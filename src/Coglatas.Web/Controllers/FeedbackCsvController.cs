using Coglatas.Application.Common;
using Coglatas.Application.SurveyFeedback.Csv;
using Coglatas.Web.Configuration;
using Coglatas.Web.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Coglatas.Web.Controllers;

[AqProtectedEndpoint]
[ApiController]
[Authorize]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[EnableRateLimiting(HttpSecurityPolicy.TenantExportRateLimitPolicy)]
[Route("api/v1/core")]
[ProducesResponseType<ApiErrorEnvelope>(StatusCodes.Status401Unauthorized, "application/json")]
[ProducesResponseType<ApiErrorEnvelope>(StatusCodes.Status403Forbidden, "application/json")]
[ProducesResponseType<ApiErrorEnvelope>(StatusCodes.Status404NotFound, "application/json")]
[ProducesResponseType<ApiErrorEnvelope>(StatusCodes.Status500InternalServerError, "application/json")]
[ProducesResponseType<RateLimitResponse>(StatusCodes.Status429TooManyRequests, "application/json")]
public sealed class FeedbackCsvController(FeedbackCsvService exports) : ControllerBase
{
    [HttpPost("presentations/{id:guid}/feedback-export")]
    [RequiresAqProtectedIdempotencyKey]
    [RequestSizeLimit(4096)]
    [ProducesResponseType<ApiSuccessEnvelope<FeedbackCsvQueued>>(StatusCodes.Status202Accepted, "application/json")]
    [ProducesResponseType<ApiErrorEnvelope>(StatusCodes.Status400BadRequest, "application/json")]
    [ProducesResponseType<ApiErrorEnvelope>(StatusCodes.Status409Conflict, "application/json")]
    [ProducesResponseType<ApiErrorEnvelope>(StatusCodes.Status413PayloadTooLarge, "application/json")]
    [ProducesResponseType<ErrorResponse>(StatusCodes.Status413PayloadTooLarge, "application/json")]
    public async Task<IActionResult> Create(Guid id, FeedbackCsvRequest request, CancellationToken cancellationToken)
    {
        var key = AqProtectedIdempotencyKey.Read(Request.Headers);
        if (!key.IsSuccess)
            return Fail(key);

        var result = await exports.RequestAsync(id, request, key.Value, HttpContext.TraceIdentifier, cancellationToken);
        return result.IsSuccess
            ? StatusCode(StatusCodes.Status202Accepted, new ApiSuccessEnvelope<FeedbackCsvQueued>(
                result.Value!.RequestId, result.Value.Data, Array.Empty<object>()))
            : Fail(result);
    }

    [HttpGet("presentation-feedback-exports/{id:guid}")]
    [ProducesResponseType<ApiSuccessEnvelope<FeedbackCsvStatus>>(StatusCodes.Status200OK, "application/json")]
    [ProducesResponseType<ApiErrorEnvelope>(StatusCodes.Status409Conflict, "application/json")]
    [ProducesResponseType<ApiErrorEnvelope>(StatusCodes.Status410Gone, "application/json")]
    [ProducesResponseType<ApiErrorEnvelope>(StatusCodes.Status413PayloadTooLarge, "application/json")]
    [ProducesResponseType<ErrorResponse>(StatusCodes.Status413PayloadTooLarge, "application/json")]
    public async Task<IActionResult> GetStatus(Guid id, CancellationToken cancellationToken)
    {
        var result = await exports.StatusAsync(id, cancellationToken);
        return result.IsSuccess ? Ok(ApiEnvelope.Success(HttpContext, result.Value!)) : Fail(result);
    }

    [HttpPost("presentation-feedback-exports/{id:guid}/download-grants")]
    [RequiresAqProtectedIdempotencyKey]
    [RequestSizeLimit(4096)]
    [ProducesResponseType<ApiSuccessEnvelope<FeedbackCsvGrantReceipt>>(StatusCodes.Status201Created, "application/json")]
    [ProducesResponseType<ApiErrorEnvelope>(StatusCodes.Status400BadRequest, "application/json")]
    [ProducesResponseType<ApiErrorEnvelope>(StatusCodes.Status409Conflict, "application/json")]
    [ProducesResponseType<ApiErrorEnvelope>(StatusCodes.Status410Gone, "application/json")]
    [ProducesResponseType<ErrorResponse>(StatusCodes.Status413PayloadTooLarge, "application/json")]
    public async Task<IActionResult> CreateGrant(Guid id, CancellationToken cancellationToken)
    {
        var key = AqProtectedIdempotencyKey.Read(Request.Headers);
        if (!key.IsSuccess)
            return Fail(key);

        var result = await exports.GrantAsync(id, key.Value, HttpContext.TraceIdentifier, cancellationToken);
        return result.IsSuccess
            ? StatusCode(StatusCodes.Status201Created, new ApiSuccessEnvelope<FeedbackCsvGrantReceipt>(
                result.Value!.RequestId, result.Value.Data, Array.Empty<object>()))
            : Fail(result);
    }

    [HttpGet("presentation-feedback-exports/{id:guid}/download-grants/{grantId:guid}/content")]
    [ProducesResponseType<Stream>(StatusCodes.Status200OK, "text/csv", "application/json",
        Description = "UTF-8 feedback attachment. Choose CSV (default) or the versioned JSON export with the format parameter.")]
    [ProducesResponseType<ApiErrorEnvelope>(StatusCodes.Status400BadRequest, "application/json")]
    [ProducesResponseType<ApiErrorEnvelope>(StatusCodes.Status410Gone, "application/json")]
    [ProducesResponseType<ApiErrorEnvelope>(StatusCodes.Status413PayloadTooLarge, "application/json")]
    [ProducesResponseType<ErrorResponse>(StatusCodes.Status413PayloadTooLarge, "application/json")]
    public async Task<IActionResult> Download(Guid id, Guid grantId, string? format, CancellationToken cancellationToken)
    {
        if (format is not (null or "csv" or "json"))
            return Fail(Result<FeedbackCsvFile>.Failure(new ApplicationErrorDetail("ValidationFailed", "Select csv or json.")));

        var json = format == "json";
        var result = await exports.DownloadAsync(id, grantId,
            json ? FeedbackExportFormat.Json : FeedbackExportFormat.Csv, cancellationToken);
        if (!result.IsSuccess)
            return Fail(result);

        return json
            ? File(result.Value!.Content, "application/json; charset=utf-8", "presentation-feedback.json")
            : File(result.Value!.Content, "text/csv; charset=utf-8", "presentation-feedback.csv");
    }

    private IActionResult Fail<T>(Result<T> result)
    {
        var detail = result.ErrorDetail ?? new ApplicationErrorDetail("UnexpectedError", "The export could not be completed.");
        var status = detail.Code switch
        {
            "AuthenticationRequired" => StatusCodes.Status401Unauthorized,
            "NotFound" => StatusCodes.Status404NotFound,
            "CapabilityDenied" or "RestrictedFieldDenied" => StatusCodes.Status403Forbidden,
            "ConcurrentModification" or "IdempotencyConflict" => StatusCodes.Status409Conflict,
            "ExportExpired" => StatusCodes.Status410Gone,
            "ExportTooLarge" => StatusCodes.Status413PayloadTooLarge,
            "ValidationFailed" or "MissingIdempotencyKey" or "InvalidIdempotencyKey" => StatusCodes.Status400BadRequest,
            _ => StatusCodes.Status500InternalServerError
        };

        return StatusCode(status, ApiEnvelope.Error(HttpContext, status, detail.Code, detail.Message, detail.Target));
    }
}
