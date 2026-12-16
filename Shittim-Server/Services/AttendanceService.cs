using BlueArchiveAPI.Services;
using Schale.Data;
using Schale.Data.GameModel;
using Schale.FlatData;
using Schale.MX.Core.Math;
using Schale.MX.Data;
using Schale.MX.GameLogic.DBModel;
using Schale.MX.GameLogic.Parcel;
using Schale.MX.NetworkProtocol;

namespace Shittim_Server.Services;

// Attendance books ("stamp cards"), built to the wire model reconstructed from the captures. Account_Auth carries AttendanceBookRewards as the full definitions of every open book with a claimable day left today, and [] once everything is claimed - the pre-claim login at 04:12 shows both books, later logins the same game day show none - while AttendanceHistoryDBs is always the account's full history.
// Attendance_Reward repeats just the claimed book's definition plus its updated history row and carries no ParcelResultDB, because the reward arrives as mail (Type 1, UniqueId = book id, sender UI_MAILBOX_POST_SENDER_ARONA, comment UI_MAILBOX_ATTENDANCE_REWARD_MESSAGE_NORMAL, expiry send+7d); hence ServerNotification 12 on the response and bit 4 consumed by the next Mail_Check.
// History rows on the wire carry only ServerId, AttendanceBookUniqueId and AttendedDay, plus Expired once a book is finished.
public class AttendanceService
{
    // From the recovered post-claim Mail_List of the truncating official capture.
    private const string MailSender = "UI_MAILBOX_POST_SENDER_ARONA";
    private const string MailComment = "UI_MAILBOX_ATTENDANCE_REWARD_MESSAGE_NORMAL";

    private readonly ExcelTableService _excelService;

    public AttendanceService(ExcelTableService excelService)
    {
        _excelService = excelService;
    }

    // Official only advertises books whose window is open, whose level gate the account passes, and whose TargetGroup matches the account's state - a Normal account never sees the Comeback/Newbie variants. Over-advertising desynchronises the client's claim loop into resubmitting already-claimed books (error 9000 on the wire).
    private List<AttendanceExcelT> OpenBooks(AccountDBServer account, DateTime now)
    {
        return _excelService.GetTable<AttendanceExcelT>()
            .Where(x => x.BookSize > 0 && TryParse(x.StartDate) is { } start && start <= now
                && TryParse(x.EndDate) is { } end && now < end
                && account.Level >= x.AccountLevelLimit
                && (x.TargetGroup == TargetGroup.WaitingSignIn || (int)x.TargetGroup == (int)account.State))
            .ToList();
    }

    public async Task<(List<AttendanceBookReward> Books, List<AttendanceHistoryDB> Histories)> Login(SchaleDataContext db, AccountDBServer account)
    {
        var now = account.GameSettings.ServerDateTime();
        var openBooks = OpenBooks(account, now);
        var books = _excelService.GetTable<AttendanceExcelT>();
        var histories = db.GetAccountAttendanceHistories(account.ServerId).ToList();
        var changed = false;

        foreach (var history in histories)
        {
            var excel = books.FirstOrDefault(x => x.Id == history.AttendanceBookUniqueId);
            if (excel != null && RollOver(excel, history, now, openBooks.Contains(excel)))
                changed = true;
        }

        if (changed)
            await db.SaveChangesAsync();

        var current = histories.GroupBy(x => x.AttendanceBookUniqueId)
            .ToDictionary(g => g.Key, g => LatestHistory(g)!);
        var claimable = openBooks
            .Where(x =>
            {
                var history = current.GetValueOrDefault(x.Id);
                return !ClaimedToday(history, now) && NextDay(x, history) > 0;
            })
            .Select(BuildBook)
            .ToList();
        return (claimable, current.Values.Select(ToWire).ToList());
    }

    private static AttendanceHistoryDBServer? LatestHistory(IEnumerable<AttendanceHistoryDBServer> histories)
    {
        return histories.OrderByDescending(x => x.AttendedDay is { Count: > 0 } days ? days.Values.Max() : x.LastAttendedDate)
            .ThenByDescending(x => x.ServerId)
            .FirstOrDefault();
    }

    private static bool RollOver(AttendanceExcelT excel, AttendanceHistoryDBServer history, DateTime now, bool open)
    {
        if (excel.BookSize <= 0 || LastDay(history) < excel.BookSize)
            return false;

        if (open && excel.Type == AttendanceType.Basic && !ClaimedToday(history, now))
        {
            history.LastAttendedDate = history.AttendedDay!.Values.Max();
            history.AttendedDay = new Dictionary<long, DateTime>();
            history.LastAttendedDay = 0;
            history.Expired = false;
            return true;
        }

        if (history.Expired)
            return false;

        history.Expired = true;
        return true;
    }

    // returns the claimed book's definition plus the updated history row - exactly what the official response carries.
    public async Task<(AttendanceBookReward Book, AttendanceHistoryDB History, bool Delivered)> Claim(
        SchaleDataContext db, AccountDBServer account, long bookUniqueId, long requestedDay)
    {
        var now = account.GameSettings.ServerDateTime();
        var excel = OpenBooks(account, now).FirstOrDefault(x => x.Id == bookUniqueId)
            ?? throw new WebAPIException(WebAPIErrorCode.AttendanceInvalid, $"Attendance book {bookUniqueId} is not open");

        var history = LatestHistory(db.GetAccountAttendanceHistories(account.ServerId)
            .Where(x => x.AttendanceBookUniqueId == bookUniqueId).ToList());
        var changed = history != null && RollOver(excel, history, now, true);
        var day = NextDay(excel, history);

        var stale = excel.Type == AttendanceType.Basic && requestedDay != day;
        if (history != null && (ClaimedToday(history, now) || day == 0 || stale))
        {
            if (changed)
                await db.SaveChangesAsync();
            return (BuildBook(excel), ToWire(history), false);
        }

        if (stale)
            throw new WebAPIException(WebAPIErrorCode.AttendanceInvalid, $"Day {requestedDay} is not claimable for attendance book {bookUniqueId}");

        if (history == null)
        {
            history = new AttendanceHistoryDBServer
            {
                AccountServerId = account.ServerId,
                AttendanceBookUniqueId = bookUniqueId,
            };
            db.AttendanceHistories.Add(history);
        }

        history.AttendedDay ??= new Dictionary<long, DateTime>();
        history.AttendedDay[day] = now;
        history.LastAttendedDay = day;
        history.LastAttendedDate = now;
        history.Expired = day == excel.BookSize;

        var rewards = DayRewards(excel).GetValueOrDefault(day) ?? [];

        // The reward is delivered as mail, never as an in-response parcel. Official's mail: Type = the book's MailType (1, Attendance), UniqueId = the book id, localisation keys as sender/comment, expiry exactly 7 days after send.
        db.Mails.Add(new MailDBServer
        {
            AccountServerId = account.ServerId,
            Type = excel.MailType,
            UniqueId = bookUniqueId,
            Sender = MailSender,
            Comment = MailComment,
            LocalizedSender = Enum.GetValues<Language>().ToDictionary(x => x, _ => MailSender),
            LocalizedComment = Enum.GetValues<Language>().ToDictionary(x => x, _ => MailComment),
            SendDate = now,
            ExpireDate = now.AddDays(7),
            ParcelInfos = rewards,
            RemainParcelInfos = null
        });

        await db.SaveChangesAsync();

        // Attendance mail (unlike clan mail) leaves the NewMailArrived bit pending for the next Mail_Check - off1's first Mail_Check after the claims reports 12, the second 8.
        MailNotificationService.MarkNewMail(account.ServerId);

        return (BuildBook(excel), ToWire(history), true);
    }

    // LastAttendedDay/LastAttendedDate stay server-side (official never emits them). Expired drops off the wire while false, like every other default.
    private static AttendanceHistoryDB ToWire(AttendanceHistoryDBServer history) => new()
    {
        ServerId = history.ServerId,
        AttendanceBookUniqueId = history.AttendanceBookUniqueId,
        AttendedDay = history.AttendedDay ?? [],
        Expired = history.Expired,
    };

    private static long NextDay(AttendanceExcelT excel, AttendanceHistoryDBServer? history)
    {
        var lastDay = LastDay(history);
        return history?.Expired == true || lastDay >= excel.BookSize ? 0 : lastDay + 1;
    }

    private static long LastDay(AttendanceHistoryDBServer? history) => history?.AttendedDay is { Count: > 0 } days ? days.Keys.Max() : 0;

    private static bool ClaimedToday(AttendanceHistoryDBServer? history, DateTime now)
    {
        if (history?.AttendedDay is not { Count: > 0 } days)
            return false;
        var reset = DailyResetTime(now);
        return days.Values.Any(x => x >= reset);
    }

    // The game day rolls over at 04:00, like everything else on this server.
    private static DateTime DailyResetTime(DateTime now)
    {
        var todaysReset = now.Date.AddHours(4);
        return now < todaysReset ? todaysReset.AddDays(-1) : todaysReset;
    }

    private AttendanceBookReward BuildBook(AttendanceExcelT excel)
    {
        var rewards = DayRewards(excel);
        var icons = _excelService.GetTable<AttendanceRewardExcelT>()
            .Where(x => x.AttendanceId == excel.Id)
            .ToDictionary(x => x.Day, x => x.RewardIcon ?? "");

        return new AttendanceBookReward
        {
            UniqueId = excel.Id,
            Type = excel.Type,
            // AccountType left at default: official never emits it on the wire.
            DisplayOrder = excel.DisplayOrder,
            AccountLevelLimit = excel.AccountLevelLimit,
            // no localisation key -> official emits '' rather than omitting the title.
            Title = excel.Title ?? "",
            TitleImagePath = excel.TitleImagePath ?? "",
            CountRule = excel.CountRule,
            CountReset = excel.CountReset,
            TargetGroup = (long)excel.TargetGroup,
            BookSize = excel.BookSize,
            StartDate = TryParse(excel.StartDate) ?? DateTime.MinValue,
            StartableEndDate = TryParse(excel.StartableEndDate) ?? DateTime.MaxValue,
            EndDate = TryParse(excel.EndDate) ?? DateTime.MaxValue,
            ExpiryDate = excel.ExpiryDate,
            MailType = excel.MailType,
            DailyRewardIcons = icons,
            DailyRewards = rewards,
        };
    }

    private Dictionary<long, List<ParcelInfo>> DayRewards(AttendanceExcelT excel)
    {
        return _excelService.GetTable<AttendanceRewardExcelT>()
            .Where(x => x.AttendanceId == excel.Id)
            .ToDictionary(
                x => x.Day,
                x => Enumerable.Range(0, x.RewardParcelType?.Count ?? 0)
                    .Select(i => new ParcelInfo
                    {
                        Key = new ParcelKeyPair { Type = x.RewardParcelType![i], Id = x.RewardId![i] },
                        Amount = x.RewardAmount![i],
                        // Official carries both at 1x on every attendance parcel.
                        Multiplier = BasisPoint.One,
                        Probability = BasisPoint.One
                    })
                    .ToList());
    }

    private static DateTime? TryParse(string? value) =>
        DateTime.TryParse(value, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None, out var parsed) ? parsed : null;
}
