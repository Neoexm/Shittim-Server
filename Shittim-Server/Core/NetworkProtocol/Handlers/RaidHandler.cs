using AutoMapper;
using BlueArchiveAPI.Services;
using Schale.Data;
using Schale.Data.GameModel;
using Schale.Data.ModelMapping;
using Schale.FlatData;
using Schale.MX.GameLogic.DBModel;
using Schale.MX.NetworkProtocol;

namespace Shittim_Server.Core.NetworkProtocol.Handlers;

public class RaidHandler : ProtocolHandlerBase
{
    private readonly ISessionKeyService _sessionService;
    private readonly ExcelTableService _excelService;
    private readonly IMapper _mapper;

    public RaidHandler(IProtocolHandlerRegistry registry, ISessionKeyService sessionService, ExcelTableService excelService, IMapper mapper) : base(registry)
    {
        _sessionService = sessionService;
        _excelService = excelService;
        _mapper = mapper;
    }

    [ProtocolHandler(Protocol.Raid_Login)]
    public async Task<RaidLoginResponse> Login(SchaleDataContext db, RaidLoginRequest request, RaidLoginResponse response)
    {
        await _sessionService.GetAuthenticatedUser(db, request.SessionKey);
        response.SeasonType = RaidSeasonType.Close;
        return response;
    }

    [ProtocolHandler(Protocol.Raid_Lobby)]
    public async Task<RaidLobbyResponse> Lobby(SchaleDataContext db, RaidLobbyRequest request, RaidLobbyResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);
        var seasons = _excelService.GetTable<RaidSeasonManageExcelT>();
        var season = seasons.FirstOrDefault(x => x.SeasonId == account.ContentInfo.RaidDataInfo.SeasonId) ?? seasons.FirstOrDefault();
        if (season == null)
            throw new WebAPIException(WebAPIErrorCode.RaidSeasonNotOpen);

        response.SeasonType = RaidSeasonType.Close;
        response.RaidLobbyInfoDB = new SingleRaidLobbyInfoDB
        {
            SeasonId = season.SeasonId,
            NextSeasonStartDate = new DateTime(2099, 12, 31),
            ReceiveRewardIds = [],
            ReceiveLimitedRewardIds = []
        };
        response.AccountCurrencyDB = db.GetAccountCurrencies(account.ServerId).FirstMapTo(_mapper);
        return response;
    }

    [ProtocolHandler(Protocol.Raid_SeasonInfo)]
    public async Task<RaidSeasonInfoResponse> SeasonInfo(SchaleDataContext db, RaidSeasonInfoRequest request, RaidSeasonInfoResponse response)
    {
        await _sessionService.GetAuthenticatedUser(db, request.SessionKey);
        return response;
    }

    [ProtocolHandler(Protocol.Raid_List)]
    [ProtocolHandler(Protocol.Raid_CompleteList)]
    [ProtocolHandler(Protocol.Raid_Detail)]
    [ProtocolHandler(Protocol.Raid_Search)]
    [ProtocolHandler(Protocol.Raid_CreateBattle)]
    [ProtocolHandler(Protocol.Raid_EnterBattle)]
    [ProtocolHandler(Protocol.Raid_BattleUpdate)]
    [ProtocolHandler(Protocol.Raid_EndBattle)]
    [ProtocolHandler(Protocol.Raid_Reward)]
    [ProtocolHandler(Protocol.Raid_RewardAll)]
    [ProtocolHandler(Protocol.Raid_Revive)]
    [ProtocolHandler(Protocol.Raid_Share)]
    [ProtocolHandler(Protocol.Raid_SeasonReward)]
    [ProtocolHandler(Protocol.Raid_GiveUp)]
    [ProtocolHandler(Protocol.Raid_OpponentList)]
    [ProtocolHandler(Protocol.Raid_RankingReward)]
    [ProtocolHandler(Protocol.Raid_Sweep)]
    [ProtocolHandler(Protocol.Raid_GetBestTeam)]
    [ProtocolHandler(Protocol.Raid_RankingIndex)]
    public async Task<ResponsePacket> RejectClosedRaid(SchaleDataContext db, RequestPacket request, ResponsePacket response)
    {
        await _sessionService.GetAuthenticatedUser(db, request.SessionKey);
        throw new WebAPIException(WebAPIErrorCode.RaidSeasonNotOpen);
    }

    [ProtocolHandler(Protocol.WorldRaid_Lobby)]
    [ProtocolHandler(Protocol.WorldRaid_BossList)]
    [ProtocolHandler(Protocol.WorldRaid_EnterBattle)]
    [ProtocolHandler(Protocol.WorldRaid_BattleResult)]
    [ProtocolHandler(Protocol.WorldRaid_ReceiveReward)]
    [ProtocolHandler(Protocol.WorldRaid_UpdateCarrierSkill)]
    public async Task<ResponsePacket> RejectClosedWorldRaid(SchaleDataContext db, RequestPacket request, ResponsePacket response)
    {
        await _sessionService.GetAuthenticatedUser(db, request.SessionKey);
        throw new WebAPIException(WebAPIErrorCode.WorldRaidSeasonNotOpen);
    }
}
