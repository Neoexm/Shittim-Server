using BlueArchiveAPI.Services;
using Schale.Data;
using Schale.MX.NetworkProtocol;
using Shittim_Server.Core;

namespace Shittim_Server.Core.NetworkProtocol.Handlers;

public class OpenConditionHandler : ProtocolHandlerBase
{
    private readonly ISessionKeyService _sessionService;

    public OpenConditionHandler(
        IProtocolHandlerRegistry registry,
        ISessionKeyService sessionService) : base(registry)
    {
        _sessionService = sessionService;
    }

    [ProtocolHandler(Protocol.OpenCondition_List)]
    public async Task<OpenConditionListResponse> List(
        SchaleDataContext db,
        OpenConditionListRequest request,
        OpenConditionListResponse response)
    {
        await _sessionService.GetAuthenticatedUser(db, request.SessionKey);

        // same content set the auth/sync StaticOpenConditions dictionary covers
        response.ConditionContents = [.. AccountHandler.BuildStaticOpenConditions().Keys];

        return response;
    }

    [ProtocolHandler(Protocol.OpenCondition_Set)]
    public async Task<OpenConditionSetResponse> Set(
        SchaleDataContext db,
        OpenConditionSetRequest request,
        OpenConditionSetResponse response)
    {
        await _sessionService.GetAuthenticatedUser(db, request.SessionKey);

        // the client evaluates its own open conditions; nothing server-side to update
        response.ConditionDBs = request.ConditionDB != null ? [request.ConditionDB] : [];

        return response;
    }

    [ProtocolHandler(Protocol.OpenCondition_EventList)]
    public async Task<OpenConditionEventListResponse> EventList(
        SchaleDataContext db,
        OpenConditionEventListRequest request,
        OpenConditionEventListResponse response)
    {
        await _sessionService.GetAuthenticatedUser(db, request.SessionKey);

        response.ConquestTiles = new();
        response.WorldRaidLocalBossDBs = new();
        // Official OpenCondition_EventList responses carry no StaticOpenConditions
        // (that dict only appears on Account_Auth / Account_LoginSync).

        return response;
    }
}
