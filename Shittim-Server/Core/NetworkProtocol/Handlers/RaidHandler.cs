using AutoMapper;
using Microsoft.EntityFrameworkCore;
using BlueArchiveAPI.Services;
using Schale.Data;
using Schale.Data.GameModel;
using Schale.Data.ModelMapping;
using Schale.MX.NetworkProtocol;
using Schale.MX.GameLogic.Parcel;
using Schale.MX.GameLogic.DBModel;
using Schale.MX.Core.Math;
using Schale.FlatData;
using Shittim_Server.Core;
using Shittim_Server.Services;
using Shittim.Services;
using Shittim_Server.GameClient;

namespace Shittim_Server.Core.NetworkProtocol.Handlers;

public class RaidHandler : ProtocolHandlerBase
{
    private readonly ISessionKeyService _sessionService;
    private readonly ExcelTableService _excelService;
    private readonly IMapper _mapper;
    private readonly RaidManager _raidManager;
    private readonly ParcelHandler _parcelHandler;

    public RaidHandler(
        IProtocolHandlerRegistry registry,
        ISessionKeyService sessionService,
        ExcelTableService excelService,
        IMapper mapper,
        RaidManager raidManager,
        ParcelHandler parcelHandler) : base(registry)
    {
        _sessionService = sessionService;
        _excelService = excelService;
        _mapper = mapper;
        _raidManager = raidManager;
        _parcelHandler = parcelHandler;
    }

    [ProtocolHandler(Protocol.Raid_Login)]
    public async Task<RaidLoginResponse> Login(
        SchaleDataContext db,
        RaidLoginRequest request,
        RaidLoginResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);
        response.SeasonType = RaidManager.SeasonFor(_excelService, account).State;
        return response;
    }

    [ProtocolHandler(Protocol.Raid_Lobby)]
    public async Task<RaidLobbyResponse> Lobby(
        SchaleDataContext db,
        RaidLobbyRequest request,
        RaidLobbyResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);

        var raidLobby = await _raidManager.GetUpdatedLobby(db, account);

        response.SeasonType = RaidManager.SeasonFor(_excelService, account).State;
        response.RaidLobbyInfoDB = raidLobby.ToMap(_mapper);
        response.AccountCurrencyDB = db.GetAccountCurrencies(account.ServerId).FirstMapTo(_mapper);
        response.ServerTimeTicks = _raidManager.GetRaidTimeTicks(account).Ticks;

        return response;
    }

    [ProtocolHandler(Protocol.Raid_List)]
    public async Task<RaidListResponse> List(
        SchaleDataContext db,
        RaidListRequest request,
        RaidListResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);

        // no other players to browse: the only room that can exist is this account's own run, handed back so the client can rejoin it
        var playing = _raidManager.GetRaidData(db, account);

        response.CreateRaidDBs = [];
        response.EnterRaidDBs = playing != null ? [playing.ToMap(_mapper)] : [];
        response.ListRaidDBs = [];
        response.ServerTimeTicks = _raidManager.GetRaidTimeTicks(account).Ticks;

        return response;
    }

    [ProtocolHandler(Protocol.Raid_Search)]
    public async Task<RaidSearchResponse> Search(
        SchaleDataContext db,
        RaidSearchRequest request,
        RaidSearchResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);

        response.RaidDBs = [];
        response.ServerTimeTicks = _raidManager.GetRaidTimeTicks(account).Ticks;

        return response;
    }

    [ProtocolHandler(Protocol.Raid_CompleteList)]
    public async Task<RaidCompleteListResponse> CompleteList(
        SchaleDataContext db,
        RaidCompleteListRequest request,
        RaidCompleteListResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);

        var seasonId = account.ContentInfo.RaidDataInfo.SeasonId;
        var raidLobby = _raidManager.GetLobbyData(db, account);

        response.RaidDBs = db.GetAccountRaids(account.ServerId)
            .Where(x => x.ContentType == ContentType.Raid && x.SeasonId == seasonId && x.RaidState != RaidStatus.Playing && !x.IsPractice)
            .ToMapList(_mapper);
        response.StackedDamage = db.GetAccountRaidBattles(account.ServerId)
            .Where(x => x.ContentType == ContentType.Raid && x.IsClear).AsEnumerable()
            .Sum(b => b.RaidMembers.Sum(m => m.DamageCollection.Sum(d => d.GivenDamage)));
        response.ReceiveRewardId = raidLobby.ReceiveRewardIds;
        response.CurSeasonUniqueId = seasonId;
        response.ServerTimeTicks = _raidManager.GetRaidTimeTicks(account).Ticks;

        return response;
    }

    [ProtocolHandler(Protocol.Raid_Detail)]
    public async Task<RaidDetailResponse> Detail(
        SchaleDataContext db,
        RaidDetailRequest request,
        RaidDetailResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);

        var raid = db.GetAccountRaids(account.ServerId).FirstOrDefault(x => x.ServerId == request.RaidServerId);
        // battle rows are reused per run, so the same stage played twice leaves two of them - the newest belongs to this raid
        var battle = db.GetAccountRaidBattles(account.ServerId)
            .Where(x => x.RaidUniqueId == raid.UniqueId)
            .OrderByDescending(x => x.ServerId).FirstOrDefault();

        response.RaidDetailDB = new RaidDetailDB
        {
            RaidUniqueId = raid.UniqueId,
            EndDate = raid.End,
            DamageTable = battle.RaidMembers.Select(m => new RaidPlayerInfoDB
            {
                RaidServerId = raid.ServerId,
                AccountId = m.AccountId,
                Nickname = m.AccountName,
                CharacterId = m.CharacterId,
                JoinDate = raid.Begin,
                DamageAmount = m.DamageCollection.Sum(d => d.GivenDamage)
            }).ToList()
        };
        response.ParticipateCharacterServerIds = raid.ParticipateCharacterServerIds.TryGetValue(account.ServerId, out var ids) ? ids : [];
        response.ServerTimeTicks = _raidManager.GetRaidTimeTicks(account).Ticks;

        return response;
    }

    [ProtocolHandler(Protocol.Raid_CreateBattle)]
    public async Task<RaidCreateBattleResponse> CreateBattle(
        SchaleDataContext db,
        RaidCreateBattleRequest request,
        RaidCreateBattleResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);
        await using var transaction = await db.Database.BeginTransactionAsync();
        var schedule = RaidManager.SeasonFor(_excelService, account);
        if (schedule.State != RaidSeasonType.Open)
            throw new WebAPIException(WebAPIErrorCode.RaidSeasonNotOpen);

        var stage = _excelService.GetTable<RaidStageExcelT>().FirstOrDefault(x => x.Id == request.RaidUniqueId);
        if (stage == null || stage.BossCharacterId.Count == 0 || stage.RaidRoomLifeTime <= 0 || !schedule.Season.OpenRaidBossGroup.Contains(stage.RaidBossGroup))
            throw new WebAPIException(WebAPIErrorCode.RaidExcelDataNotFound);

        await _raidManager.GetUpdatedLobby(db, account);
        var active = _raidManager.GetRaidData(db, account);
        if (active != null && (active.End <= _raidManager.GetRaidTimeTicks(account) || active.SeasonId != schedule.Season.SeasonId))
        {
            await _raidManager.EndBossBattle(db, account, RaidStatus.Close);
            active = null;
        }
        if (active != null && (active.UniqueId != stage.Id || active.IsPractice != request.IsPractice))
            throw new WebAPIException(WebAPIErrorCode.RaidRoomCanNotCreate);

        var currency = db.GetAccountCurrencies(account.ServerId).First();
        if (active == null && !request.IsPractice)
        {
            if (currency.CurrencyDict.GetValueOrDefault(CurrencyTypes.RaidTicket) <= 0)
                throw new WebAPIException(WebAPIErrorCode.RaidTicketZero);
            currency.CurrencyDict[CurrencyTypes.RaidTicket]--;
            currency.UpdateTimeDict[CurrencyTypes.RaidTicket] = account.GameSettings.ServerDateTime();
        }

        account.ContentInfo.RaidDataInfo.CurrentRaidUniqueId = request.RaidUniqueId;
        account.ContentInfo.RaidDataInfo.CurrentDifficulty = stage.Difficulty;

        db.Entry(account).Property(x => x.ContentInfo).IsModified = true;
        await db.SaveChangesAsync();

        var raidDB = await _raidManager.CreateOrUpdateRaid(db, account, request.IsPractice, request.RaidUniqueId);
        var raidBattleDB = await _raidManager.CreateOrUpdateBattle(db, account, request.RaidUniqueId);

        response.RaidDB = raidDB.ToMap(_mapper);
        response.RaidBattleDB = raidBattleDB.ToMap(_mapper);
        response.AccountCurrencyDB = db.GetAccountCurrencies(account.ServerId).FirstMapTo(_mapper);
        response.ServerTimeTicks = _raidManager.GetRaidTimeTicks(account).Ticks;
        response.MissionProgressDBs = [];

        if (request.AssistUseInfo != null)
        {
            response.AssistCharacterDB = RaidService.FinishingAssistCharacterInfo(
                SchaleService.GetAssistCharacter(request.AssistUseInfo.EchelonType)
                    .FirstOrDefault(x => x.AssistCharacterServerId == request.AssistUseInfo.CharacterDBId),
                request.AssistUseInfo);
        }

        await transaction.CommitAsync();
        return response;
    }

    [ProtocolHandler(Protocol.Raid_EnterBattle)]
    public async Task<RaidEnterBattleResponse> EnterBattle(
        SchaleDataContext db,
        RaidEnterBattleRequest request,
        RaidEnterBattleResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);

        var raidDB = _raidManager.GetRaidData(db, account) ?? throw new WebAPIException(WebAPIErrorCode.RaidBattleNotFound);
        var raidBattleDB = _raidManager.GetRaidBattleData(db, account) ?? throw new WebAPIException(WebAPIErrorCode.RaidBattleNotFound);
        if (raidDB.End <= _raidManager.GetRaidTimeTicks(account))
            throw new WebAPIException(WebAPIErrorCode.RaidBattleNotFound);

        response.RaidDB = raidDB.ToMap(_mapper);
        response.RaidBattleDB = raidBattleDB.ToMap(_mapper);
        response.AccountCurrencyDB = db.GetAccountCurrencies(account.ServerId).FirstMapTo(_mapper);
        response.ServerTimeTicks = _raidManager.GetRaidTimeTicks(account).Ticks;
        response.MissionProgressDBs = [];

        if (request.AssistUseInfo != null)
        {
            response.AssistCharacterDB = RaidService.FinishingAssistCharacterInfo(
                SchaleService.GetAssistCharacter(request.AssistUseInfo.EchelonType)
                    .FirstOrDefault(x => x.AssistCharacterServerId == request.AssistUseInfo.CharacterDBId),
                request.AssistUseInfo);
        }

        return response;
    }

    [ProtocolHandler(Protocol.Raid_BattleUpdate)]
    public async Task<RaidBattleUpdateResponse> BattleUpdate(
        SchaleDataContext db,
        RaidBattleUpdateRequest request,
        RaidBattleUpdateResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);

        var raid = _raidManager.GetRaidData(db, account) ?? throw new WebAPIException(WebAPIErrorCode.RaidBattleNotFound);
        var raidBattle = _raidManager.GetRaidBattleData(db, account) ?? throw new WebAPIException(WebAPIErrorCode.RaidBattleNotFound);
        var targetStage = _excelService.GetTable<RaidStageExcelT>().FirstOrDefault(x => x.Id == raidBattle.RaidUniqueId);
        if (targetStage == null || request.RaidBossIndex < 0 || request.RaidBossIndex >= targetStage.BossCharacterId.Count || request.RaidBossIndex >= raid.RaidBossDBs.Count)
            throw new WebAPIException(WebAPIErrorCode.RaidBattleUpdateFail);
        var targetBoss = _excelService.GetTable<CharacterStatExcelT>().FirstOrDefault(x => x.CharacterId == targetStage.BossCharacterId[request.RaidBossIndex]);

        // mid-battle checkpoint so a crashed client re-enters at the boss's live HP; the member damage table settles from the battle summary at EndBattle
        raidBattle.RaidBossIndex = request.RaidBossIndex;
        raidBattle.CurrentBossHP = Math.Min(raid.RaidBossDBs[request.RaidBossIndex].BossCurrentHP, Math.Max(0, targetBoss.MaxHP100 - request.CumulativeDamage));
        raidBattle.CurrentBossGroggy = request.CumulativeGroggyPoint;
        db.RaidBattles.Update(raidBattle);
        await db.SaveChangesAsync();

        response.RaidBattleDB = raidBattle.ToMap(_mapper);

        return response;
    }

    [ProtocolHandler(Protocol.Raid_EndBattle)]
    public async Task<RaidEndBattleResponse> EndBattle(
        SchaleDataContext db,
        RaidEndBattleRequest request,
        RaidEndBattleResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);
        await using var transaction = await db.Database.BeginTransactionAsync();
        var raid = _raidManager.GetRaidData(db, account) ?? throw new WebAPIException(WebAPIErrorCode.RaidBattleNotFound);
        var reportHash = request.Summary?.HashKey ?? 0;
        if (reportHash != 0 && account.ContentInfo.RaidDataInfo.LastReportHash == reportHash)
            return response;

        bool isCleared = await _raidManager.SaveBattle(db, account, request.Summary, raid.IsPractice);
        account.ContentInfo.RaidDataInfo.LastReportHash = reportHash;

        if (!isCleared)
        {
            account.ContentInfo.RaidDataInfo.TimeBonus += request.Summary.EndFrame;
            db.Entry(account).Property(x => x.ContentInfo).IsModified = true;
            await db.SaveChangesAsync();
            response.ServerTimeTicks = _raidManager.GetRaidTimeTicks(account).Ticks;
            await transaction.CommitAsync();
            return response;
        }

        var targetStage = _raidManager.GetRaidStage(account);

        var totalTime = (request.Summary.EndFrame + account.ContentInfo.RaidDataInfo.TimeBonus) / 30f;
        var timeScore = MathService.CalculateTimeScore(totalTime, targetStage.PerSecondMinusScore);
        var hpPercentScorePoint = targetStage.HPPercentScore;
        var defaultClearPoint = targetStage.DefaultClearScore;

        var rankingPoint = Math.Max(0, timeScore) + hpPercentScorePoint + defaultClearPoint;

        if (!raid.IsPractice)
        {
            account.ContentInfo.RaidDataInfo.BestRankingPoint = rankingPoint > account.ContentInfo.RaidDataInfo.BestRankingPoint ?
                rankingPoint : account.ContentInfo.RaidDataInfo.BestRankingPoint;
            account.ContentInfo.RaidDataInfo.TotalRankingPoint += rankingPoint;
        }
        account.ContentInfo.RaidDataInfo.TimeBonus = 0;
        db.Entry(account).Property(x => x.ContentInfo).IsModified = true;
        await db.SaveChangesAsync();

        await _raidManager.EndBossBattle(db, account, RaidStatus.Clear, rankingPoint);
        await transaction.CommitAsync();

        response.RankingPoint = rankingPoint;
        response.BestRankingPoint = account.ContentInfo.RaidDataInfo.BestRankingPoint;
        response.ClearTimePoint = timeScore;
        response.HPPercentScorePoint = hpPercentScorePoint;
        response.DefaultClearPoint = defaultClearPoint;
        response.ServerTimeTicks = _raidManager.GetRaidTimeTicks(account).Ticks;

        return response;
    }

    [ProtocolHandler(Protocol.Raid_GiveUp)]
    public async Task<RaidGiveUpResponse> GiveUp(
        SchaleDataContext db,
        RaidGiveUpRequest request,
        RaidGiveUpResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);

        var giveUpRaid = new RaidGiveUpDB
        {
            Ranking = 1,
            RankingPoint = account.ContentInfo.RaidDataInfo.TotalRankingPoint,
            BestRankingPoint = account.ContentInfo.RaidDataInfo.BestRankingPoint
        };

        await _raidManager.EndBossBattle(db, account, RaidStatus.Close);

        response.RaidGiveUpDB = giveUpRaid;
        response.ServerTimeTicks = _raidManager.GetRaidTimeTicks(account).Ticks;

        return response;
    }

    [ProtocolHandler(Protocol.Raid_Reward)]
    public async Task<RaidRewardResponse> Reward(
        SchaleDataContext db,
        RaidRewardRequest request,
        RaidRewardResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);

        var raid = db.GetAccountRaids(account.ServerId).FirstOrDefault(x => x.ServerId == request.RaidServerId);

        response.RankingPoint = account.ContentInfo.RaidDataInfo.TotalRankingPoint;
        response.BestRankingPoint = account.ContentInfo.RaidDataInfo.BestRankingPoint;
        response.ServerTimeTicks = _raidManager.GetRaidTimeTicks(account).Ticks;

        // Clear is cleared-but-unclaimed; paying settles the row to Close so RewardAll cannot pay it again
        if (raid == null || raid.ContentType != ContentType.Raid || raid.IsPractice || raid.RaidState != RaidStatus.Clear)
            return response;

        var targetStage = _excelService.GetTable<RaidStageExcelT>().FirstOrDefault(x => x.Id == raid.UniqueId);
        var drops = RollStageRewards(targetStage.RaidRewardGroupId);
        raid.RaidState = RaidStatus.Close;
        var resolver = await _parcelHandler.BuildParcel(db, account, drops);
        await db.SaveChangesAsync();

        response.ParcelResultDB = resolver.ParcelResult;

        return response;
    }

    [ProtocolHandler(Protocol.Raid_RewardAll)]
    public async Task<RaidRewardAllResponse> RewardAll(
        SchaleDataContext db,
        RaidRewardAllRequest request,
        RaidRewardAllResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);

        var raidStageExcels = _excelService.GetTable<RaidStageExcelT>();
        var unclaimed = db.GetAccountRaids(account.ServerId)
            .Where(x => x.ContentType == ContentType.Raid && x.RaidState == RaidStatus.Clear && !x.IsPractice)
            .ToList();

        var drops = new List<ParcelResult>();
        foreach (var raid in unclaimed)
        {
            var targetStage = raidStageExcels.FirstOrDefault(x => x.Id == raid.UniqueId);
            drops.AddRange(RollStageRewards(targetStage.RaidRewardGroupId));
            raid.RaidState = RaidStatus.Close;
        }

        var resolver = await _parcelHandler.BuildParcel(db, account, drops);
        await db.SaveChangesAsync();

        response.ParcelResultDB = resolver.ParcelResult;
        response.ServerTimeTicks = _raidManager.GetRaidTimeTicks(account).Ticks;

        return response;
    }

    [ProtocolHandler(Protocol.Raid_Share)]
    public async Task<RaidShareResponse> Share(
        SchaleDataContext db,
        RaidShareRequest request,
        RaidShareResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);

        // there is no clan feed to post into, so sharing is just an echo
        response.RaidDB = db.GetAccountRaids(account.ServerId).FirstOrDefaultMapTo(x => x.ServerId == request.RaidServerId, _mapper);

        return response;
    }

    [ProtocolHandler(Protocol.Raid_OpponentList)]
    public async Task<RaidOpponentListResponse> OpponentList(
        SchaleDataContext db,
        RaidOpponentListRequest request,
        RaidOpponentListResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);
        var season = RaidManager.SeasonFor(_excelService, account).Season;
        var ranked = season == null ? [] : await _raidManager.Rankings(db, season);
        var cursor = request.Rank.GetValueOrDefault();
        if (!request.IsFirstRequest && cursor > 0)
            ranked = request.IsUpper ? ranked.Where(x => x.Rank < cursor).TakeLast(50).ToList() : ranked.Where(x => x.Rank > cursor).ToList();
        response.OpponentUserDBs = ranked.Take(50).ToList();
        response.ServerTimeTicks = _raidManager.GetRaidTimeTicks(account).Ticks;

        return response;
    }

    [ProtocolHandler(Protocol.Raid_RankingIndex)]
    public async Task<RaidRankingIndexResponse> RankingIndex(
        SchaleDataContext db,
        RaidRankingIndexRequest request,
        RaidRankingIndexResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);

        var season = RaidManager.SeasonFor(_excelService, account).Season;
        response.RankBrackets = season == null ? [] : db.RaidSummaries
            .Where(x => x.SeasonId == season.SeasonId && x.ContentType == ContentTypeSummary.Raid && !x.IsMock && x.BattleStatus == BattleStatus.Win)
            .Select(x => new { x.AccountServerId, x.Difficulty }).Distinct().AsEnumerable().GroupBy(x => x.Difficulty)
            .Select(x => new RaidRankBracket { Difficulty = x.Key, RankCount = x.Count() }).ToList();
        response.ServerTimeTicks = _raidManager.GetRaidTimeTicks(account).Ticks;

        return response;
    }

    [ProtocolHandler(Protocol.Raid_RankingReward)]
    public async Task<RaidRankingRewardResponse> RankingReward(
        SchaleDataContext db,
        RaidRankingRewardRequest request,
        RaidRankingRewardResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);

        var raidLobby = await _raidManager.GetUpdatedLobby(db, account);
        var targetSeason = _excelService.GetTable<RaidSeasonManageExcelT>().FirstOrDefault(x => x.SeasonId == account.ContentInfo.RaidDataInfo.SeasonId);
        var bracket = _excelService.GetTable<RaidRankingRewardExcelT>()
            .FirstOrDefault(x => x.RankingRewardGroupId == targetSeason.RankingRewardGroupId && x.RankStart <= raidLobby.Ranking && raidLobby.Ranking <= x.RankEnd);

        response.ReceivedRankingRewardId = raidLobby.ReceivedRankingRewardId;
        if (bracket == null || !raidLobby.CanReceiveRankingReward)
            return response;

        var parcels = bracket.RewardParcelType
            .Select((type, i) => new ParcelResult(type, bracket.RewardParcelUniqueId[i], bracket.RewardParcelAmount[i]))
            .ToList();
        raidLobby.ReceivedRankingRewardId = bracket.Id;
        raidLobby.CanReceiveRankingReward = false;
        db.SingleRaidLobbyInfos.Update(raidLobby);
        var resolver = await _parcelHandler.BuildParcel(db, account, parcels);
        await db.SaveChangesAsync();

        response.ReceivedRankingRewardId = bracket.Id;
        response.ParcelResultDB = resolver.ParcelResult;

        return response;
    }

    [ProtocolHandler(Protocol.Raid_SeasonReward)]
    public async Task<RaidSeasonRewardResponse> SeasonReward(
        SchaleDataContext db,
        RaidSeasonRewardRequest request,
        RaidSeasonRewardResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);

        var raidLobby = await _raidManager.GetUpdatedLobby(db, account);
        var targetSeason = _excelService.GetTable<RaidSeasonManageExcelT>().FirstOrDefault(x => x.SeasonId == account.ContentInfo.RaidDataInfo.SeasonId);

        var unclaimed = targetSeason.SeasonRewardId.Zip(targetSeason.StackedSeasonRewardGauge)
            .Where(x => x.Second <= raidLobby.TotalRankingPoint && !raidLobby.ReceiveRewardIds.Contains(x.First)).Select(x => x.First).ToList();
        var seasonRewardExcels = _excelService.GetTable<RaidStageSeasonRewardExcelT>();

        var parcels = new List<ParcelResult>();
        foreach (var id in unclaimed)
        {
            var row = seasonRewardExcels.FirstOrDefault(x => x.SeasonRewardId == id);
            if (row == null) continue;
            parcels.AddRange(row.SeasonRewardParcelType.Select((type, i) => new ParcelResult(type, row.SeasonRewardParcelUniqueId[i], row.SeasonRewardAmount[i])));
        }

        raidLobby.ReceiveRewardIds.AddRange(unclaimed);
        db.SingleRaidLobbyInfos.Update(raidLobby);
        var resolver = await _parcelHandler.BuildParcel(db, account, parcels);
        await db.SaveChangesAsync();

        response.ReceiveRewardIds = raidLobby.ReceiveRewardIds;
        response.ParcelResultDB = resolver.ParcelResult;

        return response;
    }

    [ProtocolHandler(Protocol.Raid_Sweep)]
    public async Task<RaidSweepResponse> Sweep(
        SchaleDataContext db,
        RaidSweepRequest request,
        RaidSweepResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);

        var schedule = RaidManager.SeasonFor(_excelService, account);
        if (schedule.State != RaidSeasonType.Open)
            throw new WebAPIException(WebAPIErrorCode.RaidSeasonNotOpen);
        var targetStage = _excelService.GetTable<RaidStageExcelT>().FirstOrDefault(x => x.Id == request.UniqueId && schedule.Season.OpenRaidBossGroup.Contains(x.RaidBossGroup));
        var best = db.RaidSummaries.Where(x => x.AccountServerId == account.ServerId && x.SeasonId == schedule.Season.SeasonId &&
            x.RaidStageId == request.UniqueId && x.ContentType == ContentTypeSummary.Raid && !x.IsMock && x.BattleStatus == BattleStatus.Win)
            .Max(x => (long?)x.Score) ?? 0;
        if (targetStage == null || best <= 0 || request.SweepCount <= 0)
            throw new WebAPIException(WebAPIErrorCode.RaidClearHistoryNotSave);
        var currency = db.GetAccountCurrencies(account.ServerId).First();
        if (currency.CurrencyDict.GetValueOrDefault(CurrencyTypes.RaidTicket) < request.SweepCount)
            throw new WebAPIException(WebAPIErrorCode.RaidTicketZero);
        currency.CurrencyDict[CurrencyTypes.RaidTicket] -= request.SweepCount;
        currency.UpdateTimeDict[CurrencyTypes.RaidTicket] = account.GameSettings.ServerDateTime();
        account.ContentInfo.RaidDataInfo.TotalRankingPoint += best * request.SweepCount;
        db.Entry(account).Property(x => x.ContentInfo).IsModified = true;

        var rewards = new List<List<ParcelInfo>>();
        var allDrops = new List<ParcelResult>();
        for (var i = 0; i < request.SweepCount; i++)
        {
            var run = RollStageRewards(targetStage.RaidRewardGroupId);
            rewards.Add(run.Select(r => new ParcelInfo
            {
                Key = new ParcelKeyPair { Type = r.Type, Id = r.Id },
                Amount = r.Amount,
                Multiplier = BasisPoint.One,
                Probability = BasisPoint.One
            }).ToList());
            allDrops.AddRange(run);
        }

        var resolver = await _parcelHandler.BuildParcel(db, account, allDrops);
        await db.SaveChangesAsync();

        response.TotalSeasonPoint = account.ContentInfo.RaidDataInfo.TotalRankingPoint;
        response.Rewards = rewards;
        response.ParcelResultDB = resolver.ParcelResult;
        response.ServerTimeTicks = _raidManager.GetRaidTimeTicks(account).Ticks;

        return response;
    }

    [ProtocolHandler(Protocol.Raid_GetBestTeam)]
    public async Task<RaidGetBestTeamResponse> GetBestTeam(
        SchaleDataContext db,
        RaidGetBestTeamRequest request,
        RaidGetBestTeamResponse response)
    {
        await _sessionService.GetAuthenticatedUser(db, request.SessionKey);

        response.RaidTeamSettingDBs = [];

        return response;
    }

    [ProtocolHandler(Protocol.Raid_Revive)]
    public async Task<RaidReviveResponse> Revive(
        SchaleDataContext db,
        RaidReviveRequest request,
        RaidReviveResponse response)
    {
        await _sessionService.GetAuthenticatedUser(db, request.SessionKey);
        return response;
    }

    [ProtocolHandler(Protocol.Raid_SeasonInfo)]
    public async Task<RaidSeasonInfoResponse> SeasonInfo(
        SchaleDataContext db,
        RaidSeasonInfoRequest request,
        RaidSeasonInfoResponse response)
    {
        await _sessionService.GetAuthenticatedUser(db, request.SessionKey);
        return response;
    }

    [ProtocolHandler(Protocol.WorldRaid_Lobby)]
    [ProtocolHandler(Protocol.WorldRaid_BossList)]
    [ProtocolHandler(Protocol.WorldRaid_EnterBattle)]
    [ProtocolHandler(Protocol.WorldRaid_BattleResult)]
    [ProtocolHandler(Protocol.WorldRaid_ReceiveReward)]
    [ProtocolHandler(Protocol.WorldRaid_UpdateCarrierSkill)]
    public async Task<ResponsePacket> RejectClosedWorldRaid(SchaleDataContext db, RequestPacket request, ResponsePacket response)
    {
        await _sessionService.GetAuthenticatedUser(db, request.SessionKey);
        throw new WebAPIException(WebAPIErrorCode.WorldRaidSeasonNotOpen);
    }

    private List<ParcelResult> RollStageRewards(long rewardGroupId) =>
        _excelService.GetTable<RaidStageRewardExcelT>()
            .Where(x => x.GroupId == rewardGroupId && MathService.GenerateProbability(x.ClearStageRewardProb))
            .Select(x => new ParcelResult(x.ClearStageRewardParcelType, x.ClearStageRewardParcelUniqueID, x.ClearStageRewardAmount))
            .ToList();
}
