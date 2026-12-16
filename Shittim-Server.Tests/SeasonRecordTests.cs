using AutoMapper;
using BlueArchiveAPI.Services;
using Google.FlatBuffers;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json;
using Schale.Data;
using Schale.Data.GameModel;
using Schale.FlatData;
using Schale.MappingProfiles;
using Schale.MX.NetworkProtocol;
using Shittim_Server.Controllers.Api;
using Shittim_Server.Services;
using Xunit;

namespace Shittim_Server.Tests;

[Collection("exceldb-paths")]
public class SeasonRecordTests : IDisposable
{
    private const long Survey = 8001001;
    private readonly string _dumped = Path.Combine(Path.GetTempPath(), $"shittim-survey-{Guid.NewGuid():N}");
    private readonly string _previousDumped = ExcelTableService.DumpedDir;
    private readonly ServiceProvider _services;
    private readonly SeasonRecordService _records;

    public SeasonRecordTests()
    {
        Directory.CreateDirectory(_dumped);
        SqliteProvider.EnsureInitialized();
        WriteExcels();
        ExcelTableService.DumpedDir = _dumped;

        _services = new ServiceCollection().AddLogging()
            .AddAutoMapper(cfg => { }, typeof(GameModelsMappingProfile).Assembly).BuildServiceProvider();
        var excels = new ExcelTableService();
        _records = new SeasonRecordService(excels, new ParcelHandler(excels, _services.GetRequiredService<IMapper>()));
    }

    [Fact]
    public async Task AFirstLoginStartsAtDayOneAndTheNextStampOpensAtNineteenUtc()
    {
        using var db = CreateAccount(out var account);
        At(account, 2026, 11, 10, 1, 59);
        Assert.Null(await _records.Login(db, account));

        At(account, 2026, 12, 15, 18, 59);
        var first = Assert.Single((await _records.Login(db, account))!);
        Assert.Equal(1, first.CurrentDay);
        Assert.Equal(1, Assert.Single((await _records.Login(db, account))!).CurrentDay);

        At(account, 2026, 12, 15, 19, 1);
        var next = Assert.Single((await _records.Login(db, account))!);
        Assert.Equal(2, next.CurrentDay);
        var json = JsonConvert.SerializeObject(new AccountAuthResponse { SeasonRecordDBs = [next] }, GatewayController.OfficialPacketJsonSettings);
        Assert.Contains("\"SeasonRecordDBs\":[{\"SeasonRecordId\":8001001,\"CurrentDay\":2}]", json);

        At(account, 2026, 12, 20, 20);
        Assert.Equal(3, Assert.Single((await _records.Login(db, account))!).CurrentDay);
        Assert.Equal(3, db.Accounts.AsNoTracking().Single().ContentInfo.SeasonRecords[Survey].CurrentDay);
    }

    [Fact]
    public async Task AClaimPaysAllEarnedDaysAndMilestonesOnce()
    {
        using var db = CreateAccount(out var account);
        At(account, 2026, 12, 15, 12);
        await _records.Login(db, account);
        var supplement = await _records.Supplement(db, account, Survey, 9);
        Assert.Equal(10, supplement.Record.CurrentDay);
        Assert.Equal(550, supplement.Parcel.AccountCurrencyDB!.CurrencyDict![CurrencyTypes.Gem]);
        Assert.Empty(db.Items);

        var claim = await _records.Claim(db, account, Survey);
        Assert.Equal(10, claim.Record.ReceivedRewardDay);
        Assert.Equal(30, db.Items.Single(x => x.UniqueId == 12).StackCount);
        Assert.Equal(1, db.Items.Single(x => x.UniqueId == 6997).StackCount);
        Assert.Equal(2, claim.Parcel!.DisplaySequence!.Count);

        var replay = await _records.Claim(db, account, Survey);
        Assert.Null(replay.Parcel);
        Assert.Equal(10, replay.Record.ReceivedRewardDay);
        Assert.Equal(30, db.Items.Single(x => x.UniqueId == 12).StackCount);
    }

    [Fact]
    public async Task MakeupIsLimitedByElapsedDaysAndTheRecordedBalance()
    {
        using var db = CreateAccount(out var account, 60);
        At(account, 2026, 11, 12, 2, 5);
        await _records.Login(db, account);

        var tooMany = await Assert.ThrowsAsync<WebAPIException>(() => _records.Supplement(db, account, Survey, 3));
        Assert.Equal(WebAPIErrorCode.SeasonRecordInvalidSupplementRequest, tooMany.ErrorCode);
        var unaffordable = await Assert.ThrowsAsync<WebAPIException>(() => _records.Supplement(db, account, Survey, 2));
        Assert.Equal(WebAPIErrorCode.AccountCurrencyCannotAffordCost, unaffordable.ErrorCode);
        Assert.Equal(1, account.ContentInfo.SeasonRecords[Survey].CurrentDay);

        await _records.Supplement(db, account, Survey, 1);
        Assert.Equal(2, account.ContentInfo.SeasonRecords[Survey].CurrentDay);
        Assert.Equal(10, db.Currencies.AsNoTracking().Single().CurrencyDict[CurrencyTypes.Gem]);
    }

    [Fact]
    public async Task MakeupStopsAtTheLastRewardDayEvenWhenMoreDaysElapsed()
    {
        using var db = CreateAccount(out var account, 9000);
        At(account, 2027, 5, 3, 23);
        await _records.Login(db, account);

        var tooMany = await Assert.ThrowsAsync<WebAPIException>(() => _records.Supplement(db, account, Survey, 168));
        Assert.Equal(WebAPIErrorCode.SeasonRecordInvalidSupplementRequest, tooMany.ErrorCode);
        var result = await _records.Supplement(db, account, Survey, 167);
        Assert.Equal(168, result.Record.CurrentDay);
        Assert.Equal(650, db.Currencies.AsNoTracking().Single().CurrencyDict[CurrencyTypes.Gem]);
    }

    [Fact]
    public async Task TheDeliveryWindowMailsTheArchiveTicketButLetsTheRegularTicketExpire()
    {
        using var db = CreateAccount(out var account, 3000);
        At(account, 2027, 5, 4, 1, 59);
        await _records.Login(db, account);
        await _records.Supplement(db, account, Survey, 39);

        At(account, 2027, 5, 4, 2);
        Assert.Null(await _records.Login(db, account));
        Assert.Null(await _records.Login(db, account));
        var mail = Assert.Single(db.Mails.AsNoTracking());
        Assert.Equal(MailType.ExpirySeasonRecordItem, mail.Type);
        Assert.Equal(mail.SendDate.AddDays(7), mail.ExpireDate);
        Assert.Contains(mail.ParcelInfos!, x => x.Key.Type == ParcelType.Item && x.Key.Id == 6997);
        Assert.DoesNotContain(mail.ParcelInfos!, x => x.Key.Type == ParcelType.Item && x.Key.Id == 90006808);
        Assert.Equal(40, db.Accounts.AsNoTracking().Single().ContentInfo.SeasonRecords[Survey].CurrentDay);
        var expired = await Assert.ThrowsAsync<WebAPIException>(() => _records.Supplement(db, account, Survey, 1));
        Assert.Equal(WebAPIErrorCode.SeasonRecordInvalidSeasonId, expired.ErrorCode);
        await Assert.ThrowsAsync<WebAPIException>(() => _records.Claim(db, account, Survey));
    }

    [Fact]
    public async Task AReturningPlayerAfterTheDeliveryWindowGetsNoMail()
    {
        using var db = CreateAccount(out var account);
        At(account, 2027, 5, 4, 1, 59);
        await _records.Login(db, account);
        At(account, 2027, 5, 11, 2);

        Assert.Null(await _records.Login(db, account));
        Assert.Empty(db.Mails);
        Assert.Equal(1, account.ContentInfo.SeasonRecords[Survey].CurrentDay);
    }

    private void WriteExcels()
    {
        using var connection = new SqliteConnection($"Data Source={Path.Combine(_dumped, "ExcelDB.db")};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        var tables = new[] { "SeasonRecordInfo", "SeasonRecordReward", "Localize", "CharacterLevel", "FavorLevel", "AcademyLocationRank", "Character", "AccountLevel", "GachaElement", "Costume", "Currency" };
        command.CommandText = string.Join(";", tables.Select(x => $"CREATE TABLE {x}DBSchema (Bytes BLOB)"));
        command.ExecuteNonQuery();

        var builder = new FlatBufferBuilder(128);
        builder.Finish(SeasonRecordInfoExcel.Pack(builder, new SeasonRecordInfoExcelT
        {
            Id = Survey,
            TargetGroup = TargetGroup.Normal,
            StartDate = "2026-11-10 11:00:00",
            EndDate = "2027-05-04 10:59:59",
            BasicRewardId = 1001,
            AccumulatedRewardId = 1002,
            SupplementCost = 400
        }).Value);
        command.CommandText = "INSERT INTO SeasonRecordInfoDBSchema VALUES ($bytes)";
        var bytes = command.Parameters.AddWithValue("$bytes", builder.SizedByteArray());
        command.ExecuteNonQuery();

        command.CommandText = "INSERT INTO SeasonRecordRewardDBSchema VALUES ($bytes)";
        foreach (var (group, day, item, amount) in Enumerable.Range(1, 168).Select(x => (1001, x, 12, 3)).Concat([(1002, 10, 6997, 1), (1002, 40, 90006808, 1)]))
        {
            builder.Clear();
            builder.Finish(SeasonRecordRewardExcel.Pack(builder, new SeasonRecordRewardExcelT
            {
                GroupId = group,
                Day = day,
                RewardParcelType = [ParcelType.Item],
                RewardParcelId = [item],
                RewardAmount = [amount]
            }).Value);
            bytes.Value = builder.SizedByteArray();
            command.ExecuteNonQuery();
        }
    }

    private static SchaleDataContext CreateAccount(out AccountDBServer account, int gems = 1000)
    {
        var db = new SchaleDataContext(new DbContextOptionsBuilder<SchaleDataContext>().UseSqlite("Data Source=:memory:").Options);
        db.Database.OpenConnection();
        db.Database.EnsureCreated();
        account = new AccountDBServer(1) { ServerId = 1, State = AccountState.Normal };
        var currency = new AccountCurrencyDBServer(account.ServerId);
        currency.CurrencyDict[CurrencyTypes.GemBonus] = gems;
        currency.CurrencyDict[CurrencyTypes.GemPaid] = 0;
        currency.UpdateGem(DateTime.UtcNow);
        db.Accounts.Add(account);
        db.Currencies.Add(currency);
        db.SaveChanges();
        return db;
    }

    private static void At(AccountDBServer account, int year, int month, int day, int hour, int minute = 0)
    {
        account.GameSettings.ForceDateTime = true;
        account.GameSettings.ForceDateTimeOffset = new DateTimeOffset(year, month, day, hour, minute, 0, TimeSpan.Zero);
        account.GameSettings.CurrentDateTime = DateTimeOffset.Now;
    }

    public void Dispose()
    {
        ExcelTableService.DumpedDir = _previousDumped;
        _services.Dispose();
        MailNotificationService.Consume(1);
        SqliteConnection.ClearAllPools();
        File.Delete(Path.Combine(_dumped, "ExcelDB.db"));
        Directory.Delete(_dumped);
    }
}
