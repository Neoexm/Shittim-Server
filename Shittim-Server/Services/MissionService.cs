using System.Globalization;
using AutoMapper;
using BlueArchiveAPI.Services;
using Schale.Data;
using Schale.Data.GameModel;
using Schale.Data.ModelMapping;
using Schale.Excel;
using Schale.FlatData;
using Schale.MX.GameLogic.DBModel;

namespace Shittim_Server.Services;

public class MissionService
{
    private readonly ExcelTableService _excelService;
    private readonly IMapper _mapper;

    public MissionService(ExcelTableService excelService, IMapper mapper)
    {
        _excelService = excelService;
        _mapper = mapper;
    }

    internal static DateTime DailyMissionStart(DateTime now) => ShopManager.PeriodStart(PurchaseCountResetType.Day, now).AddHours(4);

    internal static bool IsVisibleToday(MissionExcelT mission, DateTime now) => mission.ViewFlag &&
        (!DateTime.TryParse(mission.StartDate, CultureInfo.InvariantCulture, DateTimeStyles.None, out var start) || start <= now) &&
        (!DateTime.TryParse(mission.EndDate, CultureInfo.InvariantCulture, DateTimeStyles.None, out var end) || now < end);

    internal List<MissionProgressDB> UpdateDailyMilestone(SchaleDataContext db, AccountDBServer account, DateTime now)
    {
        var dayStart = DailyMissionStart(now);
        var claimed = db.GetAccountMissionHistories(account.ServerId)
            .Where(x => x.CompleteTime >= dayStart && x.CompleteTime <= now)
            .Select(x => x.MissionUniqueId).ToHashSet();
        claimed.UnionWith(db.MissionHistories.Local
            .Where(x => x.AccountServerId == account.ServerId && x.CompleteTime >= dayStart && x.CompleteTime <= now)
            .Select(x => x.MissionUniqueId));

        var missions = _excelService.GetTable<MissionExcelT>();
        var dailyCount = missions.Count(x => x.Category == MissionCategory.Daily && claimed.Contains(x.Id) && IsVisibleToday(x, now));
        var updated = new List<MissionProgressDB>();
        foreach (var milestone in missions.Where(x => x.Category == MissionCategory.DailyFixed && x.CompleteConditionType == MissionCompleteConditionType.Reset_DailyMissionFulfill && IsVisibleToday(x, now)))
        {
            if (claimed.Contains(milestone.Id))
                continue;

            var progress = db.GetAccountMissionProgresses(account.ServerId).FirstOrDefault(x => x.MissionUniqueId == milestone.Id);
            if (progress == null)
            {
                progress = new MissionProgressDBServer { AccountServerId = account.ServerId, MissionUniqueId = milestone.Id, StartTime = now };
                db.MissionProgresses.Add(progress);
            }
            else if (progress.StartTime < dayStart || progress.StartTime > now)
                progress.StartTime = now;

            progress.ProgressParameters = new Dictionary<long, long> { [0] = Math.Min(dailyCount, milestone.CompleteConditionCount) };
            progress.Complete = dailyCount >= milestone.CompleteConditionCount;
            updated.Add(progress.ToMap(_mapper));
        }

        return updated;
    }

    public List<MissionProgressDB> UpdateMissionProgress(
        SchaleDataContext context,
        AccountDBServer account,
        MissionCompleteConditionType conditionType,
        long amount = 1,
        long? parameter = null)
    {
        var missionExcels = _excelService.GetTable<MissionExcelT>();
        var battlePassMissionExcels = _excelService.GetTable<BattlePassMissionExcelT>();
        var updatedMissions = new List<MissionProgressDB>();

        var relevantMissions = missionExcels
            .Where(m => m.CompleteConditionType == conditionType)
            .Where(m => m.Category == MissionCategory.Daily ||
                       m.Category == MissionCategory.Weekly ||
                       m.Category == MissionCategory.Achievement ||
                       // Challenge is the per-stage "clear it in N turns" mission. Official sends these in MissionProgressDBs like any other (30150 on the campaign clear), and Mission_List serves them from the same storage. Every Reset_CompleteCampaignStageMinimumTurn row is Challenge.
                       m.Category == MissionCategory.Challenge)
            .Select(m => new { m.Id, m.CompleteConditionParameter, m.CompleteConditionCount, IsBattlePass = false })
            .ToList();

        // BattlePass missions share the MissionProgresses storage (BattlePass_MissionList serves them from it), but they must never reach the returned list: handlers attach it to client responses as MissionProgressDBs,
        // and the client's mission screen cannot resolve a BattlePassMissionExcel id (2000001+) against MissionExcel - unresolvable ids break the screen.
        // Progress is still persisted for both kinds below.
        var relevantBpMissions = battlePassMissionExcels
            .Where(m => m.CompleteConditionType == conditionType)
            .Select(m => new { m.Id, m.CompleteConditionParameter, m.CompleteConditionCount, IsBattlePass = true })
            .ToList();

        relevantMissions.AddRange(relevantBpMissions);

        var lowerIsBetter = IsLowerBetter(conditionType);

        foreach (var mission in relevantMissions)
        {
            // A mission that names its subject only moves for that subject.
            // Letting a caller with no parameter tick every parameterised row of the condition type means one campaign clear satisfies all 259 "clear stage X" missions at once.
            var declared = mission.CompleteConditionParameter;
            var hasDeclared = declared is { Count: > 0 };
            if (hasDeclared && (!parameter.HasValue || !declared!.Contains(parameter.Value)))
                continue;

            // Official keys ProgressParameters by the parameter the mission matched on, not by 0: its campaign clear reports {"1161101": 1} for the stage-specific mission and {"0": 16} for the ones with no parameter.
            // The client reads the count out by that key.
            var key = hasDeclared ? parameter!.Value : 0L;

            var existingMission = context.MissionProgresses
                .FirstOrDefault(m => m.AccountServerId == account.ServerId &&
                                   m.MissionUniqueId == mission.Id);

            if (existingMission != null && existingMission.Complete)
                continue;

            if (existingMission == null)
            {
                existingMission = new MissionProgressDBServer
                {
                    AccountServerId = account.ServerId,
                    MissionUniqueId = mission.Id,
                    StartTime = account.GameSettings.ServerDateTime(),
                    ProgressParameters = new Dictionary<long, long>(),
                    Complete = false
                };
                context.MissionProgresses.Add(existingMission);
            }

            existingMission.ProgressParameters ??= new Dictionary<long, long>();
            var current = existingMission.ProgressParameters.GetValueOrDefault(key);

            if (lowerIsBetter)
            {
                // Here `amount` is a result to beat, not a tally: the turn count the stage was cleared in. Keeping the best run is what makes the mission completable at all - accumulating would walk the number away from the target on every replay.
                existingMission.ProgressParameters[key] = current == 0 ? amount : Math.Min(current, amount);
                existingMission.Complete = existingMission.ProgressParameters[key] <= mission.CompleteConditionCount;
            }
            else
            {
                existingMission.ProgressParameters[key] = current + amount;
                existingMission.Complete = existingMission.ProgressParameters[key] >= mission.CompleteConditionCount;
            }

            if (!mission.IsBattlePass)
                updatedMissions.Add(existingMission.ToMap(_mapper));
        }

        return updatedMissions;
    }

    // Conditions whose progress is a personal best rather than a running total - the target is a ceiling to get under, so a smaller number is further along.
    // Official's capture shows the per-stage turn mission sitting at {"1161101": 5} against a count of 4 and NOT complete.
    private static bool IsLowerBetter(MissionCompleteConditionType conditionType)
        => conditionType is MissionCompleteConditionType.Reset_CompleteCampaignStageMinimumTurn
            or MissionCompleteConditionType.Reset_EventCompleteCampaignStageMinimumTurn;
}
