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

    [HttpGet("events/{eventId:guid}/program-code/qr-history")]
    [ProducesResponseType<ApiSuccessEnvelope<AqManagementPage<AqQrGenerationHistoryItem>>>(StatusCodes.Status200OK, "application/json")]
    public async Task<IActionResult> ListProgramQrHistory(Guid eventId, string? cursor, CancellationToken ct, int pageSize = 25) =>
        Respond(await service.ReadProgramQrHistoryAsync(eventId, cursor, pageSize, ct));

    [HttpGet("events/{eventId:guid}/program-code/qr-share")]
    [ProducesResponseType<ApiSuccessEnvelope<AqProgramQrShare>>(StatusCodes.Status200OK, "application/json")]
    [ProducesResponseType<ApiErrorEnvelope>(StatusCodes.Status409Conflict, "application/json")]
    public async Task<IActionResult> ShareProgramQr(Guid eventId, CancellationToken ct)
    {
        var artifact = await GenerateProgramQrAsync(eventId, AqQrArtifactFormat.Preview, entry => WithQrOrigin(origin =>
        {
            var url = ProgramUrl(origin, entry.EntryRef);
            return Ok(ApiEnvelope.Success(HttpContext,
                new AqProgramQrShare(entry.Title, url, Convert.ToBase64String(AqQrDocuments.Png(url)))));
        }), ct);
        return RespondQr(artifact);
    }

    [HttpGet("events/{eventId:guid}/program-code/qr-export")]
    [ProducesResponseType<Stream>(StatusCodes.Status200OK, "image/png", "image/svg+xml", "application/pdf")]
    [ProducesResponseType<ApiErrorEnvelope>(StatusCodes.Status409Conflict, "application/json")]
    public async Task<IActionResult> ExportProgramQr(Guid eventId, string format, CancellationToken ct, string? layout = null)
    {
        if (ExportFormat(format) is not { } export || PrintLayout(layout, export) is not { } printLayout)
            return Respond(Result<byte[]>.Failure(new ApplicationErrorDetail("ValidationFailed", "Select a QR format and a supported PDF layout.")));
        var artifact = await GenerateProgramQrAsync(eventId, export, entry => WithQrOrigin(origin =>
        {
            var title = entry.Title.Length == 0 ? "Event program" : $"Event program: {entry.Title}";
            return RenderQrExport(export, [(title, ProgramUrl(origin, entry.EntryRef))], "event-program-qr", printLayout);
        }), ct);
        return RespondQr(artifact);
    }

    private Task<Result<IActionResult>> GenerateProgramQrAsync(Guid eventId, AqQrArtifactFormat format,
        Func<AqProgramQrEntry, Result<IActionResult>> generate, CancellationToken ct) =>
        configuration.GetValue<bool>("AQ:EnablePublicSurveys")
            ? service.GenerateProgramQrArtifactAsync(eventId, format, generate, ct)
            : Task.FromResult(Result<IActionResult>.Failure(new ApplicationErrorDetail("NotFound", "The resource was not found.")));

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

        var artifact = await service.GenerateSurveyQrArtifactAsync(campaignId, targetId, AqQrArtifactFormat.Preview,
            entries => WithQrOrigin(origin =>
            {
                var entry = entries.Single();
                var url = SurveyUrl(origin, entry.EntryRef);
                return Ok(ApiEnvelope.Success(HttpContext,
                    new AqQrShare(entry.Title, url, Convert.ToBase64String(AqQrDocuments.Png(url)))));
            }), ct);
        return RespondQr(artifact);
    }

    [HttpGet("survey-campaigns/{campaignId:guid}/qr-export")]
    [ProducesResponseType<Stream>(StatusCodes.Status200OK, "image/png", "image/svg+xml", "application/pdf")]
    [ProducesResponseType<ApiErrorEnvelope>(StatusCodes.Status409Conflict, "application/json")]
    [ProducesResponseType<ApiErrorEnvelope>(StatusCodes.Status413PayloadTooLarge, "application/json")]
    public async Task<IActionResult> ExportQr(Guid campaignId, string format, Guid? targetId, CancellationToken ct, string? layout = null)
    {
        if (ExportFormat(format) is not { } export || (export != AqQrArtifactFormat.Pdf && !targetId.HasValue) ||
            PrintLayout(layout, export) is not { } printLayout)
            return Respond(Result<byte[]>.Failure(new ApplicationErrorDetail("ValidationFailed", "Select a QR format, a supported PDF layout and any required target.")));
        var artifact = await service.GenerateSurveyQrArtifactAsync(campaignId, targetId, export,
            entries => WithQrOrigin(origin => RenderQrExport(export,
                entries.Select(row => (row.Title, SurveyUrl(origin, row.EntryRef))).ToArray(), "survey-qr", printLayout)), ct);
        return RespondQr(artifact);
    }

    private FileContentResult RenderQrExport(AqQrArtifactFormat format, IReadOnlyList<(string Title, string SurveyUrl)> entries,
        string name, AqQrPrintLayout printLayout) =>
        format switch
        {
            AqQrArtifactFormat.Png => File(AqQrDocuments.Png(entries[0].SurveyUrl), "image/png", name + ".png"),
            AqQrArtifactFormat.Svg => File(AqQrDocuments.Svg(entries[0].SurveyUrl), "image/svg+xml", name + ".svg"),
            _ => File(AqQrDocuments.Pdf(entries, printLayout), "application/pdf", name + ".pdf")
        };

    private static AqQrPrintLayout? PrintLayout(string? layout, AqQrArtifactFormat format) => layout switch
    {
        null => AqQrPrintLayout.Compact,
        "compact" when format == AqQrArtifactFormat.Pdf => AqQrPrintLayout.Compact,
        "poster" when format == AqQrArtifactFormat.Pdf => AqQrPrintLayout.Poster,
        _ => null
    };

    private static AqQrArtifactFormat? ExportFormat(string format) => format switch
    {
        "png" => AqQrArtifactFormat.Png,
        "svg" => AqQrArtifactFormat.Svg,
        "pdf" => AqQrArtifactFormat.Pdf,
        _ => null
    };

    private Result<IActionResult> WithQrOrigin(Func<Uri, IActionResult> generate) => TryGetOrigin(out var origin)
        ? Result<IActionResult>.Success(generate(origin))
        : Result<IActionResult>.Failure(new ApplicationErrorDetail("InvalidStateTransition", "A trusted public application origin is required."));

    private IActionResult RespondQr(Result<IActionResult> artifact) => artifact.IsSuccess ? artifact.Value! : Respond(artifact);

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
