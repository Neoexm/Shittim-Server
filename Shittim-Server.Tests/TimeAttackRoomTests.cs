using AutoMapper;
using BlueArchiveAPI.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Schale.Data;
using Schale.Data.GameModel;
using Schale.FlatData;
using Schale.MappingProfiles;
using Schale.MX.Logic.Battles.Summary;
using Shittim_Server.Services;
using Xunit;

namespace Shittim_Server.Tests;

[Trait("ExternalExcel", "true")]
public class TimeAttackRoomTests
{
    [Fact]
    public async Task ACompletedBattleUpdatesTheRoomScoreAcrossRequests()
    {
        var path = Path.Combine(Path.GetTempPath(), $"shittim-timeattack-{Guid.NewGuid():N}.sqlite3");
        var options = new DbContextOptionsBuilder<SchaleDataContext>().UseSqlite($"Data Source={path}").Options;
        var stage = Excels.GetTable<TimeAttackDungeonGeasExcelT>().First();
        var manager = new TimeAttackDungeonManager(Excels, Mapper);

        using (var db = new SchaleDataContext(options))
        {
            db.Database.EnsureCreated();
            var account = new AccountDBServer { ServerId = 1, Nickname = "Sensei" };
            db.Accounts.Add(account);
            db.SaveChanges();

            await manager.CreateBattle(db, account, false);
            await manager.BattleResult(db, account, new BattleSummary { StageId = stage.Id, EndFrame = 900 });
        }

        using (var db = new SchaleDataContext(options))
        {
            var room = db.TimeAttackDungeonRooms.Single();
            Assert.Equal(1, room.PlayCount);
            Assert.Equal(stage.ClearDefaultPoint + (long)((180 - 30f) / 180 * 10000), room.TotalPointSum);
            Assert.Single(room.BattleHistoryDBs!);
        }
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

    private static readonly IMapper Mapper = BuildMapper();

    private static IMapper BuildMapper()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAutoMapper(cfg => { }, typeof(GameModelsMappingProfile).Assembly);
        return services.BuildServiceProvider().GetRequiredService<IMapper>();
    }
}
