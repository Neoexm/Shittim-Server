using System.Globalization;
using BlueArchiveAPI.Services;
using Schale.Data;
using Schale.Data.GameModel;
using Schale.FlatData;
using Schale.MX.GameLogic.DBModel;
using Schale.MX.GameLogic.Parcel;
using Schale.MX.NetworkProtocol;

namespace Shittim_Server.Services;

public class SeasonRecordService(ExcelTableService excels, ParcelHandler parcelHandler)
{
    private const long FieldSurveyId = 8001001;
    private const long ExpiringRecruitmentTicket = 90006808;

    public async Task<List<AttendanceSeasonRecordDB>?> Login(SchaleDataContext db, AccountDBServer account)
    {
        var survey = GetSurvey();
        var now = UtcNow(account);
        if (survey == null || now < survey.Starts)
            return null;

        var records = account.ContentInfo.SeasonRecords;
        var progress = records.GetValueOrDefault(FieldSurveyId);
        if (now < survey.Ends)
        {
            if (!Eligible(survey, account))
                return null;

            if (progress == null)
                records[FieldSurveyId] = progress = new SeasonRecordProgress();

            var day = AttendanceDay(now);
            if (day > progress.LastLoginDay)
            {
                progress.LastLoginDay = day;
                progress.CurrentDay = Math.Min(progress.CurrentDay + 1, AvailableDays(survey, now));
                await db.SaveChangesAsync();
            }

            return [ToWire(progress)];
        }

        if (progress == null || progress.ReceivedRewardDay >= progress.CurrentDay || now >= survey.Ends.AddDays(7))
            return null;

        var parcels = EarnedRewards(survey, progress);
        parcels.RemoveAll(x => x.Type == ParcelType.Item && x.Id == ExpiringRecruitmentTicket);
        progress.ReceivedRewardDay = progress.CurrentDay;
        if (parcels.Count > 0)
        {
            var comment = excels.GetTable<LocalizeExcelT>().FirstOrDefault(x => x.Key == 1873474259);
            var english = comment?.En ?? "This is an unclaimed item from the Kivotos Field Survey.";
            var sent = account.GameSettings.ServerDateTime();
            db.Mails.Add(new MailDBServer
            {
                AccountServerId = account.ServerId,
                Type = MailType.ExpirySeasonRecordItem,
                UniqueId = FieldSurveyId,
                Comment = english,
                LocalizedComment = new Dictionary<Language, string>
                {
                    [Language.En] = english,
                    [Language.Kr] = comment?.Kr ?? english,
                    [Language.Jp] = comment?.Jp ?? english,
                    [Language.Th] = comment?.Th ?? english,
                    [Language.Tw] = comment?.Tw ?? english
                },
                SendDate = sent,
                ExpireDate = sent.AddDays(7),
                ParcelInfos = parcels.Select(x => new ParcelInfo { Key = new ParcelKeyPair { Type = x.Type, Id = x.Id }, Amount = x.Amount }).ToList()
            });
        }

        await db.SaveChangesAsync();
        if (parcels.Count > 0)
            MailNotificationService.MarkNewMail(account.ServerId);
        return null;
    }

    public async Task<(AttendanceSeasonRecordDB Record, ParcelResultDB? Parcel)> Claim(SchaleDataContext db, AccountDBServer account, long seasonId)
    {
        var (survey, progress, _) = OpenRecord(account, seasonId);
        if (progress.ReceivedRewardDay >= progress.CurrentDay)
            return (ToWire(progress), null);

        var rewards = EarnedRewards(survey, progress);
        progress.ReceivedRewardDay = progress.CurrentDay;
        if (rewards.Count == 0)
        {
            await db.SaveChangesAsync();
            return (ToWire(progress), null);
        }

        var result = await parcelHandler.BuildParcel(db, account, rewards);
        return (ToWire(progress), result.ParcelResult);
    }

    public async Task<(AttendanceSeasonRecordDB Record, ParcelResultDB Parcel)> Supplement(SchaleDataContext db, AccountDBServer account, long seasonId, int days)
    {
        var (survey, progress, now) = OpenRecord(account, seasonId);
        if (progress.CurrentDay >= survey.MaxDay)
            throw new WebAPIException(WebAPIErrorCode.SeasonRecordAlreadyAttendedAll);
        if (days <= 0 || days > AvailableDays(survey, now) - progress.CurrentDay)
            throw new WebAPIException(WebAPIErrorCode.SeasonRecordInvalidSupplementRequest);

        // Global charges 50 per day for this survey. The bundled table still says 400.
        var cost = 50L * days;
        var currency = db.GetAccountCurrencies(account.ServerId).FirstOrDefault();
        if (currency == null || currency.CurrencyDict.GetValueOrDefault(CurrencyTypes.GemBonus) + currency.CurrencyDict.GetValueOrDefault(CurrencyTypes.GemPaid) < cost)
            throw new WebAPIException(WebAPIErrorCode.AccountCurrencyCannotAffordCost);
        currency.UpdateGem(account.GameSettings.ServerDateTime());

        progress.CurrentDay += days;
        var result = await parcelHandler.BuildParcel(db, account, new ParcelResult(ParcelType.Currency, (long)CurrencyTypes.Gem, cost), isConsume: true);
        return (ToWire(progress), result.ParcelResult);
    }

    private (Survey Survey, SeasonRecordProgress Progress, DateTimeOffset Now) OpenRecord(AccountDBServer account, long seasonId)
    {
        var survey = GetSurvey();
        var now = UtcNow(account);
        if (seasonId != FieldSurveyId || survey == null || now < survey.Starts || now >= survey.Ends || !Eligible(survey, account)
            || !account.ContentInfo.SeasonRecords.TryGetValue(seasonId, out var progress))
            throw new WebAPIException(WebAPIErrorCode.SeasonRecordInvalidSeasonId);

        return (survey, progress, now);
    }

    private Survey? GetSurvey()
    {
        var info = excels.GetTable<SeasonRecordInfoExcelT>().FirstOrDefault(x => x.Id == FieldSurveyId);
        if (info == null || !DateTime.TryParse(info.StartDate, CultureInfo.InvariantCulture, DateTimeStyles.None, out var start)
            || !DateTime.TryParse(info.EndDate, CultureInfo.InvariantCulture, DateTimeStyles.None, out var end) || end <= start)
            return null;

        var rewards = excels.GetTable<SeasonRecordRewardExcelT>().Where(x => x.GroupId == info.BasicRewardId || x.GroupId == info.AccumulatedRewardId).ToList();
        var maxDay = rewards.Where(x => x.GroupId == info.BasicRewardId).Select(x => x.Day).DefaultIfEmpty().Max();
        if (maxDay <= 0 || !excels.IsTableComplete<SeasonRecordRewardExcelT>())
            return null;

        var excelOffset = TimeSpan.FromHours(9);
        return new Survey(info, new DateTimeOffset(start, excelOffset).ToUniversalTime(), new DateTimeOffset(end, excelOffset).ToUniversalTime().AddSeconds(1), maxDay, rewards);
    }

    private static List<ParcelResult> EarnedRewards(Survey survey, SeasonRecordProgress progress) => survey.Rewards
        .Where(x => x.Day > progress.ReceivedRewardDay && x.Day <= progress.CurrentDay)
        .OrderBy(x => x.Day)
        .SelectMany(x => ParcelResult.ConvertParcelResult(x.RewardParcelType, x.RewardParcelId, x.RewardAmount))
        .Where(x => x.Type != ParcelType.None && x.Amount > 0)
        .ToList();

    private static bool Eligible(Survey survey, AccountDBServer account) => account.Level >= survey.Info.AccountLevelLimit
        && (survey.Info.TargetGroup == TargetGroup.WaitingSignIn || (int)survey.Info.TargetGroup == (int)account.State);

    private static int AvailableDays(Survey survey, DateTimeOffset now) => Math.Min(survey.MaxDay, (AttendanceDay(now) - AttendanceDay(survey.Starts)).Days + 1);

    internal static DateTime AttendanceDay(DateTimeOffset now) => now.UtcDateTime.AddHours(5).Date;

    internal static DateTimeOffset UtcNow(AccountDBServer account) => account.GameSettings.ForceDateTime
        ? new DateTimeOffset(account.GameSettings.ServerDateTime(), account.GameSettings.ForceDateTimeOffset.Offset).ToUniversalTime()
        : DateTimeOffset.UtcNow;

    private static AttendanceSeasonRecordDB ToWire(SeasonRecordProgress progress) => new()
    {
        SeasonRecordId = FieldSurveyId,
        CurrentDay = progress.CurrentDay,
        ReceivedRewardDay = progress.ReceivedRewardDay
    };

    private record Survey(SeasonRecordInfoExcelT Info, DateTimeOffset Starts, DateTimeOffset Ends, int MaxDay, List<SeasonRecordRewardExcelT> Rewards);
}
