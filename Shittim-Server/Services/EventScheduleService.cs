using System.Text.Json;
using BlueArchiveAPI.Configuration;
using BlueArchiveAPI.Services;
using Google.FlatBuffers;
using Microsoft.Data.Sqlite;
using Schale.Crypto;
using Schale.FlatData;
using Serilog;

namespace Shittim_Server.Services;

// Whether an event is running is decided entirely inside the client: MX.Data.EventContentData compares the current time against the EventContentSeasonExcel date strings from its own ExcelDB.db (IsEventActivated over BeforehandExposedTime..ExtensionTime, IsEventPlayable over OpenTime..CloseTime, IsEventRewardable over OpenTime..ExtensionTime), and none of that is on the wire. So running an old event again means rewriting those dates in the client's table, the same way ClientExcelBannerPatchService rewrites banner art.
// The server's own dump is never patched, so it stays the source of the shipped dates a switched-off event gets restored to.
public static class EventScheduleService
{
    private const string SchemaTable = "EventContentSeasonDBSchema";
    private const string ItemSchemaTable = "ItemDBSchema";
    private const string ForcedOpen = "2020-01-01 00:00:00";
    private const string ForcedClose = "2099-12-31 23:59:59";

    private static string StatePath => Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "event_schedule.json");

    private class ScheduleState
    {
        public List<long> enabled { get; set; } = new();
    }

    public static HashSet<long> Enabled { get; private set; } = new();

    public static void Load()
    {
        try
        {
            var path = Path.GetFullPath(StatePath);
            if (!File.Exists(path))
                return;

            var state = JsonSerializer.Deserialize<ScheduleState>(File.ReadAllText(path));
            if (state == null)
                return;

            Enabled = state.enabled.ToHashSet();
            if (Enabled.Count > 0)
                Log.Information("Event schedule override: {Count} event(s) forced open", Enabled.Count);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Could not read {Path}, the event schedule stays as the client shipped it", StatePath);
        }
    }

    public static int Set(IEnumerable<long> enabled, ExcelTableService excel)
    {
        var previous = Enabled;
        Enabled = enabled.ToHashSet();

        int written;
        try
        {
            written = Apply(excel);
        }
        catch
        {
            // the caller turns this into a BadRequest, so persisting first would leave disk and process state insisting the events are on while the operator was told it failed - and Load() would pick that up again at the next start
            Enabled = previous;
            throw;
        }

        var state = new ScheduleState { enabled = Enabled.OrderBy(x => x).ToList() };
        File.WriteAllText(Path.GetFullPath(StatePath), JsonSerializer.Serialize(state, new JsonSerializerOptions { WriteIndented = true }));
        return written;
    }

    // Rewrites every season row in the client's ExcelDB to either the forced-open window or its shipped one, so the result depends only on the current enabled set and re-applying it changes nothing.
    public static int Apply(ExcelTableService excel, bool requireClient = true)
    {
        if (!requireClient && Enabled.Count == 0)
            return 0;

        var dbPath = GetExcelDbPath();
        var hasClient = File.Exists(dbPath);

        // grouped rather than a plain ToDictionary because a client that ever ships two rows for one (id, type) would otherwise throw out of the startup re-apply, which GameServer only logs - every forced date would quietly go back to shipped
        var pristine = excel.GetTable<EventContentSeasonExcelT>()
            .GroupBy(s => (s.EventContentId, s.EventContentType))
            .ToDictionary(g => g.Key, g => g.First());
        if (pristine.Count == 0)
            throw new InvalidOperationException("EventContentSeasonExcel loaded empty on the server side, so there is nothing to restore switched-off events to");

        var raidIds = pristine.Values.GroupBy(s => s.EventContentId).Where(g => !CanSchedule(g)).Select(g => g.Key).ToHashSet();
        Enabled = Enabled.Except(raidIds).ToHashSet();
        if (!hasClient)
        {
            if (!requireClient && Enabled.Count == 0)
                return 0;
            throw new FileNotFoundException("The installed client's ExcelDB.db was not found, so the event schedule cannot be changed", dbPath);
        }

        SqliteProvider.EnsureInitialized();

        var matched = 0;
        var seasonChanges = 0;
        var unmatched = 0;
        var expiryChanged = 0;

        // ExcelDB flatbuffer strings are stored plaintext (the SQLCipher layer is the only encryption), so read and write them with the string cipher off or every untouched field comes back mangled. The repack is not byte-identical - the builder lays a buffer out its own way - but it is value-identical and stable, so applying the same enabled set twice writes the same bytes the second time. UseEncryption is the same process-global a table load flips, and this runs on a request thread, so it takes the loader's lock for as long as the unpack and repack below need the flag to stay put.
        lock (ExcelTableService.loadLock)
        {
            TableEncryptionService.UseEncryption = false;

            using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = dbPath,
                Mode = SqliteOpenMode.ReadWrite,
                Pooling = false
            }.ToString());
            conn.Open();
            ApplyKey(conn);

            var properties = typeof(EventContentSeasonExcelT).GetProperties();
            var compiledSlots = Enumerable.Range(0, properties.Length).ToArray();
            var clientSlots = ClientExcelSchema.SlotMapFor(typeof(EventContentSeasonExcelT), "EventContentSeasonExcel");
            var dateNames = new[] { nameof(EventContentSeasonExcelT.BeforehandExposedTime), nameof(EventContentSeasonExcelT.EventContentOpenTime), nameof(EventContentSeasonExcelT.EventContentCloseTime), nameof(EventContentSeasonExcelT.ExtensionTime), nameof(EventContentSeasonExcelT.EventContentCloseNoteTime) };
            var rows = new List<(long RowId, EventContentSeasonExcelT Season, byte[] Bytes, int[] Slots)>();
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = $"SELECT rowid, Bytes FROM [{SchemaTable}]";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    var bytes = (byte[])reader[1];
                    var slots = compiledSlots;
                    if (clientSlots != null)
                    {
                        var (compiled, candidate) = RealignedRowReader.ScoreMaps(bytes, properties, clientSlots);
                        if (candidate < compiled)
                            slots = clientSlots;
                    }
                    EventContentSeasonExcelT season;
                    try { season = (EventContentSeasonExcelT)RealignedRowReader.Read(bytes, typeof(EventContentSeasonExcelT), slots); }
                    catch when (clientSlots != null && slots == compiledSlots)
                    {
                        slots = clientSlots;
                        season = (EventContentSeasonExcelT)RealignedRowReader.Read(bytes, typeof(EventContentSeasonExcelT), slots);
                    }
                    rows.Add((reader.GetInt64(0), season, bytes, slots));
                }
            }

            raidIds.UnionWith(rows.Select(row => row.Season).GroupBy(s => s.EventContentId).Where(g => !CanSchedule(g)).Select(g => g.Key));
            Enabled = Enabled.Except(raidIds).ToHashSet();

            using (var tx = conn.BeginTransaction())
            {
                foreach (var row in rows)
                {
                    var rec = row.Season;
                    var dates = (rec.BeforehandExposedTime, rec.EventContentOpenTime, rec.EventContentCloseTime, rec.ExtensionTime, rec.EventContentCloseNoteTime);

                    // WorldRaidData loads the season rows even when the events are closed.
                    if (rec.EventContentType == EventContentType.WorldRaid || rec.EventContentType != EventContentType.Raid && raidIds.Contains(rec.EventContentId))
                    {
                        rec.BeforehandExposedTime = ForcedClose;
                        rec.EventContentOpenTime = ForcedClose;
                        rec.EventContentCloseTime = ForcedClose;
                        rec.ExtensionTime = ForcedClose;
                        rec.EventContentCloseNoteTime = "";
                    }
                    else if (Enabled.Contains(rec.EventContentId))
                    {
                        rec.BeforehandExposedTime = ForcedOpen;
                        rec.EventContentOpenTime = ForcedOpen;
                        rec.EventContentCloseTime = ForcedClose;
                        rec.ExtensionTime = ForcedClose;
                        // TimeService.TryParse only runs on a non-empty string, so blanking this leaves CloseNoteTime at DateTime.MinValue and IsEventCloseNotifyPeriod short-circuits instead of nagging that a permanently-open event is about to end.
                        rec.EventContentCloseNoteTime = "";
                    }
                    else if (pristine.TryGetValue((rec.EventContentId, rec.EventContentType), out var original))
                    {
                        rec.BeforehandExposedTime = original.BeforehandExposedTime;
                        rec.EventContentOpenTime = original.EventContentOpenTime;
                        rec.EventContentCloseTime = original.EventContentCloseTime;
                        rec.ExtensionTime = original.ExtensionTime;
                        rec.EventContentCloseNoteTime = original.EventContentCloseNoteTime;
                    }
                    else
                    {
                        unmatched++;
                        continue;
                    }

                    matched++;
                    if (dates == (rec.BeforehandExposedTime, rec.EventContentOpenTime, rec.EventContentCloseTime, rec.ExtensionTime, rec.EventContentCloseNoteTime))
                        continue;

                    var newBytes = row.Bytes;
                    var oldDates = new[] { dates.Item1, dates.Item2, dates.Item3, dates.Item4, dates.Item5 };
                    var newDates = new[] { rec.BeforehandExposedTime, rec.EventContentOpenTime, rec.EventContentCloseTime, rec.ExtensionTime, rec.EventContentCloseNoteTime };
                    for (var i = 0; i < dateNames.Length; i++)
                    {
                        if (oldDates[i] == newDates[i] || (string.IsNullOrEmpty(oldDates[i]) && string.IsNullOrEmpty(newDates[i])))
                            continue;
                        var slot = row.Slots[Array.FindIndex(properties, x => x.Name == dateNames[i])];
                        newBytes = RealignedRowReader.WithString(newBytes, slot, newDates[i]) ?? throw new InvalidOperationException($"EventContentSeasonExcel row {row.RowId} has no {dateNames[i]} field to rewrite");
                    }

                    using var upd = conn.CreateCommand();
                    upd.Transaction = tx;
                    upd.CommandText = $"UPDATE [{SchemaTable}] SET Bytes = @b WHERE rowid = @r";
                    upd.Parameters.Add("@b", SqliteType.Blob).Value = newBytes;
                    upd.Parameters.Add("@r", SqliteType.Integer).Value = row.RowId;
                    upd.ExecuteNonQuery();
                    seasonChanges++;
                }

                var shippedRaidConditions = excel.GetTable<OpenConditionExcelT>().Where(x => x.OpenConditionContentType == OpenConditionContent.Raid).ToList();
                var raidConditions = new List<(long RowId, OpenConditionExcelT Condition)>();
                using (var cmd = conn.CreateCommand())
                {
                    cmd.Transaction = tx;
                    cmd.CommandText = "SELECT rowid, Bytes FROM OpenConditionDBSchema";
                    using var reader = cmd.ExecuteReader();
                    while (reader.Read())
                    {
                        var condition = OpenConditionExcel.GetRootAsOpenConditionExcel(new ByteBuffer((byte[])reader[1]));
                        if (condition.OpenConditionContentType != OpenConditionContent.Raid || !condition.HideWhenLocked || condition.ContentsOpenShow)
                            continue;
                        var row = condition.UnPack();
                        var shipped = shippedRaidConditions.FirstOrDefault(x => x.CampaignStageId == row.CampaignStageId && x.ScenarioModeId == row.ScenarioModeId &&
                            x.LockUI.SequenceEqual(row.LockUI) && (x.ContentsOpenShow || !x.HideWhenLocked));
                        if (shipped == null)
                            continue;
                        row.HideWhenLocked = shipped.HideWhenLocked;
                        row.ContentsOpenShow = shipped.ContentsOpenShow;
                        raidConditions.Add((reader.GetInt64(0), row));
                    }
                }

                foreach (var (rowId, raidCondition) in raidConditions)
                {
                    var fbb = new FlatBufferBuilder(256);
                    fbb.Finish(OpenConditionExcel.Pack(fbb, raidCondition).Value);

                    using var upd = conn.CreateCommand();
                    upd.Transaction = tx;
                    upd.CommandText = "UPDATE OpenConditionDBSchema SET Bytes = @b WHERE rowid = @r";
                    upd.Parameters.Add("@b", SqliteType.Blob).Value = fbb.SizedByteArray();
                    upd.Parameters.Add("@r", SqliteType.Integer).Value = rowId;
                    upd.ExecuteNonQuery();
                }

                using (var cmd = conn.CreateCommand())
                {
                    cmd.Transaction = tx;
                    cmd.CommandText = "SELECT Bytes FROM MissionDBSchema WHERE Id = 400006";
                    if (cmd.ExecuteScalar() is byte[] bytes)
                    {
                        var buffer = new ByteBuffer(bytes);
                        var mission = MissionExcel.GetRootAsMissionExcel(buffer);
                        if (mission.Id == 400006 && mission.Category == MissionCategory.Daily && !mission.ViewFlag &&
                            mission.CompleteConditionType == MissionCompleteConditionType.Reset_UseTiket &&
                            mission.CompleteConditionParameterLength == 1 && mission.CompleteConditionParameter(0) == (long)CurrencyTypes.RaidTicket &&
                            excel.GetTable<MissionExcelT>().Any(x => x.Id == mission.Id && x.ViewFlag))
                        {
                            var table = new Table(buffer.GetInt(0), buffer);
                            var slot = table.__offset(16);
                            if (slot != 0)
                            {
                                buffer.Put(table.bb_pos + slot, 1);
                                cmd.CommandText = "UPDATE MissionDBSchema SET Bytes = @b WHERE Id = 400006";
                                cmd.Parameters.Add("@b", SqliteType.Blob).Value = bytes;
                                cmd.ExecuteNonQuery();
                            }
                        }
                    }
                }
                tx.Commit();
            }

            // Event currency disappears from the inventory once its ItemExcel.ExpirationDateTime is in the past: ItemObject.IsValid is nothing but IsRemainExpirationTime and InventoryObjectBase.GetList drops whatever is invalid, so a replayed event hands out tokens the player is told they received and then cannot find. Blanking the date on the forced-open events leaves IsRemainExpirationTime on its is-null-or-empty early out, which also keeps them out of the lobby's expiring-soon popup.
            var itemOwners = new Dictionary<long, List<long>>();
            foreach (var currency in excel.GetTable<EventContentCurrencyItemExcelT>().Where(x => x.ItemUniqueId != 0))
            {
                if (!itemOwners.TryGetValue(currency.ItemUniqueId, out var owners))
                    itemOwners[currency.ItemUniqueId] = owners = new List<long>();
                owners.Add(currency.EventContentId);
            }
            foreach (var season in pristine.Values.Where(x => x.EventItemId != 0))
            {
                if (!itemOwners.TryGetValue(season.EventItemId, out var owners))
                    itemOwners[season.EventItemId] = owners = new List<long>();
                owners.Add(season.EventContentId);
            }

            var shippedExpiry = excel.GetTable<ItemExcelT>()
                .Where(x => itemOwners.ContainsKey(x.Id) && !string.IsNullOrEmpty(x.ExpirationDateTime))
                .GroupBy(x => x.Id)
                .ToDictionary(g => g.Key, g => g.First().ExpirationDateTime);

            // ItemExcel drifted the same way ShopRecruitExcel did, and the write has to poke the one field rather than repack: Pack re-emits at our slot indices, so ExpirationDateTime would land on the client's slot 28 (ShopCategory) and every slot past our last field would be dropped.
            var itemSlots = ClientExcelSchema.RowSlots(typeof(ItemExcelT), "ItemExcel");
            var expirySlot = itemSlots[Array.FindIndex(typeof(ItemExcelT).GetProperties(), p => p.Name == nameof(ItemExcelT.ExpirationDateTime))];

            var itemRows = new List<(long RowId, byte[] Bytes)>();
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = $"SELECT rowid, Bytes FROM [{ItemSchemaTable}]";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                    itemRows.Add((reader.GetInt64(0), (byte[])reader[1]));
            }

            using (var tx = conn.BeginTransaction())
            {
                foreach (var row in itemRows)
                {
                    var rec = (ItemExcelT)RealignedRowReader.Read(row.Bytes, typeof(ItemExcelT), itemSlots);
                    if (!itemOwners.TryGetValue(rec.Id, out var owners) || !shippedExpiry.TryGetValue(rec.Id, out var shipped))
                        continue;

                    var wanted = owners.Any(Enabled.Contains) ? "" : shipped;
                    if (rec.ExpirationDateTime == wanted)
                        continue;

                    var newBytes = RealignedRowReader.WithString(row.Bytes, expirySlot, wanted);
                    if (newBytes == null)
                        continue;

                    using var upd = conn.CreateCommand();
                    upd.Transaction = tx;
                    upd.CommandText = $"UPDATE [{ItemSchemaTable}] SET Bytes = @b WHERE rowid = @r";
                    upd.Parameters.Add("@b", SqliteType.Blob).Value = newBytes;
                    upd.Parameters.Add("@r", SqliteType.Integer).Value = row.RowId;
                    upd.ExecuteNonQuery();
                    expiryChanged++;
                }
                tx.Commit();
            }
        }

        // every .db under Preload\TableBundles is crc32'd against TableCatalog.bytes, and the pass that keeps those in step runs earlier in startup than this one does, so the rows just written have to carry the recorded checksum with them or the client calls the set damaged and restores the shipped ExcelDB.db over them.
        var install = ModCatalogService.InstallCatalogPath();
        if (install != null)
        {
            var installedDb = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(install)!, "..", "..", "Preload", "TableBundles", "ExcelDB.db"));
            if (string.Equals(Path.GetFullPath(dbPath), installedDb, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                ModCatalogService.SyncTableCatalog(install);
        }

        if (expiryChanged > 0)
            Log.Information("Event schedule: {Count} event currency item(s) had their expiry date rewritten", expiryChanged);

        if (unmatched > 0)
            Log.Warning("Event schedule: {Count} client season row(s) have no counterpart in the server's dump and were left alone", unmatched);

        Log.Information("Event schedule: {Written} season row(s) rewritten, {Enabled} event(s) forced open", seasonChanges, Enabled.Count);
        return matched;
    }

    internal static bool CanSchedule(IEnumerable<EventContentSeasonExcelT> seasons)
        => !seasons.Any(s => s.EventContentType is EventContentType.WorldRaidEntrance or EventContentType.InteractiveWorldRaid)
            && seasons.Any(s => s.EventContentType is not (EventContentType.Raid or EventContentType.WorldRaid));

    private static void ApplyKey(SqliteConnection conn)
    {
        var key = Environment.GetEnvironmentVariable("SHITTIM_EXCELDB_SQLCIPHER_KEY");
        if (string.IsNullOrWhiteSpace(key))
            key = Config.Instance.ServerConfiguration.ExcelDbSqlCipherKey;

        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"PRAGMA key = \"x'{key.Trim()}'\";";
        cmd.ExecuteNonQuery();
    }

    private static string GetExcelDbPath()
    {
        var configured = Environment.GetEnvironmentVariable("SHITTIM_CLIENT_EXCELDB_PATH");
        if (string.IsNullOrWhiteSpace(configured))
            configured = Config.Instance.ServerConfiguration.ClientExcelDbPath;
        if (!string.IsNullOrWhiteSpace(configured))
        {
            // scanning on from here would rewrite whichever install the Steam locator turns up rather than the one that was named, and on a machine holding two copies that is the wrong game getting patched with no sign it happened
            if (!File.Exists(configured))
                throw new FileNotFoundException("The configured client ExcelDB.db does not exist", configured);
            return configured;
        }

        const string relative = @"BlueArchive_Data\StreamingAssets\PUB\Resource\Preload\TableBundles\ExcelDB.db";

        // Derive from the configured client-metadata install root (same install tree).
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

        // Any Steam library can hold the install.
        return SteamGameLocator.FindGameFile(relative) ?? string.Empty;
    }
}
