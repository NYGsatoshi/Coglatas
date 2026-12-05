using Coglatas.Domain.Entities;
using Coglatas.Domain.Enums;

namespace Coglatas.Tests.Aq;

[Trait("Feature", "AQ")]
public sealed class AqQuestionDraftTests
{
    private static readonly SurveyField First = new("first", "First", SurveyFieldType.Text, false, []);
    private static readonly SurveyField Second = new("second", "Second", SurveyFieldType.Text, false, []);

    [Fact]
    public void IndependentQuestionChangesCompareTheirOwnVersionsWithoutRewritingPublishedFields()
    {
        var form = CreateForm();
        var published = FormVersion.Publish(form, 1, [First, Second], DateTimeOffset.UtcNow);
        var draft = SurveyQuestionDraft.Create(form);
        draft.ReplaceQuestions([First, Second]);

        Assert.True(draft.TryUpdateQuestion(First with { Label = "One" }, 1));
        Assert.True(draft.TryUpdateQuestion(Second with { Label = "" }, 1));
        Assert.False(draft.TryUpdateQuestion(First with { Label = "Stale" }, 1));
        Assert.Equal(3, draft.Revision);
        Assert.Equal(["One", ""], draft.ReadQuestions().Select(question => question.Field.Label));
        Assert.Equal(["First", "Second"], published.Fields.OrderBy(field => field.SortOrder).Select(field => field.Label));
    }

    [Fact]
    public void ReintroducedKeysAndReorderingAdvanceAffectedVersions()
    {
        var draft = SurveyQuestionDraft.Create(CreateForm());
        draft.ReplaceQuestions([First, Second]);
        draft.ReplaceQuestions([Second]);
        draft.ReplaceQuestions([Second, First]);

        Assert.False(draft.TryUpdateQuestion(First with { Label = "Old proposal" }, 1));
        Assert.Equal([2L, 3L], draft.ReadQuestions().Select(question => question.VersionNo));
        var unchanged = draft.Revision;
        draft.ReplaceQuestions([Second, First]);
        Assert.Equal(unchanged, draft.Revision);
    }

    [Fact]
    public void EmptyDraftIsDistinctFromMissingDraftAndInvalidSaveIsAtomic()
    {
        var draft = SurveyQuestionDraft.Create(CreateForm());
        draft.ReplaceQuestions([]);
        Assert.Equal(1, draft.Revision);

        Assert.Throws<ArgumentException>(() => draft.ReplaceQuestions([First, First]));
        Assert.Equal(1, draft.Revision);
        Assert.Empty(draft.ReadQuestions());
    }

    [Fact]
    public void EarlierCommonPublicationCreatesAnIndependentDraftWithStableKeysAndConstraints()
    {
        var form = CreateForm();
        var choice = new SurveyField("choice", "Choice", SurveyFieldType.SingleChoice, true,
            [new("older-key", "Older label"), new("retained-key", "Retained label")]);
        var number = new SurveyField("limit", "Limit", SurveyFieldType.Number, false, [],
            new SurveyFieldConstraints(Minimum: 1, Maximum: 5, Step: 1));
        var now = DateTimeOffset.UtcNow;
        var historical = FormVersion.Publish(form, 1, [choice, number], now);
        var current = FormVersion.Publish(form, 2, [number, choice with { Label = "Current choice" }], now);
        var originalSnapshot = historical.SnapshotJson;

        var draft = SurveyQuestionDraft.CreateFromPublication(form, historical);

        Assert.NotEqual(historical.Id, draft.Id);
        Assert.Equal(form.Id, draft.FormDefinitionId);
        Assert.Equal(1, draft.Revision);
        var questions = draft.ReadQuestions();
        Assert.Equal(["choice", "limit"], questions.Select(question => question.Field.FieldKey));
        Assert.All(questions, question => Assert.Equal(1, question.VersionNo));
        Assert.Equal(choice.Options, questions[0].Field.Options);
        Assert.Equal(number.Constraints, questions[1].Field.Constraints);
        Assert.True(draft.TryUpdateQuestion(choice with { Label = "Restored and edited" }, 1));
        Assert.Equal(originalSnapshot, historical.SnapshotJson);
        Assert.Equal("Choice", historical.Fields[0].Label);
        Assert.Equal("Current choice", current.Fields[1].Label);
        var unrelatedForm = FormDefinition.Create(form.TenantId, Guid.NewGuid(), form.WorkspaceId, null, null,
            FormPurpose.Survey, "Unrelated form");
        Assert.Throws<ArgumentException>(() => SurveyQuestionDraft.CreateFromPublication(unrelatedForm, historical));
    }

    [Fact]
    public void EmptyTargetPublicationCreatesARevisionedDraftOnlyForItsOwnTarget()
    {
        var project = new Project { TenantId = Guid.NewGuid(), WorkspaceId = Guid.NewGuid() };
        var form = FormDefinition.Create(project.TenantId, Guid.NewGuid(), null, null, project.Id,
            FormPurpose.Survey, "Synthetic form");
        var activity = new ActivityEvent { TenantId = project.TenantId, ProjectId = project.Id };
        var now = DateTimeOffset.UtcNow;
        var presentation = Presentation.Create(activity, "Synthetic talk", null, now, now.AddHours(1));
        var campaign = SurveyCampaign.Create(activity, project, form);
        var target = SurveyTarget.Create(campaign, presentation, "first");
        var anotherTarget = SurveyTarget.Create(campaign, presentation, "second");
        var publication = TargetQuestionSetVersion.Publish(target, 1, [], now);

        var draft = SurveyQuestionDraft.CreateFromPublication(target, publication);

        Assert.NotEqual(publication.Id, draft.Id);
        Assert.Equal(target.Id, draft.SurveyTargetId);
        Assert.Equal(1, draft.Revision);
        Assert.Empty(draft.ReadQuestions());
        Assert.Throws<ArgumentException>(() => SurveyQuestionDraft.CreateFromPublication(anotherTarget, publication));
    }

    private static FormDefinition CreateForm() =>
        FormDefinition.Create(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), null, null,
            FormPurpose.Survey, "Synthetic form");
}
