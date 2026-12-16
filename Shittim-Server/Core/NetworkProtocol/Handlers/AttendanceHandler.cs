using BlueArchiveAPI.Services;
using Schale.Data;
using Schale.MX.Data;
using Schale.MX.GameLogic.DBModel;
using Schale.MX.NetworkProtocol;
using Shittim_Server.Core;
using Shittim_Server.Services;

namespace Shittim_Server.Core.NetworkProtocol.Handlers;

public class AttendanceHandler : ProtocolHandlerBase
{
    private readonly ISessionKeyService _sessionService;
    private readonly AttendanceService _attendanceService;

    public AttendanceHandler(
        IProtocolHandlerRegistry registry,
        ISessionKeyService sessionService,
        AttendanceService attendanceService) : base(registry)
    {
        _sessionService = sessionService;
        _attendanceService = attendanceService;
    }

    // Official's claim (both captured exchanges): the request names the book and day in DayByBookUniqueId {"<bookId>": day};
    // the response repeats just the claimed book's definition + that book's updated history, carries NO ParcelResultDB (the reward goes out as mail),
    // and reads ServerNotification 12 - the mailbox baseline plus NewMailArrived from the delivery itself.
    [ProtocolHandler(Protocol.Attendance_Reward)]
    public async Task<AttendanceRewardResponse> Reward(
        SchaleDataContext db,
        AttendanceRewardRequest request,
        AttendanceRewardResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);

        var books = new List<AttendanceBookReward>();
        var histories = new List<AttendanceHistoryDB>();

        // Officially one book per request; accept several defensively.
        foreach (var (bookUniqueId, day) in request.DayByBookUniqueId ?? [])
        {
            var (book, history, delivered) = await _attendanceService.Claim(db, account, bookUniqueId, day);
            books.Add(book);
            histories.Add(history);
            if (delivered)
                response.ServerNotification |= ServerNotificationFlag.NewMailArrived;
        }

        if (books.Count == 0)
            throw new WebAPIException(WebAPIErrorCode.AttendanceInvalid, "No attendance book named in the request");

        response.AttendanceBookRewards = books;
        response.AttendanceHistoryDBs = histories;
        return response;
    }

    // 9000/9001 predate the book flow; the retail client reads its books from Account_Auth and claims through Attendance_Reward, so neither of these ever leaves it.
    [ProtocolHandler(Protocol.Attendance_List)]
    public async Task<AttendanceListResponse> List(
        SchaleDataContext db,
        AttendanceListRequest request,
        AttendanceListResponse response)
    {
        await _sessionService.GetAuthenticatedUser(db, request.SessionKey);
        return response;
    }

    [ProtocolHandler(Protocol.Attendance_Check)]
    public async Task<AttendanceCheckResponse> Check(
        SchaleDataContext db,
        AttendanceCheckRequest request,
        AttendanceCheckResponse response)
    {
        await _sessionService.GetAuthenticatedUser(db, request.SessionKey);
        return response;
    }
}
