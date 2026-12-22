using System.Text;
using AutoMapper;
using BlueArchiveAPI.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Schale.Data;
using Schale.Data.ModelMapping;
using Schale.MappingProfiles;
using Schale.Data.GameModel;
using Schale.FlatData;
using Schale.MX.GameLogic.Services;
using Schale.MX.Logic.Battles;
using Schale.MX.Logic.Battles.Summary;
using Schale.MX.Logic.Data;
using Schale.MX.NetworkProtocol;
using Shittim.Commands;
using Shittim.GameMasters;
using Shittim.Services.WebClient;
using Shittim_Server.Controllers.Api;
using Shittim_Server.Core;
using Shittim_Server.Core.NetworkProtocol.Handlers;
using Shittim_Server.Services;
using Xunit;
using EventHandler = Shittim_Server.Core.NetworkProtocol.Handlers.EventHandler;

namespace Shittim_Server.Tests;

[Collection("exceldb-paths")]
[Trait("ExternalExcel", "true")]
public class RaidSeasonChangeTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"shittim-season-{Guid.NewGuid():N}.sqlite3");
    private readonly string _originalDumpedDir = ExcelTableService.DumpedDir;
    private readonly ExcelTableService _excels;

    public RaidSeasonChangeTests()
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null && !File.Exists(Path.Combine(dir, "Shittim-Server", "Shittim-Server.csproj")))
            dir = Path.GetDirectoryName(dir);

        ExcelTableService.DumpedDir = new[]
        {
            Path.Combine(dir!, "Shittim-Server", "Resources", "Dumped"),
            Path.Combine(dir!, "Shittim-Server", "bin", "Debug", "net10.0", "Resources", "Dumped"),
            Path.Combine(dir!, "Shittim-Server", "bin", "Release", "net10.0", "Resources", "Dumped"),
        }.First(Directory.Exists);

        _excels = new ExcelTableService();

        if (CommandFactory.commands.Count == 0)
            CommandFactory.LoadCommands();

        using var seed = NewContext();
        seed.Database.EnsureCreated();
        seed.Accounts.Add(new AccountDBServer(12345) { ServerId = 1, Nickname = "MakiChan" });
        seed.SaveChanges();
    }

    [Fact]
    public async Task ClosedRaidRequestsLeaveAnExistingBattleAlone()
    {
        using (var db = NewContext())
        {
            db.Currencies.Add(new AccountCurrencyDBServer(1));
            db.Raids.Add(new RaidDBServer { AccountServerId = 1, ContentType = ContentType.Raid, RaidState = RaidStatus.Playing, SeasonId = 4 });
            await db.SaveChangesAsync();
        }

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IDbContextFactory<SchaleDataContext>>(new Factory(_path));
        services.AddSingleton<ISessionKeyService, FixedSessionService>();
        services.AddSingleton(_excels);
        services.AddSingleton(Mapper());
        services.AddProtocolHandlers();
        using var provider = services.BuildServiceProvider();
        var registry = provider.GetRequiredService<IProtocolHandlerRegistry>();
        registry.RegisterHandlerType(typeof(RaidHandler));

        var key = new SessionKey { AccountServerId = 1, MxToken = "t" };
        var login = Assert.IsType<RaidLoginResponse>(await registry.InvokeHandler(Protocol.Raid_Login, new RaidLoginRequest { SessionKey = key }));
        Assert.Equal(RaidSeasonType.Close, login.SeasonType);
        var lobby = Assert.IsType<RaidLobbyResponse>(await registry.InvokeHandler(Protocol.Raid_Lobby, new RaidLobbyRequest { SessionKey = key }));
        Assert.Equal(RaidSeasonType.Close, lobby.SeasonType);
        Assert.NotNull(lobby.RaidLobbyInfoDB);
        Assert.Null(lobby.RaidLobbyInfoDB.PlayingRaidDB);

        var raid = await Assert.ThrowsAsync<WebAPIException>(() => registry.InvokeHandler(Protocol.Raid_CreateBattle, new RaidCreateBattleRequest { SessionKey = key }));
        Assert.Equal(WebAPIErrorCode.RaidSeasonNotOpen, raid.ErrorCode);
        var worldRaid = await Assert.ThrowsAsync<WebAPIException>(() => registry.InvokeHandler(Protocol.WorldRaid_Lobby, new WorldRaidLobbyRequest { SessionKey = key }));
        Assert.Equal(WebAPIErrorCode.WorldRaidSeasonNotOpen, worldRaid.ErrorCode);
        var locks = AccountHandler.BuildStaticOpenConditions();
        Assert.Equal(OpenConditionLockReason.Time, locks[OpenConditionContent.Raid]);
        Assert.Equal(OpenConditionLockReason.None, locks[OpenConditionContent.EliminateRaid]);

        using var check = NewContext();
        Assert.Equal(RaidStatus.Playing, Assert.Single(check.Raids).RaidState);
        Assert.Empty(check.SingleRaidLobbyInfos);
    }

    [Fact]
    public async Task ReplayDoesNotReplaceTheLobbyAndMailClocks()
    {
        using var db = NewContext();
        var account = db.GetAccount(1);
        account.GameSettings.EnableMultiFloorRaid = true;
        await db.SaveChangesAsync();

        var session = new FixedSessionService();
        var key = new SessionKey { AccountServerId = account.ServerId, MxToken = "t" };
        var ticks = new DateTime(2026, 12, 15, 19, 37, 56).Ticks;
        var events = await new EventHandler(null!, session).RewardIncrease(db,
            new EventRewardIncreaseRequest { SessionKey = key }, new EventRewardIncreaseResponse { ServerTimeTicks = ticks });
        var notification = await new NotificationHandler(null!, session, _excels).EventContentReddotCheck(db,
            new NotificationEventContentReddotRequest { SessionKey = key }, new NotificationEventContentReddotResponse { ServerTimeTicks = ticks });
        var mail = await new MailHandler(null!, session, Mapper(), null!).List(db,
            new MailListRequest { SessionKey = key }, new MailListResponse { ServerTimeTicks = ticks });

        Assert.Equal(ticks, events.ServerTimeTicks);
        Assert.Equal(ticks, notification.ServerTimeTicks);
        Assert.Equal(ticks, mail.ServerTimeTicks);
    }

    [Fact]
    public async Task GrandAssaultSeasonChangeReachesTheLobby()
    {
        var manager = new EliminateRaidManager(_excels);

        using (var db = NewContext())
            await manager.GetUpdatedLobby(db, db.GetAccount(1));

        using (var db = NewContext())
            await ContentGM.SetEliminateRaidSeason(db, db.GetAccount(1), _excels, 40);

        using (var db = NewContext())
        {
            var lobby = await manager.GetUpdatedLobby(db, db.GetAccount(1));
            var season = _excels.GetTable<EliminateRaidSeasonManageExcelT>().First(x => x.SeasonId == 40);
            Assert.Equal(40, lobby.SeasonId);
            Assert.Equal(41, lobby.NextSeasonId);
            Assert.Equal(season.OpenRaidBossGroup01, lobby.OpenedBossGroups.First());
            Assert.Contains(season.OpenRaidBossGroup01, lobby.BestRankingPointPerBossGroup.Keys);
            Assert.Contains(season.OpenRaidBossGroup01, lobby.PlayableHighestDifficulty.Keys);

            var wire = lobby.ToMap(Mapper());
            Assert.Equal(40, wire.SeasonId);
            Assert.Equal(season.OpenRaidBossGroup01, wire.OpenedBossGroups.First());
            Assert.Contains(season.OpenRaidBossGroup01, wire.PlayableHighestDifficulty.Keys);
        }
    }

    [Theory]
    [InlineData(7, RaidSeasonType.Open)]
    [InlineData(8, RaidSeasonType.Settlement)]
    [InlineData(15, RaidSeasonType.Close)]
    public async Task GrandAssaultLoginAnnouncesTheCalendarSeason(int day, RaidSeasonType expected)
    {
        using var db = NewContext();
        var manager = new EliminateRaidManager(_excels);
        var handler = new EliminateRaidHandler(null!, new FixedSessionService(), _excels, Mapper(), manager, null!);
        var request = new EliminateRaidLoginRequest { SessionKey = new SessionKey { AccountServerId = 1, MxToken = "t" } };
        var response = new EliminateRaidLoginResponse { ServerTimeTicks = new DateTime(2026, 12, day, 19, 5, 0).Ticks };

        Assert.Equal(expected, (await handler.Login(db, request, response)).SeasonType);
    }

    [Fact]
    public async Task GrandAssaultLobbyDoesNotSetTheClockToAnOldSeason()
    {
        using var db = NewContext();
        var account = db.GetAccount(1);
        account.ContentInfo.EliminateRaidDataInfo.SeasonId = 36;
        var manager = new EliminateRaidManager(_excels);
        var handler = new EliminateRaidHandler(null!, new FixedSessionService(), _excels, Mapper(), manager, null!);
        var request = new EliminateRaidLobbyRequest { SessionKey = new SessionKey { AccountServerId = 1, MxToken = "t" } };
        var response = new EliminateRaidLobbyResponse { ServerTimeTicks = new DateTime(2026, 12, 15, 19, 5, 0).Ticks };

        var reply = await handler.Lobby(db, request, response);

        Assert.Equal(RaidSeasonType.Close, reply.SeasonType);
        Assert.NotNull(reply.RaidLobbyInfoDB);
        Assert.Equal(39, reply.RaidLobbyInfoDB.SeasonId);
        Assert.Equal(new DateTime(2026, 12, 29, 11, 0, 0), reply.RaidLobbyInfoDB.NextSeasonStartDate);
        Assert.True(Math.Abs(reply.ServerTimeTicks - account.GameSettings.ServerDateTimeTicks()) < TimeSpan.FromMinutes(1).Ticks);
    }

    [Fact]
    public async Task MockRaidStartsWithBossAndMemberState()
    {
        var handler = new PermanentRaidHandler(null!, new FixedSessionService(), _excels);
        var key = new SessionKey { AccountServerId = 1, MxToken = "t" };
        var stage = _excels.GetTable<RaidStageExcelT>().Single(x => x.Id == 1);
        var hp = _excels.GetTable<CharacterStatExcelT>().First(x => x.CharacterId == stage.BossCharacterId[0]).MaxHP100;
        var enter = new PermanentRaidEnterBattleRequest { SessionKey = key, StageId = stage.Id };

        DateTime started;
        using (var db = NewContext())
        {
            var reply = await handler.EnterBattle(db, enter, new PermanentRaidEnterBattleResponse());
            var packet = JObject.Parse(JsonConvert.SerializeObject(reply, GatewayController.OfficialPacketJsonSettings));
            var battle = Assert.IsType<JObject>(packet["BattleHistoryDB"]);
            Assert.Equal(stage.Id, (long?)battle["StageId"]);
            Assert.Equal(hp, (long?)battle["RaidBattleDB"]?["CurrentBossHP"]);
            Assert.Equal(hp, (long?)Assert.Single(Assert.IsType<JArray>(battle["RaidBossDBs"]))["BossCurrentHP"]);
            Assert.Single(Assert.IsType<JArray>(battle["RaidBattleDB"]?["RaidMembers"]));
            Assert.Empty(Assert.IsType<JArray>(battle["ParticipateCharacterUniqueIds"]));
            started = reply.BattleHistoryDB!.StartDate;
            Assert.Equal(TimeSpan.FromMilliseconds(stage.RaidRoomLifeTime), reply.BattleHistoryDB.EndDate - started);
        }

        using (var db = NewContext())
        {
            var lobby = await handler.Lobby(db, new PermanentRaidLobbyRequest { SessionKey = key }, new PermanentRaidLobbyResponse());
            Assert.Equal(started, lobby.BattleHistoryDB!.StartDate);
            Assert.Equal(1, Assert.Single(lobby.BattleHistoryDB.RaidBattleDB!.RaidMembers!).AccountId);
            var retry = await handler.EnterBattle(db, enter, new PermanentRaidEnterBattleResponse());
            Assert.Equal(started, retry.BattleHistoryDB!.StartDate);
            await handler.GiveUp(db, new PermanentRaidGiveUpRequest { SessionKey = key }, new PermanentRaidGiveUpResponse());
        }

        using var after = NewContext();
        var closed = await handler.Lobby(after, new PermanentRaidLobbyRequest { SessionKey = key }, new PermanentRaidLobbyResponse());
        Assert.Null(closed.BattleHistoryDB);
    }

    [Fact]
    public async Task MockRaidClearRecordsOneResultAndBestScore()
    {
        var handler = new PermanentRaidHandler(null!, new FixedSessionService(), _excels);
        var key = new SessionKey { AccountServerId = 1, MxToken = "t" };
        var enter = new PermanentRaidEnterBattleRequest { SessionKey = key, StageId = 1 };
        using (var db = NewContext())
            await handler.EnterBattle(db, enter, new PermanentRaidEnterBattleResponse());

        var end = new PermanentRaidEndBattleRequest
        {
            SessionKey = key,
            Summary = new BattleSummary { StageId = 1, EndFrame = 900, EndType = BattleEndType.Clear, Winner = GroupTag.Group01 }
        };
        long score;
        using (var db = NewContext())
        {
            var reply = await handler.EndBattle(db, end, new PermanentRaidEndBattleResponse());
            Assert.Equal(RaidStatus.Clear, reply.BattleHistoryDB!.Status);
            Assert.Equal(1, reply.BattleHistoryDB.StageId);
            Assert.Equal(0, reply.BattleHistoryDB.RaidBattleDB!.CurrentBossHP);
            Assert.True(reply.BattleHistoryDB.RaidBattleDB.IsClear);
            score = reply.ScoreInfo!.RankingPoint;
            Assert.True(score > 0);
            Assert.Equal(score, reply.ScoreInfo.BestRankingPoint);
        }

        using var after = NewContext();
        var replay = await handler.EndBattle(after, end, new PermanentRaidEndBattleResponse());
        Assert.Equal(score, replay.ScoreInfo!.RankingPoint);
        var lobby = await handler.Lobby(after, new PermanentRaidLobbyRequest { SessionKey = key }, new PermanentRaidLobbyResponse());
        Assert.Null(lobby.BattleHistoryDB);
        Assert.Equal(score, Assert.Single(lobby.BestScoreHistoryDBs!).Score);
    }

    [Fact]
    public async Task MockRaidKeepsBossDamageAcrossTeams()
    {
        var handler = new PermanentRaidHandler(null!, new FixedSessionService(), _excels);
        var key = new SessionKey { AccountServerId = 1, MxToken = "t" };
        var enter = new PermanentRaidEnterBattleRequest { SessionKey = key, StageId = 1 };
        long hp;
        using (var db = NewContext())
            hp = (await handler.EnterBattle(db, enter, new PermanentRaidEnterBattleResponse())).BattleHistoryDB!.RaidBattleDB!.CurrentBossHP;

        var results = new RaidBossResultCollection();
        results.Add(new RaidBossResult { RaidDamage = new RaidDamage { Index = 0, GivenDamage = 12345 } });
        var end = new PermanentRaidEndBattleRequest
        {
            SessionKey = key,
            Summary = new BattleSummary { StageId = 1, EndType = BattleEndType.TimeOut, RaidSummary = new RaidSummary { RaidBossResults = results } }
        };
        using (var db = NewContext())
        {
            var reply = await handler.EndBattle(db, end, new PermanentRaidEndBattleResponse());
            Assert.Equal(RaidStatus.Playing, reply.BattleHistoryDB!.Status);
            Assert.Equal(hp - 12345, reply.BattleHistoryDB.RaidBattleDB!.CurrentBossHP);
        }

        using var after = NewContext();
        var lobby = await handler.Lobby(after, new PermanentRaidLobbyRequest { SessionKey = key }, new PermanentRaidLobbyResponse());
        Assert.Equal(hp - 12345, lobby.BattleHistoryDB!.RaidBossDBs![0].BossCurrentHP);
        var next = await handler.EnterBattle(after, enter, new PermanentRaidEnterBattleResponse());
        Assert.Equal(hp - 12345, next.BattleHistoryDB!.RaidBattleDB!.CurrentBossHP);
    }

    private static IMapper Mapper()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAutoMapper(cfg => { }, typeof(GameModelsMappingProfile).Assembly);
        return services.BuildServiceProvider().GetRequiredService<IMapper>();
    }

    // The lobby is the only thing the client reads, so a season that only lands on the account row still shows the old boss.
    [Fact]
    public async Task ASeasonSetWhileNoLobbyRowExistsStillShowsTheRightBoss()
    {
        using (var db = NewContext())
            await ContentGM.SetEliminateRaidSeason(db, db.GetAccount(1), _excels, 40);

        using (var db = NewContext())
        {
            var lobby = await new EliminateRaidManager(_excels).GetUpdatedLobby(db, db.GetAccount(1));
            var season = _excels.GetTable<EliminateRaidSeasonManageExcelT>().First(x => x.SeasonId == 40);
            Assert.Equal(season.OpenRaidBossGroup01, lobby.OpenedBossGroups.First());
        }
    }

    [Fact]
    public async Task EverySeasonAppliesThroughTheChatCommand()
    {
        var failures = new StringBuilder();

        using (var db = NewContext())
        {
            await new EliminateRaidManager(_excels).GetUpdatedLobby(db, db.GetAccount(1));
        }

        foreach (var seasonId in _excels.GetTable<EliminateRaidSeasonManageExcelT>().Select(x => x.SeasonId))
            await Run("grand", seasonId, failures);

        Assert.True(failures.Length == 0, failures.ToString());
    }

    private async Task Run(string type, long seasonId, StringBuilder failures)
    {
        using var output = new MemoryStream();
        var writer = new StreamWriter(output) { AutoFlush = true };
        var connection = new WebClientConnection(new Factory(_path), null!, _excels, writer, 1);

        var cmd = CommandFactory.CreateCommand("setseason", connection, [type, seasonId.ToString()]);
        try
        {
            await cmd.Execute();
        }
        catch (Exception ex)
        {
            failures.AppendLine($"{type} {seasonId}: {ex}");
            return;
        }

        var text = Encoding.UTF8.GetString(output.ToArray());
        if (!text.Contains($"set to {seasonId}"))
            failures.AppendLine($"{type} {seasonId}: {text.Replace(Environment.NewLine, " / ").Trim()}");
    }

    private SchaleDataContext NewContext() => new(
        new DbContextOptionsBuilder<SchaleDataContext>().UseSqlite($"Data Source={_path}").Options);

    private sealed class Factory(string path) : IDbContextFactory<SchaleDataContext>
    {
        public SchaleDataContext CreateDbContext() => new(
            new DbContextOptionsBuilder<SchaleDataContext>().UseSqlite($"Data Source={path}").Options);
    }

    private class FixedSessionService : ISessionKeyService
    {
        public Task<AccountDBServer> GetAuthenticatedUser(SchaleDataContext context, SessionKey? sessionKey) =>
            Task.FromResult(context.GetAccount(sessionKey!.AccountServerId));

        public Task<SessionKey?> GenerateSession(long publisherAccountId, string? customToken = null) => throw new NotSupportedException();
        public bool ValidateRequest(RequestPacket request) => true;
        public void RevokeSession(long userId) { }
        public int PurgeExpiredSessions(TimeSpan maxInactivity) => 0;
    }

    public void Dispose()
    {
        ExcelTableService.DumpedDir = _originalDumpedDir;
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (File.Exists(_path)) File.Delete(_path);
    }
}
