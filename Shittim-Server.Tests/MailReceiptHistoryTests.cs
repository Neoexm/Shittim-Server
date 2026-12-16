using AutoMapper;
using BlueArchiveAPI.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Schale.Data;
using Schale.Data.GameModel;
using Schale.FlatData;
using Schale.MappingProfiles;
using Schale.MX.GameLogic.Parcel;
using Schale.MX.NetworkProtocol;
using Shittim_Server.Core.NetworkProtocol.Handlers;
using Shittim_Server.Services;
using Xunit;

namespace Shittim_Server.Tests;

[Collection("exceldb-paths")]
[Trait("ExternalExcel", "true")]
public class MailReceiptHistoryTests
{
    [Fact]
    public async Task ClaimedMailMovesToReceiptHistoryAndCannotBeClaimedTwice()
    {
        using var db = NewContext();
        var account = new AccountDBServer { ServerId = 1, Nickname = "Sensei" };
        db.Accounts.Add(account);
        db.Currencies.Add(new AccountCurrencyDBServer(account.ServerId));
        var now = account.GameSettings.ServerDateTime();
        db.Mails.Add(new MailDBServer
        {
            AccountServerId = account.ServerId,
            Type = MailType.System,
            SendDate = now.AddMinutes(-1),
            ExpireDate = now.AddDays(7),
            ParcelInfos = [new ParcelInfo { Key = new ParcelKeyPair { Type = ParcelType.Currency, Id = (long)CurrencyTypes.Gold }, Amount = 50 }]
        });
        db.SaveChanges();

        var mailId = db.Mails.Single().ServerId;
        var key = new SessionKey { AccountServerId = account.ServerId, MxToken = "test" };
        var handler = new MailHandler(null!, new FixedSessionService(), Mapper, new ParcelHandler(Excels, Mapper));

        var emptyHistory = await handler.List(db, new MailListRequest { SessionKey = key, IsReadMail = true, IsDescending = true, PivotTime = DateTime.MaxValue }, new MailListResponse());
        Assert.Empty(emptyHistory.MailDBs!);

        await handler.Receive(db, new MailReceiveRequest { SessionKey = key, MailServerIds = [mailId] }, new MailReceiveResponse());
        var gold = db.Currencies.Single().CurrencyDict[CurrencyTypes.Gold];
        Assert.Equal(50, gold);
        using var reloaded = new SchaleDataContext(new DbContextOptionsBuilder<SchaleDataContext>().UseSqlite(db.Database.GetConnectionString()!).Options);
        Assert.NotNull(reloaded.Mails.Single().ReceiptDate);

        var unread = await handler.List(reloaded, new MailListRequest { SessionKey = key, IsDescending = true, PivotTime = DateTime.MaxValue }, new MailListResponse());
        Assert.Empty(unread.MailDBs!);
        Assert.Equal(0, unread.Count);
        var history = await handler.List(reloaded, new MailListRequest { SessionKey = key, IsReadMail = true, IsDescending = true, PivotTime = DateTime.MaxValue }, new MailListResponse());
        Assert.Equal(mailId, Assert.Single(history.MailDBs!).ServerId);
        Assert.NotNull(history.MailDBs![0].ReceiptDate);
        Assert.Equal(1, history.Count);

        await handler.Receive(reloaded, new MailReceiveRequest { SessionKey = key, MailServerIds = [mailId] }, new MailReceiveResponse());
        Assert.Equal(gold, reloaded.Currencies.Single().CurrencyDict[CurrencyTypes.Gold]);
    }

    [Fact]
    public void ReceiptHistoryUsesReceiptDateForItsPageBoundary()
    {
        var first = new MailDBServer { ServerId = 1, SendDate = new DateTime(2026, 12, 1), ReceiptDate = new DateTime(2026, 12, 15, 12, 0, 0) };
        var second = new MailDBServer { ServerId = 2, SendDate = new DateTime(2026, 12, 14), ReceiptDate = new DateTime(2026, 12, 15, 11, 0, 0).AddTicks(100) };

        var page = MailHandler.ApplyListWindow([first, second], new DateTime(2026, 12, 15, 11, 0, 0), true, MailSortingRule.ReceiptDate, true);

        Assert.Equal(2, Assert.Single(page).ServerId);
    }

    private static SchaleDataContext NewContext()
    {
        var path = Path.Combine(Path.GetTempPath(), $"shittim-mailhistory-{Guid.NewGuid():N}.sqlite3");
        var db = new SchaleDataContext(new DbContextOptionsBuilder<SchaleDataContext>().UseSqlite($"Data Source={path}").Options);
        db.Database.EnsureCreated();
        return db;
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

    private class FixedSessionService : ISessionKeyService
    {
        public Task<AccountDBServer> GetAuthenticatedUser(SchaleDataContext db, SessionKey? key) => Task.FromResult(db.Accounts.Single(x => x.ServerId == key!.AccountServerId));
        public Task<SessionKey?> GenerateSession(long publisherAccountId, string? customToken = null) => throw new NotSupportedException();
        public bool ValidateRequest(RequestPacket request) => true;
        public void RevokeSession(long userId) { }
        public int PurgeExpiredSessions(TimeSpan maxInactivity) => 0;
    }
}
