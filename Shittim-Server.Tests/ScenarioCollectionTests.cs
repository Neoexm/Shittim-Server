using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Schale.MX.NetworkProtocol;
using Shittim_Server.Controllers.Api;
using Shittim_Server.Core;
using Shittim_Server.Core.NetworkProtocol.Handlers;
using Xunit;

namespace Shittim_Server.Tests;

public class ScenarioCollectionTests
{
    [Fact]
    public void TheClientCanRequestScenarioCollectionsOnTheirOwn()
    {
        var registry = new ProtocolHandlerRegistry(null!, null!, NullLogger<ProtocolHandlerRegistry>.Instance);
        registry.RegisterHandlerType(typeof(ScenarioHandler));

        var protocol = (Protocol)19021;
        Assert.Equal(typeof(ScenarioCollectionRequest), registry.GetRequestType(protocol));
        Assert.Equal(typeof(ScenarioCollectionResponse), registry.GetResponseType(protocol));
        Assert.Equal(nameof(ScenarioHandler.Collection), registry.GetHandler(protocol)?.Name);

        var response = new ScenarioCollectionResponse { ScenarioCollectionDBs = [] };
        var json = JObject.Parse(JsonConvert.SerializeObject(response, GatewayController.OfficialPacketJsonSettings));
        Assert.Equal(19021, (int)json["Protocol"]!);
        Assert.Empty(Assert.IsType<JArray>(json["ScenarioCollectionDBs"]));
    }
}
