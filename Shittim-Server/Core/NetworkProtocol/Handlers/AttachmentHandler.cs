using AutoMapper;
using Microsoft.EntityFrameworkCore;
using BlueArchiveAPI.Services;
using Schale.Data;
using Schale.Data.GameModel;
using Schale.Data.ModelMapping;
using Schale.MX.GameLogic.DBModel;
using Schale.MX.NetworkProtocol;
using Schale.FlatData;
using Shittim_Server.Core;

namespace Shittim_Server.Core.NetworkProtocol.Handlers;

public class AttachmentHandler : ProtocolHandlerBase
{
    private readonly ISessionKeyService _sessionService;
    private readonly IMapper _mapper;
    private readonly ExcelTableService _excelService;

    public AttachmentHandler(
        IProtocolHandlerRegistry registry,
        ISessionKeyService sessionService,
        IMapper mapper,
        ExcelTableService excelService) : base(registry)
    {
        _sessionService = sessionService;
        _mapper = mapper;
        _excelService = excelService;
    }

    [ProtocolHandler(Protocol.Attachment_Get)]
    public async Task<AttachmentGetResponse> Get(
        SchaleDataContext db,
        AttachmentGetRequest request,
        AttachmentGetResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);
        response.AccountAttachmentDB = GetAttachment(db, account);
        return response;
    }

    [ProtocolHandler(Protocol.Attachment_EmblemList)]
    public async Task<AttachmentEmblemListResponse> EmblemList(
        SchaleDataContext db,
        AttachmentEmblemListRequest request,
        AttachmentEmblemListResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);
        response.EmblemDBs = db.GetAccountEmblems(account.ServerId).ToMapList(_mapper);
        return response;
    }

    [ProtocolHandler(Protocol.Attachment_EmblemAcquire)]
    public async Task<AttachmentEmblemAcquireResponse> EmblemAcquire(
        SchaleDataContext db,
        AttachmentEmblemAcquireRequest request,
        AttachmentEmblemAcquireResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);

        var emblemData = request.UniqueIds.Select(x => new EmblemDBServer
        {
            UniqueId = x,
            ReceiveDate = DateTime.UtcNow.Date
        }).ToList();

        db.AddEmblems(account.ServerId, [.. emblemData]);
        await db.SaveChangesAsync();

        response.EmblemDBs = emblemData.ToMapList(_mapper);
        return response;
    }

    [ProtocolHandler(Protocol.Attachment_EmblemAttach)]
    public async Task<AttachmentEmblemAttachResponse> EmblemAttach(
        SchaleDataContext db,
        AttachmentEmblemAttachRequest request,
        AttachmentEmblemAttachResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);
        var accountAttachment = db.GetAccountAttachments(account.ServerId).FirstOrDefault();

        if (accountAttachment != null)
        {
            accountAttachment.EmblemUniqueId = request.UniqueId;
            await db.SaveChangesAsync();
            response.AttachmentDB = accountAttachment.ToMap(_mapper);
            response.AttachmentDB!.StudentFrameUniqueId = account.ContentInfo.StudentFrameUniqueId;
        }

        return response;
    }

    [ProtocolHandler(Protocol.Attachment_StudentFrameList)]
    public async Task<AttachmentStudentFrameListResponse> StudentFrameList(
        SchaleDataContext db,
        AttachmentStudentFrameListRequest request,
        AttachmentStudentFrameListResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);
        response.StudentFrameDBs = GetStudentFrames(account);
        return response;
    }

    [ProtocolHandler(Protocol.Attachment_StudentFrameAcquire)]
    public async Task<AttachmentStudentFrameAcquireResponse> StudentFrameAcquire(
        SchaleDataContext db,
        AttachmentStudentFrameAcquireRequest request,
        AttachmentStudentFrameAcquireResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);
        var defaults = _excelService.GetTable<StudentFrameExcelT>().Where(x => x.Category == FrameCategory.Default
            && x.CheckPassType == FrameCheckPassType.Default && x.DisplayType == FrameDisplayType.Always).Select(x => x.Id).ToHashSet();
        var frames = account.ContentInfo.StudentFrameReceiveDates;
        var receiveDate = account.GameSettings.ServerDateTime().Date;
        var changed = false;
        response.StudentFrameDBs = [];

        foreach (var id in (request.UniqueIds ?? []).Distinct())
        {
            if (!defaults.Contains(id))
                continue;

            changed |= frames.TryAdd(id, receiveDate);
            response.StudentFrameDBs.Add(new StudentFrameDB { UniqueId = id, ReceiveDate = frames[id] });
        }

        if (changed)
            await db.SaveChangesAsync();

        return response;
    }

    [ProtocolHandler(Protocol.Attachment_StudentFrameAttach)]
    public async Task<AttachmentStudentFrameAttachResponse> StudentFrameAttach(
        SchaleDataContext db,
        AttachmentStudentFrameAttachRequest request,
        AttachmentStudentFrameAttachResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);
        if (!account.ContentInfo.StudentFrameReceiveDates.ContainsKey(request.UniqueId))
            throw new WebAPIException(WebAPIErrorCode.DataEntityNotFound, $"Student frame {request.UniqueId} is not owned");

        account.ContentInfo.StudentFrameUniqueId = request.UniqueId;
        await db.SaveChangesAsync();
        response.AttachmentDB = GetAttachment(db, account);
        return response;
    }

    internal static AccountAttachmentDB GetAttachment(SchaleDataContext db, AccountDBServer account) => new()
    {
        AccountId = account.ServerId,
        EmblemUniqueId = db.GetAccountAttachments(account.ServerId).Select(x => x.EmblemUniqueId).FirstOrDefault(),
        StudentFrameUniqueId = account.ContentInfo.StudentFrameUniqueId
    };

    internal static List<StudentFrameDB> GetStudentFrames(AccountDBServer account) =>
        account.ContentInfo.StudentFrameReceiveDates.Select(x => new StudentFrameDB { UniqueId = x.Key, ReceiveDate = x.Value }).ToList();
}
