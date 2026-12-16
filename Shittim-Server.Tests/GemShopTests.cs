using BlueArchiveAPI.Services;
using Microsoft.EntityFrameworkCore;
using Schale.Data;
using Schale.Data.GameModel;
using Schale.FlatData;
using Schale.MX.GameLogic.DBModel;
using Shittim_Server.Services;
using Xunit;

namespace Shittim_Server.Tests;

[Trait("ExternalExcel", "true")]
public class GemShopTests
{
    [Theory]
    [InlineData(ShopCategoryType.GemDaily, PurchaseCountResetType.Day, 1)]
    [InlineData(ShopCategoryType.GemWeekly, PurchaseCountResetType.Week, 7)]
    public async Task GemStockShowsOneProductPerGroupAndResets(ShopCategoryType category, PurchaseCountResetType period, int days)
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null && !Directory.Exists(Path.Combine(dir, "Shittim-Server")))
            dir = Path.GetDirectoryName(dir);

        ExcelTableService.DumpedDir = new[]
        {
            Path.Combine(dir!, "Shittim-Server", "Resources", "Dumped"),
            Path.Combine(dir!, "Shittim-Server", "bin", "Debug", "net10.0", "Resources", "Dumped")
        }.First(Directory.Exists);

        var excels = new ExcelTableService();
        var manager = new ShopManager(excels, null!, null!, null!);
        var now = new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);
        var account = new AccountDBServer { ServerId = 1, GameSettings = new AccountGameSettingDB { ForceDateTime = true, ForceDateTimeOffset = now, CurrentDateTime = DateTimeOffset.Now } };
        var path = Path.Combine(Path.GetTempPath(), $"shittim-gemshop-{Guid.NewGuid():N}.sqlite3");
        using var db = new SchaleDataContext(new DbContextOptionsBuilder<SchaleDataContext>().UseSqlite($"Data Source={path}").Options);
        db.Database.EnsureCreated();

        var stock = Assert.Single(await manager.GetShopList(db, account, [], [category]));
        var products = stock.ShopProductList!;
        var rows = excels.GetTable<ShopRefreshExcelT>().Where(x => x.CategoryType == category && !x.IsLegacy).ToList();
        var groups = rows.GroupBy(x => x.RefreshGroup).ToList();
        var classified = excels.GetTable<ShopFilterClassifiedExcelT>().Select(x => x.GoodsId).ToHashSet();

        Assert.True(stock.IsRefresh);
        Assert.Equal(ShopGroupType.Gem, stock.ShopGroupType);
        Assert.Equal(0, stock.ManualRefreshCount);
        Assert.Equal(groups.Count, products.Count);
        Assert.All(products, x => Assert.Equal(ShopProductType.Refresh, x.ProductType));
        Assert.Equal(groups.Count, products.Select(x => rows.First(y => y.Id == x.ShopExcelId).RefreshGroup).Distinct().Count());
        Assert.All(products, x => Assert.Contains(rows.First(y => y.Id == x.ShopExcelId).GoodsId, classified));
        Assert.Equal(ShopManager.PeriodStart(period, now.DateTime).AddDays(days).AddHours(4), stock.NextAutoRefreshDate);

        var first = products[0];
        db.ShopPurchaseHistories.Add(new ShopPurchaseHistoryDBServer
        {
            AccountServerId = account.ServerId,
            ShopUniqueId = first.ShopExcelId,
            PurchaseCount = 1,
            PeriodStart = ShopManager.PeriodStart(period, now.DateTime)
        });
        await db.SaveChangesAsync();

        var bought = manager.GetRefreshShopInfo(db, account, category);
        Assert.Equal(first.ShopExcelId, bought.ShopProductList![0].ShopExcelId);
        Assert.Equal(1, bought.ShopProductList[0].PurchaseCount);

        account.GameSettings.ForceDateTimeOffset = now.AddDays(days);
        account.GameSettings.CurrentDateTime = DateTimeOffset.Now;
        var rolled = manager.GetRefreshShopInfo(db, account, category);
        Assert.Equal(first.ShopExcelId, rolled.ShopProductList![0].ShopExcelId);
        Assert.Equal(0, rolled.ShopProductList[0].PurchaseCount);
    }
}
