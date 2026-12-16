using AutoMapper;
using Microsoft.EntityFrameworkCore;
using BlueArchiveAPI.Configuration;
using BlueArchiveAPI.Services;
using Schale.Data;
using Schale.Data.GameModel;
using Schale.Data.ModelMapping;
using Schale.MX.GameLogic.DBModel;
using Schale.MX.NetworkProtocol;
using Schale.MX.GameLogic.Parcel;
using Schale.FlatData;
using Shittim_Server.Core;
using Shittim_Server.GameClient;
using Shittim_Server.Services;

namespace Shittim_Server.Core.NetworkProtocol.Handlers;

public class CafeHandler : ProtocolHandlerBase
{
    private readonly ISessionKeyService _sessionService;
    private readonly ExcelTableService _excelService;
    private readonly IMapper _mapper;
    private readonly CafeManager _cafeManager;
    private readonly MissionService _missionService;

    public CafeHandler(
        IProtocolHandlerRegistry registry,
        ISessionKeyService sessionService,
        ExcelTableService excelService,
        IMapper mapper,
        CafeManager cafeManager,
        MissionService missionService) : base(registry)
    {
        _sessionService = sessionService;
        _excelService = excelService;
        _mapper = mapper;
        _cafeManager = cafeManager;
        _missionService = missionService;
    }

    [ProtocolHandler(Protocol.Cafe_Get)]
    public async Task<CafeGetInfoResponse> Get(
        SchaleDataContext db,
        CafeGetInfoRequest request,
        CafeGetInfoResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);

        var cafes = db.GetAccountCafes(account.ServerId).ToList();
        await _cafeManager.RefreshVisitors(db, account, cafes);
        var furnitures = db.GetAccountFurnitures(account.ServerId).ToList();

        if (Config.Instance.ServerConfiguration.KoyukiIncident)
        {
            var accountCharacters = db.GetAccountCharacters(account.ServerId).ToList();
            cafes.ForEach(x => x.CafeVisitCharacterDBs = CafeService.CreateKoyukiVisitors(accountCharacters));
        }

        response.CafeDBs = cafes.ToMapList(_mapper);
        response.FurnitureDBs = furnitures.ToMapList(_mapper);

        return response;
    }

    [ProtocolHandler(Protocol.Cafe_Travel)]
    public async Task<CafeTravelResponse> Travel(
        SchaleDataContext db,
        CafeTravelRequest request,
        CafeTravelResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);
        var target = request.TargetAccountId.GetValueOrDefault();
        if (target == account.ServerId)
            throw new WebAPIException(WebAPIErrorCode.CafeCannotTravelToOwnCafe);

        var owner = await GuestCafeOwner(db, account.ServerId, target);
        if (owner == null || owner.ServerId == request.CurrentVisitingAccountId)
            throw new WebAPIException(target == 0 ? WebAPIErrorCode.CafeNoPlaceToTravel : WebAPIErrorCode.CafeCannotTravel);

        var cafes = await db.GetAccountCafes(owner.ServerId).AsNoTracking().OrderBy(x => x.CafeId).ToListAsync();
        if (cafes.Count == 0)
            throw new WebAPIException(target == 0 ? WebAPIErrorCode.CafeNoPlaceToTravel : WebAPIErrorCode.CafeCannotTravel_CafeLock);

        var cafeIds = cafes.Select(x => x.CafeDBId).ToArray();
        var pieces = await db.GetAccountFurnitures(owner.ServerId).AsNoTracking()
            .Where(x => cafeIds.Contains(x.CafeDBId) && x.Location > FurnitureLocation.Inventory && x.ItemDeploySequence != 0)
            .OrderBy(x => x.ItemDeploySequence).ToListAsync();
        var furnitureByCafe = pieces.ToLookup(x => x.CafeDBId);
        response.CafeDBs = cafes.Select(cafe => new CafeDB
        {
            CafeDBId = cafe.CafeDBId,
            CafeId = cafe.CafeId,
            AccountId = owner.ServerId,
            CafeRank = cafe.CafeRank,
            LastUpdate = cafe.LastUpdate,
            CafeVisitCharacterDBs = cafe.CafeVisitCharacterDBs.ToDictionary(x => x.Key, x => new CafeDB.CafeCharacterDB
            {
                ServerId = x.Value.ServerId,
                UniqueId = x.Value.UniqueId
            }),
            FurnitureDBs = furnitureByCafe[cafe.CafeDBId].ToList().ToMapList(_mapper),
            ProductionDB = new CafeProductionDB
            {
                CafeDBId = cafe.CafeDBId,
                ComfortValue = cafe.ProductionDB?.ComfortValue ?? 0,
                ProductionParcelInfos = []
            }
        }).ToList();

        var represent = await db.GetAccountCharacters(owner.ServerId).Where(x => x.ServerId == owner.RepresentCharacterServerId)
            .Select(x => x.UniqueId).FirstOrDefaultAsync();
        response.FriendDB = new FriendDB
        {
            AccountId = owner.ServerId,
            Nickname = owner.Nickname,
            Level = owner.Level,
            LastConnectTime = owner.LastConnectTime,
            RepresentCharacterUniqueId = represent != 0 ? represent : owner.RepresentCharacterServerId,
            ComfortValue = response.CafeDBs[0].ProductionDB!.ComfortValue,
            AttachmentDB = AttachmentHandler.GetAttachment(db, owner)
        };
        response.AllowCopy = CanCopyGuestCafe(owner);
        return response;
    }

    [ProtocolHandler(Protocol.Cafe_Ack)]
    public async Task<CafeAckResponse> Ack(
        SchaleDataContext db,
        CafeAckRequest request,
        CafeAckResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);

        var cafe = await _cafeManager.CafeAck(db, account, request.CafeDBId);
        response.CafeDB = cafe.ToMap(_mapper);

        return response;
    }

    [ProtocolHandler(Protocol.Cafe_Open)]
    public async Task<CafeOpenResponse> Open(
        SchaleDataContext db,
        CafeOpenRequest request,
        CafeOpenResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);

        response.OpenedCafeDB = db.Cafes.GetCafeById(account.ServerId, request.CafeId).ToMap(_mapper);
        response.FurnitureDBs = db.GetAccountFurnitures(account.ServerId).ToMapList(_mapper);

        return response;
    }

    [ProtocolHandler(Protocol.Cafe_RankUp)]
    public async Task<CafeRankUpResponse> RankUp(
        SchaleDataContext db,
        CafeRankUpRequest request,
        CafeRankUpResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);

        return response;
    }

    [ProtocolHandler(Protocol.Cafe_Deploy)]
    public async Task<CafeDeployFurnitureResponse> Deploy(
        SchaleDataContext db,
        CafeDeployFurnitureRequest request,
        CafeDeployFurnitureResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);

        var (cafeDb, placedFurniture, inventoryFurniture) = await _cafeManager.CafeDeployFurniture(db, account, request);

        response.CafeDB = cafeDb.ToMap(_mapper);
        response.NewFurnitureServerId = placedFurniture.ServerId;
        response.ChangedFurnitureDBs = [placedFurniture.ToMap(_mapper), inventoryFurniture.ToMap(_mapper)];

        return response;
    }

    [ProtocolHandler(Protocol.Cafe_Relocate)]
    public async Task<CafeRelocateFurnitureResponse> Relocate(
        SchaleDataContext db,
        CafeRelocateFurnitureRequest request,
        CafeRelocateFurnitureResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);

        var (cafeDb, furniture) = await _cafeManager.CafeRelocateFurniture(db, account, request);

        response.CafeDB = cafeDb.ToMap(_mapper);
        response.RelocatedFurnitureDB = furniture.ToMap(_mapper);

        return response;
    }

    [ProtocolHandler(Protocol.Cafe_Remove)]
    public async Task<CafeRemoveFurnitureResponse> Remove(
        SchaleDataContext db,
        CafeRemoveFurnitureRequest request,
        CafeRemoveFurnitureResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);

        var (cafeDb, removedFurniture) = await _cafeManager.CafeRemoveFurniture(db, account, request);

        response.CafeDB = cafeDb.ToMap(_mapper);
        response.FurnitureDBs = removedFurniture.ToMapList(_mapper);

        return response;
    }

    [ProtocolHandler(Protocol.Cafe_RemoveAll)]
    public async Task<CafeRemoveAllFurnitureResponse> RemoveAll(
        SchaleDataContext db,
        CafeRemoveAllFurnitureRequest request,
        CafeRemoveAllFurnitureResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);

        var (cafeDb, allFurnitures) = await _cafeManager.CafeRemoveAllFurniture(db, account, request);

        response.CafeDB = cafeDb.ToMap(_mapper);
        response.FurnitureDBs = allFurnitures.ToMapList(_mapper);

        return response;
    }

    [ProtocolHandler(Protocol.Cafe_SummonCharacter)]
    public async Task<CafeSummonCharacterResponse> SummonCharacter(
        SchaleDataContext db,
        CafeSummonCharacterRequest request,
        CafeSummonCharacterResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);

        var cafeDb = await _cafeManager.CafeSummonCharacter(db, account, request);

        response.MissionProgressDBs = _missionService.UpdateMissionProgress(
            db,
            account,
            MissionCompleteConditionType.Reset_CharacterInviteCount,
            1);

        response.CafeDB = cafeDb.ToMap(_mapper);
        response.CafeDBs = db.GetAccountCafes(account.ServerId).ToMapList(_mapper);

        return response;
    }

    [ProtocolHandler(Protocol.Cafe_SummonCharacterTicketUse)]
    public async Task<CafeSummonCharacterTicketUseResponse> SummonCharacterTicketUse(
        SchaleDataContext db,
        CafeSummonCharacterTicketUseRequest request,
        CafeSummonCharacterTicketUseResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);

        var (cafeDb, cafeDbs, parcelResultDb) = await _cafeManager.CafeSummonCharacterTicketUse(db, account, request);

        response.CafeDB = cafeDb.ToMap(_mapper);
        response.CafeDBs = cafeDbs.ToMapList(_mapper);
        response.ParcelResultDB = parcelResultDb;

        return response;
    }

    [ProtocolHandler(Protocol.Cafe_Interact)]
    public async Task<CafeInteractWithCharacterResponse> Interact(
        SchaleDataContext db,
        CafeInteractWithCharacterRequest request,
        CafeInteractWithCharacterResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);

        var (cafeDb, character, parcelResult) = await _cafeManager.CafeInteractWithCharacter(db, account, request);

        response.CafeDB = cafeDb.ToMap(_mapper);
        response.CharacterDB = character;
        response.ParcelResultDB = parcelResult;

        var updatedMissions = _missionService.UpdateMissionProgress(
            db, account, MissionCompleteConditionType.Reset_CafeInteractionCount);
        if (updatedMissions.Count > 0)
            response.MissionProgressDBs = updatedMissions;

        return response;
    }

    [ProtocolHandler(Protocol.Cafe_GiveGift)]
    public async Task<CafeGiveGiftResponse> GiveGift(
        SchaleDataContext db,
        CafeGiveGiftRequest request,
        CafeGiveGiftResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);

        var (consumeResult, parcelResultList) = await _cafeManager.CafeGiveGift(db, account, request);

        response.ConsumeResultDB = consumeResult;
        response.ParcelResultDB = parcelResultList;

        return response;
    }

    [ProtocolHandler(Protocol.Cafe_ReceiveCurrency)]
    public async Task<CafeReceiveCurrencyResponse> ReceiveCurrency(
        SchaleDataContext db,
        CafeReceiveCurrencyRequest request,
        CafeReceiveCurrencyResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);

        var (cafeDb, cafeDbs, parcelResultDb) = await _cafeManager.CafeReceiveCurrency(db, account, request.CafeDBId);

        response.CafeDB = cafeDb.ToMap(_mapper);
        response.CafeDBs = cafeDbs.ToMapList(_mapper);
        response.ParcelResultDB = parcelResultDb;

        var acquiredGold = parcelResultDb.DisplaySequence
            .Where(x => x.Key.Type == ParcelType.Currency && x.Key.Id == (long)CurrencyTypes.Gold)
            .Sum(x => x.Amount);

        var missionProgresses = acquiredGold > 0
            ? _missionService.UpdateMissionProgress(
                db,
                account,
                MissionCompleteConditionType.Achieve_GetGold,
                acquiredGold)
            : [];

        if (missionProgresses.Count > 0)
            response.MissionProgressDBs = missionProgresses;

        response.ServerNotification = (account.UnReadMailCount.GetValueOrDefault() > 0)
            ? ServerNotificationFlag.HasUnreadMail
            : ServerNotificationFlag.None;

        await db.SaveChangesAsync();

        return response;
    }

    [ProtocolHandler(Protocol.Cafe_ListPreset)]
    public async Task<CafeListPresetResponse> ListPreset(
        SchaleDataContext db,
        CafeListPresetRequest request,
        CafeListPresetResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);
        var layouts = await db.CafeLayouts.Where(x => x.AccountServerId == account.ServerId).ToDictionaryAsync(x => x.SlotId);
        var constants = _excelService.GetTable<ConstCommonExcelT>().First();
        var ownSlots = Enumerable.Range(0, constants.CafePresetSlotCount);
        var copySlots = Enumerable.Range(0, constants.CafeCopyPresetSlotCount);
        foreach (var key in ownSlots.Concat(copySlots.Select(slot => PresetSlotKey(CafePresetType.CopyPreset, slot))))
        {
            if (layouts.ContainsKey(key))
                continue;

            var layout = new CafeLayoutDBServer { AccountServerId = account.ServerId, SlotId = key };
            db.CafeLayouts.Add(layout);
            layouts.Add(key, layout);
        }
        await db.SaveChangesAsync();

        response.CafePresetDBs = ownSlots.Select(slot => ToPreset(CafePresetType.Preset, slot)).ToList();
        response.CafeCopyPresetDBs = copySlots.Select(slot => ToPreset(CafePresetType.CopyPreset, slot)).ToList();
        return response;

        CafePresetDB ToPreset(CafePresetType type, int slot)
        {
            var layout = layouts[PresetSlotKey(type, slot)];
            return new CafePresetDB
            {
                ServerId = layout.ServerId,
                SlotId = slot,
                PresetName = layout.PresetName,
                IsEmpty = layout.Furniture.Count == 0
            };
        }
    }

    [ProtocolHandler(Protocol.Cafe_ApplyPreset)]
    public async Task<CafeApplyPresetResponse> ApplyPreset(
        SchaleDataContext db,
        CafeApplyPresetRequest request,
        CafeApplyPresetResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);
        var layout = await OwnLayout(db, account.ServerId, request.PresetType, request.SlotId);
        if (layout.Furniture.Count == 0)
            throw new WebAPIException(WebAPIErrorCode.CafePresetIsEmpty);

        var (cafes, furniture) = await _cafeManager.ApplyCafeLayout(db, account, request.CafeDBId, request.UseOtherCafeFurniture, layout.Furniture);
        response.CafeDBs = cafes.ToMapList(_mapper);
        response.FurnitureDBs = furniture.ToMapList(_mapper);

        return response;
    }

    [ProtocolHandler(Protocol.Cafe_ApplyTemplate)]
    public async Task<CafeApplyTemplateResponse> ApplyTemplate(
        SchaleDataContext db,
        CafeApplyTemplateRequest request,
        CafeApplyTemplateResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);

        var (cafeDb, allFurnitures) = await _cafeManager.CafeApplyTemplate(db, account, request);

        response.CafeDBs = cafeDb.ToMapList(_mapper);
        response.FurnitureDBs = allFurnitures.ToMapList(_mapper);

        return response;
    }

    [ProtocolHandler(Protocol.Cafe_RenamePreset)]
    public async Task<CafeRenamePresetResponse> RenamePreset(
        SchaleDataContext db,
        CafeRenamePresetRequest request,
        CafeRenamePresetResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);
        var maxLength = _excelService.GetTable<ConstCommonExcelT>().First().CafePresetEditNameLength;
        if (string.IsNullOrWhiteSpace(request.PresetName) || request.PresetName.Length > maxLength)
            throw new WebAPIException(WebAPIErrorCode.CafeRenamePresetFail);

        var layout = await OwnLayout(db, account.ServerId, request.PresetType, request.SlotId);
        layout.PresetName = request.PresetName;
        await db.SaveChangesAsync();

        return response;
    }

    [ProtocolHandler(Protocol.Cafe_ClearPreset)]
    public async Task<CafeClearPresetResponse> ClearPreset(
        SchaleDataContext db,
        CafeClearPresetRequest request,
        CafeClearPresetResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);
        var layout = await OwnLayout(db, account.ServerId, request.PresetType, request.SlotId);
        layout.PresetName = null;
        layout.Furniture = [];
        await db.SaveChangesAsync();

        return response;
    }

    [ProtocolHandler(Protocol.Cafe_TrophyHistory)]
    public async Task<CafeTrophyHistoryResponse> TrophyHistory(
        SchaleDataContext db,
        CafeTrophyHistoryRequest request,
        CafeTrophyHistoryResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);

        return response;
    }

    [ProtocolHandler(Protocol.Cafe_UpdatePresetFurniture)]
    public async Task<CafeUpdatePresetFurnitureResponse> UpdatePresetFurniture(
        SchaleDataContext db,
        CafeUpdatePresetFurnitureRequest request,
        CafeUpdatePresetFurnitureResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);
        if (!await db.GetAccountCafes(account.ServerId).AnyAsync(x => x.CafeDBId == request.CafeDBId))
            throw new WebAPIException(WebAPIErrorCode.CafeNotFound);

        var furniture = await ReadLayout(db, account.ServerId, request.CafeDBId);
        if (furniture.Count == 0)
            throw new WebAPIException(WebAPIErrorCode.CafeUpdatePresetFurnitureFail);

        var layout = await OwnLayout(db, account.ServerId, CafePresetType.Preset, request.SlotId);
        layout.Furniture = furniture;
        await db.SaveChangesAsync();

        return response;
    }

    [ProtocolHandler(Protocol.Cafe_PresetDetail)]
    public async Task<CafePresetDetailResponse> PresetDetail(
        SchaleDataContext db,
        CafePresetDetailRequest request,
        CafePresetDetailResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);
        var layout = await OwnLayout(db, account.ServerId, request.PresetType, request.SlotId);
        response.DeployCountByFurnitureId = layout.Furniture.GroupBy(x => x.FurnitureId).ToDictionary(x => x.Key, x => x.LongCount());

        return response;
    }

    [ProtocolHandler(Protocol.Cafe_UpdateCopyPresetFurniture)]
    public async Task<CafeUpdateCopyPresetFurnitureResponse> UpdateCopyPresetFurniture(
        SchaleDataContext db,
        CafeUpdateCopyPresetFurnitureRequest request,
        CafeUpdateCopyPresetFurnitureResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);
        var owner = await GuestCafeOwner(db, account.ServerId, request.TargetAccountId);
        if (owner == null || request.TargetAccountId != owner.ServerId || !CanCopyGuestCafe(owner)
            || !await db.GetAccountCafes(owner.ServerId).AnyAsync(x => x.CafeDBId == request.TargetCafeDBId))
            throw new WebAPIException(WebAPIErrorCode.CafeUpdatePresetFurnitureFail);

        var furniture = await ReadLayout(db, owner.ServerId, request.TargetCafeDBId);
        if (furniture.Count == 0)
            throw new WebAPIException(WebAPIErrorCode.CafeUpdatePresetFurnitureFail);

        var layout = await OwnLayout(db, account.ServerId, CafePresetType.CopyPreset, request.SlotId);
        layout.Furniture = furniture;
        await db.SaveChangesAsync();
        return response;
    }

    private async Task<CafeLayoutDBServer> OwnLayout(SchaleDataContext db, long accountId, CafePresetType type, int slotId)
    {
        var constants = _excelService.GetTable<ConstCommonExcelT>().First();
        var count = type switch
        {
            CafePresetType.Preset => constants.CafePresetSlotCount,
            CafePresetType.CopyPreset => constants.CafeCopyPresetSlotCount,
            _ => 0
        };
        if (slotId < 0 || slotId >= count)
            throw new WebAPIException(WebAPIErrorCode.CafePresetNotFound);

        var key = PresetSlotKey(type, slotId);
        var layout = await db.CafeLayouts.SingleOrDefaultAsync(x => x.AccountServerId == accountId && x.SlotId == key);
        if (layout != null)
            return layout;

        layout = new CafeLayoutDBServer { AccountServerId = accountId, SlotId = key };
        db.CafeLayouts.Add(layout);
        return layout;
    }

    // own slots already occupy the non-negative keys in CafeLayouts.
    private static int PresetSlotKey(CafePresetType type, int slot) => type == CafePresetType.CopyPreset ? -1 - slot : slot;

    private static Task<List<CafeLayoutPlacement>> ReadLayout(SchaleDataContext db, long ownerId, long cafeId) =>
        db.Furnitures.GetCafeDeployedFurniture(ownerId, cafeId).Where(x => x.Location > FurnitureLocation.Inventory)
            .OrderBy(x => x.ItemDeploySequence).Select(x => new CafeLayoutPlacement
            {
                FurnitureId = x.UniqueId,
                Location = x.Location,
                PositionX = x.PositionX,
                PositionY = x.PositionY,
                Rotation = x.Rotation
            }).ToListAsync();

    private static async Task<AccountDBServer?> GuestCafeOwner(SchaleDataContext db, long requester, long target)
    {
        var id = SchaleAI.AccountId;
        if (id <= 0 || id == requester || (target != 0 && target != id))
            return null;

        return await db.Accounts.AsNoTracking().SingleOrDefaultAsync(x =>
            x.ServerId == id && x.DevId == SchaleAI.AccountDevId && x.State == AccountState.Normal);
    }

    private static bool CanCopyGuestCafe(AccountDBServer owner) =>
        owner.ContentInfo.Option.CafeAllowCopy is CafeAllowCopyPreset.All or CafeAllowCopyPreset.CircleAndFriend or CafeAllowCopyPreset.CircleOnly;
}
