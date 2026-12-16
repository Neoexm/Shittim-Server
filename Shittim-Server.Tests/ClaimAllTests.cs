using AutoMapper;
using BlueArchiveAPI.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Schale.Data;
using Schale.Data.GameModel;
using Schale.FlatData;
using Schale.MappingProfiles;
using Schale.MX.Data;
using Schale.MX.NetworkProtocol;
using Shittim_Server.Core.NetworkProtocol.Handlers;
using Shittim_Server.Services;
using Xunit;

namespace Shittim_Server.Tests;

[Collection("exceldb-paths")]
[Trait("ExternalExcel", "true")]
public class ClaimAllTests
{
    [Fact]
    public async Task SpendingApAndFinishingArenaBattleAdvanceBattlePassTasks()
    {
        using var db = NewContext();
        var account = NewAccount(db);
        db.Currencies.Single().UpdateCurrency(CurrencyTypes.ActionPoint, 20, account.GameSettings.ServerDateTime());
        db.SaveChanges();

        var parcels = new ParcelHandler(Excels, Mapper);
        await parcels.BuildParcel(db, account, new ParcelResult(ParcelType.Currency, (long)CurrencyTypes.ActionPoint, 10), isConsume: true);
        var ap = Excels.GetTable<BattlePassMissionExcelT>().Single(x => x.Id == 3011001);
        Assert.Equal(MissionCompleteConditionType.Reset_UseActionPoint, ap.CompleteConditionType);
        Assert.Equal(10, db.MissionProgresses.Single(x => x.MissionUniqueId == ap.Id).ProgressParameters[0]);

        var arena = new ArenaHandler(null!, new FixedSessionService(), Excels, parcels, Mapper, new MissionService(Excels, Mapper));
        await arena.EnterBattlePart2(db, new ArenaEnterBattlePart2Request { SessionKey = Key(account) }, new ArenaEnterBattlePart2Response());
        var participation = Excels.GetTable<BattlePassMissionExcelT>().Single(x => x.Id == 3012005);
        Assert.Equal(MissionCompleteConditionType.Reset_JoinArenaCount, participation.CompleteConditionType);
        Assert.Equal(1, db.MissionProgresses.Single(x => x.MissionUniqueId == participation.Id).ProgressParameters[0]);
    }

    [Fact]
    public async Task ClaimAllOnTheAllTabClaimsACompletedCafeDaily()
    {
        using var db = NewContext();
        var account = NewAccount(db);
        var daily = CompletedCafeDaily(db, account);

        var response = await Handler().MultipleReward(db,
            new MissionMultipleRewardRequest { SessionKey = Key(account), MissionCategory = MissionCategory.All },
            new MissionMultipleRewardResponse());

        Assert.Contains(response.AddedHistoryDBs!, x => x.MissionUniqueId == daily.Id);
        Assert.Empty(db.MissionProgresses.Where(x => x.AccountServerId == account.ServerId && x.MissionUniqueId == daily.Id));
        Assert.Single(db.MissionHistories.Where(x => x.AccountServerId == account.ServerId && x.MissionUniqueId == daily.Id));
    }

    [Fact]
    public async Task LessonProgressIsAvailableToTheBattlePassOnTheNextRequest()
    {
        using var db = NewContext();
        var account = NewAccount(db);
        var currency = db.Currencies.Single();
        currency.UpdateCurrency(CurrencyTypes.AcademyTicket, 1, account.GameSettings.ServerDateTime());
        await db.SaveChangesAsync();

        var rewardGroups = Excels.GetTable<AcademyRewardExcelT>().Where(x => x.LocationRank == 1).Select(x => x.ScheduleGroupId).ToHashSet();
        var zone = Excels.GetTable<AcademyZoneExcelT>().First(x => rewardGroups.Contains(x.RewardGroupId));
        var mission = Excels.GetTable<BattlePassMissionExcelT>().First(x =>
            x.CompleteConditionType == MissionCompleteConditionType.Reset_CompleteScheduleCount && x.CompleteConditionCount == 1);
        var parcels = new ParcelHandler(Excels, Mapper);
        var session = new FixedSessionService();
        var academy = new AcademyHandler(null!, session, Excels, parcels, Mapper, new MissionService(Excels, Mapper));
        var attended = await academy.AttendSchedule(db,
            new AcademyAttendScheduleRequest { SessionKey = Key(account), ZoneId = zone.Id }, new AcademyAttendScheduleResponse());
        Assert.NotNull(attended.ParcelResultDB);
        Assert.DoesNotContain(attended.ParcelResultDB.DisplaySequence!, x => x.Key.Type == ParcelType.Currency && x.Key.Id == (long)CurrencyTypes.AcademyTicket);
        Assert.Equal(0, db.Currencies.Single().CurrencyDict[CurrencyTypes.AcademyTicket]);

        using var nextRequest = new SchaleDataContext(
            new DbContextOptionsBuilder<SchaleDataContext>().UseSqlite(db.Database.GetConnectionString()!).Options);
        var battlePass = new BattlePassHandler(null!, session, Excels, parcels);
        var missions = await battlePass.MissionList(nextRequest,
            new BattlePassMissionListRequest { SessionKey = Key(account), BattlePassId = mission.BattlePassId }, new BattlePassMissionListResponse());
        var progress = Assert.Single(missions.ProgressDBs!, x => x.MissionUniqueId == mission.Id);
        Assert.Equal(1, progress.ProgressParameters![0]);
        Assert.True(progress.Complete);
    }

    [Fact]
    public async Task ClaimAllOnTheDailyTabClaimsACompletedCafeDaily()
    {
        using var db = NewContext();
        var account = NewAccount(db);
        var daily = CompletedCafeDaily(db, account);

        var response = await Handler().MultipleReward(db,
            new MissionMultipleRewardRequest { SessionKey = Key(account), MissionCategory = MissionCategory.Daily },
            new MissionMultipleRewardResponse());

        Assert.Contains(response.AddedHistoryDBs!, x => x.MissionUniqueId == daily.Id);
    }

    [Fact]
    public async Task AZeroEventContentIdDoesNotFilterEveryMissionOut()
    {
        using var db = NewContext();
        var account = NewAccount(db);
        var daily = CompletedCafeDaily(db, account);

        var response = await Handler().MultipleReward(db,
            new MissionMultipleRewardRequest { SessionKey = Key(account), MissionCategory = MissionCategory.All, EventContentId = 0 },
            new MissionMultipleRewardResponse());

        Assert.Contains(response.AddedHistoryDBs!, x => x.MissionUniqueId == daily.Id);
    }

    [Fact]
    public async Task BothClaimRoutesCountEachDailyTaskOncePerDay()
    {
        using var db = NewContext();
        var account = NewAccount(db);
        var now = account.GameSettings.ServerDateTime();
        var dailyStart = MissionService.DailyMissionStart(now);
        var daily = CompletedCafeDaily(db, account);
        var missions = Excels.GetTable<MissionExcelT>();
        var login = missions.Single(x => x.Id == 1513);
        var milestone = missions.Single(x => x.Id == 1701);
        db.MissionHistories.AddRange(
            new MissionHistoryDBServer { AccountServerId = account.ServerId, MissionUniqueId = 1502, CompleteTime = dailyStart },
            new MissionHistoryDBServer { AccountServerId = account.ServerId, MissionUniqueId = 1502, CompleteTime = dailyStart },
            new MissionHistoryDBServer { AccountServerId = account.ServerId, MissionUniqueId = 1503, CompleteTime = dailyStart.AddSeconds(-1) });
        db.SaveChanges();

        var single = await Handler().Reward(db, new MissionRewardRequest { SessionKey = Key(account), MissionUniqueId = daily.Id }, new MissionRewardResponse());
        var singleProgress = Assert.Single(single.MissionProgressDBs!);
        Assert.Equal(milestone.Id, singleProgress.MissionUniqueId);
        Assert.Equal(2, singleProgress.ProgressParameters![0]);

        CompleteMission(db, account, login);
        var batch = await Handler().MultipleReward(db,
            new MissionMultipleRewardRequest { SessionKey = Key(account), MissionCategory = MissionCategory.Daily }, new MissionMultipleRewardResponse());
        var progress = Assert.Single(batch.MissionProgressDBs!, x => x.MissionUniqueId == milestone.Id);
        Assert.Equal(3, progress.ProgressParameters![0]);
        Assert.False(progress.Complete);
        Assert.Equal(5, db.MissionHistories.Count());
    }

    [Fact]
    public async Task TheDailyMilestoneIsClaimableOnceAndDoesNotCountItself()
    {
        using var db = NewContext();
        var account = NewAccount(db);
        var now = account.GameSettings.ServerDateTime();
        var daily = CompletedCafeDaily(db, account);
        var missions = Excels.GetTable<MissionExcelT>();
        var milestone = missions.Single(x => x.Id == 1701);
        var completed = new[] { 1502L, 1503, 1504, 1505, 1508, 1510, 1513 };
        db.MissionHistories.AddRange(completed.Select(id => new MissionHistoryDBServer
        {
            AccountServerId = account.ServerId,
            MissionUniqueId = id,
            CompleteTime = now
        }));
        db.SaveChanges();

        var response = await Handler().Reward(db, new MissionRewardRequest { SessionKey = Key(account), MissionUniqueId = daily.Id }, new MissionRewardResponse());
        var progress = Assert.Single(response.MissionProgressDBs!, x => x.MissionUniqueId == milestone.Id);
        Assert.Equal(8, progress.ProgressParameters![0]);
        Assert.True(progress.Complete);

        var claimed = await Handler().MultipleReward(db,
            new MissionMultipleRewardRequest { SessionKey = Key(account), MissionCategory = MissionCategory.All }, new MissionMultipleRewardResponse());
        Assert.Equal(milestone.Id, Assert.Single(claimed.AddedHistoryDBs!).MissionUniqueId);
        Assert.Null(claimed.MissionProgressDBs);

        var arena = missions.Single(x => x.Id == 1507);
        CompleteMission(db, account, arena);
        var later = await Handler().Reward(db, new MissionRewardRequest { SessionKey = Key(account), MissionUniqueId = arena.Id }, new MissionRewardResponse());
        Assert.Empty(later.MissionProgressDBs!);
        Assert.Single(db.MissionHistories.Where(x => x.MissionUniqueId == milestone.Id));
    }

    [Fact]
    public async Task HardCampaignAndScrimmageSweepsAdvanceTheirOwnDailyTasks()
    {
        using var db = NewContext();
        var account = NewAccount(db);
        var currency = db.Currencies.Single();
        var now = account.GameSettings.ServerDateTime();
        currency.UpdateCurrency(CurrencyTypes.ActionPoint, 500, now);
        currency.UpdateCurrency(CurrencyTypes.SchoolDungeonTotalTicket, 6, now);
        await db.SaveChangesAsync();

        var campaign = Excels.GetTable<CampaignStageExcelT>();
        var chapter = Excels.GetTable<CampaignChapterExcelT>().First(x => x.NormalCampaignStageId.Count > 0 && x.HardCampaignStageId.Count > 0);
        var normal = campaign.First(x => chapter.NormalCampaignStageId.Contains(x.Id) && x.StageEnterCostAmount > 0);
        var hard = campaign.First(x => chapter.HardCampaignStageId.Contains(x.Id) && x.StageEnterCostAmount > 0);
        var scrimmage = Excels.GetTable<SchoolDungeonStageExcelT>().First(x => x.StageEnterCostType.All(t => t == ParcelType.Currency));
        var handler = new ContentSweepHandler(null!, new FixedSessionService(), Excels, new ParcelHandler(Excels, Mapper), null!, new MissionService(Excels, Mapper), Mapper);
        var request = new ContentSweepMultiSweepRequest
        {
            SessionKey = Key(account),
            MultiSweepParameters =
            [
                new MultiSweepParameter { ContentType = ContentType.CampaignMainStage, StageId = normal.Id, SweepCount = 1 },
                new MultiSweepParameter { ContentType = ContentType.CampaignMainStage, StageId = hard.Id, SweepCount = 1 },
                new MultiSweepParameter { ContentType = ContentType.CampaignMainStage, StageId = hard.Id, SweepCount = 2 },
                new MultiSweepParameter { ContentType = ContentType.SchoolDungeon, StageId = scrimmage.StageId, SweepCount = 3 }
            ]
        };
        var response = await handler.MultiSweep(db, request, new ContentSweepMultiSweepResponse());

        foreach (var id in new[] { 1505L, 1510L })
        {
            var progress = Assert.Single(response.MissionProgressDBs!, x => x.MissionUniqueId == id);
            Assert.Equal(3, progress.ProgressParameters![0]);
            Assert.True(progress.Complete);
            Assert.True(db.MissionProgresses.Single(x => x.MissionUniqueId == id).Complete);
        }
    }

    [Fact]
    public async Task MultiSweepIncludesEquipmentInParcelResult()
    {
        using var db = NewContext();
        var account = NewAccount(db);
        var currency = db.Currencies.Single();
        currency.UpdateCurrency(CurrencyTypes.ActionPoint, 500, account.GameSettings.ServerDateTime());
        await db.SaveChangesAsync();

        var handler = new ContentSweepHandler(null!, new FixedSessionService(), Excels, new ParcelHandler(Excels, Mapper), null!, new MissionService(Excels, Mapper), Mapper);
        var response = await handler.MultiSweep(db, new ContentSweepMultiSweepRequest
        {
            SessionKey = Key(account),
            MultiSweepParameters =
            [
                new MultiSweepParameter { ContentType = ContentType.CampaignMainStage, StageId = 1021103, SweepCount = 2 },
                new MultiSweepParameter { ContentType = ContentType.CampaignMainStage, StageId = 1021103, SweepCount = 3 }
            ]
        }, new ContentSweepMultiSweepResponse());

        var equipment = Assert.Single(db.Equipments, x => x.UniqueId == 6000);
        Assert.Equal(5, equipment.StackCount);
        Assert.Equal(equipment.StackCount, response.ParcelResult!.EquipmentDBs[equipment.ServerId].StackCount);
    }

    private static MissionExcelT CompletedCafeDaily(SchaleDataContext db, AccountDBServer account)
    {
        var now = account.GameSettings.ServerDateTime();
        var daily = Excels.GetTable<MissionExcelT>().First(x =>
            x.Category == MissionCategory.Daily && x.CompleteConditionType == MissionCompleteConditionType.Reset_CafeInteractionCount && MissionService.IsVisibleToday(x, now));

        CompleteMission(db, account, daily);
        return daily;
    }

    private static void CompleteMission(SchaleDataContext db, AccountDBServer account, MissionExcelT daily)
    {
        db.MissionProgresses.Add(new MissionProgressDBServer
        {
            AccountServerId = account.ServerId,
            MissionUniqueId = daily.Id,
            StartTime = DateTime.UtcNow,
            ProgressParameters = new Dictionary<long, long> { [0] = daily.CompleteConditionCount },
            Complete = true
        });
        db.SaveChanges();
    }

    private static readonly ExcelTableService Excels = LoadExcels();

    private static ExcelTableService LoadExcels()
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

        return new ExcelTableService();
    }

    private static MissionHandler Handler() => new(
        null!, new FixedSessionService(), Mapper, Excels,
        new ParcelHandler(Excels, Mapper), new MissionService(Excels, Mapper));

    private static SessionKey Key(AccountDBServer account) => new() { AccountServerId = account.ServerId, MxToken = "t" };

    private class FixedSessionService : ISessionKeyService
    {
        public Task<AccountDBServer> GetAuthenticatedUser(SchaleDataContext context, SessionKey? sessionKey) =>
            Task.FromResult(context.Accounts.Single(x => x.ServerId == sessionKey!.AccountServerId));

        public Task<SessionKey?> GenerateSession(long publisherAccountId, string? customToken = null) => throw new NotSupportedException();
        public bool ValidateRequest(RequestPacket request) => true;
        public void RevokeSession(long userId) { }
        public int PurgeExpiredSessions(TimeSpan maxInactivity) => 0;
    }

    private static SchaleDataContext NewContext()
    {
        var path = Path.Combine(Path.GetTempPath(), $"shittim-claimalltest-{Guid.NewGuid():N}.sqlite3");
        var context = new SchaleDataContext(
            new DbContextOptionsBuilder<SchaleDataContext>().UseSqlite($"Data Source={path}").Options);

        context.Database.EnsureCreated();
        return context;
    }

    private static AccountDBServer NewAccount(SchaleDataContext db)
    {
        var account = new AccountDBServer { ServerId = 1, Nickname = "Sensei1" };
        db.Accounts.Add(account);
        db.Currencies.Add(new AccountCurrencyDBServer(1));
        db.SaveChanges();
        return account;
    }

    private static readonly IMapper Mapper = BuildMapper();

    private static IMapper BuildMapper()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAutoMapper(cfg => { }, typeof(GameModelsMappingProfile).Assembly);
        return services.BuildServiceProvider().GetRequiredService<IMapper>();
    }
}
