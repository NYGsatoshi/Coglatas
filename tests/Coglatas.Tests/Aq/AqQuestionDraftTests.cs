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

    private static FormDefinition CreateForm() =>
        FormDefinition.Create(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), null, null,
            FormPurpose.Survey, "Synthetic form");
}
