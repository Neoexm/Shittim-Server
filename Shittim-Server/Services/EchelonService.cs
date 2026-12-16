using Microsoft.EntityFrameworkCore;
using Schale.Data;
using Schale.Data.GameModel;
using Schale.FlatData;
using Schale.MX.NetworkProtocol;

namespace Shittim_Server.Services;

public class EchelonService
{
    internal const int PresetGroupCount = 4;
    internal const int PresetSlotCount = 5;

    public static EchelonDBServer GetEchelon(SchaleDataContext context, EchelonDBServer echelonData)
    {
        return context.Echelons.FirstOrDefault(e =>
            e.AccountServerId == echelonData.AccountServerId &&
            e.EchelonType == echelonData.EchelonType &&
            e.EchelonNumber == echelonData.EchelonNumber &&
            e.ExtensionType == echelonData.ExtensionType
        );
    }

    public static EchelonPresetDBServer GetEchelonPreset(SchaleDataContext context, long accountId, EchelonPresetDBServer echelonData)
    {
        return context.EchelonPresets.FirstOrDefault(e =>
            e.AccountServerId == accountId &&
            e.ExtensionType == echelonData.ExtensionType &&
            e.Index == echelonData.Index && 
            e.GroupIndex == echelonData.GroupIndex
        );
    }
    
    public static EchelonPresetGroupDBServer GetEchelonPresetGroup(SchaleDataContext context, long accountId, EchelonPresetDBServer echelonData)
    {
        return context.EchelonPresetGroups.FirstOrDefault(e =>
            e.AccountServerId == accountId &&
            e.ExtensionType == echelonData.ExtensionType &&
            e.GroupIndex == echelonData.GroupIndex
        );
    }

    internal static List<EchelonPresetGroupDBServer> EnsurePresetGroups(SchaleDataContext context, long accountId, EchelonExtensionType extension)
    {
        if (extension != EchelonExtensionType.Base && extension != EchelonExtensionType.Extension)
            throw new WebAPIException(WebAPIErrorCode.EchelonPresetInvalidSave);

        var savedGroups = context.GetAccountEchelonPresetGroups(accountId)
            .Where(x => x.ExtensionType == extension || extension == EchelonExtensionType.Base && x.ExtensionType == null)
            .OrderBy(x => x.ServerId).ToList().ToLookup(x => x.GroupIndex ?? 0);
        var savedPresets = context.GetAccountEchelonPresets(accountId)
            .Where(x => x.ExtensionType == extension || extension == EchelonExtensionType.Base && x.ExtensionType == null)
            .OrderBy(x => x.ServerId).ToList().ToLookup(x => (x.GroupIndex, x.Index));
        var groups = new List<EchelonPresetGroupDBServer>();
        var strikerSlots = extension == EchelonExtensionType.Base ? 4 : 6;
        var specialSlots = extension == EchelonExtensionType.Base ? 2 : 4;

        for (var groupIndex = 0; groupIndex < PresetGroupCount; groupIndex++)
        {
            var group = savedGroups[groupIndex].FirstOrDefault();
            if (group == null)
            {
                group = new EchelonPresetGroupDBServer { GroupLabel = $"Group {groupIndex + 1}" };
                context.AddEchelonPresetGroups(accountId, group);
            }

            group.GroupIndex = groupIndex;
            group.ExtensionType = extension;
            var presets = group.PresetDBs != null ? new Dictionary<int, EchelonPresetDBServer>(group.PresetDBs) : [];
            for (var index = 0; index < PresetSlotCount; index++)
            {
                var preset = savedPresets[(groupIndex, index)].FirstOrDefault();
                if (preset == null)
                {
                    preset = presets.GetValueOrDefault(index) ?? new EchelonPresetDBServer { Label = $"Preset {index + 1}" };
                    preset.ServerId = 0;
                    context.AddEchelonPresets(accountId, preset);
                }

                preset.GroupIndex = groupIndex;
                preset.Index = index;
                preset.ExtensionType = extension;
                preset.StrikerUniqueIds = PadPreset(preset.StrikerUniqueIds, strikerSlots);
                preset.SpecialUniqueIds = PadPreset(preset.SpecialUniqueIds, specialSlots);
                preset.CombatStyleIndex = PadPreset(preset.CombatStyleIndex, strikerSlots + specialSlots);
                preset.MulliganUniqueIds ??= [];
                presets[index] = preset;
            }

            group.PresetDBs = presets;
            groups.Add(group);
        }

        return groups;
    }

    private static T[] PadPreset<T>(T[]? values, int length)
    {
        if (values?.Length >= length)
            return values;

        var padded = new T[length];
        values?.CopyTo(padded, 0);
        return padded;
    }

    public static async Task<EchelonDBServer?> GetConcentratedCampaignEchelon(
        SchaleDataContext context, 
        long accountId, 
        long echelonNum)
    {
        return await context.Echelons
            .FirstOrDefaultAsync(e =>
                e.AccountServerId == accountId &&
                e.EchelonType == EchelonType.Adventure &&
                e.EchelonNumber == echelonNum &&
                e.ExtensionType == EchelonExtensionType.Base
            );
    }

    public static EchelonDBServer GetArenaAttackEchelon(SchaleDataContext context, long accountId)
    {
        return context.Echelons.OrderBy(e => e.ServerId).LastOrDefault(e =>
            e.AccountServerId == accountId &&
            e.EchelonType == EchelonType.ArenaAttack &&
            e.EchelonNumber == 1 &&
            e.ExtensionType == EchelonExtensionType.Base
        );
    }
    
    public static EchelonDBServer GetArenaDefenseEchelon(SchaleDataContext context, long accountId)
    {
        return context.Echelons.OrderBy(x => x.ServerId).LastOrDefault(x =>
            x.AccountServerId == accountId &&
            x.EchelonType == EchelonType.ArenaDefence &&
            x.EchelonNumber == 1 &&
            x.ExtensionType == EchelonExtensionType.Base
        );
    }
}
