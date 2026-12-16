using AutoMapper;
using BlueArchiveAPI.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Schale.Data;
using Schale.Data.GameModel;
using Schale.Excel;
using Schale.FlatData;
using Schale.MappingProfiles;
using Schale.MX.GameLogic.DBModel;
using Schale.MX.NetworkProtocol;
using Shittim.Services;
using Shittim_Server.Controllers.Api;
using Shittim_Server.Core.NetworkProtocol.Handlers;
using Shittim_Server.GameClient;
using Shittim_Server.Services;
using Xunit;

namespace Shittim_Server.Tests;

[Trait("ExternalExcel", "true")]
public class CafePresetTests
{
    [Fact]
    public async Task ApplyingATemplateBringsItsOwnFloorWallpaperAndBackground()
    {
        using var db = NewContext();
        var account = NewAccount(db);
        var cafe = NewCafe(db, account);

        var elements = Excels.GetTable<FurnitureTemplateElementExcelT>().Where(x => x.FurnitureTemplateId == 1).ToList();
        foreach (var group in elements.GroupBy(x => x.FurnitureId))
            db.Furnitures.Add(new FurnitureDBServer { AccountServerId = account.ServerId, UniqueId = group.Key, StackCount = group.Count() });
        db.SaveChanges();

        await Manager().CafeApplyTemplate(db, account, new CafeApplyTemplateRequest { CafeDBId = cafe.CafeDBId, TemplateId = 1 });

        var deployed = db.Furnitures.Where(x => x.AccountServerId == account.ServerId && x.ItemDeploySequence != 0).ToList();
        Assert.Equal(elements.Count, deployed.Count);
        Assert.All(deployed, x => Assert.Equal(cafe.CafeDBId, x.CafeDBId));

        var furnById = Excels.GetTable<FurnitureExcelT>().ToDictionary(x => x.Id);
        foreach (var sub in new[] { FurnitureSubCategory.Floor, FurnitureSubCategory.Wallpaper, FurnitureSubCategory.Background })
            Assert.Contains(deployed, x => furnById[x.UniqueId].SubCategory == sub);
    }

    [Fact]
    public async Task ApplyingATemplateConsumesAnOwnedStackWithoutDuplicatingTheRow()
    {
        using var db = NewContext();
        var account = NewAccount(db);
        var cafe = NewCafe(db, account);

        var background = Excels.GetTable<FurnitureTemplateElementExcelT>()
            .Where(x => x.FurnitureTemplateId == 1)
            .First(x => Excels.GetTable<FurnitureExcelT>().First(f => f.Id == x.FurnitureId).SubCategory == FurnitureSubCategory.Background);

        db.Furnitures.Add(new FurnitureDBServer { AccountServerId = account.ServerId, UniqueId = background.FurnitureId, Location = FurnitureLocation.Inventory, StackCount = 1, ItemDeploySequence = 0 });
        db.SaveChanges();

        await Manager().CafeApplyTemplate(db, account, new CafeApplyTemplateRequest { CafeDBId = cafe.CafeDBId, TemplateId = 1 });

        var rows = db.Furnitures.Where(x => x.AccountServerId == account.ServerId && x.UniqueId == background.FurnitureId).ToList();
        Assert.Single(rows);
        Assert.Equal(cafe.CafeDBId, rows[0].CafeDBId);
        Assert.Empty(db.Furnitures.Where(x => x.AccountServerId == account.ServerId && x.ItemDeploySequence != 0 && x.CafeDBId == 0));
    }

    [Fact]
    public async Task ReapplyingAPartialTemplateKeepsTheInteriorsAndDoesNotGrantFurniture()
    {
        using var db = NewContext();
        var account = NewAccount(db);
        var cafe = NewCafe(db, account);
        var manager = Manager();
        await manager.RepairFurniture(db, account, [cafe]);
        var defaults = db.Furnitures.Select(x => x.ServerId).ToArray();
        var (furnitureId, _) = TemplateFurniture();
        db.Furnitures.Add(new FurnitureDBServer { AccountServerId = account.ServerId, UniqueId = furnitureId, StackCount = 1 });
        db.SaveChanges();

        var request = new CafeApplyTemplateRequest { CafeDBId = cafe.CafeDBId, TemplateId = 2 };
        await manager.CafeApplyTemplate(db, account, request);
        await manager.CafeApplyTemplate(db, account, request);
        db.ChangeTracker.Clear();

        var rows = db.GetAccountFurnitures(account.ServerId).ToList();
        Assert.Equal(defaults.Length + 1, rows.Sum(x => x.StackCount));
        Assert.All(defaults, id => Assert.Contains(rows, x => x.ServerId == id && x.ItemDeploySequence != 0));
        var piece = Assert.Single(rows, x => x.UniqueId == furnitureId);
        Assert.Equal(cafe.CafeDBId, piece.CafeDBId);
        Assert.NotEqual(0, piece.ItemDeploySequence);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnOwnedPieceMovesFromAnotherCafeOnlyWhenRequested(bool useOtherCafe)
    {
        using var db = NewContext();
        var account = NewAccount(db);
        var cafe = NewCafe(db, account);
        var otherCafe = NewCafe(db, account, 2);
        var manager = Manager();
        await manager.RepairFurniture(db, account, [cafe, otherCafe]);
        var (furnitureId, anotherId) = TemplateFurniture();
        var borrowed = new FurnitureDBServer { AccountServerId = account.ServerId, CafeDBId = otherCafe.CafeDBId, UniqueId = furnitureId, StackCount = 1, Location = FurnitureLocation.Floor, ItemDeploySequence = 1000 };
        db.Furnitures.Add(borrowed);
        db.Furnitures.Add(new FurnitureDBServer { AccountServerId = account.ServerId, UniqueId = anotherId, StackCount = 1 });
        db.SaveChanges();
        await manager.UpdateCafeData(db, account, otherCafe);
        var defaults = otherCafe.FurnitureDBs.Where(x => x.ServerId != borrowed.ServerId).Select(x => x.ServerId).ToArray();

        await manager.CafeApplyTemplate(db, account, new CafeApplyTemplateRequest { CafeDBId = cafe.CafeDBId, TemplateId = 2, UseOtherCafeFurniture = useOtherCafe });
        db.ChangeTracker.Clear();

        var placements = db.GetAccountFurnitures(account.ServerId).ToList();
        Assert.Equal(useOtherCafe ? cafe.CafeDBId : otherCafe.CafeDBId, Assert.Single(placements, x => x.UniqueId == furnitureId).CafeDBId);
        Assert.All(defaults, id => Assert.Contains(placements, x => x.ServerId == id && x.CafeDBId == otherCafe.CafeDBId));
        var donor = db.Cafes.Single(x => x.CafeDBId == otherCafe.CafeDBId);
        Assert.Equal(!useOtherCafe, donor.FurnitureDBs.Any(x => x.ServerId == borrowed.ServerId));
    }

    [Fact]
    public async Task UnknownCafeTemplateLeavesTheExistingRoomAlone()
    {
        using var db = NewContext();
        var account = NewAccount(db);
        var cafe = NewCafe(db, account);
        var manager = Manager();
        await manager.RepairFurniture(db, account, [cafe]);
        var room = db.Furnitures.Select(x => x.ServerId).OrderBy(x => x).ToArray();

        var error = await Assert.ThrowsAsync<WebAPIException>(() => manager.CafeApplyTemplate(db, account, new CafeApplyTemplateRequest { CafeDBId = cafe.CafeDBId, TemplateId = long.MaxValue }));
        Assert.Equal(WebAPIErrorCode.CafeTemplateNotFound, error.ErrorCode);
        Assert.Equal(room, db.Furnitures.Where(x => x.CafeDBId == cafe.CafeDBId && x.ItemDeploySequence != 0).Select(x => x.ServerId).OrderBy(x => x).ToArray());
    }

    private static (long First, long Second) TemplateFurniture()
    {
        var furniture = Excels.GetTable<FurnitureExcelT>().ToDictionary(x => x.Id);
        var ids = Excels.GetTable<FurnitureTemplateElementExcelT>().Where(x => x.FurnitureTemplateId == 2 && furniture[x.FurnitureId].Category != FurnitureCategory.Interiors).Select(x => x.FurnitureId).Distinct().Take(2).ToArray();
        return (ids[0], ids[1]);
    }

    [Fact]
    public async Task RemoveAllLeavesTheInteriorsAlone()
    {
        using var db = NewContext();
        var account = NewAccount(db);
        var cafe = NewCafe(db, account);

        var furniture = Excels.GetTable<FurnitureExcelT>();
        var floorCovering = furniture.First(x => x.SubCategory == FurnitureSubCategory.Floor);
        var chair = furniture.First(x => x.SubCategory == FurnitureSubCategory.Chair);

        db.Furnitures.Add(new FurnitureDBServer { AccountServerId = account.ServerId, CafeDBId = cafe.CafeDBId, UniqueId = floorCovering.Id, Location = FurnitureLocation.Floor, StackCount = 1, ItemDeploySequence = 11 });
        db.Furnitures.Add(new FurnitureDBServer { AccountServerId = account.ServerId, CafeDBId = cafe.CafeDBId, UniqueId = chair.Id, Location = FurnitureLocation.Floor, StackCount = 1, ItemDeploySequence = 12 });
        db.SaveChanges();

        await Manager().CafeRemoveAllFurniture(db, account, new CafeRemoveAllFurnitureRequest { CafeDBId = cafe.CafeDBId });

        Assert.Contains(db.Furnitures, x => x.UniqueId == floorCovering.Id && x.ItemDeploySequence != 0);
        Assert.Contains(db.Furnitures, x => x.UniqueId == chair.Id && x.ItemDeploySequence == 0);
    }

    [Fact]
    public async Task LoginRepairReturnsOrphanedDeployedRowsToInventory()
    {
        using var db = NewContext();
        var account = NewAccount(db);
        var cafe = NewCafe(db, account);

        var chair = Excels.GetTable<FurnitureExcelT>().First(x => x.SubCategory == FurnitureSubCategory.Chair);
        db.Furnitures.Add(new FurnitureDBServer { AccountServerId = account.ServerId, CafeDBId = 0, UniqueId = chair.Id, Location = FurnitureLocation.Floor, StackCount = 1, ItemDeploySequence = 21 });
        db.Furnitures.Add(new FurnitureDBServer { AccountServerId = account.ServerId, CafeDBId = 0, UniqueId = chair.Id, Location = FurnitureLocation.Floor, StackCount = 1, ItemDeploySequence = 22 });
        db.SaveChanges();

        await Manager().RepairFurniture(db, account, [cafe]);

        Assert.Empty(db.Furnitures.Where(x => x.AccountServerId == account.ServerId && x.ItemDeploySequence != 0 && x.UniqueId == chair.Id));
        var stack = db.Furnitures.Single(x => x.AccountServerId == account.ServerId && x.UniqueId == chair.Id);
        Assert.Equal(2, stack.StackCount);
        Assert.Equal(FurnitureLocation.Inventory, stack.Location);
    }

    [Fact]
    public async Task LoginRepairReseedsACafeMissingItsInteriors()
    {
        using var db = NewContext();
        var account = NewAccount(db);
        var cafe = NewCafe(db, account);

        await Manager().RepairFurniture(db, account, [cafe]);

        var furnById = Excels.GetTable<FurnitureExcelT>().ToDictionary(x => x.Id);
        var deployed = db.Furnitures.Where(x => x.AccountServerId == account.ServerId && x.CafeDBId == cafe.CafeDBId && x.ItemDeploySequence != 0).ToList();
        foreach (var sub in new[] { FurnitureSubCategory.Floor, FurnitureSubCategory.Wallpaper, FurnitureSubCategory.Background })
            Assert.Contains(deployed, x => furnById[x.UniqueId].SubCategory == sub);

        // a second pass must not stack more interiors on top
        await Manager().RepairFurniture(db, account, [cafe]);
        Assert.Equal(deployed.Count, db.Furnitures.Count(x => x.AccountServerId == account.ServerId && x.CafeDBId == cafe.CafeDBId && x.ItemDeploySequence != 0));
    }

    [Fact]
    public async Task VisitorsRollOnceAndHoldUntilTheNextReset()
    {
        using var db = NewContext();
        var account = NewAccount(db);
        var cafe = NewCafe(db, account);

        foreach (var id in Excels.GetTable<CharacterExcelT>().GetReleaseCharacters().Take(8).Select(x => x.Id))
            db.Characters.Add(new CharacterDBServer { AccountServerId = account.ServerId, UniqueId = id });
        db.SaveChanges();

        var manager = Manager();
        await manager.RefreshVisitors(db, account, [cafe]);

        Assert.NotEmpty(cafe.CafeVisitCharacterDBs);
        Assert.All(cafe.CafeVisitCharacterDBs.Values, v => Assert.NotEqual(0, v.ServerId));
        var rolledAt = cafe.VisitUpdateTime;
        Assert.Equal(rolledAt, cafe.LastUpdate);
        var keys = cafe.CafeVisitCharacterDBs.Keys.OrderBy(x => x).ToList();

        await manager.RefreshVisitors(db, account, [cafe]);
        Assert.Equal(rolledAt, cafe.VisitUpdateTime);
        Assert.Equal(keys, cafe.CafeVisitCharacterDBs.Keys.OrderBy(x => x).ToList());

        cafe.VisitUpdateTime = rolledAt.AddDays(-2);
        await manager.RefreshVisitors(db, account, [cafe]);
        Assert.True(cafe.VisitUpdateTime > rolledAt.AddDays(-1));
    }

    [Fact]
    public async Task ExistingCafesKeepSeparateVisitorNoticesUntilAcknowledged()
    {
        using var db = NewContext();
        var account = NewAccount(db);
        var firstCafe = NewCafe(db, account);
        var secondCafe = NewCafe(db, account, 2);
        firstCafe.VisitUpdateTime = secondCafe.VisitUpdateTime = account.GameSettings.ServerDateTime();
        db.SaveChanges();

        db.Database.ExecuteSqlRaw("ALTER TABLE Cafes DROP COLUMN VisitAcknowledgedTime");
        db.ChangeTracker.Clear();
        Assert.Contains("added column Cafes.VisitAcknowledgedTime", await SchemaReconciler.ReconcileAsync(db));

        var cafes = db.GetAccountCafes(account.ServerId).ToList();
        Assert.All(cafes, cafe => Assert.True(Mapper.Map<CafeDB>(cafe).IsNew));

        var acknowledged = await Manager().CafeAck(db, account, firstCafe.CafeDBId);
        Assert.False(Mapper.Map<CafeDB>(acknowledged).IsNew);
        db.ChangeTracker.Clear();

        Assert.False(Mapper.Map<CafeDB>(db.Cafes.Single(x => x.CafeDBId == firstCafe.CafeDBId)).IsNew);
        Assert.True(Mapper.Map<CafeDB>(db.Cafes.Single(x => x.CafeDBId == secondCafe.CafeDBId)).IsNew);
    }

    [Fact]
    public async Task AcknowledgingAtResetLeavesTheNextRosterUnseen()
    {
        using var db = NewContext();
        var account = NewAccount(db);
        var cafe = NewCafe(db, account);
        var reset = new DateTime(2026, 12, 15, 16, 0, 0);
        cafe.VisitUpdateTime = cafe.LastUpdate = reset.AddHours(-1);
        account.GameSettings.ForceDateTime = true;
        account.GameSettings.ForceDateTimeOffset = new DateTimeOffset(reset.AddMinutes(1), TimeSpan.Zero);
        account.GameSettings.CurrentDateTime = DateTimeOffset.Now;
        db.SaveChanges();

        var manager = Manager();
        await manager.CafeAck(db, account, cafe.CafeDBId);
        await manager.CafeAck(db, account, cafe.CafeDBId);
        Assert.False(cafe.IsNew);
        Assert.Equal(reset.AddHours(-1), cafe.VisitUpdateTime);

        await manager.RefreshVisitors(db, account, [cafe]);
        db.ChangeTracker.Clear();

        var refreshed = db.Cafes.Single(x => x.CafeDBId == cafe.CafeDBId);
        Assert.True(refreshed.VisitUpdateTime >= reset);
        Assert.True(Mapper.Map<CafeDB>(refreshed).IsNew);
    }

    [Theory]
    [InlineData(null, WebAPIErrorCode.CafeNoPlaceToTravel)]
    [InlineData(0L, WebAPIErrorCode.CafeNoPlaceToTravel)]
    [InlineData(1L, WebAPIErrorCode.CafeCannotTravelToOwnCafe)]
    [InlineData(2L, WebAPIErrorCode.CafeCannotTravel)]
    public async Task UnavailableCafeTravelReturnsTheVisitWarning(long? target, WebAPIErrorCode expected)
    {
        using var db = NewContext();
        var account = NewAccount(db);
        NewCafe(db, account);
        var handler = new CafeHandler(null!, new FixedSessionService(account), Excels, Mapper, Manager(), new MissionService(Excels, Mapper));
        var request = new CafeTravelRequest { TargetAccountId = target, CurrentVisitingAccountId = account.ServerId };
        var response = new CafeTravelResponse();

        var error = await Assert.ThrowsAsync<WebAPIException>(() => handler.Travel(db, request, response));
        Assert.Equal(expected, error.ErrorCode);
        Assert.Null(response.CafeDBs);
        Assert.Null(response.FriendDB);
    }

    [Fact]
    public async Task GuestTravelExposesOnlyTheHostedCafeAndReturningKeepsTheHomeRooms()
    {
        using var db = NewContext();
        var account = NewAccount(db);
        var home = NewCafe(db, account);
        var bot = NewAccount(db, 2);
        bot.DevId = SchaleAI.AccountDevId;
        bot.State = AccountState.Normal;
        bot.RepresentCharacterServerId = 19900006;
        var privateAccount = NewAccount(db, 3);
        NewCafe(db, privateAccount);
        privateAccount.ContentInfo.IdCard.SearchPermission = true;
        db.SaveChanges();

        var oldBotId = SchaleAI.AccountId;
        SchaleAI.AccountId = bot.ServerId;
        try
        {
            var handler = LayoutHandler(account);
            var planned = new CafeTravelRequest { TargetAccountId = bot.ServerId, CurrentVisitingAccountId = account.ServerId };
            Assert.Equal(WebAPIErrorCode.CafeCannotTravel_CafeLock, (await Assert.ThrowsAsync<WebAPIException>(() => handler.Travel(db, planned, new CafeTravelResponse()))).ErrorCode);
            var manager = Manager();
            await manager.PrepareGuestCafe(db, bot);
            var cafe = Assert.Single(db.GetAccountCafes(bot.ServerId));
            var placedIds = db.Furnitures.GetCafeDeployedFurniture(bot.ServerId, cafe.CafeDBId).Select(x => x.ServerId).Order().ToArray();
            Assert.NotEmpty(placedIds);
            await manager.PrepareGuestCafe(db, bot);
            Assert.Equal(placedIds, db.Furnitures.GetCafeDeployedFurniture(bot.ServerId, cafe.CafeDBId).Select(x => x.ServerId).Order().ToArray());

            db.Furnitures.Add(new FurnitureDBServer { AccountServerId = bot.ServerId, Location = FurnitureLocation.Inventory, UniqueId = 123456789, StackCount = 3 });
            db.SaveChanges();
            var guest = await handler.Travel(db, planned, new CafeTravelResponse());
            Assert.True(guest.AllowCopy);
            Assert.Equal(bot.ServerId, guest.FriendDB!.AccountId);
            Assert.Equal(bot.RepresentCharacterServerId, guest.FriendDB.RepresentCharacterUniqueId);
            var room = Assert.Single(guest.CafeDBs!);
            Assert.Equal(cafe.CafeDBId, room.CafeDBId);
            Assert.Equal(placedIds, room.FurnitureDBs!.Select(x => x.ServerId).Order().ToArray());
            Assert.Empty(room.ProductionDB!.ProductionParcelInfos!);
            Assert.Null(room.LastSummonDate);

            var rejected = new CafeTravelRequest { TargetAccountId = privateAccount.ServerId };
            Assert.Equal(WebAPIErrorCode.CafeCannotTravel, (await Assert.ThrowsAsync<WebAPIException>(() => handler.Travel(db, rejected, new CafeTravelResponse()))).ErrorCode);
            var random = new CafeTravelRequest { CurrentVisitingAccountId = account.ServerId };
            Assert.Equal(bot.ServerId, (await handler.Travel(db, random, new CafeTravelResponse())).FriendDB!.AccountId);
            random.CurrentVisitingAccountId = bot.ServerId;
            Assert.Equal(WebAPIErrorCode.CafeNoPlaceToTravel, (await Assert.ThrowsAsync<WebAPIException>(() => handler.Travel(db, random, new CafeTravelResponse()))).ErrorCode);
            var returned = await handler.Get(db, new CafeGetInfoRequest(), new CafeGetInfoResponse());
            Assert.Equal(home.CafeDBId, Assert.Single(returned.CafeDBs!).CafeDBId);
            Assert.Empty(returned.FurnitureDBs!);
        }
        finally
        {
            SchaleAI.AccountId = oldBotId;
        }
    }

    [Fact]
    public async Task OldDatabasesExposeAllOwnLayoutSlotsWithStableIds()
    {
        using var db = NewContext();
        var account = NewAccount(db);
        db.Database.ExecuteSqlRaw("DROP TABLE CafeLayouts");
        Assert.Contains("created table CafeLayouts", await SchemaReconciler.ReconcileAsync(db));

        var handler = LayoutHandler(account);
        var request = new CafeListPresetRequest();
        var first = await handler.ListPreset(db, request, new CafeListPresetResponse());
        Assert.Equal(Enumerable.Range(0, 10), first.CafePresetDBs!.Select(x => x.SlotId));
        Assert.All(first.CafePresetDBs!, x => Assert.True(x.IsEmpty && x.ServerId > 0));
        Assert.Equal(Enumerable.Range(0, 10), first.CafeCopyPresetDBs!.Select(x => x.SlotId));
        Assert.All(first.CafeCopyPresetDBs!, x => Assert.True(x.IsEmpty && x.ServerId > 0));
        Assert.Empty(first.CafePresetDBs!.Select(x => x.ServerId).Intersect(first.CafeCopyPresetDBs!.Select(x => x.ServerId)));
        var wire = JObject.Parse(JsonConvert.SerializeObject(first, GatewayController.OfficialPacketJsonSettings));
        Assert.Equal(0, (int)wire["CafePresetDBs"]![0]!["SlotId"]!);
        Assert.Equal(0, (int)wire["CafeCopyPresetDBs"]![0]!["SlotId"]!);

        db.ChangeTracker.Clear();
        var reopened = await handler.ListPreset(db, request, new CafeListPresetResponse());
        Assert.Equal(first.CafePresetDBs!.Select(x => x.ServerId), reopened.CafePresetDBs!.Select(x => x.ServerId));
        Assert.Equal(first.CafeCopyPresetDBs!.Select(x => x.ServerId), reopened.CafeCopyPresetDBs!.Select(x => x.ServerId));
    }

    [Fact]
    public async Task CopycatUsesTheGuestsCopyPermissionAndRetainsAnIndependentSnapshot()
    {
        using var db = NewContext();
        var account = NewAccount(db);
        var home = NewCafe(db, account);
        var bot = NewAccount(db, 2);
        bot.DevId = SchaleAI.AccountDevId;
        bot.State = AccountState.Normal;
        bot.ContentInfo.Option.CafeAllowCopy = CafeAllowCopyPreset.CircleOnly;
        var guest = NewCafe(db, bot);
        var manager = Manager();
        await manager.RepairFurniture(db, account, [home]);
        var chairs = Excels.GetTable<FurnitureExcelT>().Where(x => x.SubCategory == FurnitureSubCategory.Chair).Select(x => x.Id).Take(2).ToArray();
        var source = new FurnitureDBServer { AccountServerId = bot.ServerId, CafeDBId = guest.CafeDBId, Location = FurnitureLocation.Floor, UniqueId = chairs[0], ItemDeploySequence = 1, PositionX = 3, PositionY = 2, Rotation = 90, StackCount = 1 };
        db.Furnitures.AddRange(source,
            new FurnitureDBServer { AccountServerId = bot.ServerId, CafeDBId = guest.CafeDBId, Location = FurnitureLocation.Floor, UniqueId = chairs[1], ItemDeploySequence = 2, StackCount = 1 },
            new FurnitureDBServer { AccountServerId = account.ServerId, UniqueId = chairs[0], StackCount = 1 });
        db.SaveChanges();

        var oldBotId = SchaleAI.AccountId;
        SchaleAI.AccountId = bot.ServerId;
        try
        {
            var handler = LayoutHandler(account);
            var copy = new CafeUpdateCopyPresetFurnitureRequest { TargetAccountId = bot.ServerId, TargetCafeDBId = home.CafeDBId, SlotId = 0 };
            Assert.Equal(WebAPIErrorCode.CafeUpdatePresetFurnitureFail, (await Assert.ThrowsAsync<WebAPIException>(() => handler.UpdateCopyPresetFurniture(db, copy, new CafeUpdateCopyPresetFurnitureResponse()))).ErrorCode);
            copy.TargetCafeDBId = guest.CafeDBId;
            await handler.UpdateCopyPresetFurniture(db, copy, new CafeUpdateCopyPresetFurnitureResponse());
            await handler.RenamePreset(db, new CafeRenamePresetRequest { SlotId = 0, PresetType = CafePresetType.CopyPreset, PresetName = "Schale room" }, new CafeRenamePresetResponse());

            source.PositionX = 19;
            bot.ContentInfo.Option.CafeAllowCopy = CafeAllowCopyPreset.None;
            db.SaveChanges();
            var travel = new CafeTravelRequest { TargetAccountId = bot.ServerId };
            Assert.False((await handler.Travel(db, travel, new CafeTravelResponse())).AllowCopy);
            Assert.Equal(WebAPIErrorCode.CafeUpdatePresetFurnitureFail, (await Assert.ThrowsAsync<WebAPIException>(() => handler.UpdateCopyPresetFurniture(db, copy, new CafeUpdateCopyPresetFurnitureResponse()))).ErrorCode);

            db.ChangeTracker.Clear();
            var list = await handler.ListPreset(db, new CafeListPresetRequest(), new CafeListPresetResponse());
            Assert.True(list.CafePresetDBs![0].IsEmpty);
            Assert.False(list.CafeCopyPresetDBs![0].IsEmpty);
            Assert.Equal("Schale room", list.CafeCopyPresetDBs[0].PresetName);
            var detail = new CafePresetDetailRequest { SlotId = 0, PresetType = CafePresetType.CopyPreset };
            Assert.Equal(2, (await handler.PresetDetail(db, detail, new CafePresetDetailResponse())).DeployCountByFurnitureId!.Count);
            var apply = new CafeApplyPresetRequest { SlotId = 0, PresetType = CafePresetType.CopyPreset, CafeDBId = home.CafeDBId };
            var applied = await handler.ApplyPreset(db, apply, new CafeApplyPresetResponse());
            var placed = Assert.Single(applied.FurnitureDBs!, x => x.UniqueId == chairs[0]);
            Assert.Equal((3f, 2f, 90f), (placed.PositionX, placed.PositionY, placed.Rotation));
            Assert.DoesNotContain(applied.FurnitureDBs!, x => x.UniqueId == chairs[1]);
            Assert.Equal(19f, db.Furnitures.Single(x => x.ServerId == source.ServerId).PositionX);

            await handler.ClearPreset(db, new CafeClearPresetRequest { SlotId = 0, PresetType = CafePresetType.CopyPreset }, new CafeClearPresetResponse());
            var cleared = await handler.ListPreset(db, new CafeListPresetRequest(), new CafeListPresetResponse());
            Assert.True(cleared.CafeCopyPresetDBs![0].IsEmpty);
            Assert.Null(cleared.CafeCopyPresetDBs[0].PresetName);
        }
        finally
        {
            SchaleAI.AccountId = oldBotId;
        }
    }

    [Fact]
    public async Task AnOwnLayoutRemembersPlacementsAndAppliesOnlyCopiesStillOwned()
    {
        using var db = NewContext();
        var account = NewAccount(db);
        var cafe = NewCafe(db, account);
        var manager = Manager();
        await manager.RepairFurniture(db, account, [cafe]);
        var furnitureId = Excels.GetTable<FurnitureExcelT>().First(x => x.SubCategory == FurnitureSubCategory.Chair).Id;
        var first = new FurnitureDBServer { AccountServerId = account.ServerId, CafeDBId = cafe.CafeDBId, UniqueId = furnitureId, StackCount = 1, Location = FurnitureLocation.Floor, ItemDeploySequence = 20, PositionX = 2, PositionY = 3, Rotation = 90 };
        var extra = new FurnitureDBServer { AccountServerId = account.ServerId, CafeDBId = cafe.CafeDBId, UniqueId = furnitureId, StackCount = 1, Location = FurnitureLocation.Floor, ItemDeploySequence = 21, PositionX = 5 };
        db.Furnitures.AddRange(first, extra);
        db.SaveChanges();

        var handler = LayoutHandler(account);
        await handler.UpdatePresetFurniture(db, new CafeUpdatePresetFurnitureRequest { SlotId = 0, CafeDBId = cafe.CafeDBId }, new CafeUpdatePresetFurnitureResponse());
        await handler.RenamePreset(db, new CafeRenamePresetRequest { SlotId = 0, PresetType = CafePresetType.Preset, PresetName = "Study Room" }, new CafeRenamePresetResponse());
        first.PositionX = 7;
        first.PositionY = 8;
        first.Rotation = 180;
        db.Furnitures.Remove(extra);
        db.SaveChanges();
        db.ChangeTracker.Clear();

        var list = await handler.ListPreset(db, new CafeListPresetRequest(), new CafeListPresetResponse());
        Assert.Equal("Study Room", list.CafePresetDBs![0].PresetName);
        Assert.False(list.CafePresetDBs[0].IsEmpty);
        var detail = new CafePresetDetailRequest { SlotId = 0, PresetType = CafePresetType.Preset };
        Assert.Equal(2, (await handler.PresetDetail(db, detail, new CafePresetDetailResponse())).DeployCountByFurnitureId![furnitureId]);

        var apply = new CafeApplyPresetRequest { SlotId = 0, PresetType = CafePresetType.Preset, CafeDBId = cafe.CafeDBId };
        var applied = await handler.ApplyPreset(db, apply, new CafeApplyPresetResponse());
        var piece = Assert.Single(applied.FurnitureDBs!, x => x.UniqueId == furnitureId);
        Assert.Equal((2f, 3f, 90f), (piece.PositionX, piece.PositionY, piece.Rotation));
        Assert.Equal(2, (await handler.PresetDetail(db, detail, new CafePresetDetailResponse())).DeployCountByFurnitureId![furnitureId]);

        await handler.ClearPreset(db, new CafeClearPresetRequest { SlotId = 0, PresetType = CafePresetType.Preset }, new CafeClearPresetResponse());
        db.ChangeTracker.Clear();
        var cleared = (await handler.ListPreset(db, new CafeListPresetRequest(), new CafeListPresetResponse())).CafePresetDBs![0];
        Assert.True(cleared.IsEmpty);
        Assert.Null(cleared.PresetName);
        Assert.Equal(WebAPIErrorCode.CafePresetIsEmpty, (await Assert.ThrowsAsync<WebAPIException>(() => handler.ApplyPreset(db, apply, new CafeApplyPresetResponse()))).ErrorCode);
        Assert.Equal(2f, db.Furnitures.Single(x => x.UniqueId == furnitureId).PositionX);
    }

    [Fact]
    public async Task OwnLayoutsCannotSnapshotAnotherAccountsCafeOrCopycatSlot()
    {
        using var db = NewContext();
        var account = NewAccount(db);
        var cafe = NewCafe(db, NewAccount(db, 2));
        var handler = LayoutHandler(account);
        var save = new CafeUpdatePresetFurnitureRequest { SlotId = 0, CafeDBId = cafe.CafeDBId };
        Assert.Equal(WebAPIErrorCode.CafeNotFound, (await Assert.ThrowsAsync<WebAPIException>(() => handler.UpdatePresetFurniture(db, save, new CafeUpdatePresetFurnitureResponse()))).ErrorCode);
        var copy = new CafeUpdateCopyPresetFurnitureRequest { SlotId = 0, TargetAccountId = cafe.AccountId, TargetCafeDBId = cafe.CafeDBId };
        Assert.Equal(WebAPIErrorCode.CafeUpdatePresetFurnitureFail, (await Assert.ThrowsAsync<WebAPIException>(() => handler.UpdateCopyPresetFurniture(db, copy, new CafeUpdateCopyPresetFurnitureResponse()))).ErrorCode);
        Assert.Empty(db.CafeLayouts);
    }

    private static CafeHandler LayoutHandler(AccountDBServer account) =>
        new(null!, new FixedSessionService(account), Excels, Mapper, Manager(), new MissionService(Excels, Mapper));

    private class FixedSessionService(AccountDBServer account) : ISessionKeyService
    {
        public Task<AccountDBServer> GetAuthenticatedUser(SchaleDataContext context, SessionKey? sessionKey) => Task.FromResult(account);
        public Task<SessionKey?> GenerateSession(long publisherAccountId, string? customToken = null) => throw new NotSupportedException();
        public bool ValidateRequest(RequestPacket request) => true;
        public void RevokeSession(long userId) { }
        public int PurgeExpiredSessions(TimeSpan maxInactivity) => 0;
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

    private static CafeManager Manager() =>
        new(Excels, new ParcelHandler(Excels, Mapper), new ConsumeHandler(Excels, Mapper), Mapper);

    private static CafeDBServer NewCafe(SchaleDataContext db, AccountDBServer account, long cafeId = 1)
    {
        var cafe = new CafeDBServer(account, cafeId);
        db.AddCafes(account.ServerId, cafe);
        db.SaveChanges();
        return cafe;
    }

    private static SchaleDataContext NewContext()
    {
        var path = Path.Combine(Path.GetTempPath(), $"shittim-cafepresettest-{Guid.NewGuid():N}.sqlite3");
        var context = new SchaleDataContext(
            new DbContextOptionsBuilder<SchaleDataContext>().UseSqlite($"Data Source={path}").Options);

        context.Database.EnsureCreated();
        return context;
    }

    private static AccountDBServer NewAccount(SchaleDataContext db, long serverId = 1)
    {
        var account = new AccountDBServer { ServerId = serverId, Nickname = $"Sensei{serverId}" };
        db.Accounts.Add(account);
        db.Currencies.Add(new AccountCurrencyDBServer(serverId));
        db.SaveChanges();
        return account;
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
