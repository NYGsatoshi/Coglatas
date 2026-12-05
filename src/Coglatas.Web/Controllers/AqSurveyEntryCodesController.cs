using System.Text.Json.Serialization;
using Coglatas.Application.Common;
using Coglatas.Application.Forms.SurveyManagement;
using Coglatas.Web.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Coglatas.Web.Controllers;

public sealed record AqQrShare(string Title, string SurveyUrl, string PngBase64, Guid CodeGenerationRef);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record AqTargetLinkCopyRequest(Guid? CodeGenerationRef);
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

    [HttpGet("events/{eventId:guid}/program-code/qr-history")]
    [ProducesResponseType<ApiSuccessEnvelope<AqManagementPage<AqQrGenerationHistoryItem>>>(StatusCodes.Status200OK, "application/json")]
    public async Task<IActionResult> ListProgramQrHistory(Guid eventId, string? cursor, CancellationToken ct, int pageSize = 25) =>
        Respond(await service.ReadProgramQrHistoryAsync(eventId, cursor, pageSize, ct));

    [HttpGet("events/{eventId:guid}/program-code/qr-share")]
    [ProducesResponseType<ApiSuccessEnvelope<AqProgramQrShare>>(StatusCodes.Status200OK, "application/json")]
    [ProducesResponseType<ApiErrorEnvelope>(StatusCodes.Status409Conflict, "application/json")]
    public async Task<IActionResult> ShareProgramQr(Guid eventId, CancellationToken ct)
    {
        if (!configuration.GetValue<bool>("AQ:EnablePublicSurveys"))
            return Respond(Result<AqProgramQrShare>.Failure(new ApplicationErrorDetail("NotFound", "The resource was not found.")));

        var artifact = await service.GenerateProgramQrArtifactAsync(eventId, entry =>
        {
            if (!TryGetOrigin(out var origin))
                return InvalidQr("InvalidStateTransition", "A trusted public application origin is required.");

            var url = new Uri(origin, "/app/aq/events/" + entry.EntryRef).AbsoluteUri;
            var response = Ok(ApiEnvelope.Success(HttpContext,
                new AqProgramQrShare(entry.Title ?? string.Empty, url, Convert.ToBase64String(AqQrDocuments.Png(url)))));
            return GeneratedQr(response, AqQrArtifactFormat.Preview);
        }, ct);
        return RespondArtifact(artifact);
    }

    [HttpGet("events/{eventId:guid}/program-code/qr-export")]
    [ProducesResponseType<Stream>(StatusCodes.Status200OK, "image/png", "image/svg+xml", "application/pdf")]
    [ProducesResponseType<ApiErrorEnvelope>(StatusCodes.Status409Conflict, "application/json")]
    public async Task<IActionResult> ExportProgramQr(Guid eventId, CancellationToken ct, string format = "png", string? layout = null)
    {
        if (!configuration.GetValue<bool>("AQ:EnablePublicSurveys"))
            return Respond(Result<byte[]>.Failure(new ApplicationErrorDetail("NotFound", "The resource was not found.")));

        var artifact = await service.GenerateProgramQrArtifactAsync(eventId, entry =>
        {
            var exportFormat = ParseExportFormat(format);
            if (exportFormat is null || !SupportsLayout(exportFormat.Value, layout))
                return InvalidQr("ValidationFailed", "Select a QR format and a supported PDF layout.");
            if (!TryGetOrigin(out var origin))
                return InvalidQr("InvalidStateTransition", "A trusted public application origin is required.");

            var url = new Uri(origin, "/app/aq/events/" + entry.EntryRef).AbsoluteUri;
            var title = string.IsNullOrWhiteSpace(entry.Title) ? "Event program" : $"Event program: {entry.Title}";
            return ExportArtifact(exportFormat.Value, [(title, url)], "event-program-qr", layout);
        }, ct);
        return RespondArtifact(artifact);
    }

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

    [HttpGet("survey-campaigns/{campaignId:guid}/qr-history")]
    [ProducesResponseType<ApiSuccessEnvelope<AqManagementPage<AqQrGenerationHistoryItem>>>(StatusCodes.Status200OK, "application/json")]
    public async Task<IActionResult> ListSurveyQrHistory(Guid campaignId, Guid? targetId, string? cursor, CancellationToken ct, int pageSize = 25) =>
        Respond(await service.ReadSurveyQrHistoryAsync(campaignId, targetId, cursor, pageSize, ct));

    [HttpGet("survey-campaigns/{campaignId:guid}/qr-share")]
    [ProducesResponseType<ApiSuccessEnvelope<AqQrShare>>(StatusCodes.Status200OK, "application/json")]
    [ProducesResponseType<ApiErrorEnvelope>(StatusCodes.Status409Conflict, "application/json")]
    [ProducesResponseType<ApiErrorEnvelope>(StatusCodes.Status413PayloadTooLarge, "application/json")]
    public async Task<IActionResult> ShareQr(Guid campaignId, [FromQuery] Guid targetId, CancellationToken ct)
    {
        if (targetId == Guid.Empty)
            return Respond(Result<AqQrShare>.Failure(new ApplicationErrorDetail("ValidationFailed", "Select a survey target.")));

        var artifact = await service.GenerateSurveyQrArtifactAsync(campaignId, targetId, entries =>
        {
            if (!TryGetOrigin(out var origin))
                return InvalidQr("InvalidStateTransition", "A trusted public application origin is required.");

            var entry = entries.Single();
            var url = SurveyUrl(origin, entry.EntryRef);
            var response = Ok(ApiEnvelope.Success(HttpContext,
                new AqQrShare(entry.Title, url, Convert.ToBase64String(AqQrDocuments.Png(url)), entry.CodeGenerationRef)));
            return GeneratedQr(response, AqQrArtifactFormat.Preview);
        }, ct);
        return RespondArtifact(artifact);
    }

    [HttpPost("survey-campaigns/{campaignId:guid}/targets/{targetId:guid}/link-copy")]
    [ProducesResponseType<ApiSuccessEnvelope<bool>>(StatusCodes.Status200OK, "application/json")]
    [ProducesResponseType<ErrorResponse>(StatusCodes.Status413PayloadTooLarge, "application/json")]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status415UnsupportedMediaType, "application/problem+json")]
    public async Task<IActionResult> RecordTargetLinkCopy(Guid campaignId, Guid targetId,
        AqTargetLinkCopyRequest request, CancellationToken ct)
    {
        if (targetId == Guid.Empty || request.CodeGenerationRef is not Guid codeGenerationRef || codeGenerationRef == Guid.Empty)
            return Respond(Result<bool>.Failure(new ApplicationErrorDetail("ValidationFailed", "Select a target and code generation.")));

        return Respond(await service.RecordTargetLinkCopyAsync(campaignId, targetId, codeGenerationRef, ct));
    }

    [HttpGet("survey-campaigns/{campaignId:guid}/qr-export")]
    [ProducesResponseType<Stream>(StatusCodes.Status200OK, "image/png", "image/svg+xml", "application/pdf")]
    [ProducesResponseType<ApiErrorEnvelope>(StatusCodes.Status409Conflict, "application/json")]
    [ProducesResponseType<ApiErrorEnvelope>(StatusCodes.Status413PayloadTooLarge, "application/json")]
    public async Task<IActionResult> ExportQr(Guid campaignId, string format, Guid? targetId, CancellationToken ct, string? layout = null)
    {
        if (ParseExportFormat(format) is not { } exportFormat ||
            (exportFormat != AqQrArtifactFormat.Pdf && !targetId.HasValue) ||
            !SupportsLayout(exportFormat, layout))
            return Respond(Result<byte[]>.Failure(new ApplicationErrorDetail("ValidationFailed", "Select a QR format, a supported PDF layout and any required target.")));

        var artifact = await service.GenerateSurveyQrArtifactAsync(campaignId, targetId, rows =>
        {
            if (!TryGetOrigin(out var origin))
                return InvalidQr("InvalidStateTransition", "A trusted public application origin is required.");

            var entries = rows.Select(row => (row.Title, SurveyUrl(origin, row.EntryRef))).ToArray();
            return ExportArtifact(exportFormat, entries, "survey-qr", layout);
        }, ct);
        return RespondArtifact(artifact);
    }

    private Result<AqQrArtifact<IActionResult>> ExportArtifact(AqQrArtifactFormat format,
        IReadOnlyList<(string Title, string Url)> entries, string fileName, string? layout)
    {
        var response = format switch
        {
            AqQrArtifactFormat.Png => File(AqQrDocuments.Png(entries[0].Url), "image/png", fileName + ".png"),
            AqQrArtifactFormat.Svg => File(AqQrDocuments.Svg(entries[0].Url), "image/svg+xml", fileName + ".svg"),
            _ => File(AqQrDocuments.Pdf(entries, layout == "poster" ? AqQrPrintLayout.Poster : AqQrPrintLayout.Compact),
                "application/pdf", fileName + ".pdf")
        };
        return GeneratedQr(response, format);
    }

    private static AqQrArtifactFormat? ParseExportFormat(string format) => format switch
    {
        "png" => AqQrArtifactFormat.Png,
        "svg" => AqQrArtifactFormat.Svg,
        "pdf" => AqQrArtifactFormat.Pdf,
        _ => null
    };

    private static bool SupportsLayout(AqQrArtifactFormat format, string? layout) =>
        layout is null || (format == AqQrArtifactFormat.Pdf && layout is "compact" or "poster");

    private static Result<AqQrArtifact<IActionResult>> GeneratedQr(IActionResult response, AqQrArtifactFormat format) =>
        Result<AqQrArtifact<IActionResult>>.Success(new(response, format));

    private static Result<AqQrArtifact<IActionResult>> InvalidQr(string code, string message) =>
        Result<AqQrArtifact<IActionResult>>.Failure(new ApplicationErrorDetail(code, message));

    private IActionResult RespondArtifact(Result<IActionResult> result) => result.IsSuccess ? result.Value! : Respond(result);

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
