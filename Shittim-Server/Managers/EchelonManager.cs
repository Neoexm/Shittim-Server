using AutoMapper;
using Shittim_Server.Services;
using Schale.Data;
using Schale.Data.GameModel;
using Schale.FlatData;
using Schale.MX.GameLogic.DBModel;
using Schale.MX.NetworkProtocol;

namespace Shittim_Server.Managers
{
    public class EchelonManager(IMapper _mapper)
    {
        private readonly IMapper mapper = _mapper;

        public async Task<EchelonDB> SaveEchelon(SchaleDataContext context, AccountDBServer account, EchelonDB echelonData)
        {
            echelonData.AccountServerId = account.ServerId;
            var echelon = mapper.Map<EchelonDBServer>(echelonData);
            var existing = EchelonService.GetEchelon(context, echelon);
            if (existing != null)
                echelon = mapper.Map(echelonData, existing);
            else
                context.AddEchelons(account.ServerId, echelon);

            await context.SaveChangesAsync();
            return mapper.Map<EchelonDB>(echelon);
        }

        public async Task<EchelonPresetDB> SaveEchelonPreset(SchaleDataContext context, AccountDBServer account, EchelonPresetDB? presetData)
        {
            if (presetData == null || presetData.GroupIndex < 0 || presetData.GroupIndex >= EchelonService.PresetGroupCount || presetData.Index < 0 || presetData.Index >= EchelonService.PresetSlotCount)
                throw new WebAPIException(WebAPIErrorCode.EchelonPresetInvalidSave);

            var strikerSlots = presetData.ExtensionType == EchelonExtensionType.Base ? 4 : 6;
            var specialSlots = presetData.ExtensionType == EchelonExtensionType.Base ? 2 : 4;
            if ((presetData.StrikerUniqueIds != null && presetData.StrikerUniqueIds.Length != strikerSlots) || (presetData.SpecialUniqueIds != null && presetData.SpecialUniqueIds.Length != specialSlots)
                || (presetData.CombatStyleIndex != null && presetData.CombatStyleIndex.Length != strikerSlots + specialSlots))
                throw new WebAPIException(WebAPIErrorCode.EchelonPresetInvalidSave);

            var groups = EchelonService.EnsurePresetGroups(context, account.ServerId, presetData.ExtensionType);
            var existing = groups[presetData.GroupIndex].PresetDBs![presetData.Index];
            existing.Label = presetData.Label ?? existing.Label;
            existing.StrikerUniqueIds = presetData.StrikerUniqueIds ?? existing.StrikerUniqueIds;
            existing.SpecialUniqueIds = presetData.SpecialUniqueIds ?? existing.SpecialUniqueIds;
            existing.CombatStyleIndex = presetData.CombatStyleIndex ?? existing.CombatStyleIndex;
            if (presetData.StrikerUniqueIds != null || presetData.SpecialUniqueIds != null)
            {
                existing.LeaderUniqueId = presetData.LeaderUniqueId;
                existing.TSSInteractionUniqueId = presetData.TSSInteractionUniqueId;
                existing.MulliganUniqueIds = presetData.MulliganUniqueIds ?? [];
            }

            await context.SaveChangesAsync();
            return mapper.Map<EchelonPresetDB>(existing);
        }
    }
}
