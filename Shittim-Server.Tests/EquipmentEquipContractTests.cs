using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Schale.MX.GameLogic.DBModel;
using Schale.MX.NetworkProtocol;
using Xunit;

namespace Shittim_Server.Tests;

public class EquipmentEquipContractTests
{
    [Fact]
    public void EquipResponseCarriesTheRemovedEquipmentId()
    {
        var packet = JObject.Parse(JsonConvert.SerializeObject(new EquipmentItemEquipResponse
        {
            CharacterDB = new CharacterDB { ServerId = 45, EquipmentServerIds = [123] },
            EquipmentDBs = [new EquipmentDB { ServerId = 123 }],
            RemovedEquipmentServerId = 123
        }));

        Assert.Equal(123, (long)packet["RemovedEquipmentServerId"]!);
        Assert.Equal(45, (long)packet["CharacterDB"]!["ServerId"]!);
        Assert.Equal(123, (long)packet["EquipmentDBs"]![0]!["ServerId"]!);
    }
}
