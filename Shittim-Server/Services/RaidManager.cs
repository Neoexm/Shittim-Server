using BlueArchiveAPI.Services;
using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Schale.Data;
using Schale.Data.GameModel;
using Schale.FlatData;
using Schale.MX.Logic.Battles.Summary;
using Schale.MX.GameLogic.DBModel;
using Schale.MX.NetworkProtocol;

namespace Shittim_Server.Services;

public class RaidManager
{
    private readonly ExcelTableService excelTableService;

    private readonly List<RaidSeasonManageExcelT> raidSeasonExcels;
    private readonly List<RaidStageExcelT> raidStageExcels;
    private readonly List<CharacterStatExcelT> characterStatExcels;

    public RaidManager(ExcelTableService _excelTableService)
    {
        excelTableService = _excelTableService;

        raidSeasonExcels = excelTableService.GetTable<RaidSeasonManageExcelT>();
        raidStageExcels = excelTableService.GetTable<RaidStageExcelT>();
        characterStatExcels = excelTableService.GetTable<CharacterStatExcelT>();
    }

    public DateTime GetRaidTimeTicks(AccountDBServer account)
    {
        var ticks = account.GameSettings.ServerDateTimeTicks();
        return new DateTime(ticks - ticks % TimeSpan.TicksPerSecond);
    }

    internal static bool IsPlayableStage(RaidStageExcelT stage) => stage.BossCharacterId.Count > 0 && stage.RaidRoomLifeTime > 0;

    internal static IEnumerable<RaidSeasonManageExcelT> PlayableSeasons(ExcelTableService excel)
    {
        var bossGroups = excel.GetTable<RaidStageExcelT>().Where(IsPlayableStage).Select(x => x.RaidBossGroup).ToHashSet();
        return excel.GetTable<RaidSeasonManageExcelT>().Where(x => x.OpenRaidBossGroup.Any(bossGroups.Contains));
    }

    internal static (RaidSeasonManageExcelT Season, RaidSeasonType State, DateTime Start, DateTime End, DateTime Settlement) SeasonFor(ExcelTableService excel, AccountDBServer account)
    {
        var now = account.GameSettings.ServerDateTime();
        var seasons = PlayableSeasons(excel).ToList();
        var selected = seasons.FirstOrDefault(x => x.SeasonId == account.ContentInfo.RaidDataInfo.SeasonId);
        if (selected != null && account.ContentInfo.TotalAssaultOpenedAt is DateTime opened)
        {
            var end = opened.AddDays(7);
            var settlement = end.AddDays(1);
            return (selected, now < end ? RaidSeasonType.Open : now < settlement ? RaidSeasonType.Settlement : RaidSeasonType.Close, opened, end, settlement);
        }

        var result = (Season: selected, State: RaidSeasonType.Close, Start: DateTime.MinValue, End: DateTime.MinValue, Settlement: DateTime.MinValue);
        foreach (var season in seasons.OrderByDescending(x => x.SeasonId))
        {
            if (!DateTime.TryParse(season.SeasonStartData, CultureInfo.InvariantCulture, DateTimeStyles.None, out var start) ||
                !DateTime.TryParse(season.SeasonEndData, CultureInfo.InvariantCulture, DateTimeStyles.None, out var end) || start >= end || now < start)
                continue;
            if (!DateTime.TryParse(season.SettlementEndDate, CultureInfo.InvariantCulture, DateTimeStyles.None, out var settlement))
                settlement = end;
            if (now < end)
                return (season, RaidSeasonType.Open, start, end, settlement);
            if (now < settlement && result.State == RaidSeasonType.Close)
                result = (season, RaidSeasonType.Settlement, start, end, settlement);
        }
        return result;
    }

    internal async Task SelectSeason(SchaleDataContext db, AccountDBServer account, long seasonId, DateTime? opened)
    {
        var state = account.ContentInfo.RaidDataInfo;
        if (state.SeasonId != seasonId)
        {
            account.ContentInfo.RaidDataInfo = new RaidDataInfo { SeasonId = seasonId };
            foreach (var raid in db.GetAccountRaids(account.ServerId).Where(x => x.ContentType == ContentType.Raid && x.RaidState == RaidStatus.Playing))
                raid.RaidState = RaidStatus.Close;
            foreach (var battle in db.GetAccountRaidBattles(account.ServerId).Where(x => x.ContentType == ContentType.Raid && !x.IsClear))
                battle.IsClear = true;
            foreach (var summary in account.RaidSummaries.Where(x => x.ContentType == ContentTypeSummary.Raid && x.BattleStatus == BattleStatus.Pending))
                summary.BattleStatus = BattleStatus.Lose;
        }

        account.ContentInfo.TotalAssaultOpenedAt = opened;
        db.Entry(account).Property(x => x.ContentInfo).IsModified = true;
        await db.SaveChangesAsync();
    }

    public SingleRaidLobbyInfoDBServer GetLobbyData(SchaleDataContext context, AccountDBServer account)
    {
        return context.SingleRaidLobbyInfos.FirstOrDefault(x => x.AccountServerId == account.ServerId);
    }

    public RaidDBServer GetRaidData(SchaleDataContext context, AccountDBServer account)
    {
        return context.Raids.FirstOrDefault(x =>
            x.AccountServerId == account.ServerId &&
            x.RaidState == RaidStatus.Playing &&
            x.ContentType == ContentType.Raid
        );
    }

    public RaidBattleDBServer GetRaidBattleData(SchaleDataContext context, AccountDBServer account)
    {
        return context.RaidBattles.FirstOrDefault(x =>
            x.AccountServerId == account.ServerId &&
            x.ContentType == ContentType.Raid &&
            x.IsClear == false);
    }

    public RaidSummaryDB GetRaidSummaryData(AccountDBServer account, long raidId, long battleRaidId)
    {
        return account.RaidSummaries.FirstOrDefault(x =>
            x.ContentType == ContentTypeSummary.Raid &&
            x.BattleStatus == BattleStatus.Pending &&
            x.RaidDBId == raidId &&
            x.BattleRaidDBId == battleRaidId);
    }

    public RaidStageExcelT GetRaidStage(AccountDBServer account)
    {
        var targetSeason = raidSeasonExcels.FirstOrDefault(x => x.SeasonId == account.ContentInfo.RaidDataInfo.SeasonId);
        var targetStage = raidStageExcels.FirstOrDefault(x => x.Id == account.ContentInfo.RaidDataInfo.CurrentRaidUniqueId);

        return targetStage;
    }

    internal async Task<List<SingleRaidUserDB>> Rankings(SchaleDataContext db, RaidSeasonManageExcelT season)
    {
        var scores = db.RaidSummaries.Where(x => x.SeasonId == season.SeasonId && x.ContentType == ContentTypeSummary.Raid && !x.IsMock && x.BattleStatus == BattleStatus.Win)
            .GroupBy(x => x.AccountServerId).Select(x => new { Id = x.Key, Score = x.Max(s => s.Score) });
        var players = await (from score in scores join account in db.Accounts on score.Id equals account.ServerId
            orderby score.Score descending, account.ServerId
            select new { score.Id, score.Score, account.Nickname, account.Level,
                RepresentCharacterUniqueId = db.Characters.Where(c => c.AccountServerId == account.ServerId && c.ServerId == account.RepresentCharacterServerId).Select(c => c.UniqueId).FirstOrDefault() }).ToListAsync();
        var brackets = excelTableService.GetTable<RaidRankingRewardExcelT>().Where(x => x.RankingRewardGroupId == season.RankingRewardGroupId).ToList();
        return players.Select((x, i) => new SingleRaidUserDB
        {
            AccountId = x.Id, Nickname = x.Nickname, Level = x.Level, RepresentCharacterUniqueId = x.RepresentCharacterUniqueId,
            Rank = i + 1, BestRankingPoint = x.Score, Tier = brackets.FirstOrDefault(b => b.RankStart <= i + 1 && b.RankEnd >= i + 1)?.Tier ?? 0
        }).ToList();
    }

    public async Task<SingleRaidLobbyInfoDBServer> GetUpdatedLobby(SchaleDataContext context, AccountDBServer account)
    {
        var schedule = SeasonFor(excelTableService, account);
        var targetSeason = schedule.Season ?? raidSeasonExcels.FirstOrDefault() ?? throw new WebAPIException(WebAPIErrorCode.RaidSeasonNotOpen);
        if (schedule.State != RaidSeasonType.Close && targetSeason.SeasonId != account.ContentInfo.RaidDataInfo.SeasonId)
            await SelectSeason(context, account, targetSeason.SeasonId, null);

        var raidLobby = GetLobbyData(context, account);

        var now = GetRaidTimeTicks(account);
        var nextSeason = PlayableSeasons(excelTableService).Where(x => DateTime.TryParse(x.SeasonStartData, CultureInfo.InvariantCulture, DateTimeStyles.None, out var start) && start > now)
            .OrderBy(x => DateTime.Parse(x.SeasonStartData, CultureInfo.InvariantCulture)).FirstOrDefault();

        if (raidLobby == null)
        {
            raidLobby = new SingleRaidLobbyInfoDBServer()
            {
                AccountServerId = account.ServerId,
                Tier = 4,
                Ranking = 1,
                SeasonId = targetSeason.SeasonId,
                BestRankingPoint = account.ContentInfo.RaidDataInfo.BestRankingPoint,
                TotalRankingPoint = account.ContentInfo.RaidDataInfo.TotalRankingPoint,
                ReceiveRewardIds = [],
                PlayableHighestDifficulty = new Dictionary<string, Difficulty>()
                {
                    { targetSeason.OpenRaidBossGroup.FirstOrDefault(), Difficulty.Lunatic }
                },
                SweepPointByRaidUniqueId = new Dictionary<long, long>(),
                RemainFailCompensation = new Dictionary<int, bool>() { { 0, true } },
                ReceivedRankingRewardId = new(),
                ReceiveLimitedRewardIds = new List<long>(),
                CanReceiveRankingReward = false,
                ClearDifficulty = new List<Difficulty>() { Difficulty.Lunatic },
            };
            context.SingleRaidLobbyInfos.Add(raidLobby);
        }
        else
        {
            if (raidLobby.SeasonId != account.ContentInfo.RaidDataInfo.SeasonId)
            {
                raidLobby.SeasonId = targetSeason.SeasonId;
                raidLobby.PlayingRaidDB = null;
                raidLobby.ParticipateCharacterServerIds = [];
                raidLobby.ReceivedRankingRewardId = 0;
                raidLobby.ReceiveLimitedRewardIds = [];
                raidLobby.SweepPointByRaidUniqueId = [];
                raidLobby.ReceiveRewardIds = [];
                raidLobby.PlayableHighestDifficulty = new Dictionary<string, Difficulty>()
                {
                    { targetSeason.OpenRaidBossGroup.FirstOrDefault(), Difficulty.Lunatic }
                };
            }
            raidLobby.BestRankingPoint = account.ContentInfo.RaidDataInfo.BestRankingPoint;
            raidLobby.TotalRankingPoint = account.ContentInfo.RaidDataInfo.TotalRankingPoint;
        }
        var rank = schedule.State == RaidSeasonType.Close ? null : (await Rankings(context, targetSeason)).FirstOrDefault(x => x.AccountId == account.ServerId);
        raidLobby.Ranking = rank?.Rank ?? 0;
        raidLobby.Tier = rank?.Tier ?? 0;
        raidLobby.CanReceiveRankingReward = schedule.State == RaidSeasonType.Settlement && rank != null && raidLobby.ReceivedRankingRewardId == 0;
        raidLobby.SeasonStartDate = schedule.Start;
        raidLobby.SeasonEndDate = schedule.End;
        raidLobby.SettlementEndDate = schedule.Settlement;
        raidLobby.NextSeasonId = nextSeason?.SeasonId ?? 0;
        raidLobby.NextSeasonStartDate = nextSeason == null ? DateTime.MaxValue : DateTime.Parse(nextSeason.SeasonStartData, CultureInfo.InvariantCulture);
        raidLobby.NextSeasonEndDate = nextSeason == null ? DateTime.MaxValue : DateTime.Parse(nextSeason.SeasonEndData, CultureInfo.InvariantCulture);
        raidLobby.NextSettlementEndDate = nextSeason == null ? DateTime.MaxValue : DateTime.Parse(nextSeason.SettlementEndDate, CultureInfo.InvariantCulture);
        var room = schedule.State == RaidSeasonType.Open ? GetRaidData(context, account) : null;
        raidLobby.PlayingRaidDB = room?.SeasonId == targetSeason.SeasonId && room.End > now ? room : null;
        await context.SaveChangesAsync();
        return raidLobby;
    }

    public async Task<RaidDBServer> CreateOrUpdateRaid(SchaleDataContext context, AccountDBServer account, bool isPractice, long raidId)
    {
        var targetSeason = raidSeasonExcels.FirstOrDefault(x => x.SeasonId == account.ContentInfo.RaidDataInfo.SeasonId);
        var targetStage = raidStageExcels.FirstOrDefault(x => x.Id == raidId);

        var raidLobby = GetLobbyData(context, account);
        var raid = GetRaidData(context, account);

        var serverTime = GetRaidTimeTicks(account);

        if (raid == null)
        {
            account.ContentInfo.RaidDataInfo.LastReportHash = 0;
            context.Entry(account).Property(x => x.ContentInfo).IsModified = true;
            raid = new RaidDBServer()
            {
                AccountServerId = account.ServerId,
                Owner = new()
                {
                    AccountId = account.ServerId,
                    AccountName = account.Nickname,
                    CharacterId = account.RepresentCharacterServerId
                },
                ContentType = ContentType.Raid,
                RaidState = RaidStatus.Playing,
                SeasonId = account.ContentInfo.RaidDataInfo.SeasonId,
                UniqueId = raidId,
                BossGroup = targetStage.RaidBossGroup,
                BossDifficulty = targetStage.Difficulty,
                SecretCode = "0",
                Begin = serverTime,
                End = serverTime.AddMilliseconds(targetStage.RaidRoomLifeTime),
                PlayerCount = 1,
                IsPractice = isPractice,
                AccountLevelWhenCreateDB = account.Level,
                RaidBossDBs = RaidService.CreateRaidBosses(targetStage.BossCharacterId, characterStatExcels),
            };
            context.Raids.Add(raid);
        }
        else
        {
            raid.BossDifficulty = account.ContentInfo.RaidDataInfo.CurrentDifficulty;
            raid.UniqueId = raidId;
            raid.IsPractice = isPractice;
        }

        await context.SaveChangesAsync();
        raidLobby.PlayingRaidDB = raid;
        context.SingleRaidLobbyInfos.Update(raidLobby);
        await context.SaveChangesAsync();

        return raid;
    }

    public async Task<RaidBattleDBServer> CreateOrUpdateBattle(SchaleDataContext context, AccountDBServer account, long raidId)
    {
        var targetSeason = raidSeasonExcels.FirstOrDefault(x => x.SeasonId == account.ContentInfo.RaidDataInfo.SeasonId);
        var targetStage = raidStageExcels.FirstOrDefault(x => x.Id == raidId);
        var targetBoss = characterStatExcels.FirstOrDefault(y => y.CharacterId == targetStage.BossCharacterId.FirstOrDefault());

        var raidBattle = GetRaidBattleData(context, account);

        if (raidBattle == null)
        {
            raidBattle = new()
            {
                AccountServerId = account.ServerId,
                ContentType = ContentType.Raid,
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
        var targetSeason = raidSeasonExcels.FirstOrDefault(x => x.SeasonId == account.ContentInfo.RaidDataInfo.SeasonId);
        var targetStage = raidStageExcels.FirstOrDefault(x => x.Id == account.ContentInfo.RaidDataInfo.CurrentRaidUniqueId);

        var raidLobby = GetLobbyData(context, account);
        var raid = GetRaidData(context, account) ?? throw new WebAPIException(WebAPIErrorCode.RaidBattleNotFound);
        var raidBattle = GetRaidBattleData(context, account) ?? throw new WebAPIException(WebAPIErrorCode.RaidBattleNotFound);
        var raidSummary = GetRaidSummaryData(account, raid.ServerId, raidBattle.ServerId);

        if (summary?.RaidSummary?.RaidBossResults == null || summary.RaidSummary.RaidBossResults.Any(x => x.RaidDamage == null || x.RaidDamage.Index < 0 || x.RaidDamage.Index >= raid.RaidBossDBs.Count))
            throw new WebAPIException(WebAPIErrorCode.RaidBattleNotFound);
        raidLobby.PlayingRaidDB = raid;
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
                SeasonId = account.ContentInfo.RaidDataInfo.SeasonId,
                RaidStageId = account.ContentInfo.RaidDataInfo.CurrentRaidUniqueId,
                ContentType = ContentTypeSummary.Raid,
                RaidDBId = raid.ServerId,
                BattleRaidDBId = raidBattle.ServerId,
                Difficulty = account.ContentInfo.RaidDataInfo.CurrentDifficulty,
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
        context.SingleRaidLobbyInfos.Update(raidLobby);
        await context.SaveChangesAsync();

        bool raidCleared = raid != null && raid.RaidBossDBs.All(b => b.BossCurrentHP == 0);
        return raidCleared;
    }

    public async Task EndBossBattle(SchaleDataContext context, AccountDBServer account, RaidStatus raidStatus, long totalScore = 0)
    {
        var raidLobby = GetLobbyData(context, account);
        var raids = GetRaidData(context, account);
        var battles = GetRaidBattleData(context, account);
        if (raids == null || battles == null || raidLobby == null)
            return;
        var raidSummary = GetRaidSummaryData(account, raids.ServerId, battles.ServerId);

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

        context.SingleRaidLobbyInfos.Update(raidLobby);
        context.Raids.Update(raids);
        context.RaidBattles.Update(battles);

        account.ContentInfo.RaidDataInfo.TimeBonus = 0;
        context.Entry(account).Property(x => x.ContentInfo).IsModified = true;

        await context.SaveChangesAsync();
    }
}
