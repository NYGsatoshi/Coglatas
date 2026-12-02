using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Coglatas.Application.Artifacts;
using Coglatas.Application.Common.Interfaces;
using Coglatas.Application.Common.Tenancy;
using Coglatas.Application.Files;
using Coglatas.Application.TenantAdministration;
using Coglatas.Domain.Entities;
using Coglatas.Domain.Enums;
using Coglatas.Infrastructure.Persistence;
using Coglatas.Infrastructure.Files;
using Coglatas.Web.Configuration;
using Coglatas.Web.Controllers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using AdmissionHost = Coglatas.Tests.PostgreSql.ConversationAdmissionHostedHttpTests.AdmissionHost;

namespace Coglatas.Tests.PostgreSql;

public sealed class FileIntakePolicyHostedHttpTests
{
    private static readonly byte[] SyntheticBytes = "Prevalidated synthetic intake-policy sample.\n"u8.ToArray();

    [PostgreSqlFact]
    [Trait("Category", "PostgreSQLIntegration")]
    public Task PersistedDisabledFeatureDeniesEveryMultipartRouteWithoutEffectsAndPreservesExistingAuthorizedBytes() =>
        PostgreSqlMigrationTestDatabase.WithMigratedTemporaryDatabaseAsync(
            PostgreSqlTestEnvironment.RequireConnectionString(), async database =>
            {
                await using var host = await AdmissionHost.CreateAsync(database);
                var actorId = host.Actor.Id;
                var workspaceId = host.Workspace.Id;
                var artifactId = await PrepareAsync(host);
                await host.LoginAsync();
                using var handler = new HttpClientHandler();
                handler.CookieContainer = new CookieContainer();
                using var admin = new HttpClient(handler, disposeHandler: false);
                admin.BaseAddress = host.Client.BaseAddress;
                admin.DefaultRequestHeaders.Add("X-Tenant-Slug", host.Tenant.Slug);
                using (var login = await AdmissionHost.PostAsync(admin, "/api/auth/login", new Coglatas.Application.Auth.LoginRequest(host.Recipient.Email, AdmissionHost.Password)))
                    Assert.Equal(HttpStatusCode.OK, login.StatusCode);

                // Real positive controls make every subsequent negative about the
                // feature, not an invalid multipart body or an unauthorized owner.
                var routes = new[] { "/api/files", "/api/attachments", $"/api/artifacts/{artifactId}/versions" };
                var attachments = new List<ExistingAttachment>();
                ArtifactVersionResponse? version = null;
                foreach (var route in routes)
                {
                    using var upload = await UploadAsync(host, route, includeCsrf: true);
                    Assert.Equal(HttpStatusCode.OK, upload.StatusCode);
                    if (route.Contains("/versions", StringComparison.Ordinal))
                    {
                        version = await upload.Content.ReadFromJsonAsync<ArtifactVersionResponse>();
                        Assert.NotNull(version);
                        Assert.Equal("[redacted:file]", version.OriginalFileName);
                        Assert.Null(version.UploadedByUserId);
                    }
                    else
                    {
                        // Files applies its canonical redaction projection;
                        // private actor fields can be null in the wire response.
                        using var body = JsonDocument.Parse(await upload.Content.ReadAsStringAsync());
                        var item = body.RootElement;
                        AssertProtectedMetadata(item);
                        var attachment = new ExistingAttachment(item.GetProperty("id").GetGuid(), item.GetProperty("fileObjectId").GetGuid());
                        Assert.NotEqual(Guid.Empty, attachment.Id);
                        Assert.NotEqual(Guid.Empty, attachment.FileObjectId);
                        attachments.Add(attachment);
                    }
                }
                Assert.NotNull(version);
                Assert.Equal(2, attachments.Count);
                using (var request = new HttpRequestMessage(HttpMethod.Patch, $"/api/artifacts/{artifactId}"))
                {
                    request.Content = JsonContent.Create(new { title = "Updated synthetic artifact" });
                    await AddCsrfAsync(host.Client, request);
                    using var updated = await host.Client.SendAsync(request);
                    Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
                    using var body = JsonDocument.Parse(await updated.Content.ReadAsStringAsync());
                    AssertProtectedVersion(Assert.Single(body.RootElement.GetProperty("versions").EnumerateArray()), version.Id);
                }
                var enabled = (await host.Client.GetFromJsonAsync<TenantFeaturesResponse>("/api/tenant/features"))!;
                Assert.Equal(host.Tenant.Id, enabled.TenantId);
                Assert.Contains(FeatureKeys.FileSharing, enabled.EnabledFeatures);

                // The existing Tenant Admin endpoint is the only policy writer in
                // this scenario. No fake IFeatureFlagService is registered.
                TenantSettingsResponse? savedSettings;
                using (var saved = await PatchSettingsAsync(admin, "{\"FileSharing\":false,\"Calendar\":true}"))
                {
                    Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
                    var settings = (await saved.Content.ReadFromJsonAsync<TenantSettingsResponse>())!;
                    savedSettings = settings;
                    Assert.Equal(host.Tenant.Id, settings.TenantId);
                    using var flags = JsonDocument.Parse(settings.FeatureFlagsJson);
                    Assert.False(flags.RootElement.GetProperty(FeatureKeys.FileSharing).GetBoolean());
                }
                var closed = (await host.Client.GetFromJsonAsync<TenantFeaturesResponse>("/api/tenant/features"))!;
                Assert.DoesNotContain(FeatureKeys.FileSharing, closed.EnabledFeatures);
                Assert.Contains(FeatureKeys.Calendar, closed.EnabledFeatures);
                await WriteCaptureAsync(savedSettings, closed);
                var before = await StateAsync(host);
                foreach (var route in routes)
                {
                    using (var csrfDenied = await UploadAsync(host, route, includeCsrf: false))
                        Assert.Equal(HttpStatusCode.Forbidden, csrfDenied.StatusCode);
                    using var denied = await UploadAsync(host, route, includeCsrf: true);
                    Assert.Equal(HttpStatusCode.BadRequest, denied.StatusCode);
                    var error = await denied.Content.ReadAsStringAsync();
                    if (route == "/api/files")
                    {
                        using var envelope = JsonDocument.Parse(error);
                        Assert.True(envelope.RootElement.GetProperty("error").GetProperty("redactionApplied").GetBoolean());
                        Assert.DoesNotContain("Feature 'FileSharing'", error, StringComparison.Ordinal);
                    }
                    else
                    {
                        Assert.Contains("FileSharing", error, StringComparison.Ordinal);
                        Assert.Contains("disabled", error, StringComparison.OrdinalIgnoreCase);
                    }
                    Assert.DoesNotContain(Encoding.UTF8.GetString(SyntheticBytes), error, StringComparison.Ordinal);
                    var deniedState = await StateAsync(host);
                    Assert.Equal(before, deniedState);
                    Assert.Equal(before.Audit, deniedState.Audit);
                }

                // Workspace Admin is a real management role, but the actor stays
                // an ordinary Tenant Member and cannot change Tenant settings.
                foreach (var role in new[] { WorkspaceRole.Member, WorkspaceRole.Admin })
                {
                    await WithDbAsync(host, async db =>
                    {
                        var membership = await db.WorkspaceMembers.SingleAsync(row => row.WorkspaceId == workspaceId && row.UserId == actorId);
                        membership.Role = role;
                        Assert.Equal(TenantUserRole.Member, (await db.TenantUsers.SingleAsync(row => row.UserId == actorId)).Role);
                        await db.SaveChangesAsync();
                    });
                    using var denied = await PatchSettingsAsync(host.Client, "{\"FileSharing\":true,\"Calendar\":true}");
                    Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
                    Assert.Equal(before, await StateAsync(host));
                    Assert.DoesNotContain(FeatureKeys.FileSharing, (await host.Client.GetFromJsonAsync<TenantFeaturesResponse>("/api/tenant/features"))!.EnabledFeatures);
                }
                await WithDbAsync(host, async db =>
                {
                    var member = await db.WorkspaceMembers.SingleAsync(row => row.WorkspaceId == workspaceId && row.UserId == actorId);
                    member.Role = WorkspaceRole.Member;
                    await db.SaveChangesAsync();
                });
                await AssertExistingReadsAsync(host, attachments, version);
                var after = await StateAsync(host);
                Assert.Equal(before.Metadata, after.Metadata);
                Assert.Equal(before.Storage, after.Storage);
                Assert.Equal(before.Settings, after.Settings);
                await WithDbAsync(host, async db =>
                {
                    var serverVersion = await db.Database.SqlQueryRaw<string>("SELECT current_setting('server_version') AS \"Value\"").SingleAsync();
                    var serverVersionNumber = await db.Database.SqlQueryRaw<int>(
                        "SELECT current_setting('server_version_num')::integer AS \"Value\"").SingleAsync();
                    Assert.Equal(18, serverVersionNumber / 10000);
                    Console.WriteLine($"FILE_INTAKE_PROVIDER={serverVersion}");
                });
                var assembly = typeof(FilesController).Assembly;
                Console.WriteLine($"FILE_INTAKE_WEB_MVID={assembly.ManifestModule.ModuleVersionId:D}");
                await using var assemblyStream = File.OpenRead(assembly.Location);
                Console.WriteLine($"FILE_INTAKE_WEB_SHA256={Convert.ToHexStringLower(await SHA256.HashDataAsync(assemblyStream))}");
            });

    private static async Task<Guid> PrepareAsync(AdmissionHost host)
    {
        var artifactId = Guid.NewGuid();
        var actorId = host.Actor.Id;
        var recipientId = host.Recipient.Id;
        var workspaceId = host.Workspace.Id;
        await WithDbAsync(host, async db =>
        {
            var project = new Project { WorkspaceId = workspaceId, OwnerUserId = actorId, CreatedByUserId = actorId,
                Name = "Synthetic intake policy", Slug = "synthetic-intake-policy", Visibility = ProjectVisibility.WorkspaceVisible,
                Status = ProjectStatus.Active, ActivationState = ProjectActivationState.Activated,
                ActivatedAtUtc = DateTimeOffset.UtcNow, ActivationVersion = 1 };
            db.Projects.Add(project);
            db.ProjectMembers.Add(new ProjectMember { ProjectId = project.Id, UserId = actorId, Role = ProjectRole.Owner });
            db.Artifacts.Add(new Artifact { Id = artifactId, ProjectId = project.Id, Name = "Existing legacy synthetic Artifact", CreatedByUserId = actorId });
            // A plan that enables FileSharing must still lose to the saved false override.
            var plan = new Plan { Name = "Synthetic intake plan " + Guid.NewGuid().ToString("N"), EnabledFeaturesJson = "[\"FileSharing\",\"Calendar\"]",
                MaxUsers = 100, MaxProjects = 100, MaxStorageBytes = 104857600 };
            db.Plans.Add(plan);
            db.Subscriptions.Add(new Subscription { PlanId = plan.Id, Status = SubscriptionStatus.Active, StartedAt = DateTimeOffset.UtcNow });
            db.TenantSettings.Add(new TenantSettings { DisplayName = "Synthetic intake", FeatureFlagsJson = "{\"Calendar\":true}" });
            (await db.TenantUsers.SingleAsync(row => row.UserId == recipientId)).Role = TenantUserRole.Admin;
            await using var scope = host.Services.CreateAsyncScope();
            (await db.Users.SingleAsync(row => row.Id == recipientId)).PasswordHash = scope.ServiceProvider.GetRequiredService<IPasswordHasher>().HashPassword(AdmissionHost.Password);
            await db.SaveChangesAsync();
        });
        return artifactId;
    }

    private static async Task<HttpResponseMessage> UploadAsync(AdmissionHost host, string route, bool includeCsrf)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, route);
        using var form = new MultipartFormDataContent();
        if (!route.Contains("/versions", StringComparison.Ordinal))
        {
            form.Add(new StringContent(nameof(AttachmentOwnerType.Workspace)), "OwnerType");
            form.Add(new StringContent(host.Workspace.Id.ToString()), "OwnerId");
        }
        using var bytes = new ByteArrayContent(SyntheticBytes);
        bytes.Headers.ContentType = new MediaTypeHeaderValue("text/plain");
        form.Add(bytes, "File", "synthetic-intake.txt");
        request.Content = form;
        if (includeCsrf) await AddCsrfAsync(host.Client, request);
        return await host.Client.SendAsync(request);
    }

    private static async Task<HttpResponseMessage> PatchSettingsAsync(HttpClient client, string flags)
    {
        using var request = new HttpRequestMessage(HttpMethod.Patch, "/api/tenant/settings");
        request.Content = JsonContent.Create(new UpdateTenantSettingsRequest(null, null, null, null, null, null, null, null, null, null, flags, null));
        await AddCsrfAsync(client, request);
        return await client.SendAsync(request);
    }

    private static async Task AddCsrfAsync(HttpClient client, HttpRequestMessage request)
    {
        var token = (await client.GetFromJsonAsync<CsrfTokenResponse>("/api/security/csrf-token"))!;
        request.Headers.Add(SecurityOptions.CsrfHeaderName, token.Token);
    }

    private sealed record ExistingAttachment(Guid Id, Guid FileObjectId);

    private static async Task AssertExistingReadsAsync(AdmissionHost host, IReadOnlyList<ExistingAttachment> attachments, ArtifactVersionResponse version)
    {
        using var inventory = await host.Client.GetAsync($"/api/files?workspaceId={host.Workspace.Id}");
        Assert.Equal(HttpStatusCode.OK, inventory.StatusCode);
        using var listed = JsonDocument.Parse(await inventory.Content.ReadAsStringAsync());
        var listedIds = new HashSet<Guid>();
        foreach (var item in listed.RootElement.GetProperty("items").EnumerateArray())
            listedIds.Add(item.GetProperty("fileObjectId").GetGuid());
        foreach (var attachment in attachments)
        {
            Assert.Contains(attachment.FileObjectId, listedIds);
            using var detail = await host.Client.GetAsync($"/api/files/{attachment.FileObjectId}");
            Assert.Equal(HttpStatusCode.OK, detail.StatusCode);
            using var metadata = JsonDocument.Parse(await detail.Content.ReadAsStringAsync());
            Assert.Equal(attachment.FileObjectId, metadata.RootElement.GetProperty("id").GetGuid());
            using var attachmentDetail = await host.Client.GetAsync($"/api/attachments/{attachment.Id}");
            Assert.Equal(HttpStatusCode.OK, attachmentDetail.StatusCode);
            using var attachmentMetadata = JsonDocument.Parse(await attachmentDetail.Content.ReadAsStringAsync());
            Assert.Equal(attachment.Id, attachmentMetadata.RootElement.GetProperty("id").GetGuid());
            Assert.Equal(attachment.FileObjectId, attachmentMetadata.RootElement.GetProperty("fileObjectId").GetGuid());
            AssertProtectedMetadata(attachmentMetadata.RootElement);
            foreach (var byFile in new[] { true, false })
            {
                var grantRoute = byFile ? $"/api/files/{attachment.FileObjectId}/download-grants" : $"/api/attachments/{attachment.Id}/download-grants";
                using var issued = await AdmissionHost.PostAsync(host.Client, grantRoute, new FileDownloadGrantRequest("synthetic-intake-policy"));
                Assert.Equal(HttpStatusCode.OK, issued.StatusCode);
                var grant = (await issued.Content.ReadFromJsonAsync<FileDownloadGrantResponse>())!;
                var contentRoute = byFile ? $"/api/file-download-grants/{grant.FileDownloadGrantId}/download" : $"/api/attachment-download-grants/{grant.FileDownloadGrantId}/download";
                using var content = await AdmissionHost.PostAsync(host.Client, contentRoute, new FileDownloadGrantTokenRequest(grant.Token));
                Assert.Equal(HttpStatusCode.OK, content.StatusCode);
                Assert.Equal(SyntheticBytes, await content.Content.ReadAsByteArrayAsync());
                Assert.True(content.Headers.CacheControl!.NoStore);
            }
            using var direct = await host.Client.GetAsync($"/api/attachments/{attachment.Id}/download");
            Assert.Equal(HttpStatusCode.OK, direct.StatusCode);
            Assert.Equal(SyntheticBytes, await direct.Content.ReadAsByteArrayAsync());
        }
        using var artifact = await host.Client.GetFromJsonAsync<JsonDocument>($"/api/artifacts/{version.ArtifactId}");
        Assert.NotNull(artifact);
        Assert.Equal(version.ArtifactId, artifact.RootElement.GetProperty("id").GetGuid());
        AssertProtectedVersion(Assert.Single(artifact.RootElement.GetProperty("versions").EnumerateArray()), version.Id);
        using var versions = await host.Client.GetFromJsonAsync<JsonDocument>($"/api/artifacts/{version.ArtifactId}/versions");
        Assert.NotNull(versions);
        AssertProtectedVersion(Assert.Single(versions.RootElement.EnumerateArray()), version.Id);
        using var historical = await host.Client.GetAsync($"/api/artifact-versions/{version.Id}/download");
        Assert.Equal(HttpStatusCode.OK, historical.StatusCode);
        Assert.Equal(SyntheticBytes, await historical.Content.ReadAsByteArrayAsync());
    }

    private static void AssertProtectedVersion(JsonElement version, Guid id)
    {
        Assert.Equal(id, version.GetProperty("id").GetGuid());
        Assert.Equal(SyntheticBytes.Length, version.GetProperty("fileSize").GetInt64());
        AssertProtectedMetadata(version);
    }

    private static void AssertProtectedMetadata(JsonElement item)
    {
        Assert.Equal("[redacted:file]", item.GetProperty("originalFileName").GetString());
        Assert.Equal(JsonValueKind.Null, item.GetProperty("uploadedByUserId").ValueKind);
    }

    private sealed record Snapshot(string Metadata, string Audit, string Storage, string Settings);

    private static async Task WriteCaptureAsync(TenantSettingsResponse settings, TenantFeaturesResponse features)
    {
        // Optional test evidence only. Normal CI does not require Python, a file
        // output path, or supplied source assertions to execute the HTTP owner.
        var path = Environment.GetEnvironmentVariable("COGLATAS_FILE_INTAKE_CAPTURE");
        if (string.IsNullOrWhiteSpace(path)) return;
        Assert.True(Path.IsPathFullyQualified(path));
        var commit = Environment.GetEnvironmentVariable("COGLATAS_FILE_INTAKE_SOURCE_COMMIT");
        var tree = Environment.GetEnvironmentVariable("COGLATAS_FILE_INTAKE_SOURCE_TREE");
        foreach (var value in new[] { commit, tree })
            Assert.True(value is { Length: 40 } && value.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f'));
        var capture = new { version = 1, capturedAtUtc = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"),
            source = new { commit, tree }, tenantId = settings.TenantId, settingsResponse = settings, featuresResponse = features };
        await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await JsonSerializer.SerializeAsync(output, capture, new JsonSerializerOptions(JsonSerializerDefaults.Web));
    }

    private static async Task<Snapshot> StateAsync(AdmissionHost host)
    {
        Snapshot snapshot = null!;
        await WithDbAsync(host, async db =>
        {
            var metadata = JsonSerializer.Serialize(new {
                files = await db.FileObjects.AsNoTracking().OrderBy(row => row.Id).Select(row => new { row.Id, row.Status, row.SizeBytes, row.StorageKey, row.DeletedAt }).ToListAsync(),
                attachments = await db.Attachments.AsNoTracking().OrderBy(row => row.Id).Select(row => new { row.Id, row.FileObjectId, row.ScanStatus, row.DeletedAt }).ToListAsync(),
                artifacts = await db.Artifacts.AsNoTracking().OrderBy(row => row.Id).Select(row => new { row.Id, row.CurrentVersionId, row.DeletedAt }).ToListAsync(),
                versions = await db.ArtifactVersions.AsNoTracking().OrderBy(row => row.Id).Select(row => new { row.Id, row.FileObjectId, row.AttachmentId, row.VersionNumber, row.DeletedAt }).ToListAsync()
            });
            var audit = JsonSerializer.Serialize(await db.AuditLogs.AsNoTracking().OrderBy(row => row.Id).Select(row => new { row.Id, row.Action, row.EntityId }).ToListAsync());
            await using var scope = host.Services.CreateAsyncScope();
            var root = scope.ServiceProvider.GetRequiredService<IOptions<FileStorageOptions>>().Value.RootPath;
            var stored = new SortedDictionary<string, string>();
            foreach (var file in Directory.Exists(root) ? Directory.GetFiles(root, "*", SearchOption.AllDirectories) : [])
            {
                await using var stream = File.OpenRead(file);
                stored[Path.GetRelativePath(root, file)] = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream));
            }
            snapshot = new Snapshot(metadata, audit, JsonSerializer.Serialize(stored), (await db.TenantSettings.AsNoTracking().SingleAsync()).FeatureFlagsJson);
        });
        return snapshot;
    }

    private static async Task WithDbAsync(AdmissionHost host, Func<AppDbContext, Task> action)
    {
        await using var scope = host.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<CurrentTenantService>().SetTenant(host.Tenant.Id, host.Tenant.Slug);
        await action(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }
}
