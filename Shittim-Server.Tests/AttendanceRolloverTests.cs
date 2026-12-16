using AutoMapper;
using BlueArchiveAPI.Services;
using Google.FlatBuffers;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json;
using Schale.Data;
using Schale.Data.GameModel;
using Schale.FlatData;
using Schale.MappingProfiles;
using Schale.MX.GameLogic.DBModel;
using Schale.MX.NetworkProtocol;
using Shittim.Services;
using Shittim_Server.Controllers.Api;
using Shittim_Server.Core;
using Shittim_Server.Core.NetworkProtocol.Handlers;
using Shittim_Server.Services;
using Xunit;

namespace Shittim_Server.Tests;

[Collection("exceldb-paths")]
public class AttendanceRolloverTests : IDisposable
{
    private static readonly DateTime Noon = new(2026, 12, 15, 12, 0, 0);
    private readonly string _dumped = Path.Combine(Path.GetTempPath(), $"shittim-attendance-{Guid.NewGuid():N}");
    private readonly string _originalDumped = ExcelTableService.DumpedDir;
    private readonly ExcelTableService _excels = new();

    public AttendanceRolloverTests()
    {
        Directory.CreateDirectory(_dumped);
        SqliteProvider.EnsureInitialized();
        using var connection = new SqliteConnection($"Data Source={Path.Combine(_dumped, "ExcelDB.db")};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE AttendanceDBSchema (Bytes BLOB);
            CREATE TABLE AttendanceRewardDBSchema (Bytes BLOB);
            CREATE TABLE SeasonRecordInfoDBSchema (Bytes BLOB);
            CREATE TABLE OpenConditionDBSchema (Bytes BLOB);
            CREATE TABLE MissionDBSchema (Bytes BLOB);
            CREATE TABLE GuideMissionDBSchema (Bytes BLOB);
            """;
        command.ExecuteNonQuery();

        var basic = Book(1, AttendanceType.Basic, TargetGroup.Normal, 10);
        var comeback = Book(90027, AttendanceType.Event20Days, TargetGroup.Comeback, 20);
        var reward = new FlatBufferBuilder(128);
        reward.Finish(AttendanceRewardExcel.Pack(reward, new AttendanceRewardExcelT
        {
            AttendanceId = 1,
            Day = 1,
            RewardParcelType = [ParcelType.Currency],
            RewardId = [1],
            RewardAmount = [10],
        }).Value);

        command.CommandText = "INSERT INTO AttendanceDBSchema VALUES ($basic), ($comeback); INSERT INTO AttendanceRewardDBSchema VALUES ($reward);";
        command.Parameters.AddWithValue("$basic", basic);
        command.Parameters.AddWithValue("$comeback", comeback);
        command.Parameters.AddWithValue("$reward", reward.SizedByteArray());
        command.ExecuteNonQuery();
        ExcelTableService.DumpedDir = _dumped;
    }

    [Fact]
    public async Task AFullBasicBookFromYesterdayComesBackAsDayOne()
    {
        using var db = NewContext();
        var account = NewAccount(db, AccountState.Normal);
        Stamp(db, account, 1, 10, Noon.AddDays(-1));
        At(account, Noon);

        var response = await Auth(db, account);

        var book = Assert.Single(response.AttendanceBookRewards!, x => x.UniqueId == 1);
        var history = Assert.Single(response.AttendanceHistoryDBs!);
        Assert.Empty(history.AttendedDay!);
        Assert.Equal(1, ClientDay(book.BookSize, history, Noon));
        Assert.Empty(db.AttendanceHistories.AsNoTracking().Single().AttendedDay!);
    }

    [Fact]
    public async Task ANormalEventBookKeepsItsTargetGroup()
    {
        using (var connection = new SqliteConnection($"Data Source={Path.Combine(_dumped, "ExcelDB.db")};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "INSERT INTO AttendanceDBSchema VALUES ($book)";
            command.Parameters.AddWithValue("$book", Book(90029, AttendanceType.Event, TargetGroup.Normal, 7));
            command.ExecuteNonQuery();
        }

        using var db = NewContext();
        var account = NewAccount(db, AccountState.Normal);
        At(account, Noon);

        var response = await Auth(db, account);

        Assert.Equal(1, Assert.Single(response.AttendanceBookRewards!, x => x.UniqueId == 90029).TargetGroup);
    }

    [Fact]
    public async Task DayOneAfterTheRolloverIsStampedOnce()
    {
        using var db = NewContext();
        var account = NewAccount(db, AccountState.Normal);
        Stamp(db, account, 1, 10, Noon.AddDays(-1));
        At(account, Noon);
        db.SaveChanges();

        var services = new ServiceCollection().AddLogging()
            .AddDbContextFactory<SchaleDataContext>(options => options.UseSqlite(db.Database.GetDbConnection()))
            .AddSingleton(Handler())
            .AddSingleton(new AttendanceHandler(null!, new FixedSessionService(), new AttendanceService(_excels)));
        using var provider = services.BuildServiceProvider();
        var registry = new ProtocolHandlerRegistry(provider.GetRequiredService<IDbContextFactory<SchaleDataContext>>(), provider.GetRequiredService<IServiceScopeFactory>(), NullLogger<ProtocolHandlerRegistry>.Instance);
        registry.RegisterHandlerType(typeof(AccountHandler));
        registry.RegisterHandlerType(typeof(AttendanceHandler));
        var dispatcher = new HandlerManager(registry);
        var auth = new AccountAuthRequest { SessionKey = Key(account) };
        var login = Assert.IsType<AccountAuthResponse>(await dispatcher.Dispatch(auth.Protocol, auth));
        Assert.Contains(login.AttendanceBookRewards!, x => x.UniqueId == 1);
        Assert.Empty(Assert.Single(login.AttendanceHistoryDBs!).AttendedDay!);

        var request = new AttendanceRewardRequest { SessionKey = Key(account), DayByBookUniqueId = new() { [1] = 1 } };
        var first = Assert.IsType<AttendanceRewardResponse>(await dispatcher.Dispatch(request.Protocol, request));
        var again = Assert.IsType<AttendanceRewardResponse>(await dispatcher.Dispatch(request.Protocol, request));
        var relog = Assert.IsType<AccountAuthResponse>(await dispatcher.Dispatch(auth.Protocol, auth));

        Assert.True(first.ServerNotification.HasFlag(ServerNotificationFlag.NewMailArrived));
        Assert.False(again.ServerNotification.HasFlag(ServerNotificationFlag.NewMailArrived));
        Assert.Equal(new[] { 1L }, again.AttendanceHistoryDBs!.Single().AttendedDay!.Keys);
        var mail = Assert.Single(db.Mails.Where(x => x.AccountServerId == account.ServerId));
        Assert.Equal(10, Assert.Single(mail.ParcelInfos!).Amount);
        Assert.DoesNotContain(relog.AttendanceBookRewards!, x => x.UniqueId == 1);
        Assert.Equal(new[] { 1L }, relog.AttendanceHistoryDBs!.Single().AttendedDay!.Keys);
    }

    [Fact]
    public async Task ARepeatedFinalStampDoesNotSpendDayOneAfterReset()
    {
        using var db = NewContext();
        var account = NewAccount(db, AccountState.Normal);
        Stamp(db, account, 1, 9, Noon.AddDays(-2));
        At(account, Noon.AddDays(-1));

        var handler = new AttendanceHandler(null!, new FixedSessionService(), new AttendanceService(_excels));
        var request = new AttendanceRewardRequest { SessionKey = Key(account), DayByBookUniqueId = new() { [1] = 10 } };
        var final = await handler.Reward(db, request, new AttendanceRewardResponse());
        Assert.True(final.AttendanceHistoryDBs!.Single().Expired);

        At(account, Noon);
        var replay = await handler.Reward(db, request, new AttendanceRewardResponse());
        Assert.Empty(replay.AttendanceHistoryDBs!.Single().AttendedDay!);
        Assert.False(replay.ServerNotification.HasFlag(ServerNotificationFlag.NewMailArrived));
        Assert.Single(db.Mails);

        var auth = await Auth(db, account);
        Assert.Contains(auth.AttendanceBookRewards!, x => x.UniqueId == 1);
        request.DayByBookUniqueId[1] = 1;
        await handler.Reward(db, request, new AttendanceRewardResponse());
        Assert.Equal(2, db.Mails.Count());
    }

    [Fact]
    public async Task TheTenthStampDoesNotReopenTheBookBeforeTheNextReset()
    {
        using var db = NewContext();
        var account = NewAccount(db, AccountState.Normal);
        Stamp(db, account, 1, 9, Noon.AddDays(-1));
        At(account, Noon);

        var (_, claimed, _) = await new AttendanceService(_excels).Claim(db, account, 1, 10);
        Assert.Equal(10, claimed.AttendedDay!.Count);
        Assert.True(claimed.Expired);

        // 03:00 the next morning is still the same game day
        var late = Noon.AddHours(15);
        At(account, late);
        var response = await Auth(db, account);

        Assert.DoesNotContain(response.AttendanceBookRewards!, x => x.UniqueId == 1);
        var history = response.AttendanceHistoryDBs!.Single();
        Assert.Equal(10, history.AttendedDay!.Count);
        Assert.Equal(0, ClientDay(10, history, late));
    }

    [Fact]
    public async Task TheBookTurnsOverAtFourInTheMorningNotMidnight()
    {
        using var db = NewContext();
        var account = NewAccount(db, AccountState.Normal);
        Stamp(db, account, 1, 10, new DateTime(2026, 12, 15, 3, 0, 0));

        At(account, new DateTime(2026, 12, 15, 3, 59, 30));
        var before = await Auth(db, account);
        Assert.DoesNotContain(before.AttendanceBookRewards!, x => x.UniqueId == 1);
        Assert.Equal(10, before.AttendanceHistoryDBs!.Single().AttendedDay!.Count);

        var after4 = new DateTime(2026, 12, 15, 4, 0, 30);
        At(account, after4);
        var after = await Auth(db, account);
        Assert.Contains(after.AttendanceBookRewards!, x => x.UniqueId == 1);
        Assert.Equal(1, ClientDay(10, after.AttendanceHistoryDBs!.Single(), after4));
    }

    [Fact]
    public async Task AFinishedEventBookGoesOutExpiredInsteadOfReopening()
    {
        using var db = NewContext();
        var account = NewAccount(db, AccountState.Comeback);
        Stamp(db, account, 90027, 20, Noon.AddDays(-1));
        At(account, Noon);

        var response = await Auth(db, account);

        Assert.DoesNotContain(response.AttendanceBookRewards!, x => x.UniqueId == 90027);
        var history = response.AttendanceHistoryDBs!.Single();
        Assert.Equal(20, history.AttendedDay!.Count);
        Assert.Contains("\"Expired\":true", JsonConvert.SerializeObject(history, GatewayController.OfficialPacketJsonSettings));
        Assert.Equal(0, ClientDay(20, history, Noon));
        Assert.True(db.AttendanceHistories.AsNoTracking().Single().Expired);
    }

    [Fact]
    public async Task EveryDuplicateRowOfTheBasicBookStartsOver()
    {
        using var db = NewContext();
        var account = NewAccount(db, AccountState.Normal);
        Stamp(db, account, 1, 10, Noon.AddDays(-3));
        Stamp(db, account, 1, 10, Noon.AddDays(-1));
        At(account, Noon);

        var response = await Auth(db, account);

        Assert.Equal(1, ClientDay(10, response.AttendanceHistoryDBs!.Single(), Noon));
        Assert.Equal(2, db.AttendanceHistories.Count());
        Assert.All(db.AttendanceHistories.AsNoTracking().ToList(), x => Assert.Empty(x.AttendedDay!));
    }

    [Fact]
    public async Task ACompletedBookWithMissingStampsStillRollsOver()
    {
        using var db = NewContext();
        var account = NewAccount(db, AccountState.Normal);
        db.AttendanceHistories.Add(new AttendanceHistoryDBServer
        {
            AccountServerId = account.ServerId,
            AttendanceBookUniqueId = 1,
            AttendedDay = new() { [10] = Noon.AddDays(-1) }
        });
        await db.SaveChangesAsync();
        At(account, Noon);

        var response = await Auth(db, account);

        var book = Assert.Single(response.AttendanceBookRewards!, x => x.UniqueId == 1);
        Assert.Equal(1, ClientDay(book.BookSize, response.AttendanceHistoryDBs!.Single(), Noon));
        Assert.Empty(db.AttendanceHistories.AsNoTracking().Single().AttendedDay!);
    }

    [Fact]
    public async Task AStaleDuplicateCannotGiveOutAnotherStampOnTheSameDay()
    {
        using var db = NewContext();
        var account = NewAccount(db, AccountState.Normal);
        Stamp(db, account, 1, 9, Noon.AddDays(-1));
        Stamp(db, account, 1, 9, Noon.AddMinutes(-1));
        At(account, Noon);

        var response = await Auth(db, account);
        var history = response.AttendanceHistoryDBs!.Single();
        Assert.DoesNotContain(response.AttendanceBookRewards!, x => x.UniqueId == 1);
        Assert.Equal(Noon.AddMinutes(-1), history.AttendedDay![9]);
        var (_, claimed, _) = await new AttendanceService(_excels).Claim(db, account, 1, 9);
        Assert.Equal(history.ServerId, claimed.ServerId);
        Assert.Empty(db.Mails);
    }

    // AttendanceService.CalcAttendDay on the client for Accumulation books, throw included.
    private static long ClientDay(long bookSize, AttendanceHistoryDB history, DateTime now)
    {
        if (history.Expired)
            return 0;
        var days = history.AttendedDay!;
        var last = days.Count > 0 ? days.Values.Max() : DateTime.MinValue;
        if (last != DateTime.MinValue && (last.AddHours(-4).Date == now.AddHours(-4).Date || now < last))
            return 0;
        var day = days.FirstOrDefault(x => x.Value == last).Key + 1;
        if (day > bookSize)
            throw new InvalidOperationException($"{day} is greater than {bookSize}");
        return day;
    }

    private static void Stamp(SchaleDataContext db, AccountDBServer account, long book, int days, DateTime last)
    {
        db.AttendanceHistories.Add(new AttendanceHistoryDBServer
        {
            AccountServerId = account.ServerId,
            AttendanceBookUniqueId = book,
            AttendedDay = Enumerable.Range(1, days).ToDictionary(x => (long)x, x => last.AddDays(x - days)),
            LastAttendedDay = days,
            LastAttendedDate = last,
        });
        db.SaveChanges();
    }

    private static void At(AccountDBServer account, DateTime time)
    {
        account.GameSettings.ForceDateTime = true;
        account.GameSettings.ForceDateTimeOffset = new DateTimeOffset(time, TimeSpan.Zero);
        account.GameSettings.CurrentDateTime = DateTimeOffset.Now;
    }

    private Task<AccountAuthResponse> Auth(SchaleDataContext db, AccountDBServer account) =>
        Handler().Auth(db, new AccountAuthRequest { SessionKey = Key(account) }, new AccountAuthResponse());

    private AccountHandler Handler() => new(
        null!, new FixedSessionService(), _excels, Mapper,
        LoggerFactory.Create(b => { }).CreateLogger<AccountHandler>(),
        new MissionService(_excels, Mapper), new AttendanceService(_excels),
        new ParcelHandler(_excels, Mapper),
        new CafeManager(_excels, new ParcelHandler(_excels, Mapper), new ConsumeHandler(_excels, Mapper), Mapper),
        new SeasonRecordService(_excels, new ParcelHandler(_excels, Mapper)),
        new StreakRecordService(_excels, new ParcelHandler(_excels, Mapper)));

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
        var context = new SchaleDataContext(
            new DbContextOptionsBuilder<SchaleDataContext>().UseSqlite("Data Source=:memory:").Options);
        context.Database.OpenConnection();
        context.Database.EnsureCreated();
        return context;
    }

    private static AccountDBServer NewAccount(SchaleDataContext db, AccountState state)
    {
        var account = new AccountDBServer(1) { ServerId = 1, Nickname = "Sensei1", State = state };
        db.Accounts.Add(account);
        db.SaveChanges();
        return account;
    }

    private static byte[] Book(long id, AttendanceType type, TargetGroup target, long size)
    {
        var builder = new FlatBufferBuilder(128);
        builder.Finish(AttendanceExcel.Pack(builder, new AttendanceExcelT
        {
            Id = id,
            Type = type,
            TargetGroup = target,
            BookSize = size,
            StartDate = "2020-01-01 00:00:00",
            EndDate = "2099-12-31 23:59:59",
            MailType = MailType.Attendance,
        }).Value);
        return builder.SizedByteArray();
    }

    public void Dispose()
    {
        ExcelTableService.DumpedDir = _originalDumped;
        SqliteConnection.ClearAllPools();
        File.Delete(Path.Combine(_dumped, "ExcelDB.db"));
        Directory.Delete(_dumped);
        MailNotificationService.Consume(1);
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
