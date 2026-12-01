using Coglatas.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Coglatas.Infrastructure.Persistence.Configurations;

public sealed class SurveyQuestionDraftConfiguration : IEntityTypeConfiguration<SurveyQuestionDraft>
{
    public void Configure(EntityTypeBuilder<SurveyQuestionDraft> builder)
    {
        builder.ToTable("survey_question_drafts", table =>
        {
            table.HasCheckConstraint("CK_survey_question_drafts_owner",
                "num_nonnulls(\"FormDefinitionId\", \"SurveyTargetId\") = 1");
            table.HasCheckConstraint("CK_survey_question_drafts_revision", "\"Revision\" >= 0");
        });
        builder.ConfigureEntity();
        builder.Property(draft => draft.QuestionsJson).HasColumnType("jsonb").IsRequired();
        builder.HasIndex(draft => new { draft.FormDefinitionId, draft.TenantId }).IsUnique()
            .HasFilter("\"FormDefinitionId\" IS NOT NULL AND \"ArchivedAtUtc\" IS NULL");
        builder.HasIndex(draft => new { draft.SurveyTargetId, draft.TenantId }).IsUnique()
            .HasFilter("\"SurveyTargetId\" IS NOT NULL AND \"ArchivedAtUtc\" IS NULL");
        builder.HasOne<FormDefinition>().WithMany()
            .HasForeignKey(draft => new { draft.FormDefinitionId, draft.TenantId })
            .HasPrincipalKey(form => new { form.Id, form.TenantId }).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<SurveyTarget>().WithMany()
            .HasForeignKey(draft => new { draft.SurveyTargetId, draft.TenantId })
            .HasPrincipalKey(target => new { target.Id, target.TenantId }).OnDelete(DeleteBehavior.Restrict);
    }
}
