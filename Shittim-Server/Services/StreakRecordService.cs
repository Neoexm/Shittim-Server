using System.Globalization;
using BlueArchiveAPI.Services;
using Schale.Data;
using Schale.Data.GameModel;
using Schale.FlatData;
using Schale.MX.GameLogic.DBModel;
using Schale.MX.GameLogic.Parcel;
using Schale.MX.NetworkProtocol;

namespace Shittim_Server.Services;

public class StreakRecordService(ExcelTableService excels, ParcelHandler parcelHandler)
{
    private const long WorkSupportId = 7010001;

    public async Task<List<StreakRecordDB>?> Login(SchaleDataContext db, AccountDBServer account)
    {
        var campaign = GetCampaign();
        var now = SeasonRecordService.UtcNow(account);
        if (campaign == null || now < campaign.Starts)
            return null;

        var records = account.ContentInfo.StreakRecords;
        var progress = records.GetValueOrDefault(WorkSupportId);
        if (now < campaign.Ends)
        {
            if (progress == null)
                records[WorkSupportId] = progress = new StreakRecordProgress();

            if (Attend(progress, SeasonRecordService.AttendanceDay(now), campaign.DaySize, campaign.Rewards.Count))
                await db.SaveChangesAsync();

            return [ToWire(progress, campaign.DaySize)];
        }

        if (progress == null || progress.ReceivedRewardDay >= progress.PeakDay || now >= campaign.Ends.AddDays(7))
            return null;

        var parcels = EarnedRewards(campaign, progress);
        progress.ReceivedRewardDay = progress.PeakDay;
        if (parcels.Count > 0)
        {
            var comment = excels.GetTable<LocalizeExcelT>().FirstOrDefault(x => x.Key == 1647241840);
            var english = comment?.En ?? "Unclaimed Work Support Campaign rewards.";
            var sent = account.GameSettings.ServerDateTime();
            db.Mails.Add(new MailDBServer
            {
                AccountServerId = account.ServerId,
                Type = MailType.ExpiryStreakRecordItem,
                UniqueId = WorkSupportId,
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

    public async Task<(StreakRecordDB Record, ParcelResultDB? Parcel)> Claim(SchaleDataContext db, AccountDBServer account, long id)
    {
        var (campaign, progress) = OpenRecord(account, id);
        if (progress.ReceivedRewardDay >= progress.PeakDay)
            return (ToWire(progress, campaign.DaySize), null);

        var rewards = EarnedRewards(campaign, progress);
        progress.ReceivedRewardDay = progress.PeakDay;
        if (rewards.Count == 0)
        {
            await db.SaveChangesAsync();
            return (ToWire(progress, campaign.DaySize), null);
        }

        var result = await parcelHandler.BuildParcel(db, account, rewards);
        return (ToWire(progress, campaign.DaySize), result.ParcelResult);
    }

    public async Task<(StreakRecordDB Record, ParcelResultDB Parcel)> Restore(SchaleDataContext db, AccountDBServer account, long id)
    {
        var (campaign, progress) = OpenRecord(account, id);
        if (progress.RestoreDay <= progress.CurrentDay || progress.AbsentDays <= 0)
            throw new WebAPIException(WebAPIErrorCode.AttendanceInvalid);

        var info = campaign.Info;
        var cost = Math.Min(progress.AbsentDays, info.CostIncreaseDayMax) * info.RestoreCostParcelAmount;
        var currency = db.GetAccountCurrencies(account.ServerId).FirstOrDefault();
        if (currency == null || currency.CurrencyDict.GetValueOrDefault(CurrencyTypes.GemBonus) + currency.CurrencyDict.GetValueOrDefault(CurrencyTypes.GemPaid) < cost)
            throw new WebAPIException(WebAPIErrorCode.AccountCurrencyCannotAffordCost);

        currency.UpdateGem(account.GameSettings.ServerDateTime());
        progress.CurrentDay = progress.RestoreDay;
        progress.PeakDay = Math.Max(progress.PeakDay, progress.CurrentDay);
        progress.AbsentDays = 0;
        progress.RestoreDay = 0;
        var result = await parcelHandler.BuildParcel(db, account, new ParcelResult(info.RestoreCostParcelType, info.RestoreCostParcelId, cost), isConsume: true);
        return (ToWire(progress, campaign.DaySize), result.ParcelResult);
    }

    private (Campaign Campaign, StreakRecordProgress Progress) OpenRecord(AccountDBServer account, long id)
    {
        var campaign = GetCampaign();
        var now = SeasonRecordService.UtcNow(account);
        if (id != WorkSupportId || campaign == null || now < campaign.Starts || now >= campaign.Ends
            || !account.ContentInfo.StreakRecords.TryGetValue(id, out var progress))
            throw new WebAPIException(WebAPIErrorCode.AttendanceInvalid);

        return (campaign, progress);
    }

    private Campaign? GetCampaign()
    {
        var info = excels.GetTable<StreakRecordInfoExcelT>().FirstOrDefault(x => x.Id == WorkSupportId);
        if (info == null || info.DaySize != 7 || info.RestoreCostParcelType != ParcelType.Currency || info.RestoreCostParcelId != (long)CurrencyTypes.Gem
            || info.RestoreCostParcelAmount <= 0 || info.CostIncreaseDayMax <= 0
            || !DateTime.TryParse(info.StartDate, CultureInfo.InvariantCulture, DateTimeStyles.None, out var start)
            || !DateTime.TryParse(info.EndDate, CultureInfo.InvariantCulture, DateTimeStyles.None, out var end) || end <= start)
            return null;

        var rewards = excels.GetTable<StreakRecordRewardExcelT>().Where(x => x.GroupId == info.FreeRewardGroupId).OrderBy(x => x.Step).ThenBy(x => x.StreakDay).ToList();
        if (rewards.Count != 28 || !rewards.Select(x => (x.Step - 1) * info.DaySize + x.StreakDay).SequenceEqual(Enumerable.Range(1, 28).Select(x => (long)x)))
            return null;

        var excelOffset = TimeSpan.FromHours(9);
        return new Campaign(info, new DateTimeOffset(start, excelOffset).ToUniversalTime(), new DateTimeOffset(end, excelOffset).ToUniversalTime().AddSeconds(1), (int)info.DaySize, rewards);
    }

    private static bool Attend(StreakRecordProgress progress, DateTime day, int daySize, int maxDay)
    {
        if (day <= progress.LastLoginDay || progress.CurrentDay >= maxDay)
            return false;

        var days = (day - progress.LastLoginDay).Days;
        progress.LastLoginDay = day;

        if (progress.CurrentDay % daySize == 0 || days == 1)
            progress.CurrentDay++;
        else
        {
            var stepStart = (progress.CurrentDay - 1) / daySize * daySize + 1;
            progress.RestoreDay = Math.Max(progress.RestoreDay, progress.CurrentDay + 1);
            progress.AbsentDays += days - 1;
            progress.CurrentDay = stepStart;
        }

        if (progress.CurrentDay >= progress.RestoreDay)
        {
            progress.RestoreDay = 0;
            progress.AbsentDays = 0;
        }

        progress.PeakDay = Math.Max(progress.PeakDay, progress.CurrentDay);
        return true;
    }

    private static List<ParcelResult> EarnedRewards(Campaign campaign, StreakRecordProgress progress) => campaign.Rewards
        .Skip(progress.ReceivedRewardDay).Take(progress.PeakDay - progress.ReceivedRewardDay)
        .SelectMany(x => ParcelResult.ConvertParcelResult(x.RewardParcelType, x.RewardParcelId, x.RewardParcelAmount))
        .Where(x => x.Type != ParcelType.None && x.Amount > 0).ToList();

    private static StreakRecordDB ToWire(StreakRecordProgress progress, int daySize) => new()
    {
        SeasonId = WorkSupportId,
        Step = Step(progress.CurrentDay, daySize),
        Day = Day(progress.CurrentDay, daySize),
        PeakStreakStep = Step(progress.PeakDay, daySize),
        PeakStreakDay = Day(progress.PeakDay, daySize),
        FreeRewardStep = Step(progress.ReceivedRewardDay, daySize),
        FreeRewardDay = Day(progress.ReceivedRewardDay, daySize),
        AbsentDay = progress.AbsentDays
    };

    private static int Step(int day, int size) => day <= 0 ? 0 : (day - 1) / size + 1;
    private static int Day(int day, int size) => day <= 0 ? 0 : (day - 1) % size + 1;

    private record Campaign(StreakRecordInfoExcelT Info, DateTimeOffset Starts, DateTimeOffset Ends, int DaySize, List<StreakRecordRewardExcelT> Rewards);
}
