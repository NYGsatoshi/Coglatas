using System.IO.Compression;
using System.Text.Json;
using Coglatas.Application.Common.Interfaces;
using Coglatas.Application.Security.Redaction;
using Coglatas.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Coglatas.Infrastructure.Persistence;

public sealed class TenantExportRepository(
    AppDbContext dbContext,
    IRedactionService redactionService) : ITenantExportRepository
{
    // The archive is assembled in memory, so its compressed size is bounded.
    private const long MaxArchiveBytes = 128L * 1024 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    public Task<Tenant?> GetTenantAsync(Guid tenantId, CancellationToken cancellationToken = default)
    {
        return dbContext.Tenants
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(tenant => tenant.Id == tenantId, cancellationToken);
    }

    public Task<ExportJob?> GetExportJobAsync(Guid exportJobId, CancellationToken cancellationToken = default)
    {
        return dbContext.ExportJobs
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(job => job.Id == exportJobId, cancellationToken);
    }

    public async Task AddExportJobAsync(ExportJob exportJob, CancellationToken cancellationToken = default)
    {
        await dbContext.ExportJobs.AddAsync(exportJob, cancellationToken);
    }

    public async Task<byte[]> CreateMetadataZipAsync(
        Guid tenantId,
        AuthorizationContext authorizationContext,
        CancellationToken cancellationToken = default)
    {
        if (tenantId == Guid.Empty ||
            authorizationContext.AuthorizationState != RedactionAuthorizationState.Allowed ||
            !authorizationContext.ActorId.HasValue ||
            authorizationContext.ActorId.Value == Guid.Empty ||
            authorizationContext.TenantId != tenantId ||
            authorizationContext.Purpose != RedactionPurpose.ExportBuild ||
            !string.Equals(authorizationContext.ModuleKey, "TenantExport", StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "Tenant export authorization context does not match the requested Tenant export boundary.");
        }

        using var stream = new MemoryStream();

        async Task AddRedactedJsonAsync<T>(
            ZipArchive archive,
            Stream outputStream,
            string path,
            T value,
            CancellationToken token)
        {
            object projection;
            if (value is System.Collections.IEnumerable values && value is not string)
            {
                var rows = new List<object>();
                foreach (var row in values)
                {
                    if (row is null)
                    {
                        throw new InvalidOperationException("Tenant export rows must not be null.");
                    }

                    rows.Add(RedactRow(row));
                }

                projection = rows;
            }
            else
            {
                projection = RedactRow(value!);
            }

            await AddJsonAsync(archive, path, projection, token);

            // Stop building the archive as soon as the in-memory budget is exceeded
            // so that one oversized tenant cannot exhaust shared process memory.
            if (outputStream.Length > MaxArchiveBytes)
            {
                throw new InvalidOperationException(
                    "Tenant export exceeds the maximum supported archive size.");
            }
        }

        object RedactRow(object source)
        {
            var result = redactionService.Redact(
                authorizationContext,
                source,
                RedactionProfile.ExportRow);

            return result.Value switch
            {
                RedactedPayload => throw new InvalidOperationException(
                    "Canonical redaction did not return a serializable export row."),
                null => throw new InvalidOperationException(
                    "Canonical redaction returned a null export row."),
                _ => result.Value
            };
        }

        await using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            await AddRedactedJsonAsync(archive, stream, "manifest.json", new
            {
                exportVersion = 1,
                exportType = "Metadata",
                tenantId,
                createdAtUtc = DateTimeOffset.UtcNow,
                excludes = new[]
                {
                    "password hashes",
                    "raw tokens",
                    "token hashes",
                    "webhook secrets",
                    "sensitive secrets",
                    "file bodies"
                }
            }, cancellationToken);

            await AddRedactedJsonAsync(archive, stream, "tenant.json", await dbContext.Tenants
                .IgnoreQueryFilters()
                .Where(tenant => tenant.Id == tenantId)
                .Select(tenant => new
                {
                    tenant.Id,
                    tenant.Name,
                    tenant.Slug,
                    tenant.DisplayName,
                    tenant.PrimaryDomain,
                    tenant.Status,
                    tenant.PlanId,
                    tenant.CreatedAt,
                    tenant.UpdatedAt,
                    tenant.DeletedAt,
                    tenant.DeletedByUserId,
                    tenant.DeleteReason
                })
                .ToListAsync(cancellationToken), cancellationToken);

            await AddRedactedJsonAsync(archive, stream, "users.json", await dbContext.TenantUsers
                .IgnoreQueryFilters()
                .Where(membership => membership.TenantId == tenantId)
                .Select(membership => new
                {
                    membership.Id,
                    membership.TenantId,
                    membership.UserId,
                    membership.Role,
                    membership.Status,
                    membership.JoinedAt,
                    membership.InvitedByUserId,
                    user = membership.User == null ? null : new
                    {
                        membership.User.Id,
                        membership.User.DisplayName,
                        membership.User.Email,
                        membership.User.Status,
                        membership.User.LastLoginAt,
                        membership.User.CreatedAt,
                        membership.User.UpdatedAt,
                        membership.User.DeletedAt
                    }
                })
                .ToListAsync(cancellationToken), cancellationToken);

            await AddRedactedJsonAsync(archive, stream, "workspaces.json", await dbContext.Workspaces
                .IgnoreQueryFilters()
                .Where(workspace => workspace.TenantId == tenantId)
                .Select(workspace => new
                {
                    workspace.Id,
                    workspace.TenantId,
                    workspace.Name,
                    workspace.Slug,
                    workspace.Description,
                    workspace.Icon,
                    workspace.Status,
                    workspace.CreatedByUserId,
                    workspace.CreatedAt,
                    workspace.UpdatedAt,
                    workspace.DeletedAt,
                    workspace.DeletedByUserId,
                    workspace.DeleteReason
                })
                .ToListAsync(cancellationToken), cancellationToken);

            await AddRedactedJsonAsync(archive, stream, "groups.json", await dbContext.Groups
                .IgnoreQueryFilters()
                .Where(group => group.TenantId == tenantId)
                .Select(group => new
                {
                    group.Id,
                    group.TenantId,
                    group.WorkspaceId,
                    group.ParentGroupId,
                    group.Name,
                    group.Slug,
                    group.Description,
                    group.GroupType,
                    group.Status,
                    group.CreatedByUserId,
                    group.CreatedAt,
                    group.UpdatedAt,
                    group.DeletedAt,
                    group.DeletedByUserId,
                    group.DeleteReason
                })
                .ToListAsync(cancellationToken), cancellationToken);

            await AddRedactedJsonAsync(archive, stream, "projects.json", await dbContext.Projects
                .IgnoreQueryFilters()
                .Where(project => project.TenantId == tenantId)
                .Select(project => new
                {
                    project.Id,
                    project.TenantId,
                    project.WorkspaceId,
                    project.GroupId,
                    project.OwnerUserId,
                    project.Name,
                    project.Slug,
                    project.Description,
                    project.Status,
                    project.StartDate,
                    project.DueDate,
                    project.CreatedByUserId,
                    project.CreatedAt,
                    project.UpdatedAt,
                    project.DeletedAt,
                    project.DeletedByUserId,
                    project.DeleteReason
                })
                .ToListAsync(cancellationToken), cancellationToken);

            await AddRedactedJsonAsync(archive, stream, "tasks.json", await dbContext.TaskItems
                .IgnoreQueryFilters()
                .Where(task => task.TenantId == tenantId)
                .Select(task => new
                {
                    task.Id,
                    task.TenantId,
                    task.ProjectId,
                    task.MilestoneId,
                    task.Title,
                    task.Description,
                    task.Status,
                    task.Priority,
                    task.StartDate,
                    task.DueDate,
                    task.ProgressPercent,
                    task.SortOrder,
                    task.CreatedByUserId,
                    task.CreatedAt,
                    task.UpdatedAt,
                    task.DeletedAt,
                    task.DeletedByUserId,
                    task.DeleteReason
                })
                .ToListAsync(cancellationToken), cancellationToken);

            await AddRedactedJsonAsync(archive, stream, "events.json", await dbContext.ActivityEvents
                .IgnoreQueryFilters()
                .Where(item => item.TenantId == tenantId)
                .Select(item => new
                {
                    item.Id, item.TenantId, item.WorkspaceId, item.GroupId, item.ProjectId,
                    item.CreatedByUserId, item.Title, item.Description, item.Location,
                    item.StartsAt, item.EndsAt, item.AttendanceDeadline, item.Capacity,
                    item.BringItemsText, item.Status, item.CreatedAt, item.UpdatedAt,
                    item.DeletedAt, item.DeletedByUserId, item.DeleteReason,
                    IsDeleted = item.DeletedAt.HasValue
                })
                .ToListAsync(cancellationToken), cancellationToken);

            await AddRedactedJsonAsync(archive, stream, "attendance.json", await dbContext.EventAttendances
                .IgnoreQueryFilters()
                .Where(item => item.TenantId == tenantId)
                .Select(item => new
                {
                    item.Id, item.TenantId, item.EventId, item.UserId, item.Status,
                    item.Comment, item.RespondedAt, item.CreatedAt, item.UpdatedAt
                })
                .ToListAsync(cancellationToken), cancellationToken);

            await AddRedactedJsonAsync(archive, stream, "comments.json", await dbContext.Comments
                .IgnoreQueryFilters()
                .Where(comment => comment.TenantId == tenantId)
                .Select(comment => new
                {
                    comment.Id, comment.TenantId, comment.WorkspaceId, comment.AuthorUserId,
                    comment.TargetType, comment.TargetId, comment.Body,
                    comment.CreatedAt, comment.UpdatedAt, comment.DeletedAt,
                    comment.DeletedByUserId, comment.DeleteReason,
                    IsDeleted = comment.DeletedAt.HasValue
                })
                .ToListAsync(cancellationToken), cancellationToken);

            await AddRedactedJsonAsync(archive, stream, "artifacts.json", await dbContext.Artifacts
                .IgnoreQueryFilters()
                .Where(artifact => artifact.TenantId == tenantId)
                .Select(artifact => new
                {
                    artifact.Id, artifact.TenantId, artifact.ProjectId, artifact.TaskItemId,
                    artifact.Name, artifact.Description, artifact.ArtifactType, artifact.Status,
                    artifact.CurrentVersionId, artifact.CreatedByUserId, artifact.CreatedAt,
                    artifact.UpdatedAt, artifact.DeletedAt, artifact.DeletedByUserId,
                    artifact.DeleteReason, IsDeleted = artifact.DeletedAt.HasValue
                })
                .ToListAsync(cancellationToken), cancellationToken);

            await AddRedactedJsonAsync(archive, stream, "file_objects.json", await dbContext.FileObjects
                .IgnoreQueryFilters()
                .Where(file => file.TenantId == tenantId)
                .Select(file => new
                {
                    file.Id,
                    file.TenantId,
                    file.WorkspaceId,
                    file.GroupId,
                    file.ProjectId,
                    file.UploadedByUserId,
                    file.OriginalFileName,
                    file.StorageKey,
                    file.ContentType,
                    file.SizeBytes,
                    file.HashSha256,
                    file.Status,
                    file.CreatedAt,
                    file.UpdatedAt,
                    file.DeletedAt,
                    file.DeletedByUserId,
                    file.DeleteReason
                })
                .ToListAsync(cancellationToken), cancellationToken);

            await AddRedactedJsonAsync(archive, stream, "notifications.json", await dbContext.Notifications
                .IgnoreQueryFilters()
                .Where(notification => notification.TenantId == tenantId)
                .Select(notification => new
                {
                    notification.Id, notification.TenantId, notification.UserId,
                    notification.LogicalKey, notification.NotificationType, notification.Title,
                    notification.Body, notification.RelatedEntityType, notification.RelatedEntityId,
                    notification.IsRead, notification.ReadAt, notification.CreatedAt,
                    notification.DeletedAt, notification.StateVersion
                })
                .ToListAsync(cancellationToken), cancellationToken);

            await AddRedactedJsonAsync(archive, stream, "audit_logs.json", await dbContext.AuditLogs
                .IgnoreQueryFilters()
                .Where(log => log.TenantId == tenantId)
                .Select(log => new
                {
                    log.Id, log.TenantId, log.ActorUserId, log.Action, log.EntityType,
                    log.EntityId, log.WorkspaceId, log.GroupId, log.ProjectId,
                    log.IpAddress, log.UserAgent, log.Summary, log.MetadataJson,
                    log.CorrelationId, log.CreatedAt
                })
                .ToListAsync(cancellationToken), cancellationToken);

            await AddRedactedJsonAsync(archive, stream, "tenant_settings.json", await dbContext.TenantSettings
                .IgnoreQueryFilters()
                .Where(settings => settings.TenantId == tenantId)
                .Select(settings => new
                {
                    settings.Id, settings.TenantId, settings.DisplayName, settings.LogoFileId,
                    settings.ThemeColor, settings.DefaultLocale, settings.TimeZone,
                    settings.InvitationMode, settings.StorageQuotaBytes, settings.UserLimit,
                    settings.ProjectLimit, settings.FileUploadLimitBytes, settings.FeatureFlagsJson,
                    settings.NotificationSettingsJson, settings.CreatedAt, settings.UpdatedAt
                })
                .ToListAsync(cancellationToken), cancellationToken);

            await AddRedactedJsonAsync(archive, stream, "usage_records.json", await dbContext.UsageRecords
                .IgnoreQueryFilters()
                .Where(record => record.TenantId == tenantId)
                .Select(record => new
                {
                    record.Id, record.TenantId, record.Date, record.ActiveUserCount,
                    record.TotalUserCount, record.ProjectCount, record.TaskCount,
                    record.FileCount, record.StorageUsedBytes, record.ApiRequestCount,
                    record.CreatedAt
                })
                .ToListAsync(cancellationToken), cancellationToken);
        }

        return stream.ToArray();
    }

    private static async Task AddJsonAsync<T>(ZipArchive archive, string path, T value, CancellationToken cancellationToken)
    {
        var entry = archive.CreateEntry(path, CompressionLevel.Optimal);
        await using var entryStream = await entry.OpenAsync(cancellationToken);
        await JsonSerializer.SerializeAsync(entryStream, value, JsonOptions, cancellationToken);
    }
}
