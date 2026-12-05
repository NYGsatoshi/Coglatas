using Coglatas.Application.Common;
using Coglatas.Application.Files;
using Coglatas.Application.Security.Redaction;
using Coglatas.Web.Models;
using Coglatas.Web.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Coglatas.Web.Controllers;

[ApiController]
[Authorize]
public sealed class FilesController(
    IFileObjectService files,
    IFileSelectionSnapshotService selectionSnapshots,
    IFileSharingService sharing,
    IFileActivityService activity,
    IFileFilterReviewHost? fileFilterReviewHost = null) : ControllerBase
{
    [HttpGet("api/files")]
    public async Task<IActionResult> List(
        [FromQuery] Guid workspaceId,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        CancellationToken cancellationToken = default,
        [FromQuery] string? scope = null,
        [FromQuery] string? projectId = null,
        [FromQuery] string? folderId = null,
        [FromQuery] string? atRoot = null,
        [FromQuery] string? sort = null,
        [FromQuery] string? direction = null)
    {
        var optIn = scope is not null || projectId is not null || folderId is not null || atRoot is not null ||
            sort is not null || direction is not null ||
            new[] { "scope", "projectId", "folderId", "atRoot", "sort", "direction" }.Any(Request.Query.ContainsKey);
        if (optIn)
        {
            // Deliberately absent from production DI. Only an isolated local review host opts in.
            if (fileFilterReviewHost is null)
                return NotFound(CanonicalErrorEnvelope.FromResult(HttpContext, StatusCodes.Status404NotFound,
                    new ApplicationErrorDetail("FileScopeUnavailable", "Files not found."), "Files not found.", "FileScopeUnavailable"));
            Response.Headers.CacheControl = "no-store, private";
            Response.Headers.Vary = "Cookie";
            if (new[] { "scope", "projectId", "folderId", "atRoot", "sort", "direction" }.Any(name =>
                    Request.Query.TryGetValue(name, out var values) &&
                    (values.Count != 1 || string.IsNullOrWhiteSpace(values[0]))))
                return InvalidFileFilter();
            Guid parsedProject = Guid.Empty, parsedFolder = Guid.Empty;
            bool parsedRoot = false;
            if ((projectId is not null && !Guid.TryParse(projectId, out parsedProject)) ||
                (folderId is not null && !Guid.TryParse(folderId, out parsedFolder)) ||
                (atRoot is not null && !bool.TryParse(atRoot, out parsedRoot)))
                return InvalidFileFilter();
            var filtered = await files.ListFilteredFileObjectsAsync(workspaceId, scope,
                projectId is null ? null : parsedProject, folderId is null ? null : parsedFolder,
                atRoot is null ? null : parsedRoot, page, pageSize, sort, direction, cancellationToken);
            if (!filtered.IsSuccess)
            {
                var status = filtered.ErrorDetail?.Code == "ValidationFailed" ? StatusCodes.Status400BadRequest : StatusCodes.Status404NotFound;
                return StatusCode(status, CanonicalErrorEnvelope.FromResult(HttpContext, status,
                    filtered.ErrorDetail, filtered.Error, "FileScopeUnavailable"));
            }
            return ToFileMetadataActionResult(filtered, "FileList");
        }
        return ToFileMetadataActionResult(
            await files.ListFileObjectsAsync(workspaceId, page, pageSize, cancellationToken),
            "FileList");
    }

    [HttpPost("api/files")]
    [Consumes("multipart/form-data")]
    [EnableRateLimiting("file-upload")]
    public async Task<IActionResult> Upload([FromForm] UploadAttachmentForm form, CancellationToken cancellationToken)
    {
        if (form.File is null)
        {
            return BadRequest(ApiEnvelope.Error(
                HttpContext,
                StatusCodes.Status400BadRequest,
                "ValidationFailed",
                "File is required.",
                "file"));
        }

        await using var stream = form.File.OpenReadStream();
        return ToFileMetadataActionResult(await files.UploadAsync(new AttachmentUploadInput(
            form.OwnerType,
            form.OwnerId,
            form.File.FileName,
            form.File.ContentType,
            form.File.Length,
            stream), cancellationToken),
            "FileUpload");
    }

    [HttpGet("api/files/{fileObjectId:guid}")]
    public async Task<IActionResult> Get(Guid fileObjectId, CancellationToken cancellationToken)
    {
        return ToFileMetadataActionResult(
            await files.GetFileObjectAsync(fileObjectId, cancellationToken),
            "FileRead");
    }

    [HttpGet("api/files/{fileObjectId:guid}/activity")]
    public async Task<IActionResult> GetActivity(Guid fileObjectId, CancellationToken cancellationToken)
    {
        return ToFileMetadataActionResult(
            await activity.GetAsync(fileObjectId, cancellationToken),
            "FileActivity",
            "FileActivityFailed");
    }

    [HttpGet("api/files/{fileObjectId:guid}/versions/{versionId:guid}/content")]
    public async Task<IActionResult> ViewVersion(
        Guid fileObjectId,
        Guid versionId,
        CancellationToken cancellationToken)
    {
        var result = await activity.ViewVersionAsync(fileObjectId, versionId, cancellationToken);
        return result.IsSuccess
            ? PrivateFile(result.Value!.Content, result.Value.ContentType, result.Value.FileName)
            : BadRequest(CanonicalErrorEnvelope.FromResult(
                HttpContext,
                StatusCodes.Status400BadRequest,
                result.ErrorDetail,
                result.Error,
                "FileVersionViewFailed"));
    }

    [HttpGet("api/files/{fileObjectId:guid}/sharing")]
    public async Task<IActionResult> GetSharing(Guid fileObjectId, CancellationToken cancellationToken)
    {
        return ToFileMetadataActionResult(
            await sharing.GetAsync(fileObjectId, cancellationToken),
            "FileSharing");
    }

    [HttpPut("api/files/{fileObjectId:guid}/sharing")]
    public async Task<IActionResult> UpdateSharingPolicy(
        Guid fileObjectId,
        [FromBody] FileSharingPolicyUpdateRequest request,
        CancellationToken cancellationToken)
    {
        return ToFileMetadataActionResult(
            await sharing.UpdatePolicyAsync(fileObjectId, request, cancellationToken),
            "FileSharing");
    }

    [HttpPost("api/files/{fileObjectId:guid}/sharing/recipients")]
    public async Task<IActionResult> GrantSharingRecipient(
        Guid fileObjectId,
        [FromBody] FileShareGrantCreateRequest request,
        CancellationToken cancellationToken)
    {
        return ToFileMetadataActionResult(
            await sharing.GrantAsync(fileObjectId, request, cancellationToken),
            "FileSharing");
    }

    [HttpDelete("api/files/{fileObjectId:guid}/sharing/recipients/{grantId:guid}")]
    public async Task<IActionResult> RevokeSharingRecipient(
        Guid fileObjectId,
        Guid grantId,
        [FromQuery] long expectedSharingVersion,
        CancellationToken cancellationToken)
    {
        return ToFileMetadataActionResult(
            await sharing.RevokeAsync(fileObjectId, grantId, expectedSharingVersion, cancellationToken),
            "FileSharing");
    }

    [HttpGet("api/files/{fileObjectId:guid}/download")]
    public async Task<IActionResult> Download(Guid fileObjectId, CancellationToken cancellationToken)
    {
        var result = await files.DownloadFileObjectAsync(fileObjectId, cancellationToken);
        return result.IsSuccess
            ? PrivateFile(result.Value!.Content, result.Value.ContentType, result.Value.FileName)
            : BadRequest(CanonicalErrorEnvelope.FromResult(
                HttpContext,
                StatusCodes.Status400BadRequest,
                result.ErrorDetail,
                result.Error,
                "FileDownloadFailed"));
    }

    [HttpPost("api/files/{fileObjectId:guid}/download-grants")]
    [EnableRateLimiting("file-download-grant")]
    public async Task<IActionResult> CreateDownloadGrant(
        Guid fileObjectId,
        [FromBody] FileDownloadGrantRequest? request,
        CancellationToken cancellationToken)
    {
        return ToDownloadGrantActionResult(await files.RequestFileObjectDownloadGrantAsync(
            fileObjectId,
            request ?? new FileDownloadGrantRequest(),
            cancellationToken));
    }

    [HttpPost("api/files/selection-snapshots")]
    [EnableRateLimiting("search")]
    public async Task<IActionResult> CaptureSelectionSnapshot(
        [FromQuery] FileSelectionSnapshotCreateRequest request,
        CancellationToken cancellationToken)
    {
        return ToFileMetadataActionResult(
            await selectionSnapshots.CaptureAsync(request, cancellationToken),
            "FileSelectionSnapshot",
            "FileSelectionSnapshotFailed");
    }

    [HttpPost("api/files/selection-snapshots/{selectionSnapshotId:guid}/delete")]
    public async Task<IActionResult> DeleteSelectionSnapshot(
        Guid selectionSnapshotId,
        CancellationToken cancellationToken)
    {
        return ToFileMetadataActionResult(
            await selectionSnapshots.DeleteAsync(selectionSnapshotId, cancellationToken),
            "FileSelectionSnapshot",
            "FileSelectionSnapshotDeleteFailed");
    }

    [HttpPost("api/file-download-grants/{fileDownloadGrantId:guid}/download")]
    public async Task<IActionResult> DownloadWithGrant(
        Guid fileDownloadGrantId,
        [FromBody] FileDownloadGrantTokenRequest request,
        CancellationToken cancellationToken)
    {
        var result = await files.DownloadFileObjectWithGrantAsync(fileDownloadGrantId, request.Token, cancellationToken);
        return result.IsSuccess
            ? PrivateFile(result.Value!.Content, result.Value.ContentType, result.Value.FileName)
            : BadRequest(CanonicalErrorEnvelope.FromResult(
                HttpContext,
                StatusCodes.Status400BadRequest,
                result.ErrorDetail,
                result.Error,
                "FileDownloadFailed"));
    }

    [HttpDelete("api/files/{fileObjectId:guid}")]
    public async Task<IActionResult> Delete(Guid fileObjectId, [FromQuery] string? reason, CancellationToken cancellationToken)
    {
        return OkOrBad(await files.DeleteFileObjectAsync(fileObjectId, reason, cancellationToken));
    }

    private IActionResult InvalidFileFilter() => BadRequest(CanonicalErrorEnvelope.FromResult(
        HttpContext, StatusCodes.Status400BadRequest,
        new ApplicationErrorDetail("ValidationFailed", "File filter is invalid."), "File filter is invalid.", "ValidationFailed"));

    private IActionResult OkOrBad(Result result) =>
        result.IsSuccess
            ? Ok(new { status = "OK" })
            : BadRequest(CanonicalErrorEnvelope.FromResult(
                HttpContext,
                StatusCodes.Status400BadRequest,
                result.ErrorDetail,
                result.Error,
                "FileOperationFailed"));

    private IActionResult ToDownloadGrantActionResult<T>(Result<T> result) =>
        result.IsSuccess
            ? Ok(CanonicalRedactionProjection.Apply(
                HttpContext,
                result.Value!,
                RedactionProfile.UiDetail,
                "FileDownloadGrant",
                RedactionAuthorizationState.Allowed,
                RedactionPurpose.FileDownload))
            : BadRequest(CanonicalErrorEnvelope.FromResult(
                HttpContext,
                StatusCodes.Status400BadRequest,
                result.ErrorDetail,
                result.Error,
                "FileGrantFailed"));

    private IActionResult ToFileMetadataActionResult<T>(
        Result<T> result,
        string moduleKey,
        string failureCode = "FileMetadataFailed") =>
        result.IsSuccess
            ? Ok(CanonicalRedactionProjection.Apply(
                HttpContext,
                result.Value!,
                RedactionProfile.FileMetadata,
                moduleKey,
                RedactionAuthorizationState.Allowed))
            : BadRequest(CanonicalErrorEnvelope.FromResult(
                HttpContext,
                StatusCodes.Status400BadRequest,
                result.ErrorDetail,
                result.Error,
                failureCode));

    private FileStreamResult PrivateFile(Stream content, string contentType, string fileName)
    {
        Response.Headers.CacheControl = "no-store, max-age=0";
        Response.Headers.Pragma = "no-cache";
        Response.Headers.Expires = "0";
        return File(content, contentType, fileName);
    }
}
