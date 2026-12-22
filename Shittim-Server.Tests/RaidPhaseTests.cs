using Schale.FlatData;
using Shittim_Server.Services;
using Xunit;

namespace Shittim_Server.Tests;

public class RaidPhaseTests
{
    [Fact]
    public void BinahLunaticKeepsTheBattlePhase()
    {
        var stats = new List<CharacterStatExcelT> { new() { CharacterId = 100, MaxHP100 = 23000000 } };
        Assert.Equal(1, RaidService.AIPhaseCheck(0, 12000000, 1, "Binah", Difficulty.Lunatic, [100], stats));
        Assert.Equal(2, RaidService.AIPhaseCheck(0, 4000000, 1, "Binah", Difficulty.Torment, [100], stats));
    }
}
