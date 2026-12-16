using AutoMapper;
using BlueArchiveAPI.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Schale.Data;
using Schale.Data.GameModel;
using Schale.Excel;
using Schale.FlatData;
using Schale.MappingProfiles;
using Schale.MX.Logic.Battles;
using Schale.MX.Logic.Battles.Summary;
using Schale.MX.NetworkProtocol;
using Shittim_Server.Core.NetworkProtocol.Handlers;
using Shittim_Server.Services;
using Xunit;

namespace Shittim_Server.Tests;

[Trait("ExternalExcel", "true")]
public class SchoolDungeonRewardTests
{
    [Fact]
    public async Task FirstClearAndThreeStarRewardsPayOnce()
    {
        using var db = NewContext();
        var account = NewAccount(db);
        var stage = Stage();
        var rewards = Excels.GetTable<SchoolDungeonRewardExcelT>().GetAllRewardsByGroupId(stage.StageRewardId).ToList();
        var firstGems = rewards.Where(x => x.RewardTag == RewardTag.FirstClear && x.RewardParcelType == ParcelType.Currency && x.RewardParcelId == (long)CurrencyTypes.GemBonus).Sum(x => x.RewardParcelAmount);
        var threeStarGems = rewards.Where(x => x.RewardTag == RewardTag.ThreeStar && x.RewardParcelType == ParcelType.Currency && x.RewardParcelId == (long)CurrencyTypes.GemBonus).Sum(x => x.RewardParcelAmount);
        Assert.True(firstGems + threeStarGems > 0);

        var manager = new SchoolDungeonManager(Excels, new ParcelHandler(Excels, Mapper), Mapper, new MissionService(Excels, Mapper));
        await manager.SchoolDungeonBattleResult(db, account, Result(account, stage.StageId, false));
        Assert.Equal(firstGems, Gems(db));

        await manager.SchoolDungeonBattleResult(db, account, Result(account, stage.StageId, true));
        Assert.Equal(firstGems + threeStarGems, Gems(db));

        await manager.SchoolDungeonBattleResult(db, account, Result(account, stage.StageId, true));
        Assert.Equal(firstGems + threeStarGems, Gems(db));
    }

    [Fact]
    public async Task SweepOnlyPaysTheRegularDrops()
    {
        using var db = NewContext();
        var account = NewAccount(db);
        var stage = Stage();
        var currency = db.Currencies.Single();
        var now = account.GameSettings.ServerDateTime();
        currency.UpdateCurrency(CurrencyTypes.ActionPoint, 100, now);
        currency.UpdateCurrency(CurrencyTypes.SchoolDungeonTotalTicket, 3, now);
        db.SchoolDungeonStageHistories.Add(new SchoolDungeonStageHistoryDBServer
        {
            AccountServerId = account.ServerId,
            StageUniqueId = stage.StageId,
            StarFlags = [true, true, true],
            IsClearedEver = true
        });
        await db.SaveChangesAsync();

        var handler = new ContentSweepHandler(null!, new FixedSessionService(), Excels, new ParcelHandler(Excels, Mapper), null!, new MissionService(Excels, Mapper), Mapper);
        var response = await handler.Request(db, new ContentSweepRequest
        {
            SessionKey = Key(account),
            Content = ContentType.SchoolDungeon,
            StageId = stage.StageId,
            Count = 1
        }, new ContentSweepResponse());

        var regular = Excels.GetTable<SchoolDungeonRewardExcelT>().GetAllRewardsByGroupId(stage.StageRewardId).Where(x => x.RewardTag == RewardTag.Default).ToList();
        Assert.NotEmpty(regular);
        Assert.All(Assert.Single(response.ClearParcels!), parcel => Assert.Contains(regular, row => row.RewardParcelType == parcel.Key.Type && row.RewardParcelId == parcel.Key.Id && row.RewardParcelAmount == parcel.Amount));
        Assert.Equal(0, Gems(db));
    }

    private static SchoolDungeonBattleResultRequest Result(AccountDBServer account, long stageId, bool threeStar)
    {
        var heroes = new HeroSummaryCollection();
        heroes.Add(new HeroSummary { CharacterId = 10004, DeadFrame = threeStar ? -1 : 1 });
        return new SchoolDungeonBattleResultRequest
        {
            SessionKey = Key(account),
            StageUniqueId = stageId,
            Summary = new BattleSummary
            {
                StageId = stageId,
                EndType = BattleEndType.Clear,
                EndFrame = threeStar ? 0 : int.MaxValue,
                Group01Summary = new GroupSummary { TeamId = 1, Heroes = heroes }
            }
        };
    }

    private static long Gems(SchaleDataContext db) => db.Currencies.Single().CurrencyDict[CurrencyTypes.GemBonus];

    private static SchoolDungeonStageExcelT Stage()
    {
        var rewards = Excels.GetTable<SchoolDungeonRewardExcelT>();
        return Excels.GetTable<SchoolDungeonStageExcelT>().First(x => x.StarGoal.Count == 3 &&
            rewards.Any(r => r.GroupId == x.StageRewardId && r.RewardTag == RewardTag.FirstClear) &&
            rewards.Any(r => r.GroupId == x.StageRewardId && r.RewardTag == RewardTag.ThreeStar));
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
            Path.Combine(dir!, "Shittim-Server", "bin", "Release", "net10.0", "Resources", "Dumped")
        }.First(Directory.Exists);
        return new ExcelTableService();
    }

    private static SchaleDataContext NewContext()
    {
        var path = Path.Combine(Path.GetTempPath(), $"shittim-schooldungeonreward-{Guid.NewGuid():N}.sqlite3");
        var db = new SchaleDataContext(new DbContextOptionsBuilder<SchaleDataContext>().UseSqlite($"Data Source={path}").Options);
        db.Database.EnsureCreated();
        return db;
    }

    private static AccountDBServer NewAccount(SchaleDataContext db)
    {
        var account = new AccountDBServer { ServerId = 1, Nickname = "Sensei" };
        db.Accounts.Add(account);
        db.Currencies.Add(new AccountCurrencyDBServer(1));
        db.SaveChanges();
        return account;
    }

    private static SessionKey Key(AccountDBServer account) => new() { AccountServerId = account.ServerId, MxToken = "test" };

    private class FixedSessionService : ISessionKeyService
    {
        public Task<AccountDBServer> GetAuthenticatedUser(SchaleDataContext db, SessionKey? key) => Task.FromResult(db.Accounts.Single(x => x.ServerId == key!.AccountServerId));
        public Task<SessionKey?> GenerateSession(long publisherAccountId, string? customToken = null) => throw new NotSupportedException();
        public bool ValidateRequest(RequestPacket request) => true;
        public void RevokeSession(long userId) { }
        public int PurgeExpiredSessions(TimeSpan maxInactivity) => 0;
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
