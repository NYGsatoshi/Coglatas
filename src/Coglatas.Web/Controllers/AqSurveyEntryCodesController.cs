using Coglatas.Application.Common;
using Coglatas.Application.Forms.SurveyManagement;
using Coglatas.Web.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Coglatas.Web.Controllers;

public sealed record AqQrShare(string Title, string SurveyUrl, string PngBase64);
public sealed record AqProgramQrShare(string Title, string ProgramUrl, string PngBase64);

[AqProtectedEndpoint]
[ApiController]
[Authorize]
[Route("api/v1/core")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[ProducesResponseType<ApiErrorEnvelope>(StatusCodes.Status400BadRequest, "application/json")]
[ProducesResponseType<ApiErrorEnvelope>(StatusCodes.Status401Unauthorized, "application/json")]
[ProducesResponseType<ApiErrorEnvelope>(StatusCodes.Status403Forbidden, "application/json")]
[ProducesResponseType<ApiErrorEnvelope>(StatusCodes.Status404NotFound, "application/json")]
[ProducesResponseType<ApiErrorEnvelope>(StatusCodes.Status500InternalServerError, "application/json")]
public sealed class AqSurveyEntryCodesController(AqSurveyManagementService service, IConfiguration configuration) : ControllerBase
{
    [HttpPost("events/{eventId:guid}/program-code/rotate")]
    [ProducesResponseType<ApiSuccessEnvelope<AqChangedCode>>(StatusCodes.Status200OK, "application/json")]
    [ProducesResponseType<ApiErrorEnvelope>(StatusCodes.Status409Conflict, "application/json")]
    [ProducesResponseType<ErrorResponse>(StatusCodes.Status413PayloadTooLarge, "application/json")]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status415UnsupportedMediaType, "application/problem+json")]
    public async Task<IActionResult> RotateProgram(Guid eventId, AqChangeCodeRequest request, CancellationToken ct) =>
        Respond(await service.ChangeProgramCodeAsync(eventId, request, rotate: true, ct));

    [HttpPost("events/{eventId:guid}/program-code/revoke")]
    [ProducesResponseType<ApiSuccessEnvelope<AqChangedCode>>(StatusCodes.Status200OK, "application/json")]
    [ProducesResponseType<ApiErrorEnvelope>(StatusCodes.Status409Conflict, "application/json")]
    [ProducesResponseType<ErrorResponse>(StatusCodes.Status413PayloadTooLarge, "application/json")]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status415UnsupportedMediaType, "application/problem+json")]
    public async Task<IActionResult> RevokeProgram(Guid eventId, AqChangeCodeRequest request, CancellationToken ct) =>
        Respond(await service.ChangeProgramCodeAsync(eventId, request, rotate: false, ct));

    [HttpGet("events/{eventId:guid}/program-code/qr-share")]
    [ProducesResponseType<ApiSuccessEnvelope<AqProgramQrShare>>(StatusCodes.Status200OK, "application/json")]
    [ProducesResponseType<ApiErrorEnvelope>(StatusCodes.Status409Conflict, "application/json")]
    public async Task<IActionResult> ShareProgramQr(Guid eventId, CancellationToken ct)
    {
        var selected = await ReadProgramQrAsync(eventId, ct);
        if (!selected.IsSuccess)
            return Respond(selected);
        if (!TryGetOrigin(out var origin))
            return Respond(Result<AqProgramQrShare>.Failure(new ApplicationErrorDetail("InvalidStateTransition", "A trusted public application origin is required.")));

        var entry = selected.Value!;
        var url = ProgramUrl(origin, entry.EntryRef);
        return Ok(ApiEnvelope.Success(HttpContext,
            new AqProgramQrShare(entry.Title, url, Convert.ToBase64String(AqQrDocuments.Png(url)))));
    }

    [HttpGet("events/{eventId:guid}/program-code/qr-export")]
    [ProducesResponseType<Stream>(StatusCodes.Status200OK, "image/png", "image/svg+xml", "application/pdf")]
    [ProducesResponseType<ApiErrorEnvelope>(StatusCodes.Status409Conflict, "application/json")]
    public async Task<IActionResult> ExportProgramQr(Guid eventId, string format, CancellationToken ct)
    {
        if (format is not ("png" or "svg" or "pdf"))
            return Respond(Result<byte[]>.Failure(new ApplicationErrorDetail("ValidationFailed", "Select a QR format.")));
        var selected = await ReadProgramQrAsync(eventId, ct);
        if (!selected.IsSuccess)
            return Respond(selected);
        if (!TryGetOrigin(out var origin))
            return Respond(Result<byte[]>.Failure(new ApplicationErrorDetail("InvalidStateTransition", "A trusted public application origin is required.")));

        var entry = selected.Value!;
        var url = ProgramUrl(origin, entry.EntryRef);
        var title = entry.Title.Length == 0 ? "Event program" : $"Event program: {entry.Title}";
        return format switch
        {
            "png" => File(AqQrDocuments.Png(url), "image/png", "event-program-qr.png"),
            "svg" => File(AqQrDocuments.Svg(url), "image/svg+xml", "event-program-qr.svg"),
            _ => File(AqQrDocuments.Pdf([(title, url)]), "application/pdf", "event-program-qr.pdf")
        };
    }

    private Task<Result<AqProgramQrEntry>> ReadProgramQrAsync(Guid eventId, CancellationToken ct) =>
        configuration.GetValue<bool>("AQ:EnablePublicSurveys")
            ? service.ReadProgramQrEntryAsync(eventId, ct)
            : Task.FromResult(Result<AqProgramQrEntry>.Failure(new ApplicationErrorDetail("NotFound", "The resource was not found.")));

    private static string ProgramUrl(Uri origin, string entryRef) =>
        new Uri(origin, "/app/aq/events/" + entryRef).AbsoluteUri;

    [HttpPost("survey-targets/{targetId:guid}/public-code/rotate")]
    [ProducesResponseType<ApiSuccessEnvelope<AqChangedCode>>(StatusCodes.Status200OK, "application/json")]
    [ProducesResponseType<ApiErrorEnvelope>(StatusCodes.Status409Conflict, "application/json")]
    [ProducesResponseType<ErrorResponse>(StatusCodes.Status413PayloadTooLarge, "application/json")]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status415UnsupportedMediaType, "application/problem+json")]
    public async Task<IActionResult> RotateTarget(Guid targetId, AqChangeCodeRequest request, CancellationToken ct) =>
        Respond(await service.ChangeTargetCodeAsync(targetId, request, rotate: true, ct));

    [HttpPost("survey-targets/{targetId:guid}/public-code/revoke")]
    [ProducesResponseType<ApiSuccessEnvelope<AqChangedCode>>(StatusCodes.Status200OK, "application/json")]
    [ProducesResponseType<ApiErrorEnvelope>(StatusCodes.Status409Conflict, "application/json")]
    [ProducesResponseType<ErrorResponse>(StatusCodes.Status413PayloadTooLarge, "application/json")]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status415UnsupportedMediaType, "application/problem+json")]
    public async Task<IActionResult> RevokeTarget(Guid targetId, AqChangeCodeRequest request, CancellationToken ct) =>
        Respond(await service.ChangeTargetCodeAsync(targetId, request, rotate: false, ct));

    [HttpGet("survey-campaigns/{campaignId:guid}/qr-share")]
    [ProducesResponseType<ApiSuccessEnvelope<AqQrShare>>(StatusCodes.Status200OK, "application/json")]
    [ProducesResponseType<ApiErrorEnvelope>(StatusCodes.Status409Conflict, "application/json")]
    [ProducesResponseType<ApiErrorEnvelope>(StatusCodes.Status413PayloadTooLarge, "application/json")]
    public async Task<IActionResult> ShareQr(Guid campaignId, [FromQuery] Guid targetId, CancellationToken ct)
    {
        if (targetId == Guid.Empty)
            return Respond(Result<AqQrShare>.Failure(new ApplicationErrorDetail("ValidationFailed", "Select a survey target.")));

        var selected = await service.ListQrEntriesAsync(campaignId, targetId, ct);
        if (!selected.IsSuccess)
            return Respond(selected);
        if (!TryGetOrigin(out var origin))
            return Respond(Result<AqQrShare>.Failure(new ApplicationErrorDetail("InvalidStateTransition", "A trusted public application origin is required.")));

        var entry = selected.Value!.Single();
        var url = SurveyUrl(origin, entry.EntryRef);
        return Ok(ApiEnvelope.Success(HttpContext,
            new AqQrShare(entry.Title, url, Convert.ToBase64String(AqQrDocuments.Png(url)))));
    }

    [HttpGet("survey-campaigns/{campaignId:guid}/qr-export")]
    [ProducesResponseType<Stream>(StatusCodes.Status200OK, "image/png", "image/svg+xml", "application/pdf")]
    [ProducesResponseType<ApiErrorEnvelope>(StatusCodes.Status409Conflict, "application/json")]
    [ProducesResponseType<ApiErrorEnvelope>(StatusCodes.Status413PayloadTooLarge, "application/json")]
    public async Task<IActionResult> ExportQr(Guid campaignId, string format, Guid? targetId, CancellationToken ct)
    {
        if (format is not ("png" or "svg" or "pdf") || (format != "pdf" && !targetId.HasValue))
            return Respond(Result<byte[]>.Failure(new ApplicationErrorDetail("ValidationFailed", "Select a QR format and any required target.")));
        var selected = await service.ListQrEntriesAsync(campaignId, targetId, ct);
        if (!selected.IsSuccess)
            return Respond(selected);
        if (!TryGetOrigin(out var origin))
            return Respond(Result<byte[]>.Failure(new ApplicationErrorDetail("InvalidStateTransition", "A trusted public application origin is required.")));

        var entries = selected.Value!.Select(row => (row.Title, SurveyUrl: SurveyUrl(origin, row.EntryRef))).ToArray();
        return format switch
        {
            "png" => File(AqQrDocuments.Png(entries[0].SurveyUrl), "image/png", "survey-qr.png"),
            "svg" => File(AqQrDocuments.Svg(entries[0].SurveyUrl), "image/svg+xml", "survey-qr.svg"),
            _ => File(AqQrDocuments.Pdf(entries), "application/pdf", "survey-qr.pdf")
        };
    }

    private static string SurveyUrl(Uri origin, string entryRef) =>
        new Uri(origin, "/app/aq/surveys/" + entryRef).AbsoluteUri;

    private bool TryGetOrigin(out Uri origin)
    {
        origin = null!;
        if (!Request.Host.HasValue || !Uri.TryCreate($"{Request.Scheme}://{Request.Host.ToUriComponent()}", UriKind.Absolute, out var candidate)
            || candidate.UserInfo.Length != 0 || candidate.AbsolutePath != "/")
            return false;
        var approved = (configuration["AllowedHosts"] ?? "").Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Contains(candidate.IdnHost, StringComparer.OrdinalIgnoreCase);
        if (candidate.Scheme != Uri.UriSchemeHttps && !(candidate.IsLoopback && candidate.Scheme == Uri.UriSchemeHttp)
            || (!approved && !candidate.IsLoopback))
            return false;

        origin = candidate;
        return true;
    }

    private IActionResult Respond<T>(Result<T> result)
    {
        if (result.IsSuccess)
            return Ok(ApiEnvelope.Success(HttpContext, result.Value));
        var error = result.ErrorDetail;
        var status = error?.Code switch
        {
            "AuthenticationRequired" => StatusCodes.Status401Unauthorized,
            "CapabilityDenied" => StatusCodes.Status403Forbidden,
            "NotFound" => StatusCodes.Status404NotFound,
            "RowVersionConflict" or "InvalidStateTransition" or "ConcurrentModification" => StatusCodes.Status409Conflict,
            "ExportTooLarge" => StatusCodes.Status413PayloadTooLarge,
            _ => StatusCodes.Status400BadRequest
        };
        return StatusCode(status, ApiEnvelope.Error(HttpContext, status,
            error?.Code ?? "ValidationFailed", error?.Message ?? "Invalid survey entry request.", error?.Target));
    }
}
