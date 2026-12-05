using System.Data;
using System.Data.Common;
using System.Text.Json;
using Coglatas.Application.Common.Tenancy;
using Coglatas.Application.SurveyFeedback;
using Coglatas.Domain.Entities;
using Coglatas.Domain.Enums;
using Coglatas.Infrastructure.Persistence;
using Coglatas.Infrastructure.Persistence.SurveyFeedback;
using Coglatas.Tests.PostgreSql;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Coglatas.Tests.Aq;

[Trait("Feature", "AQ")]
[Trait("Category", "PostgreSQLIntegration")]
public sealed class AqSummarySnapshotPostgreSqlTests
{
    [PostgreSqlFact]
    public Task GuestCommitBetweenCountAndCellsDoesNotMixSummarySnapshots() =>
        AqPostgreSqlScenario.WithHostedEventAsync(async (database, host, project, activity) =>
        {
            var publishedAt = activity.StartsAt.AddMinutes(1);
            var form = FormDefinition.Create(activity.TenantId, host.Actor.Id, null, null, project.Id,
                FormPurpose.Survey, "Synthetic summary form");
            var eventSettings = EventFeedbackSettings.Create(activity, activity.StartsAt, activity.EndsAt, "UTC");
            var presentation = Presentation.Create(activity, "Synthetic presentation", null, activity.StartsAt, activity.EndsAt);
            var campaign = SurveyCampaign.Create(activity, project, form);
            campaign.SetPublication(campaign.VersionNo, true, true);
            var target = SurveyTarget.Create(campaign, presentation, "synthetic-summary-marker");
            target.Configure(target.VersionNo, eventSettings, null, null, true, false);
            var common = FormVersion.Publish(form, 1,
                [
                    new SurveyField("rating", "Synthetic rating", SurveyFieldType.Number, true, []),
                    new SurveyField("comment", "Synthetic comment", SurveyFieldType.Text, true, []),
                    new SurveyField("date", "Synthetic date", SurveyFieldType.Date, true, []),
                    new SurveyField("confirmed", "Synthetic confirmation", SurveyFieldType.Boolean, true, []),
                    new SurveyField("choice", "Synthetic choice", SurveyFieldType.SingleChoice, true, [new("yes", "Yes")]),
                    new SurveyField("optional", "Synthetic historical field", SurveyFieldType.Text, false, []),
                ], publishedAt);
            var extra = TargetQuestionSetVersion.Publish(target, 1, [], publishedAt);
            var schema = PublishedSurveySchema.Compose(target, common, extra, "synthetic-summary-version", publishedAt);

            await using (var seed = PostgreSqlMigrationTestDatabase.CreatePlatformContext(database))
            {
                seed.AddRange(form, eventSettings, presentation, campaign, target, common, extra);
                await seed.SaveChangesAsync();
                seed.Add(schema);
                await seed.SaveChangesAsync();
                target.Publish(target.VersionNo, schema);
                var initial = NewSubmission(1);
                seed.Add(initial);
                // Reproduce the persisted shape of a historical blank, which current submissions omit.
                var optionalFieldId = common.Fields.Single(field => field.FieldKey == "optional").Id;
                var optional = initial.Values.Single(value => value.FormFieldDefinitionId == optionalFieldId);
                seed.Entry(optional).Property(value => value.ValueJson).CurrentValue = "null";
                await seed.SaveChangesAsync();
            }

            var gate = new InsertAfterSummaryCount(async cancellationToken =>
            {
                await using var writer = PostgreSqlMigrationTestDatabase.CreatePlatformContext(database);
                var submitted = NewSubmission(4);
                writer.Add(submitted);
                await writer.SaveChangesAsync(cancellationToken);
                var commentFieldId = common.Fields.Single(field => field.FieldKey == "comment").Id;
                var decision = new AnswerVisibilityDecision
                {
                    TenantId = activity.TenantId,
                    FormSubmissionValueId = submitted.Values.Single(value => value.FormFieldDefinitionId == commentFieldId).Id,
                };
                decision.Decide(true, host.Actor.Id, "Synthetic moderation decision", expectedVersionNo: 1);
                writer.Add(decision);
                await writer.SaveChangesAsync(cancellationToken);
            });

            var tenant = new CurrentTenantService();
            tenant.SetTenant(host.Tenant.Id, host.Tenant.Slug);
            var options = new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(database).AddInterceptors(gate).Options;
            await using var reader = new AppDbContext(options, tenant);
            var repository = new EfSurveyFeedbackRepository(reader);
            var first = await repository.ReadSummaryAsync(host.Tenant.Id, presentation.Id, null, CancellationToken.None);

            Assert.True(gate.Inserted);
            Assert.Equal(IsolationLevel.RepeatableRead, gate.ObservedIsolation);
            Assert.Equal(1L, first.Count);
            Assert.Equal("1", Assert.Single(first.Values, value => value.FieldKey == "rating").ValueJson);
            Assert.All(first.Values.Where(value => value.FieldKey is "comment" or "date" or "confirmed"),
                value => Assert.Equal("true", value.ValueJson));
            Assert.Equal("\"yes\"", Assert.Single(first.Values, value => value.FieldKey == "choice").ValueJson);
            Assert.Equal("null", Assert.Single(first.Values, value => value.FieldKey == "optional").ValueJson);

            var next = await repository.ReadSummaryAsync(host.Tenant.Id, presentation.Id, null, CancellationToken.None);
            Assert.Equal(2L, next.Count);
            Assert.Equal(["1", "4"], next.Values.Where(value => value.FieldKey == "rating").Select(value => value.ValueJson).Order());
            Assert.Single(next.Values, value => value.FieldKey == "comment" && value.IsHidden && value.ValueJson == "true");
            var summary = SurveyFeedbackAggregation.Summarize(next);
            Assert.All(summary.Questions.Where(question => question.FieldKey != "optional"),
                question => Assert.Equal(2L, question.Denominator));
            Assert.Equal(1L, Assert.Single(summary.Questions, question => question.FieldKey == "optional").Denominator);
            var commentSummary = Assert.Single(summary.Questions, question => question.FieldKey == "comment");
            Assert.Equal(["Synthetic comment"], commentSummary.Labels);
            var choiceSummary = Assert.Single(summary.Questions, question => question.FieldKey == "choice");
            var option = Assert.Single(choiceSummary.Distribution!);
            Assert.Equal("yes", option.OptionKey);
            Assert.Equal(2L, option.Responses);
            var filtered = await repository.ReadSummaryAsync(host.Tenant.Id, presentation.Id, "comment", CancellationToken.None);
            Assert.Equal(2L, filtered.Count);
            Assert.Equal(2, filtered.Values.Count);
            Assert.All(filtered.Values, value => Assert.Equal("true", value.ValueJson));
            var detail = await repository.ReadAsync(host.Tenant.Id, presentation.Id, "comment", "visible", null, 10, CancellationToken.None);
            Assert.Equal("\"Synthetic answer 1\"", Assert.Single(Assert.Single(detail).Answers).ValueJson);

            FormSubmission NewSubmission(int value)
            {
                return FormSubmission.SubmitSurvey(form, target, schema,
                    new Dictionary<string, JsonElement>
                    {
                        ["rating"] = JsonSerializer.SerializeToElement(value),
                        ["comment"] = JsonSerializer.SerializeToElement($"Synthetic answer {value}"),
                        ["date"] = JsonSerializer.SerializeToElement("2026-11-29"),
                        ["confirmed"] = JsonSerializer.SerializeToElement(false),
                        ["choice"] = JsonSerializer.SerializeToElement("yes"),
                        ["optional"] = JsonSerializer.SerializeToElement("Synthetic optional answer"),
                    }, DateTimeOffset.UtcNow);
            }
        });

    private sealed class InsertAfterSummaryCount(Func<CancellationToken, Task> insert) : DbCommandInterceptor
    {
        private int _inserted;
        public bool Inserted => Volatile.Read(ref _inserted) != 0;
        public IsolationLevel? ObservedIsolation { get; private set; }

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command,
            CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("COUNT(", StringComparison.OrdinalIgnoreCase)
                && command.CommandText.Contains("form_submissions", StringComparison.OrdinalIgnoreCase)
                && Interlocked.Exchange(ref _inserted, 1) == 0)
            {
                ObservedIsolation = command.Transaction?.IsolationLevel;
                await insert(cancellationToken);
            }
            return result;
        }
    }
}
