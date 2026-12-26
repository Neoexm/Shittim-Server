using BlueArchiveAPI.Services;
using Schale.Data;
using Schale.MX.NetworkProtocol;
using Shittim_Server.Core;
using Shittim_Server.Services;

namespace Shittim_Server.Core.NetworkProtocol.Handlers;

public class SNSHandler(IProtocolHandlerRegistry registry, ISessionKeyService sessionService, ExcelTableService excel) : ProtocolHandlerBase(registry)
{
    [ProtocolHandler(Protocol.SNS_PostRead)]
    public async Task<SNSPostReadResponse> PostRead(SchaleDataContext db, SNSPostReadRequest request, SNSPostReadResponse response)
    {
        var account = await sessionService.GetAuthenticatedUser(db, request.SessionKey);
        var posts = await SNSService.GetEarnedPosts(db, account, excel);
        response.SNSPostDBs = posts.Where(x => x.SNSId == request.SNSId).OrderBy(x => x.ReceiveDate).ThenBy(x => x.PostId).ToList();
        var unread = response.SNSPostDBs.Where(x => x.ReadDate == null).ToList();
        if (unread.Count > 0)
        {
            var now = account.GameSettings.ServerDateTime();
            unread.ForEach(x => x.ReadDate = now);
            db.Entry(account).Property(x => x.ContentInfo).IsModified = true;
            await db.SaveChangesAsync();
        }
        return response;
    }
}
