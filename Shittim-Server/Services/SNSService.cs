using BlueArchiveAPI.Services;
using Microsoft.EntityFrameworkCore;
using Schale.Data;
using Schale.Data.GameModel;
using Schale.FlatData;
using Schale.MX.GameLogic.DBModel;

namespace Shittim_Server.Services;

internal static class SNSService
{
    internal static async Task<List<SNSPostDB>> GetEarnedPosts(SchaleDataContext db, AccountDBServer account, ExcelTableService excel)
    {
        var posts = account.ContentInfo.SNSPosts;
        var owned = posts.Select(x => x.PostId).ToHashSet();
        var table = excel.GetTable<SNSPostExcelT>().ToDictionary(x => x.Id);
        if (table.Count == 0 || table.Keys.All(owned.Contains))
            return posts;

        var rewards = excel.GetTable<ScenarioModeRewardExcelT>().Where(x => x.RewardParcelType == ParcelType.SNSPost && x.RewardParcelAmount > 0).ToLookup(x => x.ScenarioModeRewardId);
        var modes = excel.GetTable<ScenarioModeExcelT>().Select(x => (x.ModeId, RewardId: x.ScenarioModeRewardId != 0 ? x.ScenarioModeRewardId : x.ModeId))
            .Where(x => rewards.Contains(x.RewardId)).ToLookup(x => x.ModeId);
        var modeIds = modes.Select(g => g.Key).ToArray();
        var histories = await db.GetAccountScenarioHistories(account.ServerId).Where(x => modeIds.Contains(x.ScenarioUniqueId)).ToListAsync();
        var count = posts.Count;
        foreach (var history in histories.OrderBy(x => x.ClearDateTime))
            foreach (var mode in modes[history.ScenarioUniqueId])
                foreach (var reward in rewards[mode.RewardId])
                    if (table.TryGetValue(reward.RewardParcelId, out var post) && owned.Add(post.Id))
                        posts.Add(new SNSPostDB { SNSId = post.SNSInfoId, PostId = post.Id, ReceiveDate = history.ClearDateTime });

        if (posts.Count != count)
        {
            db.Entry(account).Property(x => x.ContentInfo).IsModified = true;
            await db.SaveChangesAsync();
        }
        return posts;
    }
}
