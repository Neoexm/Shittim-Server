using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.EntityFrameworkCore.Storage;
using Schale.Data.GameModel;

namespace Schale.Data
{
    // Brings an existing SQLite database up to date with the EF model without migrations. EnsureCreated() builds the whole schema for a brand-new database and then does nothing for one that already exists.
    // So a new entity needs a hand-written CREATE TABLE IF NOT EXISTS, and a new column on an existing entity has no escape hatch at all - it goes missing and every read of it fails at runtime.
    // Walks the model instead: missing tables come from EF's own generated script, missing columns from ALTER TABLE ... ADD COLUMN. Idempotent, so it runs on every startup.
    // Type changes, drops and renames are out of scope - SQLite cannot do them in place and they need a considered data migration.
    public static class SchemaReconciler
    {
        public static async Task<IReadOnlyList<string>> ReconcileAsync(SchaleDataContext context)
        {
            if (context.Database.IsSqlServer())
                return await ReconcileSqlServerCafeAsync(context);

            var applied = new List<string>();

            if (!context.Database.IsSqlite())
                return applied;

            var existingTables = await QueryNamesAsync(context,
                "SELECT name FROM sqlite_master WHERE type = 'table'");

            foreach (var entity in context.Model.GetEntityTypes())
            {
                var table = entity.GetTableName();
                if (string.IsNullOrEmpty(table))
                    continue;

                if (!existingTables.Contains(table))
                {
                    // A table EnsureCreated never got the chance to build. EF's create script covers the whole model, so filter it down to just this table's statement.
                    foreach (var statement in CreateStatementsFor(context, table))
                    {
                        await context.Database.ExecuteSqlRawAsync(statement);
                        applied.Add($"created table {table}");
                    }

                    existingTables.Add(table);
                    continue;
                }

                var existingColumns = await QueryNamesAsync(context,
                    $"SELECT name FROM pragma_table_info('{table.Replace("'", "''")}')");

                // Column names have to be resolved against this specific table, not taken from the property's default name.
                // Owned entities (OwnsOne) are separate entity types that share the owner's table via table splitting, and their columns carry the navigation as a prefix - WorldBossDB.HP is stored as "WorldBossDB_HP".
                // The parameterless GetColumnName() returns the unprefixed default, which reads as a missing column and ends in an ALTER TABLE ADD for a column that is already there.
                var storeObject = StoreObjectIdentifier.Table(table, entity.GetSchema());

                foreach (var property in entity.GetProperties())
                {
                    var column = property.GetColumnName(storeObject);
                    if (string.IsNullOrEmpty(column) || existingColumns.Contains(column))
                        continue;

                    // SQLite refuses a NOT NULL column without a default on a table that may already hold rows, so required columns get a zero-value default.
                    var nullability = property.IsNullable
                        ? "NULL"
                        : $"NOT NULL DEFAULT {ZeroLiteralFor(property)}";

                    var alter = $"ALTER TABLE \"{table}\" ADD COLUMN \"{column}\" {property.GetColumnType()} {nullability}";
                    await context.Database.ExecuteSqlRawAsync(alter);

                    applied.Add($"added column {table}.{column}");
                }
            }

            return applied;
        }

        private static async Task<IReadOnlyList<string>> ReconcileSqlServerCafeAsync(SchaleDataContext context)
        {
            var model = context.GetService<IDesignTimeModel>().Model;
            var cafeEntity = model.FindEntityType(typeof(CafeDBServer))!;
            var layoutEntity = model.FindEntityType(typeof(CafeLayoutDBServer))!;
            var operations = context.GetService<IMigrationsModelDiffer>().GetDifferences(null, model.GetRelationalModel());
            var tables = operations.OfType<CreateTableOperation>();
            var cafe = tables.Single(x => x.Name == cafeEntity.GetTableName() && x.Schema == cafeEntity.GetSchema());
            var layout = tables.Single(x => x.Name == layoutEntity.GetTableName() && x.Schema == layoutEntity.GetSchema());
            var store = StoreObjectIdentifier.Table(cafe.Name, cafe.Schema);
            var columnName = cafeEntity.FindProperty(nameof(CafeDBServer.VisitAcknowledgedTime))!.GetColumnName(store);
            var column = cafe.Columns.Single(x => x.Name == columnName);
            var slotIndex = layoutEntity.FindIndex([layoutEntity.FindProperty(nameof(CafeLayoutDBServer.AccountServerId))!,
                layoutEntity.FindProperty(nameof(CafeLayoutDBServer.SlotId))!])!.GetDatabaseName();
            var index = operations.OfType<CreateIndexOperation>().Single(x => x.Table == layout.Name && x.Schema == layout.Schema && x.Name == slotIndex);

            var sql = context.GetService<ISqlGenerationHelper>();
            var cafeName = sql.DelimitIdentifier(cafe.Name, cafe.Schema).Replace("'", "''");
            var layoutName = sql.DelimitIdentifier(layout.Name, layout.Schema).Replace("'", "''");
            var layoutId = $"OBJECT_ID(N'{layoutName}', N'U')";
            var upgrades = new (MigrationOperation Operation, string Condition, string Message)[]
            {
                (column, $"COL_LENGTH(N'{cafeName}', N'{column.Name.Replace("'", "''")}') IS NULL", $"added column {cafe.Name}.{column.Name}"),
                (layout, $"{layoutId} IS NULL", $"created table {layout.Name}"),
                (index, $"NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = {layoutId} AND name = N'{index.Name.Replace("'", "''")}')", $"created index {index.Name}")
            };

            var generator = context.GetService<IMigrationsSqlGenerator>();
            return await context.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                var applied = new List<string>();
                await using var transaction = await context.Database.BeginTransactionAsync();
                await using var command = context.Database.GetDbConnection().CreateCommand();
                command.Transaction = transaction.GetDbTransaction();
                command.CommandText = "DECLARE @result int; EXEC @result = sp_getapplock N'ShittimCafeSchema', N'Exclusive'; IF @result < 0 THROW 50000, 'Could not lock the Cafe schema.', 1;";
                await command.ExecuteNonQueryAsync();

                foreach (var upgrade in upgrades)
                {
                    var ddl = string.Join("\n", generator.Generate([upgrade.Operation], model).Select(x => x.CommandText));
                    command.CommandText = $"IF {upgrade.Condition}\nBEGIN\n{ddl}\nSELECT CAST(1 AS bit);\nEND\nELSE SELECT CAST(0 AS bit);";
                    if (await command.ExecuteScalarAsync() is true)
                        applied.Add(upgrade.Message);
                }

                await transaction.CommitAsync();
                return applied;
            });
        }

        private static IEnumerable<string> CreateStatementsFor(SchaleDataContext context, string table)
        {
            var script = context.Database.GenerateCreateScript();

            foreach (var statement in script.Split(';'))
            {
                var trimmed = statement.Trim();
                if (trimmed.Length == 0)
                    continue;

                // Match `CREATE TABLE "Foo" (` / `CREATE TABLE Foo (` for this table only, and skip the index statements that follow it (they are recreated below by name match).
                if (trimmed.StartsWith("CREATE TABLE", StringComparison.OrdinalIgnoreCase)
                    && NamesTable(trimmed, table))
                {
                    yield return trimmed;
                }
                else if (trimmed.StartsWith("CREATE", StringComparison.OrdinalIgnoreCase)
                    && trimmed.Contains("INDEX", StringComparison.OrdinalIgnoreCase)
                    && trimmed.Contains($"\"{table}\"", StringComparison.Ordinal))
                {
                    yield return trimmed;
                }
            }
        }

        private static bool NamesTable(string createStatement, string table)
        {
            var afterKeyword = createStatement["CREATE TABLE".Length..].TrimStart();
            var name = afterKeyword.StartsWith('"')
                ? afterKeyword[1..afterKeyword.IndexOf('"', 1)]
                : new string(afterKeyword.TakeWhile(c => !char.IsWhiteSpace(c) && c != '(').ToArray());

            return string.Equals(name, table, StringComparison.Ordinal);
        }

        private static string ZeroLiteralFor(IProperty property)
        {
            var type = Nullable.GetUnderlyingType(property.ClrType) ?? property.ClrType;

            if (type == typeof(DateTime) || type == typeof(DateTimeOffset))
                return "'0001-01-01 00:00:00'";
            if (type == typeof(string))
                return "''";
            if (type == typeof(byte[]))
                return "x''";
            if (type == typeof(Guid))
                return "'00000000-0000-0000-0000-000000000000'";
            if (type == typeof(bool) || type.IsEnum || type.IsPrimitive || type == typeof(decimal))
                return "0";

            // Collections and owned/JSON-converted values serialize to TEXT.
            return "''";
        }

        private static async Task<HashSet<string>> QueryNamesAsync(SchaleDataContext context, string sql)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);

            await using var command = context.Database.GetDbConnection().CreateCommand();
            command.CommandText = sql;

            var wasClosed = command.Connection!.State != System.Data.ConnectionState.Open;
            if (wasClosed)
                await command.Connection.OpenAsync();

            try
            {
                await using var reader = await command.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                    names.Add(reader.GetString(0));
            }
            finally
            {
                if (wasClosed)
                    await command.Connection.CloseAsync();
            }

            return names;
        }
    }
}
