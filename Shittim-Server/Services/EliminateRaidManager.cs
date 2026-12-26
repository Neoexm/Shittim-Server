using System.Globalization;
using BlueArchiveAPI.Services;
using Schale.Data;
using Schale.Data.GameModel;
using Schale.FlatData;
using Schale.MX.Logic.Battles.Summary;
using Shittim.GameMasters;

namespace Shittim_Server.Services;

public class EliminateRaidManager
{
    private readonly ExcelTableService excelTableService;

    private readonly List<EliminateRaidSeasonManageExcelT> raidSeasonExcels;
    private readonly List<EliminateRaidStageExcelT> raidStageExcels;
    private readonly List<CharacterStatExcelT> characterStatExcels;

    public EliminateRaidManager(ExcelTableService _excelTableService)
    {
        excelTableService = _excelTableService;

        raidSeasonExcels = excelTableService.GetTable<EliminateRaidSeasonManageExcelT>();
        raidStageExcels = excelTableService.GetTable<EliminateRaidStageExcelT>();
        characterStatExcels = excelTableService.GetTable<CharacterStatExcelT>();
    }

    internal static RaidSeasonType GetCalendarSeasonType(ExcelTableService excel, DateTime now)
    {
        var result = RaidSeasonType.Close;
        foreach (var season in excel.GetTable<EliminateRaidSeasonManageExcelT>())
        {
            if (!DateTime.TryParse(season.SeasonStartData, CultureInfo.InvariantCulture, DateTimeStyles.None, out var start) ||
                !DateTime.TryParse(season.SeasonEndData, CultureInfo.InvariantCulture, DateTimeStyles.None, out var end) || start >= end || now < start)
                continue;

            if (now < end)
                return RaidSeasonType.Open;

            if (DateTime.TryParse(season.SettlementEndDate, CultureInfo.InvariantCulture, DateTimeStyles.None, out var settlementEnd) && now < settlementEnd)
                result = RaidSeasonType.Settlement;
        }

        return result;
    }

    public DateTime GetRaidTimeTicks(AccountDBServer account)
    {
        var ticks = account.GameSettings.ServerDateTimeTicks();
        return new DateTime(ticks - ticks % TimeSpan.TicksPerSecond);
    }

    public EliminateRaidLobbyInfoDBServer GetLobbyData(SchaleDataContext context, AccountDBServer account)
    {
        return context.EliminateRaidLobbyInfos.FirstOrDefault(x => x.AccountServerId == account.ServerId);
    }

    public RaidDBServer GetRaidData(SchaleDataContext context, AccountDBServer account)
    {
        return context.Raids.FirstOrDefault(x =>
            x.AccountServerId == account.ServerId &&
            x.RaidState == RaidStatus.Playing &&
            x.ContentType == ContentType.EliminateRaid
        );
    }

    public RaidBattleDBServer GetRaidBattleData(SchaleDataContext context, AccountDBServer account)
    {
        return context.RaidBattles.FirstOrDefault(x =>
            x.AccountServerId == account.ServerId &&
            x.ContentType == ContentType.EliminateRaid &&
            x.IsClear == false);
    }

    public RaidSummaryDB GetRaidSummaryData(AccountDBServer account, long raidId, long battleRaidId)
    {
        return account.RaidSummaries.FirstOrDefault(x =>
            x.ContentType == ContentTypeSummary.EliminateRaid &&
            x.BattleStatus == BattleStatus.Pending &&
            x.RaidDBId == raidId &&
            x.BattleRaidDBId == battleRaidId);
    }

    public EliminateRaidStageExcelT GetRaidStage(AccountDBServer account)
    {
        var targetSeason = raidSeasonExcels.FirstOrDefault(x => x.SeasonId == account.ContentInfo.EliminateRaidDataInfo.SeasonId);
        var targetStage = raidStageExcels.FirstOrDefault(x => x.Id == account.ContentInfo.EliminateRaidDataInfo.CurrentRaidUniqueId);

        return targetStage;
    }

    public async Task<EliminateRaidLobbyInfoDBServer> GetUpdatedLobby(SchaleDataContext context, AccountDBServer account)
    {
        var now = account.GameSettings.ServerDateTime();
        var openSeason = raidSeasonExcels.Where(x => DateTime.TryParse(x.SeasonStartData, CultureInfo.InvariantCulture, DateTimeStyles.None, out var start) &&
            DateTime.TryParse(x.SeasonEndData, CultureInfo.InvariantCulture, DateTimeStyles.None, out var end) && start <= now && now < end)
            .OrderByDescending(x => x.SeasonId).FirstOrDefault();
        var currentSeason = raidSeasonExcels.Where(x => DateTime.TryParse(x.SeasonStartData, CultureInfo.InvariantCulture, DateTimeStyles.None, out var start) && start <= now)
            .OrderByDescending(x => x.SeasonId).FirstOrDefault();
        var selected = account.ContentInfo.EliminateRaidDataInfo.SeasonId;
        var seasonToApply = openSeason?.SeasonId ?? (currentSeason?.SeasonId > selected ? currentSeason.SeasonId : selected);
        if (seasonToApply != selected)
        {
            await ContentGM.SetEliminateRaidSeason(context, account, excelTableService, seasonToApply);
            context.Entry(account).Property(x => x.ContentInfo).IsModified = true;
        }

        var targetSeason = raidSeasonExcels.FirstOrDefault(x => x.SeasonId == account.ContentInfo.EliminateRaidDataInfo.SeasonId);
        var nextSeason = raidSeasonExcels.Where(x => DateTime.TryParse(x.SeasonStartData, CultureInfo.InvariantCulture, DateTimeStyles.None, out var start) && start > now)
            .OrderBy(x => DateTime.Parse(x.SeasonStartData, CultureInfo.InvariantCulture)).FirstOrDefault();
        var nextSeasonId = nextSeason?.SeasonId ?? targetSeason.SeasonId + 1;

        var raidLobby = GetLobbyData(context, account);

        DateTime serverTime = DateTime.Parse(targetSeason.SeasonStartData);
        DateTime seasonEnd = DateTime.Parse(targetSeason.SeasonEndData);
        DateTime settlementEnd = DateTime.Parse(targetSeason.SettlementEndDate);
        DateTime nextStart = nextSeason == null ? serverTime.AddMonths(1) : DateTime.Parse(nextSeason.SeasonStartData);
        DateTime nextEnd = nextSeason == null ? nextStart.AddDays(7) : DateTime.Parse(nextSeason.SeasonEndData);
        DateTime nextSettlementEnd = nextSeason == null ? nextEnd.AddDays(1) : DateTime.Parse(nextSeason.SettlementEndDate);

        if (raidLobby == null)
        {
            raidLobby = new EliminateRaidLobbyInfoDBServer()
            {
                AccountServerId = account.ServerId,
                Tier = 4,
                Ranking = 1,
                SeasonId = account.ContentInfo.EliminateRaidDataInfo.SeasonId,
                BestRankingPoint = account.ContentInfo.EliminateRaidDataInfo.BestRankingPoint,
                TotalRankingPoint = account.ContentInfo.EliminateRaidDataInfo.TotalRankingPoint,
                ReceiveRewardIds = targetSeason.SeasonRewardId,
                PlayableHighestDifficulty = new()
                {
                    { targetSeason.OpenRaidBossGroup01, Difficulty.Lunatic },
                    { targetSeason.OpenRaidBossGroup02, Difficulty.Lunatic },
                    { targetSeason.OpenRaidBossGroup03, Difficulty.Lunatic }
                },
                // The client's Mobilize handler resolves the selected boss group through these two members; leaving them empty faults it before the request is even built.
                OpenedBossGroups =
                [
                    targetSeason.OpenRaidBossGroup01,
                    targetSeason.OpenRaidBossGroup02,
                    targetSeason.OpenRaidBossGroup03
                ],
                BestRankingPointPerBossGroup = new Dictionary<string, long>
                {
                    { targetSeason.OpenRaidBossGroup01, 0 },
                    { targetSeason.OpenRaidBossGroup02, 0 },
                    { targetSeason.OpenRaidBossGroup03, 0 }
                },
                SweepPointByRaidUniqueId = new Dictionary<long, long>(),
                SeasonStartDate = serverTime,
                SeasonEndDate = seasonEnd,
                SettlementEndDate = settlementEnd,
                NextSeasonId = nextSeasonId,
                NextSeasonStartDate = nextStart,
                NextSeasonEndDate = nextEnd,
                NextSettlementEndDate = nextSettlementEnd,
                RemainFailCompensation = new Dictionary<int, bool>() { { 0, true } },
                ReceivedRankingRewardId = new(),
                ReceiveLimitedRewardIds = new List<long>(),
                CanReceiveRankingReward = false,
            };
            context.EliminateRaidLobbyInfos.Add(raidLobby);
        } 
        else
        {
            if (raidLobby.SeasonId != account.ContentInfo.EliminateRaidDataInfo.SeasonId)
            {
                raidLobby.SeasonId = account.ContentInfo.EliminateRaidDataInfo.SeasonId;
                raidLobby.SeasonStartDate = serverTime;
                raidLobby.SeasonEndDate = seasonEnd;
                raidLobby.SettlementEndDate = settlementEnd;
                raidLobby.NextSeasonStartDate = nextStart;
                raidLobby.NextSeasonEndDate = nextEnd;
                raidLobby.NextSettlementEndDate = nextSettlementEnd;
                raidLobby.ReceiveRewardIds = targetSeason.SeasonRewardId;
                raidLobby.PlayableHighestDifficulty = new()
                {
                    { targetSeason.OpenRaidBossGroup01, Difficulty.Lunatic },
                    { targetSeason.OpenRaidBossGroup02, Difficulty.Lunatic },
                    { targetSeason.OpenRaidBossGroup03, Difficulty.Lunatic }
                };
                raidLobby.OpenedBossGroups =
                [
                    targetSeason.OpenRaidBossGroup01,
                    targetSeason.OpenRaidBossGroup02,
                    targetSeason.OpenRaidBossGroup03
                ];
                raidLobby.BestRankingPointPerBossGroup = new Dictionary<string, long>
                {
                    { targetSeason.OpenRaidBossGroup01, 0 },
                    { targetSeason.OpenRaidBossGroup02, 0 },
                    { targetSeason.OpenRaidBossGroup03, 0 }
                };
            }
            raidLobby.BestRankingPoint = account.ContentInfo.EliminateRaidDataInfo.BestRankingPoint;
            raidLobby.TotalRankingPoint = account.ContentInfo.EliminateRaidDataInfo.TotalRankingPoint;
            raidLobby.SeasonStartDate = serverTime;
            raidLobby.SeasonEndDate = seasonEnd;
            raidLobby.SettlementEndDate = settlementEnd;
            raidLobby.NextSeasonStartDate = nextStart;
            raidLobby.NextSeasonId = nextSeasonId;
            raidLobby.NextSeasonEndDate = nextEnd;
            raidLobby.NextSettlementEndDate = nextSettlementEnd;

            // Repair rows persisted before OpenedBossGroups/BestRankingPointPerBossGroup were set.
            if (raidLobby.OpenedBossGroups == null || raidLobby.OpenedBossGroups.Count == 0)
            {
                raidLobby.OpenedBossGroups =
                [
                    targetSeason.OpenRaidBossGroup01,
                    targetSeason.OpenRaidBossGroup02,
                    targetSeason.OpenRaidBossGroup03
                ];
            }
            raidLobby.BestRankingPointPerBossGroup ??= new Dictionary<string, long>();
            foreach (var group in raidLobby.OpenedBossGroups)
                raidLobby.BestRankingPointPerBossGroup.TryAdd(group, 0);
        }
        await context.SaveChangesAsync();
        
        return raidLobby;
    }

    public async Task<RaidDBServer> CreateOrUpdateRaid(SchaleDataContext context, AccountDBServer account, bool isPractice, long raidId)
    {
        var targetSeason = raidSeasonExcels.FirstOrDefault(x => x.SeasonId == account.ContentInfo.EliminateRaidDataInfo.SeasonId);
        var targetStage = raidStageExcels.FirstOrDefault(x => x.Id == raidId);

        var raidLobby = GetLobbyData(context, account);
        var raid = GetRaidData(context, account);

        DateTime serverTime = DateTime.Parse(targetSeason.SeasonStartData);

        if (raid == null)
        {
            raid = new RaidDBServer()
            {
                AccountServerId = account.ServerId,
                Owner = new()
                {
                    AccountId = account.ServerId,
                    AccountName = account.Nickname,
                    CharacterId = account.RepresentCharacterServerId
                },
                ContentType = ContentType.EliminateRaid,
                RaidState = RaidStatus.Playing,
                SeasonId = account.ContentInfo.EliminateRaidDataInfo.SeasonId,
                UniqueId = raidId,
                BossGroup = targetStage.RaidBossGroup,
                BossDifficulty = targetStage.Difficulty,
                SecretCode = "0",
                Begin = serverTime,
                End = serverTime.AddHours(1),
                PlayerCount = 1,
                IsPractice = isPractice,
                AccountLevelWhenCreateDB = account.Level,
                RaidBossDBs = RaidService.CreateRaidBosses(targetStage.BossCharacterId, characterStatExcels),
            };
            context.Raids.Add(raid);
        }
        else
        {
            raid.BossDifficulty = account.ContentInfo.EliminateRaidDataInfo.CurrentDifficulty;
            raid.BossGroup = targetStage.RaidBossGroup;
            raid.UniqueId = raidId;
            raid.IsPractice = isPractice;
        }

        raidLobby.PlayingRaidDB = raid;
        await context.SaveChangesAsync();

        //Refresh Raid
        raid = GetRaidData(context, account);

        return raid;
    }

    public async Task<RaidBattleDBServer> CreateOrUpdateBattle(SchaleDataContext context, AccountDBServer account, long raidId)
    {
        var targetSeason = raidSeasonExcels.FirstOrDefault(x => x.SeasonId == account.ContentInfo.EliminateRaidDataInfo.SeasonId);
        var targetStage = raidStageExcels.FirstOrDefault(x => x.Id == raidId);
        var targetBoss = characterStatExcels.FirstOrDefault(y => y.CharacterId == targetStage.BossCharacterId.FirstOrDefault());
        
        var raidBattle = GetRaidBattleData(context, account);

        if (raidBattle == null)
        {
            raidBattle = new()
            {
                AccountServerId = account.ServerId,
                ContentType = ContentType.EliminateRaid,
                RaidUniqueId = raidId,
                CurrentBossHP = targetBoss.MaxHP100,
                RaidMembers = [
                    new() {
                        AccountId = account.ServerId,
                        AccountName = account.Nickname,
                        CharacterId = account.RepresentCharacterServerId,
                        DamageCollection = new()
                    }
                ]
            };
            context.RaidBattles.Add(raidBattle);
        }

        else
        {
            raidBattle.RaidUniqueId = raidId;
        }

        await context.SaveChangesAsync();
        return raidBattle;
    }

    public async Task<bool> SaveBattle(SchaleDataContext context, AccountDBServer account, BattleSummary summary, bool isPractice)
    {
        var targetSeason = raidSeasonExcels.FirstOrDefault(x => x.SeasonId == account.ContentInfo.EliminateRaidDataInfo.SeasonId);
        var targetStage = raidStageExcels.FirstOrDefault(x => x.Id == account.ContentInfo.EliminateRaidDataInfo.CurrentRaidUniqueId);

        var raidLobby = GetLobbyData(context, account);
        var raid = GetRaidData(context, account);
        var raidBattle = GetRaidBattleData(context, account);
        var raidSummary = GetRaidSummaryData(account, raid.ServerId, raidBattle.ServerId);

        // Calculate damage collection
        RaidService.CalculateRaidCollection(raidBattle, summary.RaidSummary);
        RaidService.UpdateRaidBossStats(summary, characterStatExcels,
            RaidService.BossNameOf(targetStage.RaidBossGroup), targetStage.Difficulty, targetStage.BossCharacterId,
            raid, raidBattle, raidLobby);
        RaidService.UpdateCharacterParticipation(account, raidLobby, summary);

        var battleId = Guid.NewGuid().ToString();
        if (raidSummary == null)
        {
            raidSummary = new RaidSummaryDB()
            {
                AccountServerId = account.ServerId,
                SeasonId = account.ContentInfo.EliminateRaidDataInfo.SeasonId,
                RaidStageId = account.ContentInfo.EliminateRaidDataInfo.CurrentRaidUniqueId,
                ContentType = ContentTypeSummary.EliminateRaid,
                RaidDBId = raid.ServerId,
                BattleRaidDBId = raidBattle.ServerId,
                Difficulty = account.ContentInfo.EliminateRaidDataInfo.CurrentDifficulty,
                IsMock = isPractice,
                CurrentTeam = 2,
                BattleSummaryIds = [battleId]
            };
            await context.RaidSummaries.AddAsync(raidSummary);
        }
        else
        {
            raidSummary.BattleSummaryIds.Add(battleId);
            raidSummary.CurrentTeam++;
        }

        var newBattleSummary = RaidService.CreateBattleSummary(account, raidSummary, targetStage.BossCharacterId, raid, raidBattle, battleId, summary);
        await context.BattleSummaries.AddAsync(newBattleSummary);

        context.Raids.Update(raid);
        context.RaidBattles.Update(raidBattle);
        context.EliminateRaidLobbyInfos.Update(raidLobby);
        await context.SaveChangesAsync();

        bool raidCleared = raid != null && raid.RaidBossDBs.All(b => b.BossCurrentHP == 0);
        return raidCleared;
    }

    public async Task ClearBossData(SchaleDataContext context, AccountDBServer account, RaidStatus raidStatus, long totalScore = 0)
    {
        var raidLobby = GetLobbyData(context, account);
        var raids = context.Raids.FirstOrDefault(r => r.AccountServerId == account.ServerId && r.RaidState == RaidStatus.Playing && r.ContentType == ContentType.EliminateRaid);
        var battles = context.RaidBattles.FirstOrDefault(b => b.AccountServerId == account.ServerId && b.IsClear == false && b.ContentType == ContentType.EliminateRaid);
        var raidSummary = account.RaidSummaries.FirstOrDefault(b => b.ContentType == ContentTypeSummary.EliminateRaid);

        raidLobby.PlayingRaidDB = null;
        raidLobby.ParticipateCharacterServerIds = [];
        raids.RaidState = raidStatus;
        battles.IsClear = true;

        if (raidSummary != null)
        {
            raidSummary.BattleStatus =
                raids != null && raids.RaidBossDBs.All(b => b.BossCurrentHP == 0) ?
                BattleStatus.Win : BattleStatus.Lose;
            raidSummary.Score = totalScore;
            context.RaidSummaries.Update(raidSummary);
        }

        context.EliminateRaidLobbyInfos.Update(raidLobby);
        context.Raids.Update(raids);
        context.RaidBattles.Update(battles);

        account.ContentInfo.EliminateRaidDataInfo.TimeBonus = 0;
        context.Entry(account).Property(x => x.ContentInfo).IsModified = true;

        await context.SaveChangesAsync();
    }

    public Difficulty GetDifficulty(long raidUniqueId)
    {
       return raidStageExcels.FirstOrDefault(x => x.Id == raidUniqueId).Difficulty;
    }
}
