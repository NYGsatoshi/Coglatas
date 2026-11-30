namespace Coglatas.Domain.Entities;

/// <summary>Prepares a branch-only target revision without creating or activating a published schema row.</summary>
public sealed class SurveyBranchPublication
{
    private SurveyBranchPublication(Guid previousSchemaId, long expectedTargetVersionNo, Guid commonVersionId,
        TargetQuestionSetVersion additionalVersion, string versionRef, SurveyBranchSnapshot branches, string schemaDigest)
    {
        PreviousSchemaId = previousSchemaId;
        ExpectedTargetVersionNo = expectedTargetVersionNo;
        CommonVersionId = commonVersionId;
        AdditionalVersion = additionalVersion;
        VersionRef = versionRef;
        Branches = branches;
        SchemaDigest = schemaDigest;
    }

    public Guid PreviousSchemaId { get; }
    public long ExpectedTargetVersionNo { get; }
    public Guid CommonVersionId { get; }
    public TargetQuestionSetVersion AdditionalVersion { get; }
    public string VersionRef { get; }
    public SurveyBranchSnapshot Branches { get; }
    public string SchemaDigest { get; }

    public static SurveyBranchPublication Prepare(SurveyTarget target, PublishedSurveySchema previousSchema,
        FormVersion common, TargetQuestionSetVersion previousAdditional, int revisionNumber, string versionRef,
        string ruleJson, DateTimeOffset publicationTime)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(versionRef);
        if (versionRef.Length > 128 || versionRef == previousSchema.VersionRef)
            throw new ArgumentException("A branch revision requires a fresh publication reference.", nameof(versionRef));

        if (target.PublishedSchemaId != previousSchema.Id || previousSchema.TenantId != target.TenantId ||
            previousSchema.SurveyTargetId != target.Id || previousSchema.FormDefinitionId != target.FormDefinitionId ||
            common.TenantId != target.TenantId || common.FormDefinitionId != target.FormDefinitionId ||
            previousAdditional.TenantId != target.TenantId || previousAdditional.SurveyTargetId != target.Id ||
            common.Id != previousSchema.FormVersionId || previousAdditional.Id != previousSchema.TargetQuestionSetVersionId)
        {
            throw new ArgumentException("Branch publication must use this target's current immutable composition.");
        }

        if (revisionNumber <= previousAdditional.Number || publicationTime < previousSchema.PublishedAtUtc ||
            publicationTime < common.PublishedAtUtc || publicationTime < previousAdditional.PublishedAtUtc)
        {
            throw new ArgumentException("The branch revision must follow the current publication.");
        }

        PublishedSurveySchema.ReadBranchSnapshot(common.SnapshotJson, previousAdditional.SnapshotJson, null,
            previousSchema.SchemaDigest);
        var branches = SurveyBranchSnapshot.Read(ruleJson,
            PublishedSurveySchema.ReadFields(common.SnapshotJson, previousAdditional.SnapshotJson));
        var next = previousAdditional.CopyForBranchPublication(target, revisionNumber, publicationTime);
        return new SurveyBranchPublication(previousSchema.Id, target.VersionNo, common.Id, next, versionRef, branches,
            PublishedSurveySchema.ComputeDigest(common.SnapshotJson, next.SnapshotJson, branches));
    }
}
