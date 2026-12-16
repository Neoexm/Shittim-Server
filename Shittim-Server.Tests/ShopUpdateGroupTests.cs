using BlueArchiveAPI.Services;
using Microsoft.EntityFrameworkCore;
using Schale.Data;
using Schale.Data.GameModel;
using Schale.FlatData;
using Shittim_Server.Services;
using Xunit;

namespace Shittim_Server.Tests;

[Trait("ExternalExcel", "true")]
public class ShopUpdateGroupTests
{
    [Theory]
    [InlineData("2026-12-15T12:00:00", ShopCategoryType.Raid, 1)]
    [InlineData("2026-12-15T12:00:00", ShopCategoryType.SecretStoneGrowth, 1)]
    [InlineData("2026-12-15T12:00:00", ShopCategoryType.EliminateRaid, 1)]
    [InlineData("2026-12-01T03:59:00", ShopCategoryType.EliminateRaid, 3)]
    [InlineData("2026-12-01T04:00:00", ShopCategoryType.EliminateRaid, 1)]
    public async Task OnlyTheCurrentMonthGroupAppears(string time, ShopCategoryType category, int group)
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
        var products = excels.GetTable<ShopExcelT>().Where(x => x.CategoryType == category && x.ShopUpdateGroupId > 0 && string.IsNullOrEmpty(x.SalePeriodFrom) && string.IsNullOrEmpty(x.SalePeriodTo)).ToList();
        var now = new DateTimeOffset(DateTime.Parse(time), TimeSpan.Zero);
        var account = new AccountDBServer { ServerId = 1, GameSettings = new AccountGameSettingDB { ForceDateTime = true, ForceDateTimeOffset = now, CurrentDateTime = DateTimeOffset.Now } };
        var path = Path.Combine(Path.GetTempPath(), $"shittim-shopgroups-{Guid.NewGuid():N}.sqlite3");
        using var db = new SchaleDataContext(new DbContextOptionsBuilder<SchaleDataContext>().UseSqlite($"Data Source={path}").Options);
        db.Database.EnsureCreated();

        var list = await manager.GetShopList(db, account, products, [category]);
        var shown = Assert.Single(list).ShopProductList!;
        var expected = products.Where(x => x.ShopUpdateGroupId == group).Select(x => x.Id).ToHashSet();

        Assert.Equal(expected.Count, shown.Count);
        Assert.True(expected.SetEquals(shown.Select(x => x.ShopExcelId)));
    }
}
