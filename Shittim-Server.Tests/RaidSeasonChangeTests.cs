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
using Shittim_Server.Managers;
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
            var account = db.GetAccount(1);
            SetClock(account, new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero));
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
        services.AddSingleton<RaidManager>();
        services.AddSingleton<ParcelHandler>();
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
        Assert.Equal(OpenConditionLockReason.None, locks[OpenConditionContent.Raid]);
        Assert.Equal(OpenConditionLockReason.None, locks[OpenConditionContent.EliminateRaid]);

        using var check = NewContext();
        Assert.Equal(RaidStatus.Playing, Assert.Single(check.Raids).RaidState);
        Assert.Null(Assert.Single(check.SingleRaidLobbyInfos).PlayingRaidDB);
    }

    [Fact]
    public async Task RankedTotalAssaultKeepsTheRoomAndSpendsOneTicket()
    {
        var manager = new RaidManager(_excels);
        var mapper = Mapper();
        var handler = new RaidHandler(null!, new FixedSessionService(), _excels, mapper, manager, new ParcelHandler(_excels, mapper));
        var key = new SessionKey { AccountServerId = 1, MxToken = "t" };
        var season = RaidManager.PlayableSeasons(_excels).MaxBy(x => x.SeasonId)!;
        var stage = _excels.GetTable<RaidStageExcelT>().First(x => season.OpenRaidBossGroup.Contains(x.RaidBossGroup) && x.BossCharacterId.Count > 0 && x.RaidRoomLifeTime > 0);
        using (var db = NewContext())
        {
            var account = db.GetAccount(1);
            var currency = new AccountCurrencyDBServer(1);
            currency.CurrencyDict[CurrencyTypes.RaidTicket] = 3;
            db.Currencies.Add(currency);
            await manager.SelectSeason(db, account, season.SeasonId, account.GameSettings.ServerDateTime());
        }

        long roomId;
        var request = new RaidCreateBattleRequest { SessionKey = key, RaidUniqueId = stage.Id, Difficulty = stage.Difficulty };
        using (var db = NewContext())
        {
            var lobby = await handler.Lobby(db, new RaidLobbyRequest { SessionKey = key }, new RaidLobbyResponse());
            Assert.Equal(RaidSeasonType.Open, lobby.SeasonType);
            Assert.Equal(season.SeasonId, lobby.RaidLobbyInfoDB!.SeasonId);
            var room = await handler.CreateBattle(db, request, new RaidCreateBattleResponse());
            roomId = room.RaidDB!.ServerId;
            Assert.Equal(2, room.AccountCurrencyDB!.CurrencyDict![CurrencyTypes.RaidTicket]);
        }

        using var reload = NewContext();
        var retry = await handler.CreateBattle(reload, request, new RaidCreateBattleResponse());
        Assert.Equal(roomId, retry.RaidDB!.ServerId);
        Assert.Equal(2, retry.AccountCurrencyDB!.CurrencyDict![CurrencyTypes.RaidTicket]);

        var results = new RaidBossResultCollection();
        foreach (var boss in retry.RaidDB.RaidBossDBs!)
            results.Add(new RaidBossResult { RaidDamage = new RaidDamage { Index = boss.BossIndex, GivenDamage = boss.BossCurrentHP }, SubPartsHPs = [] });
        var clear = await handler.EndBattle(reload, new RaidEndBattleRequest { SessionKey = key, Summary = new BattleSummary
        {
            StageId = stage.Id, HashKey = 9, Winner = GroupTag.Group01, EndType = BattleEndType.Clear, EndFrame = 900,
            Group01Summary = new GroupSummary { Heroes = [] }, RaidSummary = new RaidSummary { RaidBossResults = results }
        } }, new RaidEndBattleResponse());
        Assert.True(clear.RankingPoint > 0);
        var ranking = await handler.OpponentList(reload, new RaidOpponentListRequest { SessionKey = key, IsFirstRequest = true }, new RaidOpponentListResponse());
        Assert.Equal(clear.RankingPoint, Assert.Single(ranking.OpponentUserDBs!).BestRankingPoint);
    }

    [Fact]
    public void RankedSeasonWithoutAStageStaysClosed()
    {
        var account = new AccountDBServer(12345);
        var now = new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);
        SetClock(account, now);
        var seasons = _excels.GetTable<RaidSeasonManageExcelT>();
        var season = new RaidSeasonManageExcelT
        {
            SeasonId = seasons.Max(x => x.SeasonId) + 1,
            OpenRaidBossGroup = ["MissingRaidStage"],
            SeasonStartData = "2019-12-31 00:00:00",
            SeasonEndData = "2020-01-07 00:00:00",
            SettlementEndDate = "2020-01-08 00:00:00"
        };
        seasons.Add(season);

        Assert.DoesNotContain(season, RaidManager.PlayableSeasons(_excels));
        Assert.Equal(RaidSeasonType.Close, RaidManager.SeasonFor(_excels, account).State);

        account.ContentInfo.RaidDataInfo.SeasonId = season.SeasonId;
        account.ContentInfo.TotalAssaultOpenedAt = now.UtcDateTime;
        Assert.Equal(RaidSeasonType.Close, RaidManager.SeasonFor(_excels, account).State);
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
            var account = db.GetAccount(1);
            SetClock(account, new DateTimeOffset(2026, 12, 15, 19, 5, 0, TimeSpan.Zero));
            var lobby = await manager.GetUpdatedLobby(db, account);
            var season = _excels.GetTable<EliminateRaidSeasonManageExcelT>().First(x => x.SeasonId == 40);
            Assert.Equal(40, lobby.SeasonId);
            Assert.Equal(40, lobby.NextSeasonId);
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
        SetClock(account, new DateTimeOffset(2026, 12, 15, 19, 5, 0, TimeSpan.Zero));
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
    public async Task ASelectedFutureGrandAssaultDoesNotReplaceTheOpenSeason()
    {
        using var db = NewContext();
        var account = db.GetAccount(1);
        account.ContentInfo.EliminateRaidDataInfo.SeasonId = 40;
        SetClock(account, new DateTimeOffset(2026, 12, 7, 19, 5, 0, TimeSpan.Zero));
        var handler = new EliminateRaidHandler(null!, new FixedSessionService(), _excels, Mapper(), new EliminateRaidManager(_excels), null!);

        var reply = await handler.Lobby(db, new EliminateRaidLobbyRequest { SessionKey = new SessionKey { AccountServerId = 1, MxToken = "t" } }, new EliminateRaidLobbyResponse());

        Assert.Equal(RaidSeasonType.Open, reply.SeasonType);
        Assert.Equal(39, reply.RaidLobbyInfoDB!.SeasonId);
        Assert.Equal(40, reply.RaidLobbyInfoDB.NextSeasonId);
    }

    private static void SetClock(AccountDBServer account, DateTimeOffset date)
    {
        account.GameSettings.ForceDateTime = true;
        account.GameSettings.CurrentDateTime = DateTimeOffset.Now;
        account.GameSettings.ForceDateTimeOffset = date;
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MockRaidKeepsBossDamageAcrossTeams(bool forfeited)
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
            Summary = new BattleSummary { StageId = 1, HashKey = 21, IsAbort = forfeited, EndType = forfeited ? BattleEndType.None : BattleEndType.TimeOut, RaidSummary = new RaidSummary { RaidBossResults = results } }
        };
        using (var db = NewContext())
        {
            var reply = await handler.EndBattle(db, end, new PermanentRaidEndBattleResponse());
            Assert.Equal(RaidStatus.Playing, reply.BattleHistoryDB!.Status);
            Assert.Equal(hp - 12345, reply.BattleHistoryDB.RaidBattleDB!.CurrentBossHP);
        }

        using var after = NewContext();
        var repeated = await handler.EndBattle(after, end, new PermanentRaidEndBattleResponse());
        Assert.Equal(hp - 12345, repeated.BattleHistoryDB!.RaidBattleDB!.CurrentBossHP);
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

    [Fact]
    public async Task UnlockStoryIncludesEventEpisodesThatPermanentChaptersRequire()
    {
        using var output = new MemoryStream();
        using var writer = new StreamWriter(output) { AutoFlush = true };
        var connection = new WebClientConnection(new Factory(_path), null!, _excels, writer, 1);
        await CommandFactory.CreateCommand("unlockall", connection, ["story"]).Execute();
        await CommandFactory.CreateCommand("unlockall", connection, ["story"]).Execute();

        using var db = NewContext();
        foreach (var id in new long[] { 102210, 103160, 104070, 90002110, 90002220 })
            Assert.Single(db.ScenarioHistories.Where(x => x.AccountServerId == 1 && x.ScenarioUniqueId == id));
    }

    [Fact]
    public async Task StoryClearKeepsTheReportedEpisodeInTheNextStoryList()
    {
        var mapper = Mapper();
        var handler = new ScenarioHandler(null!, new FixedSessionService(), mapper, new ScenarioManager(_excels, new ParcelHandler(_excels, mapper)));
        var key = new SessionKey { AccountServerId = 1, MxToken = "t" };
        var request = new ScenarioClearRequest { SessionKey = key, ScenarioId = 11010 };
        using (var db = NewContext())
        {
            db.Currencies.Add(new AccountCurrencyDBServer(1));
            await db.SaveChangesAsync();
            var reply = await handler.Clear(db, request, new ScenarioClearResponse());
            Assert.Equal(11010, reply.ScenarioHistoryDB!.ScenarioUniqueId);
            Assert.NotNull(reply.ParcelResultDB);
        }

        using var reload = NewContext();
        var saved = await handler.List(reload, new ScenarioListRequest { SessionKey = key }, new ScenarioListResponse());
        Assert.Equal(11010, Assert.Single(saved.ScenarioHistoryDBs!).ScenarioUniqueId);
        Assert.Null((await handler.Clear(reload, request, new ScenarioClearResponse())).ParcelResultDB);
    }

    [Fact]
    public async Task ActTwoSavesTheClearIdThatTheNextEpisodeRequires()
    {
        var mapper = Mapper();
        var handler = new ScenarioHandler(null!, new FixedSessionService(), mapper, new ScenarioManager(_excels, new ParcelHandler(_excels, mapper)));
        var key = new SessionKey { AccountServerId = 1, MxToken = "t" };
        var next = _excels.GetTable<ScenarioModeExcelT>().Single(x => x.ModeId == 201020);
        Assert.Contains(201010, next.ClearedModeId);
        using (var db = NewContext())
        {
            db.Currencies.Add(new AccountCurrencyDBServer(1));
            await db.SaveChangesAsync();
            var request = new ScenarioClearRequest { SessionKey = key, ScenarioId = 201010 };
            var clear = await handler.Clear(db, request, new ScenarioClearResponse());
            var packet = JObject.Parse(JsonConvert.SerializeObject(clear, GatewayController.OfficialPacketJsonSettings));
            Assert.Equal(201010, (long?)packet["ScenarioHistoryId"]);
        }

        using var reload = NewContext();
        var list = await handler.List(reload, new ScenarioListRequest { SessionKey = key }, new ScenarioListResponse());
        Assert.All(next.ClearedModeId, id => Assert.Contains(id, list.ScenarioHistoryIds!));
        Assert.DoesNotContain(next.ModeId, list.ScenarioHistoryIds!);
        await handler.Enter(reload, new ScenarioEnterRequest { SessionKey = key, ScenarioId = next.ModeId }, new ScenarioEnterResponse());
        Assert.Equal(next.ModeId, (await handler.Clear(reload, new ScenarioClearRequest { SessionKey = key, ScenarioId = next.ModeId }, new ScenarioClearResponse())).ScenarioHistoryId);
    }

    [Fact]
    public async Task FruLinkKeepsNewAndRecoveredPostsAndTheirReadDates()
    {
        var mapper = Mapper();
        var session = new FixedSessionService();
        var story = new ScenarioHandler(null!, session, mapper, new ScenarioManager(_excels, new ParcelHandler(_excels, mapper)));
        var sns = new SNSHandler(null!, session, _excels);
        var key = new SessionKey { AccountServerId = 1, MxToken = "t" };
        using (var db = NewContext())
        {
            db.Currencies.Add(new AccountCurrencyDBServer(1));
            db.ScenarioHistories.Add(new ScenarioHistoryDBServer { AccountServerId = 1, ScenarioUniqueId = 90100010, ClearDateTime = new DateTime(2026, 12, 1) });
            await db.SaveChangesAsync();
            var clear = await story.Clear(db, new ScenarioClearRequest { SessionKey = key, ScenarioId = 201100 }, new ScenarioClearResponse());
            Assert.Contains(clear.ParcelResultDB!.SNSPostDBs, x => x.PostId == 1 && x.SNSId == 1 && x.ReadDate == null);
        }

        var request = new SNSPostReadRequest { SessionKey = key, SNSId = 1 };
        DateTime? readAt;
        using (var db = NewContext())
        {
            var response = await sns.PostRead(db, request, new SNSPostReadResponse());
            Assert.Contains(response.SNSPostDBs, x => x.PostId == 10);
            readAt = response.SNSPostDBs.Single(x => x.PostId == 1).ReadDate;
            Assert.NotNull(readAt);
        }

        using var reload = NewContext();
        var result = await sns.PostRead(reload, request, new SNSPostReadResponse());
        Assert.Equal(readAt, result.SNSPostDBs.Single(x => x.PostId == 1).ReadDate);
        Assert.Single(result.SNSPostDBs, x => x.PostId == 10);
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
