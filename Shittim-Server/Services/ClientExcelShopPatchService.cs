using BlueArchiveAPI.Configuration;
using BlueArchiveAPI.Services;
using Microsoft.Data.Sqlite;
using Schale.Crypto;
using Schale.FlatData;

namespace Shittim_Server.Services;

public class ClientExcelShopPatchService : IHostedService
{
    private readonly ILogger<ClientExcelShopPatchService> logger;

    public ClientExcelShopPatchService(ILogger<ClientExcelShopPatchService> logger)
    {
        this.logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            var path = GetExcelDbPath();
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                Patch(path);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to patch client shop titles");
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private void Patch(string path)
    {
        SqliteProvider.EnsureInitialized();
        TableEncryptionService.UseEncryption = false;

        using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWrite
        }.ToString());
        conn.Open();

        var key = Environment.GetEnvironmentVariable("SHITTIM_EXCELDB_SQLCIPHER_KEY");
        if (string.IsNullOrWhiteSpace(key))
            key = Config.Instance.ServerConfiguration.ExcelDbSqlCipherKey;
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = $"PRAGMA key = \"x'{key.Trim()}'\";";
            cmd.ExecuteNonQuery();
        }

        var slots = ClientExcelSchema.RowSlots(typeof(ShopExcelT), "ShopExcel");
        var titleSlot = slots[Array.FindIndex(typeof(ShopExcelT).GetProperties(), p => p.Name == nameof(ShopExcelT.LocalizeEtcId))];
        var updates = new List<(long RowId, byte[] Bytes)>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT rowid, Bytes FROM [ShopDBSchema]";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var bytes = (byte[])reader[1];
                var shop = (ShopExcelT)RealignedRowReader.Read(bytes, typeof(ShopExcelT), slots);
                var title = shop.Id switch
                {
                    1000 => (Current: 1688668283u, Correct: 3433802547u, Goods: 1002L),
                    1001 => (Current: 2952503379u, Correct: 1229651923u, Goods: 1003L),
                    1002 => (Current: 2949797158u, Correct: 596368071u, Goods: 1004L),
                    1003 => (Current: 2795379965u, Correct: 2336304110u, Goods: 1005L),
                    _ => (Current: 0u, Correct: 0u, Goods: 0L)
                };
                if (title.Goods == 0 || shop.LocalizeEtcId == title.Correct)
                    continue;
                if (shop.CategoryType != ShopCategoryType.General || shop.LocalizeEtcId != title.Current || shop.GoodsId?.SequenceEqual([title.Goods]) != true)
                {
                    logger.LogWarning("Shop {Id} no longer has the expected title and goods; leaving it alone", shop.Id);
                    continue;
                }

                var patched = RealignedRowReader.WithUInt32(bytes, titleSlot, title.Current, title.Correct);
                if (patched != null)
                    updates.Add((reader.GetInt64(0), patched));
            }
        }

        if (updates.Count == 0)
            return;

        using (var tx = conn.BeginTransaction())
        {
            foreach (var update in updates)
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "UPDATE [ShopDBSchema] SET Bytes = @b WHERE rowid = @r";
                cmd.Parameters.Add("@b", SqliteType.Blob).Value = update.Bytes;
                cmd.Parameters.Add("@r", SqliteType.Integer).Value = update.RowId;
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }

        logger.LogInformation("Patched {Count} shop title(s) in client ExcelDB", updates.Count);
    }

    private static string GetExcelDbPath()
    {
        var configured = Environment.GetEnvironmentVariable("SHITTIM_CLIENT_EXCELDB_PATH");
        if (string.IsNullOrWhiteSpace(configured))
            configured = Config.Instance.ServerConfiguration.ClientExcelDbPath;
        if (!string.IsNullOrWhiteSpace(configured))
            return configured;

        const string relative = @"BlueArchive_Data\StreamingAssets\PUB\Resource\Preload\TableBundles\ExcelDB.db";
        var metaPath = Config.Instance.ServerConfiguration.ClientMetadataPath;
        if (!string.IsNullOrWhiteSpace(metaPath))
        {
            var idx = metaPath.IndexOf(@"\BlueArchive_Data", StringComparison.OrdinalIgnoreCase);
            if (idx > 0)
            {
                var candidate = Path.Combine(metaPath[..idx], relative);
                if (File.Exists(candidate))
                    return candidate;
            }
        }

        return SteamGameLocator.FindGameFile(relative) ?? string.Empty;
    }
}
