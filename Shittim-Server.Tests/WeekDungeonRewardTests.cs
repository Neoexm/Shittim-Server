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
public class WeekDungeonRewardTests
{
    [Fact]
    public void ItemRetrievalStagesHaveBoxRewards()
    {
        var stages = Excels.GetTable<WeekDungeonExcelT>().Where(x => x.WeekDungeonType == WeekDungeonType.FindGift).ToList();
        var rewards = Excels.GetTable<GroundModuleRewardExcelT>();
        Assert.NotEmpty(stages);

        foreach (var stage in stages)
        {
            var count = stage.StarGoalAmount.Max();
            var drops = WeekDungeonManager.GetFindGiftRewards(stage, count, rewards);
            Assert.Equal(count, drops.Count);
            Assert.All(drops, x =>
            {
                Assert.Equal(ParcelType.Currency, x.Type);
                Assert.Equal((long)CurrencyTypes.Gold, x.Id);
            });
        }
    }

    [Fact]
    public async Task ItemRetrievalClearAndSweepCreditTheAccount()
    {
        using var db = NewContext();
        var account = new AccountDBServer { ServerId = 1, Nickname = "Sensei" };
        db.Accounts.Add(account);
        var currency = new AccountCurrencyDBServer(1);
        currency.UpdateCurrency(CurrencyTypes.ActionPoint, 100, account.GameSettings.ServerDateTime());
        db.Currencies.Add(currency);
        db.SaveChanges();

        var stage = Excels.GetTable<WeekDungeonExcelT>().Single(x => x.StageId == 31103);
        var manager = new WeekDungeonManager(Excels, new ParcelHandler(Excels, Mapper), Mapper);
        var result = await manager.WeekDungeonBattleResult(db, account, new WeekDungeonBattleResultRequest
        {
            SessionKey = new SessionKey { AccountServerId = account.ServerId, MxToken = "test" },
            StageUniqueId = stage.StageId,
            Summary = new BattleSummary
            {
                EndType = BattleEndType.Clear,
                WeekDungeonSummary = new WeekDungeonSummary { FindGifts = [new FindGiftSummary { UniqueName = "WeekDungeon_FindGift_Stage03", ClearCount = 5 }] }
            }
        });
        var firstGold = db.Currencies.Single().CurrencyDict[CurrencyTypes.Gold];
        Assert.InRange(firstGold, 5 * 6450, 5 * 15400);
        Assert.Equal(5, result.Item1.StarGoalRecord[StarGoalType.GetBoxes]);

        var handler = new ContentSweepHandler(null!, new FixedSessionService(), Excels, new ParcelHandler(Excels, Mapper), null!, new MissionService(Excels, Mapper), Mapper);
        var response = await handler.Request(db, new ContentSweepRequest
        {
            SessionKey = new SessionKey { AccountServerId = account.ServerId, MxToken = "test" },
            Content = ContentType.WeekDungeon,
            StageId = stage.StageId,
            Count = 1
        }, new ContentSweepResponse());

        var sweepGold = db.Currencies.Single().CurrencyDict[CurrencyTypes.Gold] - firstGold;
        Assert.InRange(sweepGold, 5 * 6450, 5 * 15400);
        Assert.Equal(sweepGold, Assert.Single(response.ClearParcels!).Where(x => x.Key.Type == ParcelType.Currency && x.Key.Id == (long)CurrencyTypes.Gold).Sum(x => x.Amount));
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
            Path.Combine(dir!, "Shittim-Server", "bin", "Debug", "net10.0", "Resources", "Dumped")
        }.First(Directory.Exists);
        return new ExcelTableService();
    }

    private static SchaleDataContext NewContext()
    {
        var path = Path.Combine(Path.GetTempPath(), $"shittim-weekdungeonreward-{Guid.NewGuid():N}.sqlite3");
        var db = new SchaleDataContext(new DbContextOptionsBuilder<SchaleDataContext>().UseSqlite($"Data Source={path}").Options);
        db.Database.EnsureCreated();
        return db;
    }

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
