using Microsoft.EntityFrameworkCore;
using Schale.Data;
using Schale.Data.GameModel;
using Shittim_Server.Services;
using Xunit;

namespace Shittim_Server.Tests;

public class ArenaOpponentTests
{
    [Fact]
    public void ThePlayerIsNotListedAsAnOpponent()
    {
        var path = Path.Combine(Path.GetTempPath(), $"shittim-arena-{Guid.NewGuid():N}.sqlite3");
        try
        {
            using var db = new SchaleDataContext(new DbContextOptionsBuilder<SchaleDataContext>().UseSqlite($"Data Source={path}").Options);
            db.Database.EnsureCreated();
            db.Accounts.Add(new AccountDBServer(12345) { ServerId = 1, Nickname = "Player" });
            db.Accounts.Add(new AccountDBServer(12346) { ServerId = 2, Nickname = "Opponent" });
            db.SaveChanges();

            var opponents = ArenaService.CreateOpponents(db, db.GetAccount(1), null!);

            Assert.Equal(3, opponents.Count);
            Assert.DoesNotContain(opponents, x => x.AccountServerId == 1);
            Assert.Equal([2L, 3L, 4L], opponents.Select(x => x.Rank));
            Assert.Contains(opponents, x => x.AccountServerId == 2);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (File.Exists(path)) File.Delete(path);
        }
    }
}
