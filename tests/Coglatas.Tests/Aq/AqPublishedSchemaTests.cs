using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Coglatas.Domain.Entities;
using Coglatas.Domain.Enums;

namespace Coglatas.Tests.Aq;

[Trait("Feature", "AQ")]
public sealed class AqPublishedSchemaTests
{
    private static readonly DateTimeOffset PublishedAt = new(2026, 11, 24, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void PublicationRejectsNullOptionDeserializedFromAQuestion()
    {
        var field = Assert.Single(PublishedSurveySchema.ReadFields("""
            [{"fieldKey":"choice","label":"Choice","type":"singleChoice","required":false,"options":[null]}]
            """, "[]"));

        Assert.False(field.HasValidLabelTranslations());
        Assert.Throws<ArgumentException>(() => FormVersion.Publish(NewDefinition(), 1, [field], PublishedAt));
    }

    [Fact]
    public void PublishingCopiesQuestionAndOptionIdentities()
    {
        var options = new List<SurveyOption> { new("green", "Green"), new("blue", "Blue") };
        var fields = new List<SurveyField>
        {
            new("color", "Preferred colour", SurveyFieldType.SingleChoice, true, options)
        };

        var definition = NewDefinition();
        var first = FormVersion.Publish(definition, 1, fields, PublishedAt);
        var firstSnapshot = first.SnapshotJson;
        options[0] = new SurveyOption("green", "Light green");
        fields[0] = fields[0] with { Label = "Preferred color" };
        var second = FormVersion.Publish(definition, 2, fields, PublishedAt.AddMinutes(1));

        Assert.Equal("Preferred colour", Assert.Single(first.Fields).Label);
        Assert.Equal("Preferred color", Assert.Single(second.Fields).Label);
        Assert.Equal(first.Fields[0].FieldKey, second.Fields[0].FieldKey);
        Assert.Equal(firstSnapshot, first.SnapshotJson);
        Assert.NotEqual(first.SnapshotJson, second.SnapshotJson);
        var firstColor = Assert.Single(PublishedSurveySchema.ReadFields(firstSnapshot, "[]"));
        Assert.Equal(new SurveyOption("green", "Green"), firstColor.Options[0]);
        Assert.Equal(new SurveyOption("blue", "Blue"), firstColor.Options[1]);
    }

    [Fact]
    public void PublishedSnapshotRejectsRepeatedQuestionAndOptionKeys()
    {
        var form = NewDefinition();
        var text = new SurveyField("same", "Comment", SurveyFieldType.Text, false, []);
        Assert.Throws<ArgumentException>(() =>
            FormVersion.Publish(form, 1, [text, text with { Label = "Duplicate question" }], PublishedAt));

        var choice = new SurveyField("choice", "Choice", SurveyFieldType.SingleChoice, false,
            [new("same", "Option A"), new("same", "Option B")]);
        Assert.Throws<ArgumentException>(() =>
            FormVersion.Publish(form, 1, [choice], PublishedAt));
    }

    [Fact]
    public void CompositionDigestChangesWhenTheVersionOrderOrContentChanges()
    {
        const string common = """[{"fieldKey":"common","label":"Common"}]""";
        const string additional = """[{"fieldKey":"extra","label":"Extra"}]""";
        var original = PublishedSurveySchema.ComputeDigest(common, additional);

        Assert.Matches("^[0-9a-f]{64}$", original);
        Assert.Equal(original, PublishedSurveySchema.ComputeDigest(common, additional));
        Assert.NotEqual(original, PublishedSurveySchema.ComputeDigest(additional, common));
        Assert.NotEqual(original, PublishedSurveySchema.ComputeDigest(common, "[]"));
        Assert.NotEqual(original, PublishedSurveySchema.ComputeDigest(common.Replace("Common", "Revised", StringComparison.Ordinal), additional));
    }

    [Fact]
    public void CompositionPinsCommonFieldsBeforeTargetFieldsAndSupportsEmptyAdditionalVersion()
    {
        var (_, definition, target) = NewPublicationScope();
        var comment = new SurveyField("comment", "Comment", SurveyFieldType.Text, false, []);
        var extra = new SurveyField("helpful", "Helpful", SurveyFieldType.Boolean, true, []);
        var common = FormVersion.Publish(definition, 1, [comment], PublishedAt);
        var empty = TargetQuestionSetVersion.Publish(target, 1, [], PublishedAt);
        var additional = TargetQuestionSetVersion.Publish(target, 2, [extra], PublishedAt);

        var noAdditions = PublishedSurveySchema.Compose(target, common, empty, "composition-1", PublishedAt);
        var composition = PublishedSurveySchema.Compose(target, common, additional, "composition-2", PublishedAt);

        Assert.Equal(common.Fields[0].Id, Assert.Single(noAdditions.Fields).FormFieldDefinitionId);
        Assert.Equal([common.Fields[0].Id, additional.Fields[0].Id],
            composition.Fields.Select(field => field.FormFieldDefinitionId));
        Assert.Equal([0, 1], composition.Fields.Select(field => field.SortOrder));
        Assert.Equal(common.Id, composition.FormVersionId);
        Assert.Equal(additional.Id, composition.TargetQuestionSetVersionId);
        Assert.NotEqual(noAdditions.SchemaDigest, composition.SchemaDigest);

        var duplicate = TargetQuestionSetVersion.Publish(target, 3, [comment], PublishedAt);
        Assert.Throws<ArgumentException>(() =>
            PublishedSurveySchema.Compose(target, common, duplicate, "composition-3", PublishedAt));
    }

    [Fact]
    public void AppearanceCompanionPinsEachPublicationWithoutChangingTheQuestionDigest()
    {
        var (_, form, target) = NewPublicationScope();
        var common = FormVersion.Publish(form, 1, [new("comment", "Comment", SurveyFieldType.Text, false, [])], PublishedAt);
        var additional = TargetQuestionSetVersion.Publish(target, 1, [], PublishedAt);
        var legacy = PublishedSurveySchema.Compose(target, common, additional, "legacy", PublishedAt);
        var tenant = new FormDesignLayer(Font: FormDesignFont.SystemSerif);
        var workspace = new FormDesignLayer(Spacing: FormDesignSpacing.Spacious);
        var activityEvent = new FormDesignLayer(Mode: FormDesignMode.Dark);
        var formLayer = new FormDesignLayer(Radius: FormDesignRadius.Large);
        var first = PublishedSurveyAppearance.Compose(target, common, additional, "first", PublishedAt,
            tenant, workspace, activityEvent, formLayer);
        var next = PublishedSurveyAppearance.Compose(target, common, additional, "next", PublishedAt.AddMinutes(1),
            tenant, workspace, activityEvent with { Mode = FormDesignMode.Light }, formLayer);

        var stored = first.Appearance.WriteSnapshot();
        var restored = PublishedSurveyAppearance.ReadSnapshot(target, first.Schema, stored);
        Assert.Equal(legacy.SchemaDigest, first.Schema.SchemaDigest);
        Assert.Equal(legacy.SchemaDigest, next.Schema.SchemaDigest);
        Assert.NotEqual(first.Schema.Id, next.Schema.Id);
        Assert.Equal("#0B141D", restored.Theme.Background.ToString());
        Assert.Equal(FormDesignRadius.Large, restored.Theme.Radius);
        Assert.Equal(FormDesignFont.SystemSerif, restored.Theme.Font);
        Assert.Equal(FormDesignSpacing.Spacious, restored.Theme.Spacing);
        Assert.Equal("#FFFFFF", next.Appearance.Theme.Background.ToString());
        Assert.Null(restored.DescriptionMarkdown);
        var legacyShape = JsonSerializer.Serialize(new
        {
            FormatVersion = 1,
            first.Schema.TenantId,
            target.EventId,
            TargetId = first.Schema.SurveyTargetId,
            PublishedSchemaId = first.Schema.Id,
            first.Appearance.Theme
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) }
        });
        Assert.Equal(legacyShape, stored);
        Assert.Equal(stored, restored.WriteSnapshot());
        Assert.Throws<InvalidOperationException>(() => PublishedSurveyAppearance.ReadSnapshot(target, next.Schema, stored));
        Assert.Throws<InvalidOperationException>(() => PublishedSurveyAppearance.ReadSnapshot(target, first.Schema,
            stored.Replace("\"formatVersion\":1", "\"formatVersion\":2", StringComparison.Ordinal)));
    }

    [Fact]
    public void DescriptionSnapshotPinsNormalizedMarkdownWithoutActivatingThePublication()
    {
        var (_, form, target) = NewPublicationScope();
        var common = FormVersion.Publish(form, 1, [new("comment", "Comment", SurveyFieldType.Text, false, [])], PublishedAt);
        var additional = TargetQuestionSetVersion.Publish(target, 1, [], PublishedAt);
        var previous = PublishedSurveySchema.Compose(target, common, additional, "legacy", PublishedAt);
        target.Publish(target.VersionNo, previous);
        var candidate = PublishedSurveyAppearance.Compose(target, common, additional, "description", PublishedAt,
            null, null, null, null, "**\u3054\u6848\u5185**\r\n\r- [Notice](https://example.test)  ");

        var json = Assert.IsType<string>(candidate.Schema.AppearanceSnapshotJson);
        var restored = PublishedSurveyAppearance.ReadSnapshot(target, candidate.Schema, json);
        Assert.Equal("**\u3054\u6848\u5185**\n\n- [Notice](https://example.test)  ", restored.DescriptionMarkdown);
        Assert.Equal(json, restored.WriteSnapshot());
        Assert.Equal(previous.SchemaDigest, candidate.Schema.SchemaDigest);
        Assert.Null(previous.AppearanceSnapshotJson);
        Assert.Equal(previous.Id, target.PublishedSchemaId);
        Assert.Throws<InvalidOperationException>(() => PublishedSurveyAppearance.ReadSnapshot(target, previous, json));
        Assert.Throws<InvalidOperationException>(() => PublishedSurveyAppearance.ReadSnapshot(target, candidate.Schema,
            json.Replace("\"formatVersion\":2", "\"formatVersion\":1", StringComparison.Ordinal)));
        Assert.Throws<InvalidOperationException>(() => PublishedSurveyAppearance.ReadSnapshot(target, candidate.Schema,
            json.Replace("\\n", "\\r", StringComparison.Ordinal)));
    }

    [Fact]
    public void SuccessorAppearanceUsesNewSchemaIdentityAndRetainsThePinnedThemeAndDescription()
    {
        var (_, form, target) = NewPublicationScope();
        var common = FormVersion.Publish(form, 1, [new("comment", "Comment", SurveyFieldType.Text, false, [])], PublishedAt);
        var initial = TargetQuestionSetVersion.Publish(target, 1, [], PublishedAt);
        var previous = PublishedSurveyAppearance.Compose(target, common, initial, "previous", PublishedAt,
            null, null, null, new FormDesignLayer(Radius: FormDesignRadius.Large), "Published notice");
        var additional = TargetQuestionSetVersion.Publish(target, 2, [], PublishedAt);
        var next = PublishedSurveySchema.Compose(target, common, additional, "next", PublishedAt.AddMinutes(1));

        PublishedSurveyAppearance.CarryForward(target, previous.Schema, next);

        var nextJson = Assert.IsType<string>(next.AppearanceSnapshotJson);
        Assert.NotEqual(previous.Schema.AppearanceSnapshotJson, nextJson);
        var restored = PublishedSurveyAppearance.ReadSnapshot(target, next, nextJson);
        Assert.Equal(previous.Appearance.Theme, restored.Theme);
        Assert.Equal("Published notice", restored.DescriptionMarkdown);
        Assert.Throws<InvalidOperationException>(() => PublishedSurveyAppearance.ReadSnapshot(target, previous.Schema, nextJson));
    }

    [Fact]
    public void DescriptionAssemblyEnforcesBothCharacterAndEscapedStorageLimits()
    {
        var (_, form, target) = NewPublicationScope();
        var common = FormVersion.Publish(form, 1, [new("comment", "Comment", SurveyFieldType.Text, false, [])], PublishedAt);
        var additional = TargetQuestionSetVersion.Publish(target, 1, [], PublishedAt);

        (PublishedSurveySchema Schema, PublishedSurveyAppearance Appearance) Compose(string description) =>
            PublishedSurveyAppearance.Compose(target, common, additional, "description", PublishedAt,
                null, null, null, null, description);

        Assert.Null(Compose("  \r\n  ").Appearance.DescriptionMarkdown);
        Assert.Equal(4_000, Compose(new string('a', 4_000)).Appearance.DescriptionMarkdown?.Length);
        var fittingJapanese = Compose(new string('\u3042', 1_000)).Appearance;
        Assert.Contains("\\u3042", fittingJapanese.WriteSnapshot(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1_000, fittingJapanese.DescriptionMarkdown?.Length);
        Assert.Throws<ArgumentException>(() => Compose(new string('a', 4_001)));
        Assert.Equal("json", Assert.Throws<ArgumentException>(() => Compose(new string('\u3042', 4_000))).ParamName);
        Assert.Throws<ArgumentException>(() => Compose("Notice\0"));
        Assert.Throws<EncoderFallbackException>(() => Compose("Notice\uD800"));
    }

    [Fact]
    public void AppearanceAssemblyRejectsUnsafePalettesAndUnresolvedImages()
    {
        var (_, form, target) = NewPublicationScope();
        var common = FormVersion.Publish(form, 1, [new("comment", "Comment", SurveyFieldType.Text, false, [])], PublishedAt);
        var additional = TargetQuestionSetVersion.Publish(target, 1, [], PublishedAt);
        var contrast = new FormDesignLayer(Text: FormDesignColor.Parse("#FFFFFF"));
        var unresolved = new FormDesignLayer(Logo: new FormDesignAsset(Guid.NewGuid(), new string('a', 64), true, null));

        Assert.Throws<InvalidOperationException>(() => PublishedSurveyAppearance.Compose(target, common, additional,
            "contrast", PublishedAt, null, null, null, contrast));
        Assert.Throws<InvalidOperationException>(() => PublishedSurveyAppearance.Compose(target, common, additional,
            "image", PublishedAt, null, null, null, unresolved));
    }

    [Fact]
    public void PreparingABranchRevisionPinsTheCurrentCompositionWithoutActivatingIt()
    {
        var (_, definition, target) = NewPublicationScope();
        var common = FormVersion.Publish(definition, 1, [new("rating", "Rating", SurveyFieldType.Number, true, [])], PublishedAt);
        var extra = TargetQuestionSetVersion.Publish(target, 1, [new("details", "Details", SurveyFieldType.Text, true, [])], PublishedAt);
        var previous = PublishedSurveySchema.Compose(target, common, extra, "legacy", PublishedAt);
        target.Publish(target.VersionNo, previous);
        var versionBefore = target.VersionNo;
        var legacyDigest = previous.SchemaDigest;
        var next = SurveyBranchPublication.Prepare(target, previous, common, extra, 2, "new-branch", BranchRules, PublishedAt.AddMinutes(1));

        Assert.Equal(common.Id, next.CommonVersionId);
        Assert.Equal(previous.Id, next.PreviousSchemaId);
        Assert.Equal(versionBefore, next.ExpectedTargetVersionNo);
        Assert.Equal(2, next.AdditionalVersion.Number);
        Assert.NotEqual(extra.Id, next.AdditionalVersion.Id);
        Assert.Equal(extra.SnapshotJson, next.AdditionalVersion.SnapshotJson);
        Assert.Equal(extra.Fields[0].FieldKey, next.AdditionalVersion.Fields[0].FieldKey);
        Assert.NotEqual(extra.Fields[0].Id, next.AdditionalVersion.Fields[0].Id);
        Assert.Equal(next.AdditionalVersion.Id, next.AdditionalVersion.Fields[0].TargetQuestionSetVersionId);
        Assert.Equal(previous.Id, target.PublishedSchemaId);
        Assert.Equal(versionBefore, target.VersionNo);
        Assert.Equal(legacyDigest, previous.SchemaDigest);
        Assert.NotEqual(legacyDigest, next.SchemaDigest);
        Assert.Equal(next.Branches.Json, PublishedSurveySchema.ReadBranchSnapshot(common.SnapshotJson,
            next.AdditionalVersion.SnapshotJson, next.Branches.Json, next.SchemaDigest)?.Json);
    }

    [Fact]
    public void PreparingABranchRevisionRejectsStaleOrMismatchedComponentIdentity()
    {
        var (_, definition, target) = NewPublicationScope();
        var common = FormVersion.Publish(definition, 1, [new("rating", "Rating", SurveyFieldType.Number, true, [])], PublishedAt);
        var extra = TargetQuestionSetVersion.Publish(target, 1, [new("details", "Details", SurveyFieldType.Text, true, [])], PublishedAt);
        var previous = PublishedSurveySchema.Compose(target, common, extra, "legacy", PublishedAt);
        var another = TargetQuestionSetVersion.Publish(target, 2, [new("details", "Details", SurveyFieldType.Text, true, [])], PublishedAt);

        Assert.Throws<ArgumentException>(() =>
            SurveyBranchPublication.Prepare(target, previous, common, extra, 2, "next", BranchRules, PublishedAt));
        target.Publish(target.VersionNo, previous);
        Assert.Throws<ArgumentException>(() =>
            SurveyBranchPublication.Prepare(target, previous, common, another, 3, "next", BranchRules, PublishedAt));
        Assert.Throws<ArgumentException>(() =>
            SurveyBranchPublication.Prepare(target, previous, common, extra, 1, "next", BranchRules, PublishedAt));
        Assert.Throws<ArgumentException>(() =>
            SurveyBranchPublication.Prepare(target, previous, common, extra, 2, "legacy", BranchRules, PublishedAt));
        Assert.Throws<ArgumentException>(() =>
            SurveyBranchPublication.Prepare(target, previous, common, extra, 2, "next", BranchRules, PublishedAt.AddMinutes(-1)));
    }

    [Fact]
    public void TrustedSubmissionValidationRequiresPinnedBranchComponentsAndRejectsUnvisitedValues()
    {
        var (activity, definition, target) = NewPublicationScope();
        var settings = EventFeedbackSettings.Create(activity, PublishedAt, PublishedAt.AddHours(1), "UTC");
        target.Configure(target.VersionNo, settings, null, null, true, false);
        var common = FormVersion.Publish(definition, 1, [new("rating", "Rating", SurveyFieldType.Number, true, [])], PublishedAt);
        var extra = TargetQuestionSetVersion.Publish(target, 1, [new("details", "Details", SurveyFieldType.Text, true, [])], PublishedAt);
        var previous = PublishedSurveySchema.Compose(target, common, extra, "legacy", PublishedAt);
        target.Publish(target.VersionNo, previous);
        var revision = SurveyBranchPublication.Prepare(target, previous, common, extra, 2, "branch", BranchRules, PublishedAt);
        var inactive = PublishedSurveySchema.AssembleInactiveBranch(target, common, revision);
        var components = new PublishedSurveyComponentSnapshots(common.SnapshotJson, revision.AdditionalVersion.SnapshotJson);
        var answers = new Dictionary<string, JsonElement> { ["rating"] = JsonSerializer.SerializeToElement(3) };

        Assert.Equal(SurveyBranchAnswerError.Required, previous.ValidateSubmissionAnswers(answers).Error);
        Assert.Equal(SurveyBranchAnswerError.Required, previous.ValidateSubmissionAnswers(answers, components).Error);
        Assert.Throws<InvalidOperationException>(() => previous.ValidateSubmissionAnswers(answers,
            components with { Additional = components.Additional + " " }));
        Assert.Throws<InvalidOperationException>(() => inactive.ValidateSubmissionAnswers(answers));
        Assert.Throws<InvalidOperationException>(() => inactive.ValidateSubmissionAnswers(answers,
            components with { Common = components.Common + " " }));
        var reached = inactive.ValidateSubmissionAnswers(answers, components);
        Assert.Null(reached.Error);
        Assert.Equal(["rating"], reached.ReachedFields);

        answers["details"] = JsonSerializer.SerializeToElement("discarded");
        Assert.Equal(SurveyBranchAnswerError.OutsidePath, inactive.ValidateSubmissionAnswers(answers, components).Error);
        Assert.Null(previous.ValidateSubmissionAnswers(answers).Error);
        Assert.Throws<ArgumentException>(() =>
            FormSubmission.SubmitSurvey(definition, target, inactive, answers, PublishedAt, components));
        var legacy = FormSubmission.SubmitSurvey(definition, target, previous, answers, PublishedAt);
        Assert.Equal(2, legacy.Values.Count);

        answers["unpublished"] = JsonSerializer.SerializeToElement("outside the linear schema");
        Assert.Equal(SurveyBranchAnswerError.OutsidePath, previous.ValidateSubmissionAnswers(answers).Error);
        Assert.Throws<ArgumentException>(() =>
            FormSubmission.SubmitSurvey(definition, target, previous, answers, PublishedAt));
        answers.Remove("unpublished");

        answers.Remove("details");
        answers["rating"] = JsonSerializer.SerializeToElement(2);
        var missing = inactive.ValidateSubmissionAnswers(answers, components);
        Assert.Equal(SurveyBranchAnswerError.Required, missing.Error);
        Assert.Equal("details", missing.FieldKey);
    }

    private const string BranchRules = """
        {"version":1,"questions":[
          {"fieldKey":"rating","transitions":[
            {"condition":{"kind":"comparison","fieldKey":"rating","comparison":"atLeast","operand":3},
             "destination":{"kind":"complete"}}
          ]},
          {"fieldKey":"details","transitions":[]}
        ]}
        """;

    [Theory]
    [InlineData("3", true)]
    [InlineData("3.5", false)]
    [InlineData("6", false)]
    [InlineData("\"3\"", false)]
    public void ScaleUsesItsPublishedBoundsAndStep(string json, bool expected)
    {
        var question = new SurveyField("score", "Score", SurveyFieldType.Scale, true, [],
            new SurveyFieldConstraints(Minimum: 1, Maximum: 5, Step: 1));
        using var answer = JsonDocument.Parse(json);
        Assert.Equal(expected, question.Accepts(answer.RootElement));
    }

    [Theory]
    [InlineData("""["green","blue"]""", true)]
    [InlineData("""["green","green"]""", false)]
    [InlineData("""["Green","blue"]""", false)]
    [InlineData("""["Green option"]""", false)]
    [InlineData("[]", false)]
    public void MultipleChoiceUsesDistinctStableKeys(string json, bool expected)
    {
        var question = new SurveyField("colors", "Colors", SurveyFieldType.MultipleChoice, true,
            [new("green", "Green option"), new("blue", "Blue option")]);
        using var answer = JsonDocument.Parse(json);
        Assert.Equal(expected, question.Accepts(answer.RootElement));
    }

    [Fact]
    public void SurveySubmissionPinsValuesAndTheOnlyFeedbackTransitionIsTerminalVoid()
    {
        var (activity, definition, target) = NewPublicationScope();
        var settings = EventFeedbackSettings.Create(activity, PublishedAt, PublishedAt.AddHours(1), "UTC");
        var (common, schema, submission) = SubmitPublishedSurvey(definition, target, settings);

        Assert.Equal(target.Id, submission.SurveyTargetId);
        Assert.Equal(schema.Id, submission.PublishedSurveySchemaId);
        Assert.Equal(common.Id, submission.FormVersionId);
        Assert.Null(submission.RespondentUserId);
        var value = Assert.Single(submission.Values);
        Assert.Equal(common.Fields[0].Id, value.FormFieldDefinitionId);
        Assert.Equal(schema.Id, value.PublishedSurveySchemaId);
        Assert.Equal("\"Synthetic answer\"", value.ValueJson);
        Assert.Throws<InvalidOperationException>(() => submission.Void(submission.VersionNo + 1));
        Assert.Equal(FormSubmissionStatus.Submitted, submission.Status);

        var priorVersion = submission.VersionNo;
        submission.Void(priorVersion);
        Assert.Equal(FormSubmissionStatus.Voided, submission.Status);
        Assert.Equal(priorVersion + 1, submission.VersionNo);
        Assert.Throws<InvalidOperationException>(() => submission.Void(submission.VersionNo));
        Assert.Same(value, Assert.Single(submission.Values));
    }

    [Fact]
    public void GuestIdentityAndOptionalAccountLinkFollowIndependentPolicy()
    {
        var (activity, definition, target) = NewPublicationScope();
        var settings = EventFeedbackSettings.Create(activity, PublishedAt, PublishedAt.AddHours(1), "UTC");
        var (_, _, submission) = SubmitPublishedSurvey(definition, target, settings);
        var signedInUser = Guid.NewGuid();

        Assert.Null(SurveyRespondentIdentity.Create(submission, target, settings, null, false, signedInUser, PublishedAt));
        Assert.Throws<ArgumentException>(() =>
            SurveyRespondentIdentity.Create(submission, target, settings, null, true, signedInUser, PublishedAt));

        settings.SetParticipationPolicy(settings.VersionNo, SurveyNameMode.OptionalName, SurveyAccountBinding.ExplicitOptIn);
        Assert.Null(SurveyRespondentIdentity.Create(submission, target, settings, null, false, signedInUser, PublishedAt));

        var named = SurveyRespondentIdentity.Create(submission, target, settings, "Synthetic guest", false, signedInUser, PublishedAt);
        Assert.NotNull(named);
        Assert.Equal("Synthetic guest", named.EnteredName);
        Assert.Null(named.AccountUserId);
        Assert.Null(named.AccountConsentAtUtc);

        var linked = SurveyRespondentIdentity.Create(submission, target, settings, null, true, signedInUser, PublishedAt);
        Assert.NotNull(linked);
        Assert.Equal(submission.Id, linked.FormSubmissionId);
        Assert.Equal(signedInUser, linked.AccountUserId);
        Assert.Equal(PublishedAt, linked.AccountConsentAtUtc);
        Assert.Null(linked.EnteredName);
        Assert.Null(submission.RespondentUserId);
    }

    private static (FormVersion Common, PublishedSurveySchema Schema, FormSubmission Submission) SubmitPublishedSurvey(
        FormDefinition definition, SurveyTarget target, EventFeedbackSettings settings)
    {
        var question = new SurveyField("comment", "Comment", SurveyFieldType.Text, true, []);
        var common = FormVersion.Publish(definition, 1, [question], PublishedAt);
        var empty = TargetQuestionSetVersion.Publish(target, 1, [], PublishedAt);
        var schema = PublishedSurveySchema.Compose(target, common, empty, "composition", PublishedAt);
        target.Configure(target.VersionNo, settings, null, null, true, false);
        target.Publish(target.VersionNo, schema);

        using var answer = JsonDocument.Parse("\"Synthetic answer\"");
        var submission = FormSubmission.SubmitSurvey(definition, target, schema,
            new Dictionary<string, JsonElement>(StringComparer.Ordinal) { [question.FieldKey] = answer.RootElement },
            PublishedAt);
        return (common, schema, submission);
    }

    private static FormDefinition NewDefinition() =>
        FormDefinition.Create(Guid.NewGuid(), Guid.NewGuid(), null, null, Guid.NewGuid(),
            FormPurpose.Survey, "Synthetic composition");

    private static (ActivityEvent Activity, FormDefinition Definition, SurveyTarget Target) NewPublicationScope()
    {
        var project = new Project { TenantId = Guid.NewGuid(), WorkspaceId = Guid.NewGuid() };
        var definition = FormDefinition.Create(project.TenantId, Guid.NewGuid(), null, null, project.Id,
            FormPurpose.Survey, "Synthetic composition");
        var activity = new ActivityEvent { TenantId = project.TenantId, ProjectId = project.Id };
        var presentation = Presentation.Create(activity, "Synthetic talk", null, PublishedAt, PublishedAt.AddHours(1));
        return (activity, definition, SurveyTarget.Create(SurveyCampaign.Create(activity, project, definition), presentation, "marker"));
    }
}
