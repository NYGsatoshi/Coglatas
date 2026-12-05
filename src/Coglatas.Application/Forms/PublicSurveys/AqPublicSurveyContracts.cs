using System.Text.Json;
using System.Text.Json.Serialization;
using Coglatas.Domain.Entities;

namespace Coglatas.Application.Forms.PublicSurveys;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record AqPublicAnswerInput(
    [property: JsonRequired] string FieldKey,
    [property: JsonRequired] JsonElement Value);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record AqPublicSubmissionInput(
    [property: JsonRequired] string VersionRef,
    [property: JsonRequired] string SchemaDigest,
    [property: JsonRequired] IReadOnlyList<AqPublicAnswerInput> Answers,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Name,
    bool AccountOptIn);

public sealed record AqPublicProgram(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Title,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? TimeZone,
    IReadOnlyList<AqPublicProgramEntry> Presentations,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? NextCursor,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? Filters = null);

public sealed record AqProgramFilters(string? Search, string? Venue, DateTimeOffset? FromUtc, DateTimeOffset? UntilUtc)
{
    public const int MaximumTextLength = 160;
}

public sealed record AqPublicProgramEntry(
    string SurveyEntryRef,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Title,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? StartAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? EndAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Venue,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? PresenterDisplayNames = null);

public sealed record AqPublicOption(string OptionKey, string Label,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SurveyLabelTranslations? LabelTranslations = null);

public sealed record AqPublicField(
    string FieldKey,
    string Label,
    bool Required,
    string Type,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<AqPublicOption>? Options,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] JsonElement? Constraints);

public sealed record AqPublicForm(
    string Title,
    string VersionRef,
    string SchemaDigest,
    IReadOnlyList<AqPublicField> Fields,
    string NameMode,
    bool AccountOptInAvailable,
    string ReceptionState,
    string LocalMarkerKey,
    string Notice,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ReceptionReason = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool RequiresConfirmation = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? DescriptionMarkdown = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AqPublicTheme? Theme = null);

public sealed record AqPublicTheme(string Background, string Text, string ActionBackground,
    string ActionText, string Font, string Radius, string Spacing);

public sealed record AqPublicReceipt(string RequestId);

public sealed record AqPublicCommandResult(string? ErrorCode, AqPublicReceipt? Receipt = null, string? Reason = null)
{
    public static AqPublicCommandResult Reject(string code, string? reason = null) => new(code, Reason: reason);
    public static AqPublicCommandResult Accept(AqPublicReceipt receipt) => new(null, receipt);
}

public sealed record AqPublicSession(Guid UserId, Guid SessionId);

public sealed record AqPublicSurveyTarget(
    SurveyTarget Target,
    PublishedSurveySchema Schema,
    EventFeedbackSettings Settings,
    SurveyCampaign Campaign,
    FormDefinition Definition,
    IReadOnlyList<FormFieldDefinition> Fields,
    bool AccountEligible,
    bool ParentCanReceive = true,
    PublishedSurveyComponentSnapshots? Components = null);

public sealed record AqPublicWritePlan(
    string IntentDigest,
    string RequestId,
    string? RespondentName,
    Guid? AccountUserId,
    IReadOnlyDictionary<string, JsonElement> Answers,
    DateTimeOffset SubmittedAt);

public sealed record AqPublicWriteDecision(AqPublicCommandResult Result, AqPublicWritePlan? Plan = null);

public interface IAqPublicSurveyStore
{
    Task<AqPublicProgram?> ReadProgramAsync(string codeDigest, string? cursor, int pageSize, CancellationToken cancellationToken,
        AqProgramFilters? filters = null);

    Task<AqPublicSurveyTarget?> ReadTargetAsync(string codeDigest, AqPublicSession? session, CancellationToken cancellationToken);

    /// <summary>
    /// Resolve and revalidate the current code and parent before loading a receipt. Serialize competing key writers.
    /// Run the supplied decision against the revalidated snapshot and commit any accepted plan and receipt together.
    /// </summary>
    Task<AqPublicCommandResult> SubmitAsync(
        string codeDigest,
        string keyDigest,
        AqPublicSession? session,
        Func<AqPublicSurveyTarget, SubmissionIdempotency?, AqPublicWriteDecision> decide,
        CancellationToken cancellationToken);
}

public sealed class AqInvalidProgramCursorException() : Exception("The public program cursor is invalid.");

public sealed record AqProgramCursor(Guid EventId, Guid CodeId, DateTimeOffset StartsAtUtc, Guid PresentationId, string? FilterScope = null);

public interface IAqPublicProjectionCodec
{
    string ProtectEntry(string code);
    string? UnprotectEntry(string protectedCode);
    string ProtectCursor(AqProgramCursor cursor);
    AqProgramCursor? UnprotectCursor(string protectedCursor);
}
