using Microsoft.EntityFrameworkCore;
using BlueArchiveAPI.Services;
using Shittim_Server.Services;
using Schale.Data;
using Schale.Data.GameModel;
using Schale.Excel;
using Schale.FlatData;
using Schale.MX.GameLogic.Parcel;
using Schale.MX.NetworkProtocol;

namespace Shittim_Server.Managers
{
    public class ScenarioManager
    {
        private readonly ExcelTableService excelTableService;
        private readonly ParcelHandler parcelHandler;

        private readonly List<ScenarioModeRewardExcelT> scenarioModeRewardExcels;

        public ScenarioManager(ExcelTableService _excelTableService, ParcelHandler _parcelHandler)
        {
            excelTableService = _excelTableService;
            parcelHandler = _parcelHandler;

            scenarioModeRewardExcels = excelTableService.GetTable<ScenarioModeRewardExcelT>();
        }

        internal ScenarioModeExcelT GetMode(long id) => excelTableService.GetTable<ScenarioModeExcelT>().FirstOrDefault(x => x.ModeId == id)
            ?? throw new WebAPIException(WebAPIErrorCode.DataEntityNotFound);

        public async Task<ScenarioGroupHistoryDBServer> ScenarioGroupHistoryUpdate(
            SchaleDataContext context, AccountDBServer account, ScenarioGroupHistoryUpdateRequest req)
        {
            var groupId = req.ScenarioGroupUniqueId;
            var scenarioType = req.ScenarioType;

            var scenarioGroup = await context.ScenarioGroupHistories
                .FirstOrDefaultAsync(x => x.AccountServerId == account.ServerId && x.ScenarioGroupUqniueId == groupId);

            if (scenarioGroup == null)
            {
                scenarioGroup = new()
                {
                    AccountServerId = account.ServerId,
                    ScenarioGroupUqniueId = groupId,
                    ScenarioType = scenarioType,
                    ClearDateTime = account.GameSettings.ServerDateTime()
                };
                context.ScenarioGroupHistories.Add(scenarioGroup);
                await context.SaveChangesAsync();
            }
            
            return scenarioGroup;
        }
        
        public async Task<(ScenarioHistoryDBServer, ParcelResultDB?)> ScenarioClear(
            SchaleDataContext context, AccountDBServer account, ScenarioClearRequest req)
        {
            var mode = GetMode(req.ScenarioId);
            var scenario = await context.ScenarioHistories
                .FirstOrDefaultAsync(x => x.AccountServerId == account.ServerId && x.ScenarioUniqueId == req.ScenarioId);

            ParcelResultDB parcelResultDB = null;
            if (scenario == null)
            {
                scenario = new ScenarioHistoryDBServer()
                {
                    AccountServerId = account.ServerId,
                    ScenarioUniqueId = req.ScenarioId,
                    ClearDateTime = account.GameSettings.ServerDateTime(),
                };
                context.ScenarioHistories.Add(scenario);

                var scenarioRewards = scenarioModeRewardExcels.GetScenarioRewardsById(mode.ScenarioModeRewardId != 0 ? mode.ScenarioModeRewardId : mode.ModeId);
                if (scenarioRewards.Count != 0)
                {
                    List<ParcelResult> parcelResult = [];
                    foreach (var reward in scenarioRewards)
                        parcelResult.Add(new ParcelResult(reward.RewardParcelType, reward.RewardParcelId, reward.RewardParcelAmount));
                    var parcelResolver = await parcelHandler.BuildParcel(context, account, parcelResult);
                    parcelResultDB = parcelResolver.ParcelResult;
                }
                else
                    await context.SaveChangesAsync();
            }

            return (scenario, parcelResultDB);
        }
    }
}
