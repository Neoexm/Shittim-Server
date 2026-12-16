using BlueArchiveAPI.Services;
using Schale.Data;
using Schale.MX.NetworkProtocol;
using Shittim_Server.Core;
using Shittim_Server.Services;

namespace Shittim_Server.Core.NetworkProtocol.Handlers;

public class DailyRecordHandler : ProtocolHandlerBase
{
    private readonly ISessionKeyService _sessionService;
    private readonly SeasonRecordService _seasonRecords;
    private readonly StreakRecordService _streakRecords;

    public DailyRecordHandler(
        IProtocolHandlerRegistry registry,
        ISessionKeyService sessionService,
        SeasonRecordService seasonRecords,
        StreakRecordService streakRecords) : base(registry)
    {
        _sessionService = sessionService;
        _seasonRecords = seasonRecords;
        _streakRecords = streakRecords;
    }

    [ProtocolHandler(Protocol.DailyRecord_Reward)]
    public async Task<DailyRecordRewardResponse> Reward(
        SchaleDataContext db,
        DailyRecordRewardRequest request,
        DailyRecordRewardResponse response)
    {
        // Daily record books ride on cash product purchases, which never happen here; official omits DailyRecordDBs from Account_Auth so the client never has a record to claim against.
        await _sessionService.GetAuthenticatedUser(db, request.SessionKey);
        return response;
    }

    [ProtocolHandler(Protocol.DailyRecord_ClaimStreakReward)]
    public async Task<DailyRecordClaimStreakRewardResponse> ClaimStreakReward(SchaleDataContext db, DailyRecordClaimStreakRewardRequest request, DailyRecordClaimStreakRewardResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);
        (response.StreakRecordDB, response.ParcelResultDB) = await _streakRecords.Claim(db, account, request.StreakRecordId);
        return response;
    }

    [ProtocolHandler(Protocol.DailyRecord_RestoreStreakAttendance)]
    public async Task<DailyRecordRestoreStreakAttendanceResponse> RestoreStreakAttendance(SchaleDataContext db, DailyRecordRestoreStreakAttendanceRequest request, DailyRecordRestoreStreakAttendanceResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);
        (response.StreakRecordDB, response.ParcelResultDB) = await _streakRecords.Restore(db, account, request.StreakRecordId);
        return response;
    }

    [ProtocolHandler(Protocol.DailyRecord_ClaimSeasonReward)]
    public async Task<DailyRecordClaimSeasonRewardResponse> ClaimSeasonReward(SchaleDataContext db, DailyRecordClaimSeasonRewardRequest request, DailyRecordClaimSeasonRewardResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);
        (response.SeasonRecordDB, response.ParcelResultDB) = await _seasonRecords.Claim(db, account, request.SeasonRecordId);
        return response;
    }

    [ProtocolHandler(Protocol.DailyRecord_SupplementSeasonAttendance)]
    public async Task<DailyRecordSupplementSeasonAttendanceResponse> SupplementSeasonAttendance(SchaleDataContext db, DailyRecordSupplementSeasonAttendanceRequest request, DailyRecordSupplementSeasonAttendanceResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);
        (response.SeasonRecordDB, response.ParcelResultDB) = await _seasonRecords.Supplement(db, account, request.SeasonRecordId, request.SupplementDays);
        return response;
    }
}
