using System.ComponentModel.DataAnnotations;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml;
using Coglatas.Application.Common;
using Coglatas.Application.Forms.SurveyManagement;
using Coglatas.Web.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.VisualBasic.FileIO;

namespace Coglatas.Web.Controllers;

[AqProtectedEndpoint]
[ApiController]
[Authorize]
[Route("api/v1/core/events/{eventId:guid}/presentations")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[ProducesResponseType<ApiErrorEnvelope>(StatusCodes.Status400BadRequest, "application/json")]
[ProducesResponseType<ApiErrorEnvelope>(StatusCodes.Status401Unauthorized, "application/json")]
[ProducesResponseType<ApiErrorEnvelope>(StatusCodes.Status403Forbidden, "application/json")]
[ProducesResponseType<ApiErrorEnvelope>(StatusCodes.Status404NotFound, "application/json")]
[ProducesResponseType<ApiErrorEnvelope>(StatusCodes.Status500InternalServerError, "application/json")]
public sealed class AqRosterImportController(
    AqSurveyManagementService management,
    IDataProtectionProvider protection) : ControllerBase
{
    private const int MaximumBytes = 64 * 1024;
    private static readonly string[] Columns = ["presentationId", "role", "personRef", "pendingRosterRef"];
    private readonly IAqRosterPreviewCodec _previewCodec = new PreviewCodec(protection);

    [HttpPost("import-preview")]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(MaximumBytes + 4096)]
    [RequestFormLimits(MultipartBodyLengthLimit = MaximumBytes)]
    [ProducesResponseType<ApiSuccessEnvelope<AqRosterPreview>>(StatusCodes.Status200OK, "application/json")]
    [ProducesResponseType<ErrorResponse>(StatusCodes.Status413PayloadTooLarge, "application/json")]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status415UnsupportedMediaType, "application/problem+json")]
    public async Task<IActionResult> Preview(Guid eventId, [Required] IFormFile? file, CancellationToken cancellationToken)
    {
        if (file is null || file.Length is <= 0 or > MaximumBytes)
            return Invalid("Provide one bounded CSV or XLSX file.");

        // Binding supplies the named file; the parsed form also includes parts with other names.
        if (!IsSingleFileForm(await Request.ReadFormAsync(cancellationToken)))
            return Invalid("Provide one bounded CSV or XLSX file.");

        if (string.Equals(Path.GetExtension(file.FileName), ".xlsx", StringComparison.OrdinalIgnoreCase))
            return await PreviewWorkbookAsync(eventId, file, cancellationToken);

        AqRosterNormalizedRows? normalized;
        try
        {
            using var stream = file.OpenReadStream();
            using var parser = new TextFieldParser(stream, new UTF8Encoding(false, true), detectEncoding: false);
            parser.TextFieldType = FieldType.Delimited;
            parser.HasFieldsEnclosedInQuotes = true;
            parser.TrimWhiteSpace = false;
            parser.SetDelimiters(",");

            var header = parser.ReadFields();
            if (header is not { Length: 4 })
                return Invalid("The roster CSV header is invalid.");
            header[0] = header[0].TrimStart('\uFEFF');
            if (!header.SequenceEqual(Columns))
                return Invalid("The roster CSV header is invalid.");

            normalized = AqRosterRowNormalizer.Normalize(ReadRows(parser, cancellationToken), cancellationToken);
        }
        catch (Exception error) when (error is MalformedLineException or DecoderFallbackException)
        {
            return Invalid("The roster CSV must use well-formed UTF-8 and quoted CSV syntax.");
        }

        if (normalized is null)
            return Invalid("The roster CSV contains too many rows.");

        return Respond(await management.PreviewRosterAsync(eventId, normalized.Rows, normalized.Diagnostics, _previewCodec, cancellationToken));
    }

    private static bool IsSingleFileForm(IFormCollection form) =>
        form.Files.Count == 1 && form.Count == 0;

    private async Task<IActionResult> PreviewWorkbookAsync(Guid eventId, IFormFile file, CancellationToken cancellationToken)
    {
        AqRosterNormalizedRows? normalized;
        try
        {
            using var stream = file.OpenReadStream();
            normalized = AqRosterRowNormalizer.Normalize(AqRosterWorkbook.Read(stream, Columns, cancellationToken), cancellationToken);
        }
        catch (Exception error) when (error is InvalidDataException or XmlException)
        {
            return Invalid("The roster XLSX must contain one worksheet with the roster header and plain-text cells.");
        }

        if (normalized is null)
            return Invalid("The roster XLSX contains too many rows.");

        return Respond(await management.PreviewRosterAsync(eventId, normalized.Rows, normalized.Diagnostics, _previewCodec, cancellationToken));
    }

    private static IEnumerable<AqRosterCells> ReadRows(TextFieldParser parser, CancellationToken cancellationToken)
    {
        for (var row = 2; !parser.EndOfData; row++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (row > AqRosterRowNormalizer.MaximumRows + 1)
            {
                // Preserve the row-limit diagnostic without parsing the first excess record.
                yield return new AqRosterCells(row, null);
                yield break;
            }
            yield return new AqRosterCells(row, parser.ReadFields());
        }
    }

    [HttpPost("import-commit")]
    [RequiresAqProtectedIdempotencyKey]
    [RequestSizeLimit(MaximumBytes)]
    [ProducesResponseType<ApiSuccessEnvelope<AqRosterReceipt>>(StatusCodes.Status200OK, "application/json")]
    [ProducesResponseType<ApiErrorEnvelope>(StatusCodes.Status409Conflict, "application/json")]
    [ProducesResponseType<ErrorResponse>(StatusCodes.Status413PayloadTooLarge, "application/json")]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status415UnsupportedMediaType, "application/problem+json")]
    public async Task<IActionResult> Commit(Guid eventId, AqCommitRosterRequest request, CancellationToken cancellationToken)
    {
        var key = AqProtectedIdempotencyKey.Read(Request.Headers);
        if (key.ErrorDetail is { } error)
            return Failure(StatusCodes.Status400BadRequest, error.Code, error.Message, error.Target);

        return Respond(await management.CommitRosterAsync(eventId, request, key.Value!, _previewCodec, cancellationToken));
    }

    private IActionResult Respond<T>(Result<T> result)
    {
        if (result.IsSuccess)
            return Ok(ApiEnvelope.Success(HttpContext, result.Value));
        var error = result.ErrorDetail;
        var status = error?.Code switch
        {
            "AuthenticationRequired" => StatusCodes.Status401Unauthorized,
            "NotFound" => StatusCodes.Status404NotFound,
            "CapabilityDenied" => StatusCodes.Status403Forbidden,
            "InvalidStateTransition" or "RowVersionConflict" or "ConcurrentModification" or "IdempotencyConflict" => StatusCodes.Status409Conflict,
            _ => StatusCodes.Status400BadRequest,
        };
        return Failure(status, error?.Code ?? "ValidationFailed", error?.Message ?? "The roster request was invalid.");
    }

    private IActionResult Invalid(string message) => Failure(StatusCodes.Status400BadRequest, "ValidationFailed", message);

    private IActionResult Failure(int status, string code, string message, string? target = null) =>
        StatusCode(status, ApiEnvelope.Error(HttpContext, status, code, message, target));

    private sealed class PreviewCodec(IDataProtectionProvider protection) : IAqRosterPreviewCodec
    {
        private readonly IDataProtector _protector = protection.CreateProtector("Coglatas.AQ.RosterPreview.v1");

        public string Protect(AqRosterPreviewState preview) => _protector.Protect(JsonSerializer.Serialize(preview));

        public AqRosterPreviewState? Unprotect(string value)
        {
            try
            {
                return JsonSerializer.Deserialize<AqRosterPreviewState>(_protector.Unprotect(value));
            }
            catch (Exception error) when (error is CryptographicException or JsonException or FormatException)
            {
                return null;
            }
        }
    }
}
