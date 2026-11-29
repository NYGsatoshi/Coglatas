using System.Net;
using System.Text;
using System.Text.Json;
using Coglatas.Application.Forms.SurveyManagement;
using Coglatas.Domain.Entities;
using Coglatas.Domain.Enums;
using Coglatas.Tests.PostgreSql;
using Coglatas.Web.Configuration;
using Microsoft.EntityFrameworkCore;
using AdmissionHost = Coglatas.Tests.PostgreSql.ConversationAdmissionHostedHttpTests.AdmissionHost;

namespace Coglatas.Tests.Aq;

[Trait("Feature", "AQ")]
[Trait("Category", "PostgreSQLIntegration")]
public sealed class AqOperatorHostedPostgreSqlTests
{
    [PostgreSqlFact]
    public Task OperatorBuildsSurveyAndRotatesTheSameTargetThroughHostedRoutes() =>
        AqPostgreSqlScenario.WithHostedEventAsync(async (database, host, project, activity) =>
        {
            const string core = "/api/v1/core";
            var eventRoute = $"{core}/events/{activity.Id:D}";
            await host.LoginAsync();
            using (var denied = await host.Client.GetAsync(eventRoute + "/presentations"))
                Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);

            await GrantOperatorAsync(database, host, project);
            var settings = await WriteAsync(host.Client, HttpMethod.Patch, eventRoute + "/feedback-settings", new
            {
                expectedVersionNo = 1L,
                startAt = activity.StartsAt,
                endAt = activity.EndsAt,
                timeZone = "UTC",
                nameMode = "anonymous"
            });
            Assert.Equal(2, settings.GetProperty("versionNo").GetInt64());

            var primary = await CreatePresentationAsync(host.Client, eventRoute, activity, "合成発表");
            var alternate = await CreatePresentationAsync(host.Client, eventRoute, activity, "Synthetic alternate");
            var presentationId = primary.GetProperty("presentation").GetProperty("id").GetGuid();
            var alternateId = alternate.GetProperty("presentation").GetProperty("id").GetGuid();
            var firstPage = await GetAsync(host.Client, eventRoute + "/presentations?pageSize=1");
            var cursor = firstPage.GetProperty("nextCursor").GetString();
            Assert.False(string.IsNullOrWhiteSpace(cursor));
            var secondPage = await GetAsync(host.Client, eventRoute + "/presentations?pageSize=1&cursor=" + Uri.EscapeDataString(cursor));
            var ids = new[] { firstPage, secondPage }.Select(page =>
                Assert.Single(page.GetProperty("items").EnumerateArray()).GetProperty("presentation").GetProperty("id").GetGuid()).ToArray();
            Assert.Equal(new[] { presentationId, alternateId }.Order(), ids.Order());

            var assignmentsRoute = $"{core}/presentations/{presentationId:D}/participants";
            var assignmentRequest = new
            {
                expectedVersionNo = primary.GetProperty("versionNo").GetInt64(),
                assignments = new[] { new { role = "presenter", personRef = host.Actor.Id } },
                pendingPresenters = new[] { new { pendingRosterRef = "synthetic-pending" } }
            };
            var assignment = await WriteAsync(host.Client, HttpMethod.Put, assignmentsRoute, assignmentRequest);
            Assert.Equal(host.Actor.Id, Assert.Single(assignment.GetProperty("assignments").EnumerateArray()).GetProperty("personRef").GetGuid());
            Assert.Equal("synthetic-pending", Assert.Single(assignment.GetProperty("pendingPresenters").EnumerateArray())
                .GetProperty("pendingRosterRef").GetString());
            var assignmentRead = await GetAsync(host.Client, assignmentsRoute);
            Assert.Equal(assignment.GetProperty("versionNo").GetInt64(), assignmentRead.GetProperty("versionNo").GetInt64());
            using (var stale = await SendAsync(host.Client, HttpMethod.Put, assignmentsRoute, assignmentRequest))
                Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);

            var form = await WriteAsync(host.Client, HttpMethod.Post, core + "/forms", new
            {
                owner = new AqFormOwnerRequest("project", project.Id),
                purpose = "survey",
                title = "Synthetic AQ form"
            }, HttpStatusCode.Created);
            var formId = form.GetProperty("id").GetGuid();
            var common = await WriteAsync(host.Client, HttpMethod.Post, $"{core}/forms/{formId:D}/versions", new
            {
                expectedVersionNo = form.GetProperty("versionNo").GetInt64(),
                action = "publish",
                fields = new[] { new { fieldKey = "rating", label = "Rating", type = "number", required = true } }
            }, HttpStatusCode.Created);

            var campaign = await WriteAsync(host.Client, HttpMethod.Post, eventRoute + "/survey-campaigns", new
            {
                formDefinitionId = formId,
                policyRef = activity.Id
            }, HttpStatusCode.Created);
            var campaignId = campaign.GetProperty("id").GetGuid();
            var campaignRoute = $"{core}/survey-campaigns/{campaignId:D}";
            using (var deniedRetention = await SendAsync(host.Client, HttpMethod.Patch, campaignRoute,
                new AqUpdateCampaignRequest(campaign.GetProperty("versionNo").GetInt64(), Enabled: null,
                    Published: null, Retention: new AqRetentionPolicyRequest(Guid.NewGuid(), "Synthetic unapproved policy"))))
            {
                Assert.Equal(HttpStatusCode.Conflict, deniedRetention.StatusCode);
            }
            await WriteAsync(host.Client, HttpMethod.Patch, campaignRoute, new
            {
                expectedVersionNo = campaign.GetProperty("versionNo").GetInt64(),
                enabled = true,
                published = true
            });
            var target = await WriteAsync(host.Client, HttpMethod.Post, campaignRoute + "/targets", new
            {
                presentationId,
                commonVersionId = common.GetProperty("id").GetGuid(),
                settings = new { enabled = true, resultsStopped = false }
            }, HttpStatusCode.Created);
            var targetId = target.GetProperty("id").GetGuid();
            var code = target.GetProperty("surveyEntryRef").GetString();

            var configuredProgram = await WriteAsync(host.Client, HttpMethod.Patch, eventRoute + "/feedback-settings", new
            {
                expectedVersionNo = settings.GetProperty("versionNo").GetInt64(),
                programPublished = true,
                publicFields = new[] { "title" },
                programTargets = new[] { new { presentationId, targetId } }
            });
            var program = await WriteAsync(host.Client, HttpMethod.Post, eventRoute + "/program-code/rotate", new
            {
                expectedVersionNo = configuredProgram.GetProperty("versionNo").GetInt64()
            });
            var publicProgramPath = "/api/v1/public/events/" + program.GetProperty("entryRef").GetString() + "/presentations";
            using var guest = AqPostgreSqlScenario.CreateGuestClient(host);
            var listing = await GetAsync(guest, publicProgramPath);
            Assert.Equal(code, Assert.Single(listing.GetProperty("presentations").EnumerateArray()).GetProperty("surveyEntryRef").GetString());

            var shareRoute = campaignRoute + $"/qr-share?targetId={targetId:D}";
            var share = await GetAsync(host.Client, shareRoute);
            using (var cache = await host.Client.GetAsync(shareRoute))
            {
                Assert.Equal(HttpStatusCode.OK, cache.StatusCode);
                Assert.True(cache.Headers.CacheControl?.NoStore is true);
            }
            using (var invalidTarget = await host.Client.GetAsync(campaignRoute + $"/qr-share?targetId={Guid.Empty:D}"))
                Assert.Equal(HttpStatusCode.BadRequest, invalidTarget.StatusCode);
            using (var unknownCampaign = await host.Client.GetAsync(core + $"/survey-campaigns/{Guid.NewGuid():D}/qr-share?targetId={targetId:D}"))
                Assert.Equal(HttpStatusCode.NotFound, unknownCampaign.StatusCode);
            Assert.Equal("合成発表", share.GetProperty("title").GetString());
            Assert.Equal("/app/aq/surveys/" + code, new Uri(share.GetProperty("surveyUrl").GetString()!).AbsolutePath);
            using (var deniedShare = await guest.GetAsync(shareRoute))
                Assert.Equal(HttpStatusCode.Unauthorized, deniedShare.StatusCode);
            using (var missingShare = await host.Client.GetAsync(campaignRoute + $"/qr-share?targetId={Guid.NewGuid():D}"))
                Assert.Equal(HttpStatusCode.NotFound, missingShare.StatusCode);
            using (var png = await host.Client.GetAsync(campaignRoute + $"/qr-export?format=png&targetId={targetId:D}"))
            {
                Assert.Equal(HttpStatusCode.OK, png.StatusCode);
                Assert.Equal("image/png", png.Content.Headers.ContentType?.MediaType);
                byte[] signature = [137, 80, 78, 71, 13, 10, 26, 10];
                var pngBytes = await png.Content.ReadAsByteArrayAsync();
                Assert.Equal(signature, pngBytes.Take(8));
                Assert.Equal(pngBytes, Convert.FromBase64String(share.GetProperty("pngBase64").GetString()!));
            }
            using (var svg = await host.Client.GetAsync(campaignRoute + $"/qr-export?format=svg&targetId={targetId:D}"))
            {
                Assert.Equal(HttpStatusCode.OK, svg.StatusCode);
                Assert.Equal("image/svg+xml", svg.Content.Headers.ContentType?.MediaType);
                Assert.Contains("<svg", await svg.Content.ReadAsStringAsync(), StringComparison.Ordinal);
            }
            using (var pdf = await host.Client.GetAsync(campaignRoute + "/qr-export?format=pdf"))
            {
                Assert.Equal(HttpStatusCode.OK, pdf.StatusCode);
                Assert.Equal("application/pdf", pdf.Content.Headers.ContentType?.MediaType);
                Assert.StartsWith("%PDF-1.4", Encoding.ASCII.GetString(await pdf.Content.ReadAsByteArrayAsync()), StringComparison.Ordinal);
            }
            var posterPath = campaignRoute + "/qr-export?format=pdf&layout=poster";
            using (var poster = await host.Client.GetAsync(posterPath))
            {
                Assert.Equal(HttpStatusCode.OK, poster.StatusCode);
                Assert.True(poster.Headers.CacheControl?.NoStore is true);
                var document = await poster.Content.ReadAsStringAsync();
                Assert.Contains("/MediaBox [0 0 595 842]", document, StringComparison.Ordinal);
                Assert.Contains("BT /F1 12 Tf", document, StringComparison.Ordinal);
            }
            using (var deniedPoster = await guest.GetAsync(posterPath))
                Assert.Equal(HttpStatusCode.Unauthorized, deniedPoster.StatusCode);
            using (var unknownTarget = await host.Client.GetAsync(posterPath + $"&targetId={Guid.NewGuid():D}"))
                Assert.Equal(HttpStatusCode.NotFound, unknownTarget.StatusCode);

            var activeCampaign = await GetAsync(host.Client, campaignRoute);
            var unpublishedCampaign = await WriteAsync(host.Client, HttpMethod.Patch, campaignRoute, new
            {
                expectedVersionNo = activeCampaign.GetProperty("versionNo").GetInt64(),
                published = false
            });
            foreach (var path in new[] { shareRoute, campaignRoute + "/qr-export?format=pdf", posterPath })
            {
                using var unavailableQr = await host.Client.GetAsync(path);
                Assert.Equal(HttpStatusCode.NotFound, unavailableQr.StatusCode);
            }
            using (var unavailableForm = await guest.GetAsync("/api/v1/public/surveys/" + code))
                Assert.Equal(HttpStatusCode.NotFound, unavailableForm.StatusCode);

            await WriteAsync(host.Client, HttpMethod.Patch, campaignRoute, new
            {
                expectedVersionNo = unpublishedCampaign.GetProperty("versionNo").GetInt64(),
                published = true
            });
            var restoredShare = await GetAsync(host.Client, shareRoute);
            Assert.Equal(share.GetProperty("surveyUrl").GetString(), restoredShare.GetProperty("surveyUrl").GetString());

            var previousForm = await GetAsync(guest, "/api/v1/public/surveys/" + code);
            var targetRoute = $"{core}/survey-targets/{targetId:D}";
            var rotation = await WriteAsync(host.Client, HttpMethod.Post, targetRoute + "/public-code/rotate", new
            {
                expectedVersionNo = target.GetProperty("versionNo").GetInt64()
            });
            var newCode = rotation.GetProperty("entryRef").GetString();
            Assert.NotEqual(code, newCode);
            var rotatedShare = await GetAsync(host.Client, shareRoute);
            Assert.Equal("/app/aq/surveys/" + newCode, new Uri(rotatedShare.GetProperty("surveyUrl").GetString()!).AbsolutePath);
            Assert.NotEqual(share.GetProperty("pngBase64").GetString(), rotatedShare.GetProperty("pngBase64").GetString());
            using (var revoked = await guest.GetAsync("/api/v1/public/surveys/" + code))
                Assert.Equal(HttpStatusCode.NotFound, revoked.StatusCode);
            var currentForm = await GetAsync(guest, "/api/v1/public/surveys/" + newCode);
            Assert.Equal(previousForm.GetProperty("versionRef").GetString(), currentForm.GetProperty("versionRef").GetString());
            Assert.Equal(previousForm.GetProperty("localMarkerKey").GetString(), currentForm.GetProperty("localMarkerKey").GetString());
            var rotatedProgram = await GetAsync(guest, publicProgramPath);
            Assert.Equal(newCode, Assert.Single(rotatedProgram.GetProperty("presentations").EnumerateArray())
                .GetProperty("surveyEntryRef").GetString());
            await WriteAsync(host.Client, HttpMethod.Post, targetRoute + "/public-code/revoke", new
            {
                expectedVersionNo = rotation.GetProperty("versionNo").GetInt64()
            });
            using (var revoked = await guest.GetAsync("/api/v1/public/surveys/" + newCode))
                Assert.Equal(HttpStatusCode.NotFound, revoked.StatusCode);

            using (var revokedShare = await host.Client.GetAsync(shareRoute))
                Assert.Equal(HttpStatusCode.NotFound, revokedShare.StatusCode);

            await using var db = PostgreSqlMigrationTestDatabase.CreatePlatformContext(database);
            Assert.Equal(2, await db.Set<SurveyPublicCode>().CountAsync(x => x.SurveyTargetId == targetId && x.RevokedAtUtc.HasValue));
            Assert.Equal(2, await db.Set<PresentationParticipant>().CountAsync(x => x.PresentationId == presentationId));
            await AssertQrGenerationHistoryAsync(database, project, host.Actor.Id,
                (targetId, nameof(SurveyTarget), "preview"), (targetId, nameof(SurveyTarget), "preview"),
                (targetId, nameof(SurveyTarget), "png"), (targetId, nameof(SurveyTarget), "svg"),
                (campaignId, nameof(SurveyCampaign), "pdf"), (campaignId, nameof(SurveyCampaign), "pdf"),
                (targetId, nameof(SurveyTarget), "preview"), (targetId, nameof(SurveyTarget), "preview"));
            var historyRoute = campaignRoute + "/qr-history";
            var targetHistory = await GetAsync(host.Client, historyRoute + $"?targetId={targetId:D}&pageSize=2");
            Assert.Equal(2, targetHistory.GetProperty("items").GetArrayLength());
            var historyCursor = Uri.EscapeDataString(targetHistory.GetProperty("nextCursor").GetString()!);
            using (var wrongCursor = await host.Client.GetAsync(historyRoute + "?cursor=" + historyCursor))
                Assert.Equal(HttpStatusCode.BadRequest, wrongCursor.StatusCode);
            using (var unknownTarget = await host.Client.GetAsync(historyRoute + $"?targetId={Guid.NewGuid():D}"))
                Assert.Equal(HttpStatusCode.NotFound, unknownTarget.StatusCode);
            var batch = await GetAsync(host.Client, historyRoute);
            Assert.Equal(["pdf", "pdf"], batch.GetProperty("items").EnumerateArray().Select(row => row.GetProperty("format").GetString()));
        });

    [PostgreSqlFact]
    public Task ProgramQrArtifactsFollowThePublicProgramAndItsCurrentCode() =>
        AqPostgreSqlScenario.WithHostedEventAsync(async (database, host, project, activity) =>
        {
            var eventRoute = $"/api/v1/core/events/{activity.Id:D}";
            var codeRoute = eventRoute + "/program-code";
            var shareRoute = codeRoute + "/qr-share";
            var exportRoute = codeRoute + "/qr-export?format=";
            await host.LoginAsync();
            using (var denied = await host.Client.GetAsync(shareRoute))
                Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
            await GrantOperatorAsync(database, host, project);

            var settings = await WriteAsync(host.Client, HttpMethod.Patch, eventRoute + "/feedback-settings", new
            {
                expectedVersionNo = 1L, startAt = activity.StartsAt, endAt = activity.EndsAt, timeZone = "UTC"
            });
            var issued = await WriteAsync(host.Client, HttpMethod.Post, codeRoute + "/rotate", new
            {
                expectedVersionNo = settings.GetProperty("versionNo").GetInt64()
            });
            using (var unpublished = await host.Client.GetAsync(shareRoute))
                Assert.Equal(HttpStatusCode.NotFound, unpublished.StatusCode);
            using (var unpublished = await host.Client.GetAsync(exportRoute + "pdf"))
                Assert.Equal(HttpStatusCode.NotFound, unpublished.StatusCode);

            var published = await WriteAsync(host.Client, HttpMethod.Patch, eventRoute + "/feedback-settings", new
            {
                expectedVersionNo = issued.GetProperty("versionNo").GetInt64(), programPublished = true,
                publicFields = Array.Empty<string>()
            });
            var code = issued.GetProperty("entryRef").GetString()!;
            using var guest = AqPostgreSqlScenario.CreateGuestClient(host);
            using (var unauthorized = await guest.GetAsync(shareRoute))
                Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
            using (var unauthorized = await guest.GetAsync(exportRoute + "png"))
                Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
            using (var badFormat = await host.Client.GetAsync(exportRoute + "unknown"))
                Assert.Equal(HttpStatusCode.BadRequest, badFormat.StatusCode);
            using (var badLayout = await host.Client.GetAsync(exportRoute + "pdf&layout=unknown"))
                Assert.Equal(HttpStatusCode.BadRequest, badLayout.StatusCode);
            using (var invalidImageLayout = await host.Client.GetAsync(exportRoute + "png&layout=poster"))
                Assert.Equal(HttpStatusCode.BadRequest, invalidImageLayout.StatusCode);

            var share = await GetAsync(host.Client, shareRoute);
            Assert.Equal(string.Empty, share.GetProperty("title").GetString());
            Assert.Equal("/app/aq/events/" + code, new Uri(share.GetProperty("programUrl").GetString()!).AbsolutePath);
            using (var png = await host.Client.GetAsync(exportRoute + "png"))
            {
                Assert.Equal(HttpStatusCode.OK, png.StatusCode);
                Assert.True(png.Headers.CacheControl?.NoStore is true);
                Assert.Equal("event-program-qr.png", png.Content.Headers.ContentDisposition?.FileName);
                Assert.Equal(Convert.FromBase64String(share.GetProperty("pngBase64").GetString()!), await png.Content.ReadAsByteArrayAsync());
            }
            using (var svg = await host.Client.GetAsync(exportRoute + "svg"))
            {
                Assert.Equal(HttpStatusCode.OK, svg.StatusCode);
                Assert.Equal("image/svg+xml", svg.Content.Headers.ContentType?.MediaType);
                Assert.StartsWith("<svg", await svg.Content.ReadAsStringAsync(), StringComparison.Ordinal);
            }
            using (var pdf = await host.Client.GetAsync(exportRoute + "pdf"))
            {
                Assert.Equal(HttpStatusCode.OK, pdf.StatusCode);
                Assert.Equal("application/pdf", pdf.Content.Headers.ContentType?.MediaType);
                Assert.StartsWith("%PDF-1.4", Encoding.ASCII.GetString(await pdf.Content.ReadAsByteArrayAsync()), StringComparison.Ordinal);
            }
            using (var poster = await host.Client.GetAsync(exportRoute + "pdf&layout=poster"))
            {
                Assert.Equal(HttpStatusCode.OK, poster.StatusCode);
                var document = await poster.Content.ReadAsStringAsync();
                Assert.Contains("BT /F1 12 Tf", document, StringComparison.Ordinal);
                Assert.DoesNotContain(Convert.ToHexString(Encoding.BigEndianUnicode.GetBytes(activity.Title)), document, StringComparison.Ordinal);
            }
            var publicRoute = "/api/v1/public/events/";
            Assert.Empty((await GetAsync(guest, publicRoute + code + "/presentations")).GetProperty("presentations").EnumerateArray());

            var titled = await WriteAsync(host.Client, HttpMethod.Patch, eventRoute + "/feedback-settings", new
            {
                expectedVersionNo = published.GetProperty("versionNo").GetInt64(), publicFields = new[] { "title" }
            });
            Assert.Equal(activity.Title, (await GetAsync(host.Client, shareRoute)).GetProperty("title").GetString());
            var replacement = await WriteAsync(host.Client, HttpMethod.Post, codeRoute + "/rotate", new
            {
                expectedVersionNo = titled.GetProperty("versionNo").GetInt64()
            });
            var newCode = replacement.GetProperty("entryRef").GetString()!;
            using (var oldProgram = await guest.GetAsync(publicRoute + code + "/presentations"))
                Assert.Equal(HttpStatusCode.NotFound, oldProgram.StatusCode);
            var newShare = await GetAsync(host.Client, shareRoute);
            Assert.EndsWith("/app/aq/events/" + newCode, newShare.GetProperty("programUrl").GetString(), StringComparison.Ordinal);
            Assert.NotEqual(share.GetProperty("pngBase64").GetString(), newShare.GetProperty("pngBase64").GetString());
            await WriteAsync(host.Client, HttpMethod.Post, codeRoute + "/revoke", new
            {
                expectedVersionNo = replacement.GetProperty("versionNo").GetInt64()
            });
            using (var revoked = await host.Client.GetAsync(shareRoute))
                Assert.Equal(HttpStatusCode.NotFound, revoked.StatusCode);
            using (var revokedPoster = await host.Client.GetAsync(exportRoute + "pdf&layout=poster"))
                Assert.Equal(HttpStatusCode.NotFound, revokedPoster.StatusCode);
            using (var revoked = await guest.GetAsync(publicRoute + newCode + "/presentations"))
                Assert.Equal(HttpStatusCode.NotFound, revoked.StatusCode);
            await AssertQrGenerationHistoryAsync(database, project, host.Actor.Id,
                (activity.Id, nameof(ActivityEvent), "preview"), (activity.Id, nameof(ActivityEvent), "png"),
                (activity.Id, nameof(ActivityEvent), "svg"), (activity.Id, nameof(ActivityEvent), "pdf"), (activity.Id, nameof(ActivityEvent), "pdf"),
                (activity.Id, nameof(ActivityEvent), "preview"), (activity.Id, nameof(ActivityEvent), "preview"));
            await AssertProgramHistoryIsolationAsync(database, host, guest, project, activity.Id, codeRoute + "/qr-history");
        });

    private static async Task AssertProgramHistoryIsolationAsync(string database, AdmissionHost host,
        HttpClient guest, Project project, Guid eventId, string historyRoute)
    {
        const string generation = "aq.distribution.qr.generate";
        const string syntheticPrivateValue = "synthetic private audit metadata";
        await using var db = PostgreSqlMigrationTestDatabase.CreatePlatformContext(database);
        var otherTenant = new Tenant { Name = "Other synthetic tenant", Slug = "other-aq-history", DisplayName = "Other synthetic tenant" };
        db.Tenants.Add(otherTenant);
        await db.SaveChangesAsync();
        AuditLog HistoryRow(Guid tenantId, Guid? workspaceId, Guid? projectId, string action, string type, Guid id) => new()
        {
            TenantId = tenantId, WorkspaceId = workspaceId, ProjectId = projectId, GroupId = project.GroupId,
            Action = action, EntityType = type, EntityId = id, CreatedAt = DateTimeOffset.UtcNow,
            Summary = syntheticPrivateValue,
            MetadataJson = JsonSerializer.Serialize(new { format = syntheticPrivateValue, destination = syntheticPrivateValue })
        };
        const string eventType = nameof(ActivityEvent);
        db.AuditLogs.AddRange(
            HistoryRow(project.TenantId, project.WorkspaceId, project.Id, generation, eventType, eventId),
            HistoryRow(otherTenant.Id, project.WorkspaceId, project.Id, generation, eventType, eventId),
            HistoryRow(project.TenantId, null, project.Id, generation, eventType, eventId),
            HistoryRow(project.TenantId, project.WorkspaceId, null, generation, eventType, eventId),
            HistoryRow(project.TenantId, project.WorkspaceId, project.Id, "unrelated.audit.action", eventType, eventId),
            HistoryRow(project.TenantId, project.WorkspaceId, project.Id, generation, nameof(SurveyTarget), eventId),
            HistoryRow(project.TenantId, project.WorkspaceId, project.Id, generation, eventType, Guid.NewGuid()));
        await db.SaveChangesAsync();

        using (var unauthorized = await guest.GetAsync(historyRoute))
            Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
        string? cursor = null;
        var formats = new List<string?>();
        for (var pageNo = 0; pageNo < 4; pageNo++)
        {
            var page = await GetAsync(host.Client, historyRoute + "?pageSize=2" +
                (cursor is null ? string.Empty : "&cursor=" + Uri.EscapeDataString(cursor)));
            Assert.DoesNotContain(syntheticPrivateValue, page.GetRawText(), StringComparison.Ordinal);
            foreach (var row in page.GetProperty("items").EnumerateArray())
            {
                Assert.Equal(["format", "generatedAtUtc", "outcome"], row.EnumerateObject().Select(field => field.Name).Order());
                Assert.Equal("generated", row.GetProperty("outcome").GetString());
                formats.Add(row.GetProperty("format").GetString());
            }
            cursor = page.TryGetProperty("nextCursor", out var next) ? next.GetString() : null;
        }
        Assert.Equal([null, "pdf", "pdf", "png", "preview", "preview", "preview", "svg"], formats.Order());
        Assert.Null(cursor);

        var grant = await db.Set<CapabilityGrant>().SingleAsync(row => row.SubjectUserId == host.Actor.Id &&
            row.ScopeId == project.WorkspaceId && row.CapabilityKey == "survey.manage");
        grant.RevokedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync();
        using var denied = await host.Client.GetAsync(historyRoute);
        Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
    }

    private static async Task AssertQrGenerationHistoryAsync(string database, Project project, Guid actor,
        params (Guid EntityId, string EntityType, string Format)[] expected)
    {
        await using var db = PostgreSqlMigrationTestDatabase.CreatePlatformContext(database);
        var history = await db.AuditLogs.AsNoTracking()
            .Where(row => row.Action == "aq.distribution.qr.generate").ToArrayAsync();
        Assert.Equal(expected.Length, history.Length);
        var expectedHistory = expected.Select(entry => ((Guid?)actor, project.TenantId, (Guid?)project.WorkspaceId,
            (Guid?)project.Id, entry.EntityId, entry.EntityType, entry.Format));
        var observed = history.Select(row =>
        {
            Assert.Null(row.Summary);
            Assert.Null(row.IpAddress);
            Assert.Null(row.UserAgent);
            using var metadata = JsonDocument.Parse(row.MetadataJson!);
            Assert.Equal(["format", "outcome"], metadata.RootElement.EnumerateObject().Select(item => item.Name).Order());
            Assert.Equal("generated", metadata.RootElement.GetProperty("outcome").GetString());
            return (row.ActorUserId, row.TenantId, row.WorkspaceId, row.ProjectId, row.EntityId!.Value,
                row.EntityType, metadata.RootElement.GetProperty("format").GetString()!);
        });
        Assert.Equal(expectedHistory.Order(), observed.Order());
    }

    [PostgreSqlFact]
    public Task RosterPreviewDoesNotWriteAndCommitUsesConfirmedSourceVersionAndIdempotency() =>
        AqPostgreSqlScenario.WithHostedEventAsync(async (database, host, project, activity) =>
        {
            const string core = "/api/v1/core";
            var eventRoute = $"{core}/events/{activity.Id:D}";
            await GrantOperatorAsync(database, host, project);
            await host.LoginAsync();
            var created = await CreatePresentationAsync(host.Client, eventRoute, activity, "Synthetic CSV roster target");
            var presentationId = created.GetProperty("presentation").GetProperty("id").GetGuid();
            var participants = $"{core}/presentations/{presentationId:D}/participants";
            var before = await GetAsync(host.Client, participants);
            var originalVersion = before.GetProperty("versionNo").GetInt64();
            Assert.Empty(before.GetProperty("assignments").EnumerateArray());

            var header = "presentationId,role,personRef,pendingRosterRef\n";
            var row = $"{presentationId:D},reviewer,{host.Actor.Id:D},\n";
            var duplicates = await PreviewAsync(host.Client, eventRoute, header + row + row);
            Assert.Equal(JsonValueKind.Null, duplicates.GetProperty("previewRef").ValueKind);
            Assert.Equal("DuplicateAssignment", Assert.Single(duplicates.GetProperty("diagnostics").EnumerateArray())
                .GetProperty("code").GetString());
            var invalid = await PreviewAsync(host.Client, eventRoute, header + $"{presentationId:D},unrecognized,{host.Actor.Id:D},\n");
            Assert.Equal(JsonValueKind.Null, invalid.GetProperty("previewRef").ValueKind);
            Assert.Equal("InvalidRosterRow", Assert.Single(invalid.GetProperty("diagnostics").EnumerateArray())
                .GetProperty("code").GetString());

            var preview = await PreviewAsync(host.Client, eventRoute, header + row);
            Assert.Empty(preview.GetProperty("diagnostics").EnumerateArray());
            var proposed = Assert.Single(preview.GetProperty("proposedAssignments").EnumerateArray());
            Assert.Equal(2, proposed.GetProperty("row").GetInt32());
            Assert.Equal(presentationId, proposed.GetProperty("presentationId").GetGuid());
            Assert.Equal("reviewer", proposed.GetProperty("role").GetString());
            Assert.Equal(host.Actor.Id, proposed.GetProperty("personRef").GetGuid());
            var version = Assert.Single(preview.GetProperty("expectedSourceVersions").EnumerateArray());
            Assert.Equal(originalVersion, version.GetProperty("versionNo").GetInt64());
            var untouched = await GetAsync(host.Client, participants);
            Assert.Empty(untouched.GetProperty("assignments").EnumerateArray());
            Assert.Equal(originalVersion, untouched.GetProperty("versionNo").GetInt64());

            var accepted = new
            {
                previewRef = preview.GetProperty("previewRef").GetString(),
                confirmedAssignments = new[]
                {
                    new AqRosterConfirmation(2, new AqParticipantAssignment("reviewer", host.Actor.Id), PendingPresenter: null)
                },
                expectedSourceVersions = preview.GetProperty("expectedSourceVersions")
            };
            var commitRoute = eventRoute + "/presentations/import-commit";
            const string key = "synthetic-roster-intent";
            var committed = await WriteAsync(host.Client, HttpMethod.Post, commitRoute, accepted, idempotencyKey: key);
            Assert.Equal(1, committed.GetProperty("presentationsUpdated").GetInt32());
            Assert.Equal(1, committed.GetProperty("assignmentsApplied").GetInt32());
            var replay = await WriteAsync(host.Client, HttpMethod.Post, commitRoute, accepted, idempotencyKey: key);
            Assert.Equal(committed.GetRawText(), replay.GetRawText());
            using (var stale = await SendAsync(host.Client, HttpMethod.Post, commitRoute, accepted, "synthetic-roster-other"))
                Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);

            var final = await GetAsync(host.Client, participants);
            var reviewer = Assert.Single(final.GetProperty("assignments").EnumerateArray());
            Assert.Equal("reviewer", reviewer.GetProperty("role").GetString());
            Assert.Equal(host.Actor.Id, reviewer.GetProperty("personRef").GetGuid());
            Assert.Equal(originalVersion + 1, final.GetProperty("versionNo").GetInt64());
            await using var db = PostgreSqlMigrationTestDatabase.CreatePlatformContext(database);
            Assert.Equal(1, await db.Set<PresentationParticipant>().CountAsync(x => x.PresentationId == presentationId));
        });

    private static async Task<JsonElement> PreviewAsync(HttpClient client, string eventRoute, string csv)
    {
        using var multipart = new MultipartFormDataContent();
        multipart.Add(new StringContent(csv, Encoding.UTF8, "text/csv"), "file", "synthetic-roster.csv");
        using var request = new HttpRequestMessage(HttpMethod.Post, eventRoute + "/presentations/import-preview");
        request.Content = multipart;
        request.Headers.Add(SecurityOptions.CsrfHeaderName, await ReadCsrfAsync(client));
        using var response = await client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"Roster preview: {(int)response.StatusCode} {body}");
        using var document = JsonDocument.Parse(body);
        return document.RootElement.GetProperty("data").Clone();
    }

    private static async Task GrantOperatorAsync(string database, AdmissionHost host, Project project)
    {
        await using var db = PostgreSqlMigrationTestDatabase.CreatePlatformContext(database);
        foreach (var capability in new[] { "survey.manage", "survey.questions.edit", "presentation.assign", "survey.retention.manage" })
        {
            db.Set<CapabilityGrant>().Add(new CapabilityGrant
            {
                TenantId = project.TenantId,
                SubjectUserId = host.Actor.Id,
                GrantedByUserId = host.Actor.Id,
                CapabilityKey = capability,
                ScopeType = CapabilityScopeType.Workspace,
                ScopeId = project.WorkspaceId,
                GrantedAt = DateTimeOffset.UtcNow.AddMinutes(-1)
            });
        }

        await db.SaveChangesAsync();
    }

    private static Task<JsonElement> CreatePresentationAsync(HttpClient client, string eventRoute, ActivityEvent activity, string title) =>
        WriteAsync(client, HttpMethod.Post, eventRoute + "/presentations", new
        {
            schedule = new AqPresentationSchedule(title, activity.StartsAt, activity.EndsAt, Venue: null)
        }, HttpStatusCode.Created);

    private static async Task<JsonElement> GetAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(path);
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{path}: {(int)response.StatusCode} {body}");
        using var result = JsonDocument.Parse(body);
        return result.RootElement.GetProperty("data").Clone();
    }

    private static async Task<JsonElement> WriteAsync<T>(
        HttpClient client, HttpMethod method, string path, T payload, HttpStatusCode expected = HttpStatusCode.OK,
        string? idempotencyKey = null)
    {
        using var response = await SendAsync(client, method, path, payload, idempotencyKey);
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expected, $"{path}: {(int)response.StatusCode} {body}");
        using var result = JsonDocument.Parse(body);
        return result.RootElement.GetProperty("data").Clone();
    }

    private static async Task<HttpResponseMessage> SendAsync<T>(
        HttpClient client, HttpMethod method, string path, T payload, string? idempotencyKey = null)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Content = JsonContent.Create(payload);
        request.Headers.Add(SecurityOptions.CsrfHeaderName, await ReadCsrfAsync(client));
        if (idempotencyKey is not null)
            request.Headers.Add("Idempotency-Key", idempotencyKey);
        return await client.SendAsync(request);
    }

    private static async Task<string> ReadCsrfAsync(HttpClient client)
    {
        using var csrf = await client.GetAsync("/api/security/csrf-token");
        csrf.EnsureSuccessStatusCode();
        using var csrfJson = JsonDocument.Parse(await csrf.Content.ReadAsStringAsync());
        return csrfJson.RootElement.GetProperty("token").GetString()!;
    }
}
