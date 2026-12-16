using BlueArchiveAPI.Services;
using Microsoft.EntityFrameworkCore;
using Schale.Data;
using Schale.Data.GameModel;
using Schale.MX.NetworkProtocol;
using Shittim_Server.Core.NetworkProtocol.Handlers;
using Xunit;

namespace Shittim_Server.Tests;

public class FriendIdCardTests
{
    [Fact]
    public async Task DefaultCardUsesCharacterUniqueId()
    {
        using var db = new SchaleDataContext(new DbContextOptionsBuilder<SchaleDataContext>()
            .UseSqlite($"Data Source={Path.Combine(Path.GetTempPath(), $"shittim-idcard-{Guid.NewGuid():N}.sqlite3")}").Options);
        db.Database.EnsureCreated();

        var account = new AccountDBServer { ServerId = 1, Nickname = "Sensei" };
        db.Accounts.Add(account);
        var character = new CharacterDBServer(account.ServerId, 10020);
        db.Characters.Add(character);
        db.SaveChanges();

        account.RepresentCharacterServerId = character.ServerId;
        db.SaveChanges();

        var handler = new FriendHandler(null!, new FixedSessionService(), null!);
        var response = await handler.GetIdCard(db, new FriendGetIdCardRequest { SessionKey = new SessionKey { AccountServerId = account.ServerId, MxToken = "t" } }, new FriendGetIdCardResponse());

        Assert.NotEqual(character.UniqueId, character.ServerId);
        Assert.Equal(character.UniqueId, response.FriendIdCardDB!.RepresentCharacterUniqueId);
    }

    private class FixedSessionService : ISessionKeyService
    {
        public Task<AccountDBServer> GetAuthenticatedUser(SchaleDataContext context, SessionKey? sessionKey) =>
            Task.FromResult(context.Accounts.Single(x => x.ServerId == sessionKey!.AccountServerId));

        public Task<SessionKey?> GenerateSession(long publisherAccountId, string? customToken = null) => throw new NotSupportedException();
        public bool ValidateRequest(RequestPacket request) => true;
        public void RevokeSession(long userId) { }
        public int PurgeExpiredSessions(TimeSpan maxInactivity) => 0;
    }
}
