using Microsoft.EntityFrameworkCore;
using Schale.Data;
using Schale.Data.GameModel;
using Schale.FlatData;

namespace BlueArchiveAPI.Services
{
    public static class MomoTalkService
    {
        internal static async Task<List<MemoryLobbyDBServer>> GetEarnedMemoryLobbies(SchaleDataContext db, long accountId, ExcelTableService excel)
        {
            var lobbies = await db.GetAccountMemoryLobbies(accountId).ToListAsync();
            var outlines = await db.GetAccountMomoTalkOutLines(accountId).ToListAsync();
            if (outlines.Count == 0)
                return lobbies;

            var completed = outlines.SelectMany(x => x.ScheduleIds.Select(id => (x.CharacterId, id))).ToHashSet();
            var owned = lobbies.Select(x => x.MemoryLobbyUniqueId).ToHashSet();
            var missing = new HashSet<long>();
            foreach (var schedule in excel.GetTable<AcademyFavorScheduleExcelT>().Where(x => completed.Contains((x.CharacterId, x.Id))))
            {
                var count = Math.Min(schedule.RewardParcelType.Count, Math.Min(schedule.RewardParcelId.Count, schedule.RewardAmount.Count));
                for (var i = 0; i < count; i++)
                {
                    var id = schedule.RewardParcelId[i];
                    if (schedule.RewardParcelType[i] == ParcelType.MemoryLobby && schedule.RewardAmount[i] > 0 && id > 0 && !owned.Contains(id))
                        missing.Add(id);
                }
            }

            if (missing.Count == 0)
                return lobbies;

            await using var transaction = await db.Database.BeginTransactionAsync();
            lobbies = await db.GetAccountMemoryLobbies(accountId).ToListAsync();
            missing.ExceptWith(lobbies.Select(x => x.MemoryLobbyUniqueId));
            foreach (var id in missing)
            {
                var lobby = new MemoryLobbyDBServer { AccountServerId = accountId, MemoryLobbyUniqueId = id };
                db.MemoryLobbies.Add(lobby);
                lobbies.Add(lobby);
            }
            await db.SaveChangesAsync();
            await transaction.CommitAsync();
            return lobbies;
        }

        public static Dictionary<long, List<long>> GetAllFavorSchedules(List<MomoTalkOutLineDBServer> momoTalkOutLines)
        {
            Dictionary<long, List<long>> favorSchedules = new();
            foreach (var outline in momoTalkOutLines)
            {
                favorSchedules[outline.CharacterId] = outline.ScheduleIds;
            }
            return favorSchedules;
        }
    }
}
