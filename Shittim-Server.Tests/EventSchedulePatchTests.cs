using BlueArchiveAPI.Services;
using Google.FlatBuffers;
using Microsoft.Data.Sqlite;
using Schale.FlatData;
using Shittim_Server.Services;
using Xunit;

namespace Shittim_Server.Tests;

// Switching an event on rewrites the dates in the installed client's ExcelDB, and switching it off has to put back exactly what shipped - so both directions run here against a throwaway SQLCipher database with the same table name and row shape the client uses.
[Collection("exceldb-paths")]
public class EventSchedulePatchTests : IDisposable
{
    private const string Key = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"shittim-evsched-{Guid.NewGuid():N}");
    private readonly string _clientDb;
    private readonly string _dumped;
    private readonly string _originalDumpedDir = ExcelTableService.DumpedDir;
    private readonly string _stateFile = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "event_schedule.json"));
    private readonly string? _savedState;

    public EventSchedulePatchTests()
    {
        _dumped = Path.Combine(_dir, "Dumped");
        _clientDb = Path.Combine(_dir, "client", "ExcelDB.db");
        Directory.CreateDirectory(_dumped);
        Directory.CreateDirectory(Path.GetDirectoryName(_clientDb)!);

        WriteSeasonDb(_clientDb, Shipped());
        File.Copy(_clientDb, Path.Combine(_dumped, "ExcelDB.db"));

        if (File.Exists(_stateFile))
            _savedState = File.ReadAllText(_stateFile);

        ExcelTableService.DumpedDir = _dumped;
        Environment.SetEnvironmentVariable("SHITTIM_EXCELDB_SQLCIPHER_KEY", Key);
        Environment.SetEnvironmentVariable("SHITTIM_CLIENT_EXCELDB_PATH", _clientDb);
    }

    [Fact]
    public void ForcingAnEventOpenWidensEveryOneOfItsSeasonRows()
    {
        EventScheduleService.Set([828L], new ExcelTableService());

        foreach (var row in ReadBack().Where(r => r.EventContentId == 828))
        {
            Assert.Equal("2020-01-01 00:00:00", row.BeforehandExposedTime);
            Assert.Equal("2020-01-01 00:00:00", row.EventContentOpenTime);
            Assert.Equal("2099-12-31 23:59:59", row.EventContentCloseTime);
            Assert.Equal("2099-12-31 23:59:59", row.ExtensionTime);
            Assert.Equal("", row.EventContentCloseNoteTime);
        }
    }

    [Fact]
    public void EventsThatWereNotAskedForKeepTheirDates()
    {
        EventScheduleService.Set([828L], new ExcelTableService());

        var untouched = ReadBack().Single(r => r.EventContentId == 831);
        Assert.Equal("2024-06-04 11:00:00", untouched.EventContentOpenTime);
        Assert.Equal("2024-06-18 10:59:59", untouched.EventContentCloseTime);
    }

    // Everything but the five date strings has to survive the unpack-repack round trip, or switching an event on quietly rewrites the rest of the row.
    [Fact]
    public void TheRestOfTheRowSurvivesTheRewrite()
    {
        EventScheduleService.Set([828L], new ExcelTableService());

        var stage = ReadBack().Single(r => r.EventContentId == 828 && r.EventContentType == EventContentType.Stage);
        Assert.Equal("Event_Name_828", stage.Name);
        Assert.True(stage.EventDisplay);
        Assert.Equal(EventContentReleaseType.None, stage.EventContentReleaseType);
        Assert.Equal(9828, stage.EventItemId);
    }

    [Fact]
    public void SwitchingEverythingBackOffRestoresTheShippedDates()
    {
        var excel = new ExcelTableService();
        EventScheduleService.Set([828L, 831L], excel);
        EventScheduleService.Set([], excel);

        var restored = ReadBack().ToDictionary(r => (r.EventContentId, r.EventContentType));
        foreach (var original in Shipped().Where(s => s.EventContentId != 821 && s.EventContentId != 854 && s.EventContentType != EventContentType.WorldRaid))
        {
            var row = restored[(original.EventContentId, original.EventContentType)];
            Assert.Equal(original.BeforehandExposedTime, row.BeforehandExposedTime);
            Assert.Equal(original.EventContentOpenTime, row.EventContentOpenTime);
            Assert.Equal(original.EventContentCloseNoteTime, row.EventContentCloseNoteTime);
            Assert.Equal(original.EventContentCloseTime, row.EventContentCloseTime);
            Assert.Equal(original.ExtensionTime, row.ExtensionTime);
        }
    }

    [Fact]
    public void ApplyingTheSameScheduleTwiceChangesNothing()
    {
        var excel = new ExcelTableService();
        EventScheduleService.Set([828L], excel);
        var first = ReadRaw();
        EventScheduleService.Apply(excel);

        Assert.Equal(first, ReadRaw());
    }

    [Fact]
    public void StartupWithNoEnabledEventsLeavesTheClientFileUntouched()
    {
        var excel = new ExcelTableService();
        EventScheduleService.Set([], excel);

        var stock = Path.Combine(_dir, "stock", "ExcelDB.db");
        Directory.CreateDirectory(Path.GetDirectoryName(stock)!);
        WriteSeasonDb(stock, Shipped());
        Environment.SetEnvironmentVariable("SHITTIM_CLIENT_EXCELDB_PATH", stock);

        var before = File.ReadAllBytes(stock);
        Assert.Equal(0, EventScheduleService.Apply(excel, requireClient: false));
        Assert.Equal(before, File.ReadAllBytes(stock));
    }

    [Fact]
    public void AnEventWithAWorldRaidEntranceStaysShut()
    {
        EventScheduleService.Set([821L, 828L, 854L], new ExcelTableService());

        foreach (var row in ReadBack().Where(r => r.EventContentId == 821 || r.EventContentId == 854))
        {
            Assert.Equal("2099-12-31 23:59:59", row.BeforehandExposedTime);
            Assert.Equal("2099-12-31 23:59:59", row.EventContentOpenTime);
            Assert.Equal("2099-12-31 23:59:59", row.EventContentCloseTime);
            Assert.Equal("2099-12-31 23:59:59", row.ExtensionTime);
        }
        Assert.DoesNotContain(821L, EventScheduleService.Enabled);
        Assert.DoesNotContain(854L, EventScheduleService.Enabled);
    }

    // 900814 ships its raid row open until 2099, and the button that row puts in the event lobby asks for a raid nothing serves.
    [Fact]
    public void AWorldRaidSeasonIsShutEvenWithNothingSwitchedOn()
    {
        EventScheduleService.Set([], new ExcelTableService());

        var raid = ReadBack().Single(r => r.EventContentId == 900814 && r.EventContentType == EventContentType.WorldRaid);
        Assert.Equal("2099-12-31 23:59:59", raid.BeforehandExposedTime);
        Assert.Equal("2099-12-31 23:59:59", raid.EventContentOpenTime);
        Assert.Equal("2099-12-31 23:59:59", raid.ExtensionTime);
    }

    [Fact]
    public void SwitchingOnAnEventWithARaidOpensEverythingButTheRaid()
    {
        EventScheduleService.Set([900814L], new ExcelTableService());

        var rows = ReadBack().Where(r => r.EventContentId == 900814).ToList();
        Assert.Equal("2020-01-01 00:00:00", rows.Single(r => r.EventContentType == EventContentType.Stage).BeforehandExposedTime);
        Assert.Equal("2099-12-31 23:59:59", rows.Single(r => r.EventContentType == EventContentType.WorldRaid).BeforehandExposedTime);
    }

    [Fact]
    public void TotalAssaultVisibilityIsRestored()
    {
        EventScheduleService.Set([], new ExcelTableService());

        using var conn = ExcelTableService.OpenExcelDbConnection(_clientDb);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT Bytes FROM OpenConditionDBSchema";
        using var reader = cmd.ExecuteReader();
        var rows = new List<OpenConditionExcelT>();
        while (reader.Read())
            rows.Add(OpenConditionExcel.GetRootAsOpenConditionExcel(new ByteBuffer((byte[])reader[0])).UnPack());

        var raids = rows.Where(r => r.OpenConditionContentType == OpenConditionContent.Raid).ToList();
        Assert.Equal(2, raids.Count);
        Assert.All(raids, raid =>
        {
            Assert.False(raid.HideWhenLocked);
            Assert.True(raid.ContentsOpenShow);
            Assert.Equal(1041101, raid.CampaignStageId);
            Assert.Equal("UIRaidLobby", Assert.Single(raid.LockUI));
        });
        var grand = Assert.Single(rows, r => r.OpenConditionContentType == OpenConditionContent.EliminateRaid);
        Assert.False(grand.HideWhenLocked);
        Assert.True(grand.ContentsOpenShow);
    }

    [Fact]
    public void TheTotalAssaultDailyTaskKeepsItsVisibility()
    {
        EventScheduleService.Set([], new ExcelTableService());

        using var conn = ExcelTableService.OpenExcelDbConnection(_clientDb);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT Bytes FROM MissionDBSchema ORDER BY Id";
        using var reader = cmd.ExecuteReader();
        Assert.True(reader.Read());
        var raid = MissionExcel.GetRootAsMissionExcel(new ByteBuffer((byte[])reader[0]));
        Assert.Equal(400006, raid.Id);
        Assert.True(raid.ViewFlag);
        Assert.Equal(1, raid.CompleteConditionCount);
        Assert.Equal((long)CurrencyTypes.RaidTicket, raid.CompleteConditionParameter(0));
        Assert.True(reader.Read());
        var grand = MissionExcel.GetRootAsMissionExcel(new ByteBuffer((byte[])reader[0]));
        Assert.True(grand.ViewFlag);
    }

    private static List<EventContentSeasonExcelT> Shipped()
    {
        return
        [
            Season(828, EventContentType.Stage, "2024-05-14 11:00:00", "2024-05-21 11:00:00", "2024-06-04 10:59:59", "2024-06-11 10:59:59", "2024-06-01 11:00:00", display: true),
            Season(828, EventContentType.Shop, "2024-05-21 11:00:00", "2024-05-21 11:00:00", "2024-06-04 10:59:59", "2024-06-11 10:59:59", ""),
            Season(828, EventContentType.MiniGameDefense, "2024-05-21 11:00:00", "2024-05-21 11:00:00", "2024-06-04 10:59:59", "2024-06-11 10:59:59", ""),
            Season(831, EventContentType.Stage, "2024-05-28 11:00:00", "2024-06-04 11:00:00", "2024-06-18 10:59:59", "2024-06-25 10:59:59", "2024-06-15 11:00:00", display: true),
            Season(821, EventContentType.Stage, "2023-07-25 11:00:00", "2023-07-25 11:00:00", "2023-08-22 10:59:59", "2023-08-22 10:59:59", "", display: true),
            Season(821, EventContentType.WorldRaidEntrance, "2023-07-25 11:00:00", "2023-07-25 11:00:00", "2023-08-22 10:59:59", "2023-08-22 10:59:59", ""),
            Season(854, EventContentType.InteractiveWorldRaid, "2024-12-03 11:00:00", "2024-12-03 11:00:00", "2099-12-31 23:59:59", "2099-12-31 23:59:59", "", display: true),
            Season(900814, EventContentType.Stage, "2024-12-03 11:00:00", "2024-12-03 11:00:00", "2099-12-31 23:59:59", "2099-12-31 23:59:59", "", display: true),
            Season(900814, EventContentType.WorldRaid, "2024-12-03 11:00:00", "2024-12-03 11:00:00", "2099-12-31 23:59:59", "2099-12-31 23:59:59", ""),
        ];
    }

    private static EventContentSeasonExcelT Season(long id, EventContentType type, string exposed, string open, string close, string extension, string closeNote, bool display = false)
    {
        return new EventContentSeasonExcelT
        {
            EventContentId = id,
            OriginalEventContentId = id,
            Name = $"Event_Name_{id}",
            EventContentType = type,
            EventDisplay = display,
            EventItemId = 9000 + id,
            EventContentReleaseType = EventContentReleaseType.None,
            BeforehandExposedTime = exposed,
            EventContentOpenTime = open,
            EventContentCloseNoteTime = closeNote,
            EventContentCloseTime = close,
            ExtensionTime = extension,
            BeforehandScenarioGroupId = [],
        };
    }

    private static void WriteSeasonDb(string path, List<EventContentSeasonExcelT> rows)
    {
        SqliteProvider.EnsureInitialized();

        using var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWriteCreate }.ToString());
        conn.Open();

        using (var key = conn.CreateCommand())
        {
            key.CommandText = $"PRAGMA key = \"x'{Key}'\";";
            key.ExecuteNonQuery();
        }

        using (var create = conn.CreateCommand())
        {
            // Apply widens the event item expiry out of the same file, so ItemDBSchema has to be there even with nothing in it.
            create.CommandText = "CREATE TABLE EventContentSeasonDBSchema (Bytes BLOB); CREATE TABLE ItemDBSchema (Bytes BLOB); CREATE TABLE OpenConditionDBSchema (Bytes BLOB); CREATE TABLE MissionDBSchema (Id INTEGER PRIMARY KEY, Bytes BLOB)";
            create.ExecuteNonQuery();
        }

        foreach (var row in rows)
        {
            var fbb = new FlatBufferBuilder(512);
            fbb.Finish(EventContentSeasonExcel.Pack(fbb, row).Value);

            using var insert = conn.CreateCommand();
            insert.CommandText = "INSERT INTO EventContentSeasonDBSchema (Bytes) VALUES (@b)";
            insert.Parameters.Add("@b", SqliteType.Blob).Value = fbb.SizedByteArray();
            insert.ExecuteNonQuery();
        }

        foreach (var (type, hidden) in new[] { (OpenConditionContent.Raid, true), (OpenConditionContent.Raid, false), (OpenConditionContent.EliminateRaid, false) })
        {
            var fbb = new FlatBufferBuilder(256);
            fbb.Finish(OpenConditionExcel.Pack(fbb, new OpenConditionExcelT
            {
                OpenConditionContentType = type,
                CampaignStageId = 1041101,
                LockUI = [type == OpenConditionContent.Raid ? "UIRaidLobby" : "UIEliminateRaidLobby"],
                HideWhenLocked = hidden,
                ContentsOpenShow = !hidden
            }).Value);
            using var insert = conn.CreateCommand();
            insert.CommandText = "INSERT INTO OpenConditionDBSchema (Bytes) VALUES (@b)";
            insert.Parameters.Add("@b", SqliteType.Blob).Value = fbb.SizedByteArray();
            insert.ExecuteNonQuery();
        }

        foreach (var (id, ticket) in new[] { (400006L, CurrencyTypes.RaidTicket), (400007L, CurrencyTypes.EliminateTicketA) })
        {
            var fbb = new FlatBufferBuilder(256);
            fbb.Finish(MissionExcel.Pack(fbb, new MissionExcelT
            {
                Id = id,
                Category = MissionCategory.Daily,
                ViewFlag = true,
                CompleteConditionType = MissionCompleteConditionType.Reset_UseTiket,
                CompleteConditionCount = 1,
                CompleteConditionParameter = [(long)ticket]
            }).Value);
            using var insert = conn.CreateCommand();
            insert.CommandText = "INSERT INTO MissionDBSchema (Id, Bytes) VALUES (@id, @b)";
            insert.Parameters.Add("@id", SqliteType.Integer).Value = id;
            insert.Parameters.Add("@b", SqliteType.Blob).Value = fbb.SizedByteArray();
            insert.ExecuteNonQuery();
        }

        SqliteConnection.ClearAllPools();
    }

    private List<EventContentSeasonExcelT> ReadBack()
    {
        return ReadRaw().Select(b => EventContentSeasonExcel.GetRootAsEventContentSeasonExcel(new ByteBuffer(b)).UnPack()).ToList();
    }

    private List<byte[]> ReadRaw()
    {
        SqliteConnection.ClearAllPools();

        using var conn = ExcelTableService.OpenExcelDbConnection(_clientDb);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT Bytes FROM EventContentSeasonDBSchema ORDER BY rowid";

        var rows = new List<byte[]>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            rows.Add((byte[])reader[0]);
        return rows;
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("SHITTIM_EXCELDB_SQLCIPHER_KEY", null);
        Environment.SetEnvironmentVariable("SHITTIM_CLIENT_EXCELDB_PATH", null);
        ExcelTableService.DumpedDir = _originalDumpedDir;

        if (_savedState != null)
            File.WriteAllText(_stateFile, _savedState);
        else
            File.Delete(_stateFile);

        SqliteConnection.ClearAllPools();

        if (Directory.Exists(_dir))
            Directory.Delete(_dir, true);
    }
}
