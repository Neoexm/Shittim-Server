using BlueArchiveAPI.Services;
using Newtonsoft.Json;
using Schale.Data;
using Schale.Data.GameModel;
using Schale.FlatData;
using Schale.MX.GameLogic.DBModel;
using Schale.MX.Logic.Battles;
using Schale.MX.NetworkProtocol;
using Shittim.Services;
using Shittim_Server.Core;
using Shittim_Server.GameClient;
using Shittim_Server.Services;

namespace Shittim_Server.Core.NetworkProtocol.Handlers;

public class PermanentRaidHandler : ProtocolHandlerBase
{
    private readonly ISessionKeyService _sessionService;
    private readonly ExcelTableService _excelService;

    public PermanentRaidHandler(
        IProtocolHandlerRegistry registry,
        ISessionKeyService sessionService,
        ExcelTableService excelService) : base(registry)
    {
        _sessionService = sessionService;
        _excelService = excelService;
    }

    [ProtocolHandler(Protocol.PermanentRaid_Lobby)]
    public async Task<PermanentRaidLobbyResponse> Lobby(
        SchaleDataContext db,
        PermanentRaidLobbyRequest request,
        PermanentRaidLobbyResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);

        // MaxValue lock dates read as "the lock never starts", so every managed group stays open.
        response.BossManageDBs = _excelService.GetTable<PermanentRaidManageExcelT>()
            .Select(x => new PermanentRaidBossManageDB { GroupType = x.Type, LockStartDate = DateTime.MaxValue, LockEndDate = DateTime.MaxValue })
            .ToList();
        response.BestScoreHistoryDBs = account.ContentInfo.PermanentRaidBestScores
            .Select(x => new PermanentRaidBestScoreHistoryDB { StageId = x.Key, Score = x.Value, ClearDeckDBs = [] }).ToList();
        var battle = account.ContentInfo.PermanentRaidBattle;
        if (battle?.Status == RaidStatus.Playing && battle.EndDate > account.GameSettings.ServerDateTime())
            response.BattleHistoryDB = battle;

        return response;
    }

    [ProtocolHandler(Protocol.PermanentRaid_EnterBattle)]
    public async Task<PermanentRaidEnterBattleResponse> EnterBattle(
        SchaleDataContext db,
        PermanentRaidEnterBattleRequest request,
        PermanentRaidEnterBattleResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);
        var now = account.GameSettings.ServerDateTime();
        var stage = _excelService.GetTable<RaidStageExcelT>().FirstOrDefault(x => x.Id == request.StageId);
        if (stage == null || stage.BossCharacterId is not { Count: > 0 } || stage.RaidRoomLifeTime <= 0 ||
            !_excelService.GetTable<PermanentRaidManageExcelT>().Any(x => x.Type == stage.RaidBossGroupType && x.OpenRaidBossGroup?.Contains(stage.RaidBossGroup) == true))
            throw new WebAPIException(WebAPIErrorCode.PermanentRaidDataNotFound);

        var assistId = request.AssistUseInfo?.CharacterDBId ?? 0;
        if (assistId != 0)
        {
            var assist = SchaleService.GetAssistCharacter(EchelonType.PermanentRaid).FirstOrDefault(x => x.AssistCharacterServerId == assistId);
            if (assist == null)
                throw new WebAPIException(WebAPIErrorCode.ClanAssistNotValidUse);

            var selected = JsonConvert.DeserializeObject<AssistCharacterDB>(JsonConvert.SerializeObject(assist));
            response.AssistCharacterDB = RaidService.FinishingAssistCharacterInfo(selected, request.AssistUseInfo!);
            response.AssistCharacterDB.EchelonType = EchelonType.PermanentRaid;
        }

        var battle = account.ContentInfo.PermanentRaidBattle;
        if (battle?.Status == RaidStatus.Playing && battle.StageId == stage.Id && battle.EndDate > now)
        {
            if (battle.AssistCharacterDBId != assistId)
            {
                battle.AssistCharacterDBId = assistId;
                await db.SaveChangesAsync();
            }
            response.BattleHistoryDB = battle;
            return response;
        }

        var stats = _excelService.GetTable<CharacterStatExcelT>();
        var bosses = stage.BossCharacterId.Select((id, index) => new RaidBossDB
        {
            ContentType = ContentType.Raid,
            BossIndex = index,
            BossCurrentHP = stats.FirstOrDefault(x => x.CharacterId == id)?.MaxHP100 ?? 0
        }).ToList();
        if (bosses.Any(x => x.BossCurrentHP <= 0))
            throw new WebAPIException(WebAPIErrorCode.PermanentRaidDataNotFound);

        battle = new PermanentRaidBattleHistoryDB
        {
            StageId = stage.Id,
            StartDate = now,
            EndDate = now.AddMilliseconds(stage.RaidRoomLifeTime),
            Status = RaidStatus.Playing,
            AssistCharacterDBId = assistId,
            RaidBossDBs = bosses,
            ParticipateCharacterUniqueIds = [],
            RaidBattleDB = new RaidBattleDB
            {
                ContentType = ContentType.Raid,
                RaidUniqueId = stage.Id,
                CurrentBossHP = bosses[0].BossCurrentHP,
                RaidMembers = [new() { AccountId = account.ServerId, AccountName = account.Nickname, CharacterId = account.RepresentCharacterServerId, DamageCollection = [] }]
            }
        };
        account.ContentInfo.PermanentRaidBattle = battle;
        account.ContentInfo.PermanentRaidLastScore = null;
        account.ContentInfo.PermanentRaidLastBattleHash = 0;
        await db.SaveChangesAsync();

        response.BattleHistoryDB = battle;
        return response;
    }

    [ProtocolHandler(Protocol.PermanentRaid_EndBattle)]
    public async Task<PermanentRaidEndBattleResponse> EndBattle(
        SchaleDataContext db,
        PermanentRaidEndBattleRequest request,
        PermanentRaidEndBattleResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);
        var state = account.ContentInfo;
        var battle = state.PermanentRaidBattle;
        var stage = _excelService.GetTable<RaidStageExcelT>().FirstOrDefault(x => x.Id == battle?.StageId);
        var summary = request.Summary;
        if (battle == null || stage == null || summary == null ||
            (summary.StageId != 0 && summary.StageId != stage.Id && summary.StageId != stage.GroundId))
            throw new WebAPIException(WebAPIErrorCode.PermanentRaidDataNotFound);

        var hash = summary.HashKey != 0 ? summary.HashKey : request.Hash;
        if (battle.Status == RaidStatus.Playing && (hash == 0 || state.PermanentRaidLastBattleHash != hash))
        {
            var cleared = !summary.IsAbort && summary.EndType == BattleEndType.Clear && summary.Winner == GroupTag.Group01;
            battle.Status = cleared ? RaidStatus.Clear : RaidStatus.Playing;
            if (cleared)
                battle.EndDate = account.GameSettings.ServerDateTime();
            var party = summary.Group01Summary;
            battle.ParticipateCharacterUniqueIds = (battle.ParticipateCharacterUniqueIds ?? []).Concat((party?.Heroes ?? []).Concat(party?.Supporters ?? [])
                .Select(x => x.CharacterId)).Where(x => x != 0).Distinct().ToList();

            if (!cleared && summary.RaidSummary?.RaidBossResults != null)
            {
                foreach (var result in summary.RaidSummary.RaidBossResults)
                {
                    var index = result.RaidDamage.Index;
                    if (index < 0 || index >= battle.RaidBossDBs!.Count)
                        throw new WebAPIException(WebAPIErrorCode.PermanentRaidDataNotFound);
                    var boss = battle.RaidBossDBs[index];
                    boss.BossCurrentHP = Math.Max(0, boss.BossCurrentHP - Math.Max(0, result.RaidDamage.GivenDamage));
                    boss.BossGroggyPoint += Math.Max(0, result.RaidDamage.GivenGroggyPoint);
                    battle.RaidBattleDB!.RaidBossIndex = index;
                    battle.RaidBattleDB.CurrentBossHP = boss.BossCurrentHP;
                    battle.RaidBattleDB.CurrentBossGroggy = boss.BossGroggyPoint;
                    battle.RaidBattleDB.CurrentBossAIPhase = result.AIPhase;
                    battle.RaidBattleDB.SubPartsHPs = result.SubPartsHPs;
                    if (boss.BossCurrentHP == 0 && index + 1 < battle.RaidBossDBs.Count)
                    {
                        battle.RaidBattleDB.RaidBossIndex = index + 1;
                        battle.RaidBattleDB.CurrentBossHP = battle.RaidBossDBs[index + 1].BossCurrentHP;
                        battle.RaidBattleDB.CurrentBossGroggy = battle.RaidBossDBs[index + 1].BossGroggyPoint;
                    }
                }
            }

            var score = new RaidScoreInfo { BestRankingPoint = state.PermanentRaidBestScores.GetValueOrDefault(stage.Id) };
            if (cleared)
            {
                battle.RaidBattleDB!.IsClear = true;
                battle.RaidBattleDB.CurrentBossHP = 0;
                foreach (var boss in battle.RaidBossDBs!)
                    boss.BossCurrentHP = 0;

                score.ClearTimePoint = Math.Max(0, MathService.CalculateTimeScore(Math.Max(0, summary.EndFrame) / 30f, stage.PerSecondMinusScore));
                score.HPPercentScorePoint = stage.HPPercentScore;
                score.DefaultClearPoint = stage.DefaultClearScore;
                score.RankingPoint = score.ClearTimePoint + score.HPPercentScorePoint + score.DefaultClearPoint;
                score.BestRankingPoint = Math.Max(score.BestRankingPoint, score.RankingPoint);
                state.PermanentRaidBestScores[stage.Id] = score.BestRankingPoint;
            }

            state.PermanentRaidLastScore = score;
            state.PermanentRaidLastBattleHash = hash;
            await db.SaveChangesAsync();
        }

        response.ScoreInfo = state.PermanentRaidLastScore;
        response.BattleHistoryDB = battle;
        return response;
    }

    [ProtocolHandler(Protocol.PermanentRaid_GiveUp)]
    public async Task<PermanentRaidGiveUpResponse> GiveUp(
        SchaleDataContext db,
        PermanentRaidGiveUpRequest request,
        PermanentRaidGiveUpResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);
        account.ContentInfo.PermanentRaidBattle = null;
        account.ContentInfo.PermanentRaidLastScore = null;
        account.ContentInfo.PermanentRaidLastBattleHash = 0;
        await db.SaveChangesAsync();
        return response;
    }
}
