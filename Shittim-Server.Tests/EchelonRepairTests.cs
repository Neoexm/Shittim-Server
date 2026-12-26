using AutoMapper;
using BlueArchiveAPI.Configuration;
using BlueArchiveAPI.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Schale.Data;
using Schale.Data.GameModel;
using Schale.FlatData;
using Schale.MappingProfiles;
using Schale.MX.GameLogic.DBModel;
using Schale.MX.NetworkProtocol;
using Shittim.Services;
using Shittim_Server.Controllers.Api;
using Shittim_Server.Core.NetworkProtocol.Handlers;
using Shittim_Server.Managers;
using Shittim_Server.Services;
using Xunit;

namespace Shittim_Server.Tests;

// a character row that goes missing leaves its ServerId behind in every echelon slot that held it and in RepresentCharacterServerId, and the client stops on a blank lobby instead of reporting it, so an account in that state can never be fixed from in game.
[Trait("ExternalExcel", "true")]
public class EchelonRepairTests
{
    [Fact]
    public async Task LoginSyncClearsEchelonSlotsPointingAtACharacterThatIsGone()
    {
        using var db = await NewContext();
        var account = db.Accounts.Single();
        var echelon = db.Echelons.Single(x => x.AccountServerId == account.ServerId);

        var lost = echelon.LeaderServerId;
        var survivor = echelon.MainSlotServerIds.First(x => x != 0 && x != lost);
        db.Characters.Remove(db.Characters.Single(x => x.ServerId == lost));
        account.RepresentCharacterServerId = lost;
        db.SaveChanges();

        await Handler().LoginSync(db, new AccountLoginSyncRequest { SessionKey = Key(account) }, new AccountLoginSyncResponse());

        echelon = db.Echelons.Single(x => x.AccountServerId == account.ServerId);
        Assert.DoesNotContain(lost, echelon.MainSlotServerIds.Concat(echelon.SupportSlotServerIds));
        Assert.Equal(survivor, echelon.LeaderServerId);
        Assert.NotEqual(lost, db.Accounts.Single().RepresentCharacterServerId);
        Assert.Contains(db.Accounts.Single().RepresentCharacterServerId, db.Characters.Select(x => x.ServerId).ToList());
    }

    [Fact]
    public async Task LoginSyncLeavesAnEchelonWhoseSlotsAllResolve()
    {
        using var db = await NewContext();
        var account = db.Accounts.Single();
        var echelon = db.Echelons.Single(x => x.AccountServerId == account.ServerId);
        var main = echelon.MainSlotServerIds.ToList();
        var support = echelon.SupportSlotServerIds.ToList();
        var leader = echelon.LeaderServerId;

        await Handler().LoginSync(db, new AccountLoginSyncRequest { SessionKey = Key(account) }, new AccountLoginSyncResponse());

        echelon = db.Echelons.Single(x => x.AccountServerId == account.ServerId);
        Assert.Equal(main, echelon.MainSlotServerIds);
        Assert.Equal(support, echelon.SupportSlotServerIds);
        Assert.Equal(leader, echelon.LeaderServerId);
    }

    [Fact]
    public async Task GameLoginAndClubVisitKeepSeparateDates()
    {
        using var db = await NewContext();
        var account = db.Accounts.Single();
        var oldVisit = new DateTime(2026, 8, 19);
        account.LastConnectTime = oldVisit.AddDays(-1);
        account.ContentInfo.LastClanVisitTime = oldVisit;
        db.SaveChanges();
        var key = Key(account);

        var loginStarted = DateTime.Now;
        await Handler().LoginSync(db, new AccountLoginSyncRequest { SessionKey = key }, new AccountLoginSyncResponse { ServerTimeTicks = loginStarted.Ticks });
        db.ChangeTracker.Clear();
        var clan = new ClanHandler(null!, new FixedSessionService(), Mapper, new ConfigurationBuilder().Build(), Excels, new MissionService(Excels, Mapper));
        var list = await clan.MemberList(db, new ClanMemberListRequest { SessionKey = key }, new ClanMemberListResponse());
        var member = Assert.Single(list.ClanMemberDBs!, x => x.AccountId == account.ServerId);
        var login = member.GameLoginDate;
        Assert.InRange(login, loginStarted, DateTime.Now);
        Assert.Equal(oldVisit, member.LastLoginDate);

        var reply = await clan.Lobby(db, new ClanLobbyRequest { SessionKey = key }, new ClanLobbyResponse());
        db.ChangeTracker.Clear();
        var visit = db.Accounts.Single().ContentInfo.LastClanVisitTime;
        Assert.NotNull(visit);
        Assert.InRange(visit.Value, login, DateTime.Now);
        Assert.Equal(visit.Value, reply.AccountClanMemberDB!.LastLoginDate);
        Assert.Equal(login, reply.AccountClanMemberDB.GameLoginDate);
    }

    [Fact]
    public async Task ClubLobbyReturnsTheActiveIrcAddress()
    {
        using var db = await NewContext();
        var account = db.Accounts.Single();
        var clan = new ClanHandler(null!, new FixedSessionService(), Mapper, new ConfigurationBuilder().Build(), Excels, new MissionService(Excels, Mapper));
        var reply = await clan.Lobby(db, new ClanLobbyRequest { SessionKey = Key(account) }, new ClanLobbyResponse());
        var irc = Config.Instance.IrcConfiguration;

        Assert.Equal(irc.IrcAddress, reply.IrcConfig!.HostAddress);
        Assert.Equal(irc.IrcPort, reply.IrcConfig.Port);
        Assert.Equal(irc.IrcPassword, reply.IrcConfig.Password);
    }

    [Fact]
    public async Task DefaultStudentFrameCanBeClaimedOnceAndEquippedAfterReload()
    {
        using var db = await NewContext();
        var key = Key(db.Accounts.Single());
        var handler = new AttachmentHandler(null!, new FixedSessionService(), Mapper, Excels);
        var attachDefault = new AttachmentStudentFrameAttachRequest { SessionKey = key, UniqueId = 1 };
        await Assert.ThrowsAsync<WebAPIException>(() => handler.StudentFrameAttach(db, attachDefault, new AttachmentStudentFrameAttachResponse()));
        var acquired = await handler.StudentFrameAcquire(db,
            new AttachmentStudentFrameAcquireRequest { SessionKey = key, UniqueIds = [1, 1, 9100000, 9999999] }, new AttachmentStudentFrameAcquireResponse());
        var frame = Assert.Single(acquired.StudentFrameDBs!);
        Assert.Equal(1, frame.UniqueId);
        Assert.Equal(32, (int)frame.Type);
        Assert.Equal(46005, (int)acquired.Protocol);

        using var nextRequest = new SchaleDataContext(
            new DbContextOptionsBuilder<SchaleDataContext>().UseSqlite(db.Database.GetConnectionString()!).Options);
        var listed = await handler.StudentFrameList(nextRequest,
            new AttachmentStudentFrameListRequest { SessionKey = key }, new AttachmentStudentFrameListResponse());
        Assert.Equal(frame.ReceiveDate, Assert.Single(listed.StudentFrameDBs!).ReceiveDate);
        Assert.Equal(46004, (int)listed.Protocol);
        var retry = await handler.StudentFrameAcquire(nextRequest,
            new AttachmentStudentFrameAcquireRequest { SessionKey = key, UniqueIds = [1] }, new AttachmentStudentFrameAcquireResponse());
        Assert.Equal(frame.ReceiveDate, Assert.Single(retry.StudentFrameDBs!).ReceiveDate);
        var attach = await handler.StudentFrameAttach(nextRequest, attachDefault, new AttachmentStudentFrameAttachResponse());
        Assert.Equal(46006, (int)attach.Protocol);
        Assert.Equal(1, attach.AttachmentDB!.StudentFrameUniqueId);
        await Assert.ThrowsAsync<WebAPIException>(() => handler.StudentFrameAttach(nextRequest,
            new AttachmentStudentFrameAttachRequest { SessionKey = key, UniqueId = 9100000 }, new AttachmentStudentFrameAttachResponse()));

        db.ChangeTracker.Clear();
        var attachment = await handler.Get(db, new AttachmentGetRequest { SessionKey = key }, new AttachmentGetResponse());
        Assert.Equal(1, attachment.AccountAttachmentDB!.StudentFrameUniqueId);
        var login = await Handler().LoginSync(db, new AccountLoginSyncRequest { SessionKey = key }, new AccountLoginSyncResponse());
        var wire = JObject.Parse(JsonConvert.SerializeObject(login, GatewayController.OfficialPacketJsonSettings));
        Assert.Equal(1, (long)wire["AttachmentGetResponse"]!["AccountAttachmentDB"]!["StudentFrameUniqueId"]!);
        Assert.Equal(1, (long)wire["AttachmentStudentFrameListResponse"]!["StudentFrameDBs"]![0]!["UniqueId"]!);
    }

    [Theory]
    [InlineData(EchelonExtensionType.Base, 4, 2)]
    [InlineData(EchelonExtensionType.Extension, 6, 4)]
    public async Task PresetListKeepsTheFirstGroupAndSlotIndexesOnTheWire(EchelonExtensionType extension, int strikers, int specials)
    {
        using var db = await NewContext();
        var account = db.Accounts.Single();
        var reply = await PresetHandler().PresetList(db, new EchelonPresetListRequest { SessionKey = Key(account), EchelonExtensionType = extension }, new EchelonPresetListResponse());
        var json = JObject.Parse(JsonConvert.SerializeObject(reply, GatewayController.OfficialPacketJsonSettings));
        var groups = Assert.IsType<JArray>(json["PresetGroupDBs"]);
        Assert.Equal(4, groups.Count);

        for (var group = 0; group < groups.Count; group++)
        {
            var row = Assert.IsType<JObject>(groups[group]);
            Assert.Equal(group, (int)row["GroupIndex"]!);
            var presets = Assert.IsType<JObject>(row["PresetDBs"]);
            Assert.Equal(5, presets.Count);
            for (var index = 0; index < presets.Count; index++)
            {
                var preset = Assert.IsType<JObject>(presets[index.ToString()]);
                Assert.Equal(group, (int)preset["GroupIndex"]!);
                Assert.Equal(index, (int)preset["Index"]!);
                Assert.Equal(strikers, Assert.IsType<JArray>(preset["StrikerUniqueIds"]).Count);
                Assert.Equal(specials, Assert.IsType<JArray>(preset["SpecialUniqueIds"]).Count);
            }
        }
    }

    [Fact]
    public async Task SavingSlotZeroRepairsMissingRowsAndPreservesExistingLoadouts()
    {
        using var db = await NewContext();
        var account = db.Accounts.Single();
        var group = db.EchelonPresetGroups.Single(x => x.GroupIndex == 1 && x.ExtensionType == EchelonExtensionType.Base);
        var existing = group.PresetDBs![1];
        existing.Label = "Saved";
        existing.StrikerUniqueIds = [21, 0, 0, 0];
        db.EchelonPresets.Remove(db.EchelonPresets.Single(x => x.GroupIndex == 1 && x.Index == 1 && x.ExtensionType == EchelonExtensionType.Base));
        db.EchelonPresetGroups.Remove(db.EchelonPresetGroups.Single(x => x.GroupIndex == 2 && x.ExtensionType == EchelonExtensionType.Base));
        db.SaveChanges();
        db.ChangeTracker.Clear();

        var key = Key(account);
        var handler = PresetHandler();
        var request = new EchelonPresetSaveRequest
        {
            SessionKey = key,
            PresetDB = new EchelonPresetDB
            {
                GroupIndex = 1, Index = 0, ExtensionType = EchelonExtensionType.Base, Label = "Imported",
                LeaderUniqueId = 11, TSSInteractionUniqueId = 31, StrikerUniqueIds = [11, 12, 0, 0], SpecialUniqueIds = [31, 0], CombatStyleIndex = [1, 0, 0, 0, 2, 0], MulliganUniqueIds = [11]
            }
        };
        var saved = await handler.PresetSave(db, request, new EchelonPresetSaveResponse());
        Assert.Equal("Imported", saved.PresetDB!.Label);
        var rename = new EchelonPresetGroupRenameRequest { SessionKey = key, PresetGroupIndex = 2, PresetGroupLabel = "Renamed" };
        await handler.PresetGroupRename(db, rename, new EchelonPresetGroupRenameResponse());
        db.ChangeTracker.Clear();

        var list = await handler.PresetList(db, new EchelonPresetListRequest { SessionKey = key }, new EchelonPresetListResponse());
        Assert.Equal(4, list.PresetGroupDBs!.Length);
        Assert.Equal("Renamed", list.PresetGroupDBs[2].GroupLabel);
        var presets = list.PresetGroupDBs[1].PresetDBs!;
        Assert.Equal("Saved", presets[1].Label);
        Assert.Equal(21, presets[1].StrikerUniqueIds![0]);
        Assert.Equal("Imported", presets[0].Label);
        Assert.Equal(31, presets[0].TSSInteractionUniqueId);
        Assert.Equal(request.PresetDB.StrikerUniqueIds, presets[0].StrikerUniqueIds);
        Assert.Equal(request.PresetDB.CombatStyleIndex, presets[0].CombatStyleIndex);
        Assert.Equal(request.PresetDB.MulliganUniqueIds, presets[0].MulliganUniqueIds);
    }

    [Fact]
    public async Task InvalidPresetIndexReturnsTheGameError()
    {
        using var db = await NewContext();
        var account = db.Accounts.Single();
        var request = new EchelonPresetSaveRequest { SessionKey = Key(account), PresetDB = new EchelonPresetDB { GroupIndex = 1, Index = -1 } };
        var error = await Assert.ThrowsAsync<WebAPIException>(() => PresetHandler().PresetSave(db, request, new EchelonPresetSaveResponse()));
        Assert.Equal(WebAPIErrorCode.EchelonPresetInvalidSave, error.ErrorCode);
    }

    [Fact]
    public async Task ApplyingALoadoutReplacesTheActiveEchelonWhenAccountIdIsOmitted()
    {
        using var db = await NewContext();
        var account = db.Accounts.Single();
        var initial = db.GetAccountEchelons(account.ServerId).Single();
        var original = Mapper.Map<EchelonDB>(initial);
        var replacement = Mapper.Map<EchelonDB>(initial);
        replacement.AccountServerId = 0;
        var slots = replacement.MainSlotServerIds!;
        (slots[0], slots[1]) = (slots[1], slots[0]);

        var handler = PresetHandler();
        await handler.Save(db, new EchelonSaveRequest { SessionKey = Key(account), EchelonDB = replacement }, new EchelonSaveResponse());
        db.ChangeTracker.Clear();
        Assert.Equal(replacement.MainSlotServerIds, db.GetAccountEchelons(account.ServerId).Single().MainSlotServerIds);

        await handler.Save(db, new EchelonSaveRequest { SessionKey = Key(account), EchelonDB = original }, new EchelonSaveResponse());
        db.ChangeTracker.Clear();
        Assert.Equal(original.MainSlotServerIds, db.GetAccountEchelons(account.ServerId).Single().MainSlotServerIds);
    }

    [Fact]
    public async Task SavingAnotherFormationReturnsAllOfItsSlotsAfterReload()
    {
        using var db = await NewContext();
        var account = db.Accounts.Single();
        var first = db.GetAccountEchelons(account.ServerId).Single();
        var second = new EchelonDB { EchelonType = first.EchelonType, EchelonNumber = 2, MainSlotServerIds = [first.LeaderServerId] };
        var handler = PresetHandler();

        var saved = await handler.Save(db, new EchelonSaveRequest { SessionKey = Key(account), EchelonDB = second }, new EchelonSaveResponse());
        Assert.Equal(new long[] { first.LeaderServerId, 0, 0, 0 }, saved.EchelonDB!.MainSlotServerIds);
        Assert.Equal(new long[2], saved.EchelonDB.SupportSlotServerIds);
        Assert.Equal(new int[6], saved.EchelonDB.CombatStyleIndex);

        db.ChangeTracker.Clear();
        var list = await handler.List(db, new EchelonListRequest { SessionKey = Key(account) }, new EchelonListResponse());
        Assert.Equal(2, list.EchelonDBs!.Count);
        Assert.Equal(saved.EchelonDB.MainSlotServerIds, list.EchelonDBs.Single(x => x.EchelonNumber == 2).MainSlotServerIds);
    }

    [Fact]
    public async Task EchelonRepliesKeepServerTimeBeforeMultiFloorRaidSync()
    {
        using var db = await NewContext();
        var account = db.Accounts.Single();
        account.GameSettings.EnableMultiFloorRaid = true;
        var key = Key(account);
        var handler = PresetHandler();
        var raidTime = MultiFloorRaidHandler.MultiFloorRaidDateTime;
        MultiFloorRaidHandler.MultiFloorRaidDateTime = default;

        try
        {
            var echelon = Mapper.Map<EchelonDB>(db.GetAccountEchelons(account.ServerId).Single());
            ResponsePacket[] replies =
            [
                await handler.List(db, new EchelonListRequest { SessionKey = key }, new EchelonListResponse()),
                await handler.Save(db, new EchelonSaveRequest { SessionKey = key, EchelonDB = echelon }, new EchelonSaveResponse()),
                await handler.PresetList(db, new EchelonPresetListRequest { SessionKey = key }, new EchelonPresetListResponse()),
                await handler.PresetSave(db, new EchelonPresetSaveRequest { SessionKey = key, PresetDB = new EchelonPresetDB { GroupIndex = 0, Index = 0 } }, new EchelonPresetSaveResponse()),
                await handler.PresetGroupRename(db, new EchelonPresetGroupRenameRequest { SessionKey = key, PresetGroupIndex = 0, PresetGroupLabel = "Group" }, new EchelonPresetGroupRenameResponse())
            ];

            foreach (var reply in replies)
            {
                var json = JObject.Parse(JsonConvert.SerializeObject(reply, GatewayController.OfficialPacketJsonSettings));
                Assert.True((long)json["ServerTimeTicks"]! > 0);
            }
        }
        finally
        {
            MultiFloorRaidHandler.MultiFloorRaidDateTime = raidTime;
        }
    }

    private static EchelonHandler PresetHandler() => new(null!, new FixedSessionService(), Mapper, new EchelonManager(Mapper));

    private static AccountHandler Handler() => new(
        null!, new FixedSessionService(), Excels, Mapper,
        LoggerFactory.Create(b => { }).CreateLogger<AccountHandler>(),
        new MissionService(Excels, Mapper), new AttendanceService(Excels),
        new ParcelHandler(Excels, Mapper),
        new CafeManager(Excels, new ParcelHandler(Excels, Mapper), new ConsumeHandler(Excels, Mapper), Mapper),
        new SeasonRecordService(Excels, new ParcelHandler(Excels, Mapper)),
        new StreakRecordService(Excels, new ParcelHandler(Excels, Mapper)));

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

    private static async Task<SchaleDataContext> NewContext()
    {
        var path = Path.Combine(Path.GetTempPath(), $"shittim-echelonrepair-{Guid.NewGuid():N}.sqlite3");
        var context = new SchaleDataContext(
            new DbContextOptionsBuilder<SchaleDataContext>().UseSqlite($"Data Source={path}").Options);

        context.Database.EnsureCreated();

        var account = new AccountDBServer { ServerId = 1, Nickname = "Sensei1", Level = 1 };
        context.Accounts.Add(account);
        context.SaveChanges();
        await AccountService.CreateAccount(context, account, Excels, new ParcelHandler(Excels, Mapper));

        return context;
    }

    private static readonly ExcelTableService Excels = LoadExcels();

    private static ExcelTableService LoadExcels()
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null && !Directory.Exists(Path.Combine(dir, "Shittim-Server")))
            dir = Path.GetDirectoryName(dir);

        ExcelTableService.DumpedDir = new[]
        {
            Path.Combine(dir!, "Shittim-Server", "Resources", "Dumped"),
            Path.Combine(dir!, "Shittim-Server", "bin", "Debug", "net10.0", "Resources", "Dumped"),
            Path.Combine(dir!, "Shittim-Server", "bin", "Release", "net10.0", "Resources", "Dumped"),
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
