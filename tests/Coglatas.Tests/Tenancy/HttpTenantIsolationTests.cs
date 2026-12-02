using System.Collections.Concurrent;
using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Coglatas.Application;
using Coglatas.Application.Announcements;
using Coglatas.Application.Common;
using Coglatas.Application.Common.Interfaces;
using Coglatas.Application.Common.Tenancy;
using Coglatas.Application.Files;
using Coglatas.Application.Notifications;
using Coglatas.Application.Workspaces;
using Coglatas.Domain.Entities;
using Coglatas.Domain.Enums;
using Coglatas.Infrastructure.Audit;
using Coglatas.Infrastructure.Files;
using Coglatas.Infrastructure.Persistence;
using Coglatas.Infrastructure.Security;
using Coglatas.Tests.SecurityArchitecture;
using Coglatas.Web.Controllers;
using Coglatas.Web.Extensions;
using Coglatas.Web.Configuration;
using Coglatas.Web.Middleware;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Infrastructure;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Coglatas.Tests.Tenancy;

public sealed class HttpTenantIsolationTests
{
    [Theory]
    [InlineData("false", HttpStatusCode.OK)]
    [InlineData("FALSE", HttpStatusCode.OK)]
    [InlineData("True", HttpStatusCode.OK)]
    [InlineData(" false ", HttpStatusCode.OK)]
    [InlineData("\tFALSE\r\n", HttpStatusCode.OK)]
    [InlineData("\0false\0", HttpStatusCode.OK)]
    [InlineData("invalid", HttpStatusCode.BadRequest)]
    [InlineData("0", HttpStatusCode.BadRequest)]
    [InlineData("1", HttpStatusCode.BadRequest)]
    [InlineData("\u0085\u00a0\u1680\u2000\u200a\u2028\u2029\u202f\u205f\u3000false\u0085", HttpStatusCode.OK)]
    [InlineData("\u001cfalse\u001c", HttpStatusCode.BadRequest)]
    [InlineData("\u001dfalse\u001d", HttpStatusCode.BadRequest)]
    [InlineData("\u001efalse\u001e", HttpStatusCode.BadRequest)]
    [InlineData("\u001ffalse\u001f", HttpStatusCode.BadRequest)]
    [InlineData("\ufefffalse\ufeff", HttpStatusCode.BadRequest)]
    public async Task Project_list_boolean_query_matches_the_security_wire_schema(string archived, HttpStatusCode expected)
    {
        await using var app = await HttpTenantIsolationTestApp.CreateAsync();
        using var response = await app.SendAsync(
            app.Data.TenantBOwner,
            app.Data.TenantB.Slug,
            $"/api/projects?WorkspaceId={app.Data.WorkspaceB.Id}&Archived={Uri.EscapeDataString(archived)}&Page=-100000000&PageSize=-0");

        Assert.Equal(expected, response.StatusCode);
        if (expected == HttpStatusCode.OK)
        {
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal(1, body.RootElement.GetProperty("page").GetInt32());
            Assert.Equal(50, body.RootElement.GetProperty("pageSize").GetInt32());
        }
    }

    [Theory]
    [InlineData("unexpected=false")]
    [InlineData("SafePage=1")]
    [InlineData("=false")]
    public async Task Project_list_still_rejects_transmitted_unmodeled_query_parameters(string extra)
    {
        await using var app = await HttpTenantIsolationTestApp.CreateAsync();
        using var response = await app.SendAsync(
            app.Data.TenantBOwner,
            app.Data.TenantB.Slug,
            $"/api/projects?Archived=false&{extra}");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }


    [Fact]
    public async Task RadialValidationWithActiveTracingPreservesCorrelationWithoutReflectingNumericInput()
    {
        const string traceBits = "abcdefab4111111111111111cdefabcd";
        var serverIds = new ConcurrentBag<string>();
        using var listener = new System.Diagnostics.ActivityListener();
        listener.ShouldListenTo = source => source.Name == "Microsoft.AspNetCore";
        listener.Sample = (ref _) => System.Diagnostics.ActivitySamplingResult.AllDataAndRecorded;
        listener.SampleUsingParentId = (ref _) => System.Diagnostics.ActivitySamplingResult.AllDataAndRecorded;
        listener.ActivityStarted = activity =>
        {
            if (activity.TraceId.ToString() == traceBits && activity.Id is { } id) serverIds.Add(id);
        };
        System.Diagnostics.ActivitySource.AddActivityListener(listener);
        await using var app = await HttpTenantIsolationTestApp.CreateAsync();
        using var request = new HttpRequestMessage(HttpMethod.Get,
            "/api/ui/radial-menu?contextType=4111111111111111&contextId=4111111111111111");
        request.Headers.TryAddWithoutValidation("X-Test-User-Id", app.Data.TenantBOwner.Id.ToString("D"));
        request.Headers.TryAddWithoutValidation("X-Test-Email", app.Data.TenantBOwner.Email);
        request.Headers.TryAddWithoutValidation("X-Test-System-Role", app.Data.TenantBOwner.SystemRole.ToString());
        request.Headers.TryAddWithoutValidation("X-Tenant-Slug", app.Data.TenantB.Slug);
        request.Headers.TryAddWithoutValidation("traceparent", "00-" + traceBits + "-abcdef1234567890-01");
        using var response = await app.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(body);
        var publicId = document.RootElement.GetProperty("traceId").GetString()!;
        Assert.StartsWith("trace-v1:", publicId, StringComparison.Ordinal);
        var original = Encoding.UTF8.GetString(Microsoft.AspNetCore.WebUtilities.WebEncoders.Base64UrlDecode(
            publicId["trace-v1:".Length..].Replace(".", string.Empty)));
        Assert.Equal(traceBits, original.Split('-')[1]);
        Assert.Contains(original, serverIds);
        Assert.DoesNotContain("4111111111111111", body, StringComparison.Ordinal);
        foreach (var name in new[] { "contextType", "contextId" })
            Assert.Equal("The supplied value is invalid.", document.RootElement.GetProperty("errors").GetProperty(name)[0].GetString());
    }

    [Theory]
    [InlineData("")]
    [InlineData("?page=1&pageSize=50")]
    [InlineData("?pageSize=50&page=1")]
    public async Task AdminInvitesDenyTenantOwnersAndRestrictedMembersWithoutDisclosingInvites(string query)
    {
        var evidence = SecurityArchitectureHttpControlRecorder.CreateCase(typeof(HttpTenantIsolationTests),
            "KESTREL_CURRENT_CONTROLLERS_INMEMORY_SYNTHETIC_AUTH", AdminInviteCaseId(query));
        await using var app = await HttpTenantIsolationTestApp.CreateAsync(captureAdminPolicyDecisions: true);
        await app.SeedAdminInvitesAsync();
        await AssertAuthorizedInviteProjectionsAsync(app, query, evidence);
        foreach (var (actor, tenant, assertionCase) in new[]
        {
            (app.Data.TenantAOwner, app.Data.TenantA, "ALPHA_OWNER"),
            (app.Data.TenantAMember, app.Data.TenantA, "ALPHA_RESTRICTED_MEMBER"),
            (app.Data.TenantBOwner, app.Data.TenantB, "BETA_OWNER")
        })
        {
            using var response = await app.SendAsync(actor, tenant.Slug, "/api/admin/invites" + query);
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            var body = await response.Content.ReadAsStringAsync();
            Assert.DoesNotContain("invite-alpha@example.invalid", body);
            Assert.DoesNotContain("invite-beta@example.invalid", body);
            Assert.DoesNotContain("synthetic-invite-secret", body);
            app.AssertAdminPolicyDecision(response, actor, success: false);
            evidence.Observe(response, "/api/admin/invites", "AUTHENTICATED_POLICY_ROLE_DENIED", HttpStatusCode.Forbidden,
                responseAssertion: "ACTUAL_AUTHENTICATED_ADMIN_ROLE_REQUIREMENT_DENIED_WITHOUT_INVITE_METADATA",
                assertionCase: assertionCase);
        }
        await evidence.SaveAsync();
    }

    [Theory]
    [InlineData("")]
    [InlineData("?page=1&pageSize=50")]
    [InlineData("?pageSize=50&page=1")]
    public async Task AdminInvitesPreserveAuthorizedEmailProjectionAndTenantIsolation(string query)
    {
        var evidence = SecurityArchitectureHttpControlRecorder.CreateCase(typeof(HttpTenantIsolationTests),
            "KESTREL_CURRENT_CONTROLLERS_INMEMORY_SYNTHETIC_AUTH", AdminInviteCaseId(query));
        await using var app = await HttpTenantIsolationTestApp.CreateAsync(captureAdminPolicyDecisions: true);
        await app.SeedAdminInvitesAsync();
        await AssertAuthorizedInviteProjectionsAsync(app, query, evidence);
        await evidence.SaveAsync();
    }

    private static string AdminInviteCaseId(string query) => query switch
    {
        "" => "EMPTY_QUERY",
        "?page=1&pageSize=50" => "PAGE_FIRST_QUERY",
        "?pageSize=50&page=1" => "SIZE_FIRST_QUERY",
        _ => throw new InvalidOperationException("Unclassified Admin invite theory case.")
    };

    private static async Task AssertAuthorizedInviteProjectionsAsync(HttpTenantIsolationTestApp app, string query,
        SecurityArchitectureHttpControlRecorder evidence)
    {
        foreach (var (tenant, expected, excluded, assertionCase) in new[]
        {
            (app.Data.TenantA, "invite-alpha@example.invalid", "invite-beta@example.invalid", "ALPHA_PLATFORM_ADMIN"),
            (app.Data.TenantB, "invite-beta@example.invalid", "invite-alpha@example.invalid", "BETA_PLATFORM_ADMIN")
        })
        {
            using var response = await app.SendAsync(app.Data.PlatformAdmin, tenant.Slug, "/api/admin/invites" + query);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var body = await response.Content.ReadAsStringAsync();
            Assert.Contains(expected, body);
            Assert.DoesNotContain(excluded, body);
            Assert.DoesNotContain("synthetic-invite-secret", body);
            Assert.DoesNotContain("tokenHash", body);
            using var document = JsonDocument.Parse(body);
            var result = document.RootElement.TryGetProperty("data", out var data) ? data : document.RootElement;
            Assert.Single(result.GetProperty("items").EnumerateArray());
            Assert.Equal(1, result.GetProperty("page").GetInt32());
            Assert.Equal(50, result.GetProperty("pageSize").GetInt32());
            app.AssertAdminPolicyDecision(response, app.Data.PlatformAdmin, success: true);
            evidence.Observe(response, "/api/admin/invites", "AUTHORIZED_SAME_SCOPE", HttpStatusCode.OK,
                responseAssertion: "CURRENT_PLATFORM_ADMIN_BOUNDED_TENANT_EMAIL_PROJECTION_EXCLUDES_FOREIGN_INVITES_AND_TOKEN_HASH",
                assertionCase: assertionCase);
        }
    }

    [Theory]
    [InlineData("displayName")]
    [InlineData("themeColor")]
    [InlineData("defaultLocale")]
    [InlineData("timeZone")]
    public async Task TenantSettingsRejectNullCharactersWithoutChangingStoredSettings(string field)
    {
        await using var app = await HttpTenantIsolationTestApp.CreateAsync();
        var data = app.Data;
        using var validContent = JsonContent("""{"displayName":"Synthetic 東京","themeColor":"#112233","defaultLocale":"en","timeZone":"Asia/Tokyo"}""");
        using var valid = await app.SendAsync(data.TenantAOwner, data.TenantA.Slug,
            "/api/tenant/settings", HttpMethod.Patch, validContent);
        Assert.Equal(HttpStatusCode.OK, valid.StatusCode);
        using var before = await app.SendAsync(data.TenantAOwner, data.TenantA.Slug, "/api/tenant/settings");
        Assert.Equal(HttpStatusCode.OK, before.StatusCode);
        var original = await before.Content.ReadAsStringAsync();
        using var content = JsonContent(JsonSerializer.Serialize(new Dictionary<string, string>
        {
            [field] = "Synthetic\0Value"
        }));

        using var response = await app.SendAsync(data.TenantAOwner, data.TenantA.Slug,
            "/api/tenant/settings", HttpMethod.Patch, content);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var after = await app.SendAsync(data.TenantAOwner, data.TenantA.Slug, "/api/tenant/settings");
        Assert.Equal(HttpStatusCode.OK, after.StatusCode);
        Assert.Equal(original, await after.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task IntegrationCreateAndUpdateRejectNullCharactersWithoutMutation()
    {
        await using var app = await HttpTenantIsolationTestApp.CreateAsync();
        var data = app.Data;
        using var invalidCreate = JsonContent("""{"provider":0,"displayName":"Synthetic\u0000Value","settingsJson":null}""");
        using var rejected = await app.SendAsync(data.TenantAOwner, data.TenantA.Slug,
            "/api/tenant/integrations", HttpMethod.Post, invalidCreate);
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        using var emptyList = await app.SendAsync(data.TenantAOwner, data.TenantA.Slug, "/api/tenant/integrations");
        using var emptyDocument = JsonDocument.Parse(await emptyList.Content.ReadAsStringAsync());
        Assert.Empty(emptyDocument.RootElement.EnumerateArray());

        using var validCreate = JsonContent("""{"provider":0,"displayName":"Synthetic 東京 integration","settingsJson":null}""");
        using var created = await app.SendAsync(data.TenantAOwner, data.TenantA.Slug,
            "/api/tenant/integrations", HttpMethod.Post, validCreate);
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        var original = await created.Content.ReadAsStringAsync();
        using var createdDocument = JsonDocument.Parse(original);
        var path = $"/api/tenant/integrations/{createdDocument.RootElement.GetProperty("id").GetGuid():D}";
        using var invalidUpdate = JsonContent("""{"displayName":"Synthetic\u0000Value"}""");
        using var updated = await app.SendAsync(data.TenantAOwner, data.TenantA.Slug, path, HttpMethod.Patch, invalidUpdate);
        Assert.Equal(HttpStatusCode.BadRequest, updated.StatusCode);
        using var retained = await app.SendAsync(data.TenantAOwner, data.TenantA.Slug, path);
        Assert.Equal(HttpStatusCode.OK, retained.StatusCode);
        Assert.Equal(original, await retained.Content.ReadAsStringAsync());
    }

    private sealed record PlanningProjectGraph(
        Project Project,
        TaskItem Task,
        Artifact Artifact,
        ActivityLog ActivityLog,
        Comment Comment,
        Conversation Conversation,
        Message Message);

    [Fact]
    public async Task PublicChannelOrdinaryReadsRecheckCurrentWorkspaceMembership()
    {
        var evidence = SecurityArchitectureHttpControlRecorder.Create(typeof(HttpTenantIsolationTests),
            "KESTREL_CURRENT_CONTROLLERS_INMEMORY_SYNTHETIC_AUTH");
        await AssertOrdinaryChannelParentReadsAsync(ChannelType.Public, evidence);
        await evidence.SaveAsync();
    }

    [Fact]
    public async Task PrivateChannelOrdinaryReadsRecheckCurrentWorkspaceMembership()
    {
        var evidence = SecurityArchitectureHttpControlRecorder.Create(typeof(HttpTenantIsolationTests),
            "KESTREL_CURRENT_CONTROLLERS_INMEMORY_SYNTHETIC_AUTH");
        await AssertOrdinaryChannelParentReadsAsync(ChannelType.Private, evidence);
        await evidence.SaveAsync();
    }

    private static async Task AssertOrdinaryChannelParentReadsAsync(
        ChannelType channelType, SecurityArchitectureHttpControlRecorder evidence)
    {
        await using var app = await HttpTenantIsolationTestApp.CreateAsync();
        var data = app.Data;
        const string channelName = "Current parent diagnostic channel";
        const string postBody = "Current parent diagnostic post";
        const string replyBody = "Current parent diagnostic reply";
        using var channelResponse = await app.SendAsync(data.TenantAOwner, data.TenantA.Slug,
            $"/api/groups/{data.GroupA.Id:D}/channels", HttpMethod.Post,
            System.Net.Http.Json.JsonContent.Create(new { name = channelName, channelType = (int)channelType }));
        Assert.Equal(HttpStatusCode.OK, channelResponse.StatusCode);
        using var channelDocument = JsonDocument.Parse(await channelResponse.Content.ReadAsStringAsync());
        var channelId = channelDocument.RootElement.GetProperty("id").GetGuid();
        if (channelType == ChannelType.Private)
        {
            using var membership = await app.SendAsync(data.TenantAOwner, data.TenantA.Slug,
                $"/api/channels/{channelId:D}/members", HttpMethod.Post,
                System.Net.Http.Json.JsonContent.Create(new { userId = data.CrossTenantUser.Id, role = (int)ChannelRole.Member }));
            Assert.Equal(HttpStatusCode.OK, membership.StatusCode);
        }
        using var postResponse = await app.SendAsync(data.TenantAOwner, data.TenantA.Slug,
            $"/api/channels/{channelId:D}/posts", HttpMethod.Post,
            System.Net.Http.Json.JsonContent.Create(new { body = postBody }));
        Assert.Equal(HttpStatusCode.OK, postResponse.StatusCode);
        using var postDocument = JsonDocument.Parse(await postResponse.Content.ReadAsStringAsync());
        var postId = postDocument.RootElement.GetProperty("id").GetGuid();
        using var replyResponse = await app.SendAsync(data.TenantAOwner, data.TenantA.Slug,
            $"/api/posts/{postId:D}/threads", HttpMethod.Post,
            System.Net.Http.Json.JsonContent.Create(new { body = replyBody }));
        Assert.Equal(HttpStatusCode.OK, replyResponse.StatusCode);
        using var replyDocument = JsonDocument.Parse(await replyResponse.Content.ReadAsStringAsync());
        var replyId = replyDocument.RootElement.GetProperty("id").GetGuid();
        // Stored read fixture only: the detached production pin mutation is separately unqualified.
        await app.SetStoredPostPinnedAsync(data.TenantA.Id, data.TenantA.Slug, postId, data.TenantAOwner.Id);
        var reads = new[]
        {
            (Path: $"/api/channels/{channelId:D}", Route: "/api/channels/{channelId}", Id: channelId,
                Text: channelName, Field: "name", Paged: false, Array: false, Error: "Channel not found."),
            (Path: $"/api/channels/{channelId:D}/posts", Route: "/api/channels/{channelId}/posts", Id: postId,
                Text: postBody, Field: "body", Paged: true, Array: false, Error: "Channel not found."),
            (Path: $"/api/posts/{postId:D}", Route: "/api/posts/{postId}", Id: postId,
                Text: postBody, Field: "body", Paged: false, Array: false, Error: "Post not found."),
            (Path: $"/api/posts/{postId:D}/threads", Route: "/api/posts/{postId}/threads", Id: replyId,
                Text: replyBody, Field: "body", Paged: true, Array: false, Error: "Post not found."),
            (Path: $"/api/channels/{channelId:D}/pinned-posts", Route: "/api/channels/{channelId}/pinned-posts", Id: postId,
                Text: postBody, Field: "body", Paged: false, Array: true, Error: "Channel not found.")
        };
        await PositiveReadsAsync(app, "AUTHORIZED_SAME_SCOPE");
        await app.SetWorkspaceMembershipStatusAsync(data.TenantA.Id, data.TenantA.Slug,
            data.WorkspaceA.Id, data.CrossTenantUser.Id, MembershipStatus.Suspended);
        var before = await app.GetPrivateChannelSnapshotAsync(data.TenantA.Id, data.TenantA.Slug);
        foreach (var read in reads)
        {
            using var response = await app.SendAsync(data.CrossTenantUser, data.TenantA.Slug, read.Path);
            var body = await response.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            using var document = JsonDocument.Parse(body);
            Assert.Single(document.RootElement.EnumerateObject());
            Assert.Equal(read.Error, document.RootElement.GetProperty("error").GetString());
            Assert.DoesNotContain(channelName, body, StringComparison.Ordinal);
            Assert.DoesNotContain(postBody, body, StringComparison.Ordinal);
            Assert.DoesNotContain(replyBody, body, StringComparison.Ordinal);
            Assert.DoesNotContain(data.CrossTenantUser.Email, body, StringComparison.Ordinal);
            Assert.Equal(before, await app.GetPrivateChannelSnapshotAsync(data.TenantA.Id, data.TenantA.Slug));
            evidence.Observe(response, read.Route, "CURRENT_WORKSPACE_MEMBERSHIP_REVOKED", HttpStatusCode.BadRequest,
                responseAssertion: "CHANNEL_PARENT_HIDDEN_WITH_UNCHANGED_CHANNEL_POST_THREAD_AUDIT_AND_OUTBOX_STATE");
        }
        await app.SetWorkspaceMembershipStatusAsync(data.TenantA.Id, data.TenantA.Slug,
            data.WorkspaceA.Id, data.CrossTenantUser.Id, MembershipStatus.Active);
        await PositiveReadsAsync(app, "AUTHORIZED_RESTORED_SCOPE");

        async Task PositiveReadsAsync(HttpTenantIsolationTestApp client, string control)
        {
            foreach (var read in reads)
            {
                using var response = await client.SendAsync(data.CrossTenantUser, data.TenantA.Slug, read.Path);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                var row = document.RootElement;
                if (read.Paged)
                {
                    Assert.Equal(1, row.GetProperty("totalCount").GetInt32());
                    row = Assert.Single(row.GetProperty("items").EnumerateArray());
                }
                else if (read.Array)
                {
                    row = Assert.Single(row.EnumerateArray());
                }
                Assert.Equal(read.Id, row.GetProperty("id").GetGuid());
                Assert.Equal(read.Text, row.GetProperty(read.Field).GetString());
                evidence.Observe(response, read.Route, control, HttpStatusCode.OK,
                    responseAssertion: "CURRENT_CHANNEL_PARENT_READ_HAS_EXACT_SCOPED_ROW_AND_CONTENT");
            }
        }
    }

    [Fact]
    [Trait("Scope", "WPC01")]
    [Trait("Scope", "Issue409")]
    public async Task WorkspaceCreateCoordinatorHttpSeamBindsCapabilityAuthorizationAndIdempotency()
    {
        // This explicit no-op initialization seam isolates the HTTP and
        // idempotency coordinator contract. It is not evidence that canonical
        // general-channel provisioning exists in production.
        await using var app = await HttpTenantIsolationTestApp.CreateAsync(workspaceInitializationAvailable: true);
        var data = app.Data;

        Assert.Contains("GET api/workspaces/capabilities", app.GetHttpRoutes());
        Assert.Contains("POST api/workspaces", app.GetHttpRoutes());
        Assert.Contains("POST api/workspaces/{workspaceId:guid}/projects", app.GetHttpRoutes());
        Assert.Contains("GET api/workspaces/{workspaceId:guid}/projects/create-options", app.GetHttpRoutes());
        Assert.Contains("POST api/projects/{projectId:guid}/activate", app.GetHttpRoutes());

        using (var ownerOptions = await app.SendAsync(
                   data.TenantAOwner,
                   data.TenantA.Slug,
                   $"/api/workspaces/{data.WorkspaceA.Id}/projects/create-options"))
        using (var document = JsonDocument.Parse(await ownerOptions.Content.ReadAsStringAsync()))
        {
            Assert.Equal(HttpStatusCode.OK, ownerOptions.StatusCode);
            var options = document.RootElement.GetProperty("data");
            Assert.Equal(data.WorkspaceA.Id, options.GetProperty("workspaceId").GetGuid());
            Assert.True(options.GetProperty("canCreateUngrouped").GetBoolean());
            Assert.Equal(
                [0, 1, 2],
                options.GetProperty("allowedVisibilities").EnumerateArray().Select(item => item.GetInt32()));
            var group = Assert.Single(options.GetProperty("groups").EnumerateArray());
            Assert.Equal(data.GroupA.Id, group.GetProperty("id").GetGuid());
            Assert.Equal(data.GroupA.Name, group.GetProperty("name").GetString());
        }

        using (var memberOptions = await app.SendAsync(
                   data.TenantAMember,
                   data.TenantA.Slug,
                   $"/api/workspaces/{data.WorkspaceA.Id}/projects/create-options"))
        using (var document = JsonDocument.Parse(await memberOptions.Content.ReadAsStringAsync()))
        {
            Assert.Equal(HttpStatusCode.OK, memberOptions.StatusCode);
            var options = document.RootElement.GetProperty("data");
            Assert.False(options.GetProperty("canCreateUngrouped").GetBoolean());
            Assert.Empty(options.GetProperty("allowedVisibilities").EnumerateArray());
            Assert.Empty(options.GetProperty("groups").EnumerateArray());
        }

        using (var crossTenantOptions = await app.SendAsync(
                   data.TenantBOwner,
                   data.TenantB.Slug,
                   $"/api/workspaces/{data.WorkspaceA.Id}/projects/create-options"))
        {
            var body = await crossTenantOptions.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.NotFound, crossTenantOptions.StatusCode);
            Assert.DoesNotContain(data.GroupA.Name, body, StringComparison.Ordinal);
        }

        using (var ownerCapability = await app.SendAsync(data.TenantAOwner, data.TenantA.Slug, "/api/workspaces/capabilities"))
        using (var document = JsonDocument.Parse(await ownerCapability.Content.ReadAsStringAsync()))
        {
            Assert.Equal(HttpStatusCode.OK, ownerCapability.StatusCode);
            Assert.True(document.RootElement.GetProperty("data").GetProperty("canCreate").GetBoolean());
            Assert.Equal(JsonValueKind.Array, document.RootElement.GetProperty("warnings").ValueKind);
            Assert.False(string.IsNullOrWhiteSpace(document.RootElement.GetProperty("requestId").GetString()));
        }

        using (var memberCapability = await app.SendAsync(data.TenantAMember, data.TenantA.Slug, "/api/workspaces/capabilities"))
        using (var document = JsonDocument.Parse(await memberCapability.Content.ReadAsStringAsync()))
        {
            Assert.Equal(HttpStatusCode.OK, memberCapability.StatusCode);
            Assert.False(document.RootElement.GetProperty("data").GetProperty("canCreate").GetBoolean());
        }

        using (var missingIdentity = await SendWorkspaceCreateAsync(
                   app,
                   data.TenantAOwner,
                   data.TenantA.Slug,
                   null,
                   "Missing identity"))
        {
            Assert.Equal(HttpStatusCode.BadRequest, missingIdentity.StatusCode);
            using var document = JsonDocument.Parse(await missingIdentity.Content.ReadAsStringAsync());
            Assert.Equal("MissingIdempotencyKey", document.RootElement.GetProperty("error").GetProperty("code").GetString());
            Assert.Equal("header.Idempotency-Key", document.RootElement.GetProperty("error").GetProperty("target").GetString());
            Assert.Equal(JsonValueKind.Array, document.RootElement.GetProperty("error").GetProperty("details").ValueKind);
            AssertCompleteErrorEnvelope(document.RootElement, 400, "MissingIdempotencyKey", "header.Idempotency-Key");
        }

        using (var denied = await SendWorkspaceCreateAsync(
                   app,
                   data.TenantAMember,
                   data.TenantA.Slug,
                   "wpc01-member-denied",
                   "Denied member workspace"))
        {
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
            using var document = JsonDocument.Parse(await denied.Content.ReadAsStringAsync());
            Assert.Equal("CapabilityDenied", document.RootElement.GetProperty("error").GetProperty("code").GetString());
            Assert.Equal("workspace", document.RootElement.GetProperty("error").GetProperty("target").GetString());
            AssertCompleteErrorEnvelope(document.RootElement, 403, "CapabilityDenied", "workspace");
        }

        using (var invalidIdentity = await SendWorkspaceCreateAsync(
                   app,
                   data.TenantAOwner,
                   data.TenantA.Slug,
                   "short",
                   "Invalid identity"))
        using (var document = JsonDocument.Parse(await invalidIdentity.Content.ReadAsStringAsync()))
        {
            Assert.Equal(HttpStatusCode.BadRequest, invalidIdentity.StatusCode);
            Assert.Equal("InvalidIdempotencyKey", document.RootElement.GetProperty("error").GetProperty("code").GetString());
            Assert.Equal("header.Idempotency-Key", document.RootElement.GetProperty("error").GetProperty("target").GetString());
            Assert.Equal(400, document.RootElement.GetProperty("status").GetInt32());
            AssertCompleteErrorEnvelope(document.RootElement, 400, "InvalidIdempotencyKey", "header.Idempotency-Key");
        }

        Guid createdId;
        using (var created = await SendWorkspaceCreateAsync(
                   app,
                   data.TenantAOwner,
                   data.TenantA.Slug,
                   "wpc01-http-create",
                   "HTTP Created Workspace"))
        using (var document = JsonDocument.Parse(await created.Content.ReadAsStringAsync()))
        {
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            var dataElement = document.RootElement.GetProperty("data");
            createdId = dataElement.GetProperty("id").GetGuid();
            Assert.Null(dataElement.GetProperty("description").GetString());
            Assert.Equal(JsonValueKind.Array, document.RootElement.GetProperty("warnings").ValueKind);
            Assert.False(string.IsNullOrWhiteSpace(document.RootElement.GetProperty("requestId").GetString()));
            Assert.NotNull(created.Headers.Location);
            Assert.EndsWith($"/api/workspaces/{createdId:D}", created.Headers.Location!.ToString(), StringComparison.OrdinalIgnoreCase);
        }

        using (var replay = await SendWorkspaceCreateAsync(
                   app,
                   data.TenantAOwner,
                   data.TenantA.Slug,
                   "wpc01-http-create",
                   "HTTP Created Workspace"))
        using (var document = JsonDocument.Parse(await replay.Content.ReadAsStringAsync()))
        {
            Assert.Equal(HttpStatusCode.Created, replay.StatusCode);
            Assert.Equal(createdId, document.RootElement.GetProperty("data").GetProperty("id").GetGuid());
        }

        using (var mismatch = await SendWorkspaceCreateAsync(
                   app,
                   data.TenantAOwner,
                   data.TenantA.Slug,
                   "wpc01-http-create",
                   "Different request"))
        using (var document = JsonDocument.Parse(await mismatch.Content.ReadAsStringAsync()))
        {
            Assert.Equal(HttpStatusCode.Conflict, mismatch.StatusCode);
            Assert.Equal(
                "IdempotencyConflict",
                document.RootElement.GetProperty("error").GetProperty("code").GetString());
            Assert.Equal(
                "header.Idempotency-Key",
                document.RootElement.GetProperty("error").GetProperty("target").GetString());
            AssertCompleteErrorEnvelope(document.RootElement, 409, "IdempotencyConflict", "header.Idempotency-Key");
        }

        Assert.Equal(
            1,
            await app.CountWorkspacesAsync(data.TenantA.Id, data.TenantA.Slug, "HTTP Created Workspace"));
    }

    [Fact]
    [Trait("Scope", "Issue409")]
    public async Task ProjectCreateOptionsFailClosedAfterMembershipOrWorkspaceDeactivation()
    {
        var controls = SecurityArchitectureHttpControlRecorder.Create(GetType(), "KESTREL_CURRENT_CONTROLLERS_INMEMORY_SYNTHETIC_AUTH");
        const string route = "/api/workspaces/{workspaceId}/projects/create-options";
        await using var app = await HttpTenantIsolationTestApp.CreateAsync();
        var data = app.Data;
        var path = $"/api/workspaces/{data.WorkspaceA.Id:D}/projects/create-options";

        async Task AssertOptionsAsync(HttpResponseMessage response, string control)
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var options = document.RootElement.GetProperty("data");
            Assert.Equal(data.WorkspaceA.Id, options.GetProperty("workspaceId").GetGuid());
            Assert.True(options.GetProperty("canCreateUngrouped").GetBoolean());
            Assert.Equal([0, 1, 2], options.GetProperty("allowedVisibilities").EnumerateArray().Select(item => item.GetInt32()));
            Assert.Equal(data.GroupA.Id, Assert.Single(options.GetProperty("groups").EnumerateArray()).GetProperty("id").GetGuid());
            controls.Observe(response, route, control, HttpStatusCode.OK,
                responseAssertion: "CURRENT_OWNER_PROJECT_CREATE_OPTIONS_HAVE_BOUNDED_WORKSPACE_GROUP_AND_VISIBILITY");
        }
        using (var allowed = await app.SendAsync(data.TenantAOwner, data.TenantA.Slug, path))
            await AssertOptionsAsync(allowed, "AUTHORIZED_SAME_SCOPE");

        await app.SetWorkspaceMembershipStatusAsync(
            data.TenantA.Id,
            data.TenantA.Slug,
            data.WorkspaceA.Id,
            data.TenantAOwner.Id,
            MembershipStatus.Suspended);
        using (var revoked = await app.SendAsync(data.TenantAOwner, data.TenantA.Slug, path))
        using (var document = JsonDocument.Parse(await revoked.Content.ReadAsStringAsync()))
        {
            Assert.Equal(HttpStatusCode.NotFound, revoked.StatusCode);
            AssertCompleteErrorEnvelope(
                document.RootElement,
                404,
                "NotFound",
                null,
                expectedRedactionApplied: true);
            Assert.DoesNotContain(data.GroupA.Name, document.RootElement.GetRawText(), StringComparison.Ordinal);
            controls.Observe(revoked, route, "CURRENT_WORKSPACE_MEMBERSHIP_REVOKED", HttpStatusCode.NotFound,
                "NotFound", "REVOKED_WORKSPACE_PROJECT_OPTIONS_HIDE_GROUP_AND_AUTHORITY_METADATA");
        }

        await app.SetWorkspaceMembershipStatusAsync(
            data.TenantA.Id,
            data.TenantA.Slug,
            data.WorkspaceA.Id,
            data.TenantAOwner.Id,
            MembershipStatus.Active);
        using (var restored = await app.SendAsync(data.TenantAOwner, data.TenantA.Slug, path))
            await AssertOptionsAsync(restored, "AUTHORIZED_RESTORED_SCOPE");
        await app.SetWorkspaceAvailabilityAsync(
            data.TenantA.Id,
            data.TenantA.Slug,
            data.WorkspaceA.Id,
            WorkspaceStatus.Archived,
            softDeleted: false);
        using (var archived = await app.SendAsync(data.TenantAOwner, data.TenantA.Slug, path))
        using (var document = JsonDocument.Parse(await archived.Content.ReadAsStringAsync()))
        {
            Assert.Equal(HttpStatusCode.Conflict, archived.StatusCode);
            AssertCompleteErrorEnvelope(
                document.RootElement,
                409,
                "InvalidStateTransition",
                null,
                expectedRedactionApplied: true);
        }
        await controls.SaveAsync();
    }

    [Fact]
    [Trait("Scope", "Issue410")]
    public async Task CanonicalTaskCreateRoutesResolveThroughTheInProcessHostAndPreserveSafeTenantBoundaries()
    {
        var controls = SecurityArchitectureHttpControlRecorder.Create(GetType(), "KESTREL_CURRENT_CONTROLLERS_INMEMORY_SYNTHETIC_AUTH");
        const string route = "/api/projects/{projectId}/tasks/create-options";
        await using var app = await HttpTenantIsolationTestApp.CreateAsync();
        var data = app.Data;
        var optionsPath = $"/api/projects/{data.ProjectA.Id}/tasks/create-options";
        var createPath = $"/api/projects/{data.ProjectA.Id}/tasks/create";

        Assert.Contains("GET api/projects/{projectId:guid}/tasks/create-options", app.GetHttpRoutes());
        Assert.Contains("POST api/projects/{projectId:guid}/tasks/create", app.GetHttpRoutes());

        using (var options = await app.SendAsync(data.TenantAMember, data.TenantA.Slug, optionsPath))
        using (var document = JsonDocument.Parse(await options.Content.ReadAsStringAsync()))
        {
            Assert.Equal(HttpStatusCode.OK, options.StatusCode);
            var payload = document.RootElement.GetProperty("data");
            Assert.Equal(data.ProjectA.Id, payload.GetProperty("projectId").GetGuid());
            Assert.Equal(data.WorkspaceA.Id, payload.GetProperty("workspaceId").GetGuid());
            Assert.True(payload.GetProperty("canCreateTask").GetBoolean());
            Assert.False(payload.GetProperty("canManageProject").GetBoolean());
            Assert.Empty(payload.GetProperty("assignees").EnumerateArray());
            Assert.False(payload.GetProperty("projectScope").GetProperty("canSetTaskOverride").GetBoolean());
            controls.Observe(options, route, "AUTHORIZED_SAME_SCOPE", HttpStatusCode.OK,
                responseAssertion: "CURRENT_CONTRIBUTOR_TASK_CREATE_OPTIONS_KEEP_MANAGER_FIELDS_UNAVAILABLE");
        }

        using (var missingKey = await app.SendAsync(
                   data.TenantAMember,
                   data.TenantA.Slug,
                   createPath,
                   HttpMethod.Post,
                   JsonContent("""{"title":"Task through host","sourceScopeMode":"Inherit"}""")))
        using (var document = JsonDocument.Parse(await missingKey.Content.ReadAsStringAsync()))
        {
            Assert.Equal(HttpStatusCode.BadRequest, missingKey.StatusCode);
            AssertCompleteErrorEnvelope(document.RootElement, 400, "MissingIdempotencyKey", "header.Idempotency-Key");
        }

        using var crossTenant = await app.SendAsync(data.TenantBOwner, data.TenantB.Slug, optionsPath);
        var crossTenantBody = await crossTenant.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.NotFound, crossTenant.StatusCode);
        Assert.DoesNotContain(data.ProjectA.Name, crossTenantBody, StringComparison.Ordinal);
        Assert.DoesNotContain(data.TenantA.Slug, crossTenantBody, StringComparison.Ordinal);
        using (var error = JsonDocument.Parse(crossTenantBody))
            AssertCompleteErrorEnvelope(error.RootElement, 404, "NotFound", null, expectedRedactionApplied: true);
        controls.Observe(crossTenant, route, "CROSS_TENANT", HttpStatusCode.NotFound,
            "NotFound", "TASK_CREATE_OPTIONS_HIDDEN_WITHOUT_PROJECT_OR_TENANT_METADATA");

        await app.SetWorkspaceMembershipStatusAsync(data.TenantA.Id, data.TenantA.Slug, data.WorkspaceA.Id,
            data.TenantAMember.Id, MembershipStatus.Suspended);
        using (var revoked = await app.SendAsync(data.TenantAMember, data.TenantA.Slug, optionsPath))
        {
            using var error = JsonDocument.Parse(await revoked.Content.ReadAsStringAsync());
            Assert.Equal(HttpStatusCode.NotFound, revoked.StatusCode);
            AssertCompleteErrorEnvelope(error.RootElement, 404, "NotFound", null, expectedRedactionApplied: true);
            Assert.DoesNotContain(data.ProjectA.Name, error.RootElement.GetRawText(), StringComparison.Ordinal);
            Assert.DoesNotContain("assignees", error.RootElement.GetRawText(), StringComparison.OrdinalIgnoreCase);
            controls.Observe(revoked, route, "CURRENT_WORKSPACE_MEMBERSHIP_REVOKED", HttpStatusCode.NotFound,
                "NotFound", "TASK_CREATE_OPTIONS_HIDDEN_WITHOUT_PROJECT_OR_TENANT_METADATA");
        }
        await app.SetWorkspaceMembershipStatusAsync(data.TenantA.Id, data.TenantA.Slug, data.WorkspaceA.Id,
            data.TenantAMember.Id, MembershipStatus.Active);
        using (var restored = await app.SendAsync(data.TenantAMember, data.TenantA.Slug, optionsPath))
        {
            Assert.Equal(HttpStatusCode.OK, restored.StatusCode);
            using var document = JsonDocument.Parse(await restored.Content.ReadAsStringAsync());
            var payload = document.RootElement.GetProperty("data");
            Assert.Equal(data.ProjectA.Id, payload.GetProperty("projectId").GetGuid());
            Assert.Equal(data.WorkspaceA.Id, payload.GetProperty("workspaceId").GetGuid());
            Assert.True(payload.GetProperty("canCreateTask").GetBoolean());
            Assert.False(payload.GetProperty("canManageProject").GetBoolean());
            Assert.Empty(payload.GetProperty("assignees").EnumerateArray());
            Assert.False(payload.GetProperty("projectScope").GetProperty("canSetTaskOverride").GetBoolean());
            controls.Observe(restored, route, "AUTHORIZED_RESTORED_SCOPE", HttpStatusCode.OK,
                responseAssertion: "CURRENT_CONTRIBUTOR_TASK_CREATE_OPTIONS_KEEP_MANAGER_FIELDS_UNAVAILABLE");
        }
        await controls.SaveAsync();
    }

    [Fact]
    [Trait("Scope", "WPC01")]
    public async Task WorkspaceCreateFailsClosedThroughCanonicalEnvelopeWhenGeneralIsUnavailable()
    {
        await using var app = await HttpTenantIsolationTestApp.CreateAsync(workspaceInitializationAvailable: false);
        var data = app.Data;
        var before = await app.GetWorkspaceCreateCountsAsync(data.TenantA.Id, data.TenantA.Slug);

        using (var capability = await app.SendAsync(
                   data.TenantAOwner,
                   data.TenantA.Slug,
                   "/api/workspaces/capabilities"))
        using (var document = JsonDocument.Parse(await capability.Content.ReadAsStringAsync()))
        {
            Assert.Equal(HttpStatusCode.OK, capability.StatusCode);
            Assert.False(document.RootElement.GetProperty("data").GetProperty("canCreate").GetBoolean());
        }

        using (var failure = await SendWorkspaceCreateAsync(
                   app,
                   data.TenantAOwner,
                   data.TenantA.Slug,
                   "wpc01-general-unavailable",
                   "Must not persist"))
        using (var document = JsonDocument.Parse(await failure.Content.ReadAsStringAsync()))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, failure.StatusCode);
            var root = document.RootElement;
            Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("requestId").GetString()));
            Assert.Equal("DependencyUnavailable", root.GetProperty("error").GetProperty("code").GetString());
            Assert.Equal(JsonValueKind.Null, root.GetProperty("error").GetProperty("target").ValueKind);
            Assert.Equal(0, root.GetProperty("error").GetProperty("details").GetArrayLength());
            Assert.False(root.GetProperty("error").GetProperty("redactionApplied").GetBoolean());
            AssertCompleteErrorEnvelope(root, 503, "DependencyUnavailable", null);
        }

        Assert.Equal(before, await app.GetWorkspaceCreateCountsAsync(data.TenantA.Id, data.TenantA.Slug));
        Assert.Equal(0, await app.CountWorkspacesAsync(data.TenantA.Id, data.TenantA.Slug, "Must not persist"));
    }

    [Fact]
    [Trait("Scope", "WPC01")]
    public async Task WorkspacePreControllerFailuresUseCompleteCanonicalEnvelopes()
    {
        await using var app = await HttpTenantIsolationTestApp.CreateAsync();
        var data = app.Data;

        using (var unauthenticatedRequest = new HttpRequestMessage(HttpMethod.Get, "/api/workspaces/capabilities"))
        {
            unauthenticatedRequest.Headers.TryAddWithoutValidation("X-Tenant-Slug", data.TenantA.Slug);
            using var response = await app.Client.SendAsync(unauthenticatedRequest);
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            AssertCompleteErrorEnvelope(document.RootElement, 401, "AuthenticationRequired", null);
        }

        using (var malformedBody = new StringContent("{", Encoding.UTF8, "application/json"))
        using (var response = await app.SendAsync(
                   data.TenantAOwner,
                   data.TenantA.Slug,
                   "/api/workspaces",
                   HttpMethod.Post,
                   malformedBody))
        using (var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync()))
        {
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            AssertCompleteErrorEnvelope(document.RootElement, 400, "MalformedJson", "body");
        }

        using (var invalidFieldTypeBody = new StringContent("""{"name":123}""", Encoding.UTF8, "application/json"))
        using (var response = await app.SendAsync(
                   data.TenantAOwner,
                   data.TenantA.Slug,
                   "/api/workspaces",
                   HttpMethod.Post,
                   invalidFieldTypeBody))
        using (var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync()))
        {
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            AssertCompleteErrorEnvelope(document.RootElement, 400, "ValidationFailed", "body");
        }

        using (var invalidRootTypeBody = new StringContent("123", Encoding.UTF8, "application/json"))
        using (var response = await app.SendAsync(
                   data.TenantAOwner,
                   data.TenantA.Slug,
                   "/api/workspaces",
                   HttpMethod.Post,
                   invalidRootTypeBody))
        using (var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync()))
        {
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            AssertCompleteErrorEnvelope(document.RootElement, 400, "ValidationFailed", "body");
        }

        using (var unsupportedBody = new StringContent("name=unsupported", Encoding.UTF8, "text/plain"))
        using (var response = await app.SendAsync(
                   data.TenantAOwner,
                   data.TenantA.Slug,
                   "/api/workspaces",
                   HttpMethod.Post,
                   unsupportedBody))
        using (var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync()))
        {
            Assert.Equal(HttpStatusCode.UnsupportedMediaType, response.StatusCode);
            AssertCompleteErrorEnvelope(
                document.RootElement,
                415,
                "UnsupportedMediaType",
                "header.Content-Type");
        }
    }

    [Fact]
    [Trait("Scope", "WPC01")]
    public async Task WorkspaceCreateCsrfFailureUsesCompleteCanonicalEnvelope()
    {
        await using var app = await HttpTenantIsolationTestApp.CreateAsync(enableCsrfProtection: true);
        var data = app.Data;

        using var response = await SendWorkspaceCreateAsync(
            app,
            data.TenantAOwner,
            data.TenantA.Slug,
            "wpc01-csrf-rejected",
            "CSRF rejected");
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        AssertCompleteErrorEnvelope(document.RootElement, 403, "CsrfRejected", null);
    }

    [Theory]
    [InlineData(ProjectStatus.Planning, ProjectStatus.Review)]
    [InlineData(ProjectStatus.Active, ProjectStatus.Planning)]
    [InlineData(ProjectStatus.Completed, ProjectStatus.Review)]
    [InlineData(ProjectStatus.Suspended, ProjectStatus.Planning)]
    [Trait("Scope", "WPC01")]
    public async Task InvalidProjectLifecycleTransitionsUseCanonicalHttp409Envelope(
        ProjectStatus previousStatus,
        ProjectStatus nextStatus)
    {
        await using var app = await HttpTenantIsolationTestApp.CreateAsync();
        var data = app.Data;
        var graph = await app.AddPlanningProjectGraphAsync(
            data.TenantA.Id,
            data.TenantA.Slug,
            data.WorkspaceA.Id,
            data.GroupA.Id,
            data.TenantAOwner.Id,
            data.TenantAAdmin.Id,
            [],
            previousStatus);

        using var response = await app.SendAsync(
            data.TenantAOwner,
            data.TenantA.Slug,
            $"/api/projects/{graph.Project.Id:D}",
            HttpMethod.Patch,
            JsonContent($$"""
                {"title":"Must not persist","description":"Must not persist","status":{{(int)nextStatus}},"startDate":"2026-02-01","endDate":"2026-11-30"}
                """));
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        AssertCompleteErrorEnvelope(
            document.RootElement,
            StatusCodes.Status409Conflict,
            "InvalidStateTransition",
            "body.status");
        var lifecycle = await app.GetProjectLifecycleAsync(
            data.TenantA.Id,
            data.TenantA.Slug,
            graph.Project.Id);
        Assert.Equal(previousStatus, lifecycle.Status);
        Assert.Null(lifecycle.DeletedAt);
    }

    [Fact]
    [Trait("Scope", "Issue367")]
    public async Task SearchModelBindingFailuresUseFixedNonReflectiveEnvelope()
    {
        await using var app = await HttpTenantIsolationTestApp.CreateAsync();
        var data = app.Data;
        var invalidRequests = new[]
        {
            ("/api/search?type=Message&authorUserId=invalid-author-secret-marker", "invalid-author-secret-marker"),
            ("/api/search?type=Message&messageRead=invalid-read-secret-marker", "invalid-read-secret-marker"),
            ("/api/search?type=Message&toDateExclusive=invalid-date-secret-marker", "invalid-date-secret-marker"),
            ("/api/search?Q=search%00invalid-query-secret-marker", "invalid-query-secret-marker"),
            ("/api/search/message-authors?Q=author%00invalid-query-secret-marker", "invalid-query-secret-marker"),
            ("/api/search/message-authors?selectedUserId=invalid-selected-secret-marker", "invalid-selected-secret-marker")
        };

        foreach (var (path, marker) in invalidRequests)
        {
            using var response = await app.SendAsync(data.TenantAOwner, data.TenantA.Slug, path);
            var body = await response.Content.ReadAsStringAsync();
            using var document = JsonDocument.Parse(body);

            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.DoesNotContain(marker, body, StringComparison.Ordinal);
            AssertCompleteErrorEnvelope(
                document.RootElement,
                StatusCodes.Status400BadRequest,
                "SearchRequestInvalid",
                "query");
        }
    }

    [Fact]
    [Trait("Scope", "WPC01")]
    public async Task PlanningProjectAndSubresourcesAreNotDisclosedBeyondProjectMembership()
    {
        await using var app = await HttpTenantIsolationTestApp.CreateAsync();
        var evidence = SecurityArchitectureHttpControlRecorder.Create(typeof(HttpTenantIsolationTests),
            "KESTREL_CURRENT_CONTROLLERS_INMEMORY_SYNTHETIC_AUTH");
        var data = app.Data;
        var graph = await app.AddPlanningProjectGraphAsync(
            data.TenantA.Id,
            data.TenantA.Slug,
            data.WorkspaceA.Id,
            data.GroupA.Id,
            data.TenantAOwner.Id,
            data.TenantAAdmin.Id,
            [data.TenantAMember.Id, data.TenantAAdmin.Id, data.PlatformAdmin.Id]);

        await AssertDraftGraphHiddenAsync(app, data, graph, ProjectStatus.Planning, evidence);

        using (var suspend = await app.SendAsync(
                   data.TenantAOwner,
                   data.TenantA.Slug,
                   $"/api/projects/{graph.Project.Id:D}",
                   HttpMethod.Patch,
                   JsonContent("""{"status":4}""")))
        {
            Assert.Equal(HttpStatusCode.OK, suspend.StatusCode);
        }
        await AssertDraftGraphHiddenAsync(app, data, graph, ProjectStatus.Suspended, evidence);

        using (var archive = await app.SendAsync(
                   data.TenantAOwner,
                   data.TenantA.Slug,
                   $"/api/projects/{graph.Project.Id:D}/archive",
                   HttpMethod.Post))
        {
            Assert.Equal(HttpStatusCode.OK, archive.StatusCode);
        }
        using (var archivedList = await app.SendAsync(
                   data.TenantAAdmin,
                   data.TenantA.Slug,
                   "/api/projects?archived=true"))
        {
            Assert.DoesNotContain(graph.Project.Name, await archivedList.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }
        using (var deniedRestore = await app.SendAsync(
                   data.TenantAAdmin,
                   data.TenantA.Slug,
                   $"/api/projects/{graph.Project.Id:D}/restore",
                   HttpMethod.Post))
        {
            Assert.Equal(HttpStatusCode.BadRequest, deniedRestore.StatusCode);
        }
        using (var ownerRestore = await app.SendAsync(
                   data.TenantAOwner,
                   data.TenantA.Slug,
                   $"/api/projects/{graph.Project.Id:D}/restore",
                   HttpMethod.Post))
        using (var restoreDocument = JsonDocument.Parse(await ownerRestore.Content.ReadAsStringAsync()))
        {
            Assert.Equal(HttpStatusCode.Conflict, ownerRestore.StatusCode);
            AssertCompleteErrorEnvelope(
                restoreDocument.RootElement,
                409,
                "InvalidStateTransition",
                "project");
        }

        var lifecycle = await app.GetProjectLifecycleAsync(
            data.TenantA.Id,
            data.TenantA.Slug,
            graph.Project.Id);
        Assert.Equal(ProjectStatus.Archived, lifecycle.Status);
        Assert.Null(lifecycle.DeletedAt);
        await evidence.SaveAsync();
    }

    private static async Task AssertDraftGraphHiddenAsync(
        HttpTenantIsolationTestApp app,
        TenantIsolationTestData data,
        PlanningProjectGraph graph,
        ProjectStatus expectedStatus,
        SecurityArchitectureHttpControlRecorder evidence)
    {
        var lifecycle = await app.GetProjectLifecycleAsync(data.TenantA.Id, data.TenantA.Slug, graph.Project.Id);
        Assert.Equal(expectedStatus, lifecycle.Status);
        var phase = expectedStatus switch
        {
            ProjectStatus.Planning => "PLANNING",
            ProjectStatus.Suspended => "SUSPENDED",
            _ => throw new InvalidOperationException("Unclassified finite Project read phase.")
        };
        using (var detail = await app.SendAsync(data.TenantAOwner, data.TenantA.Slug, $"/api/projects/{graph.Project.Id:D}"))
        {
            Assert.Equal(HttpStatusCode.OK, detail.StatusCode);
            using var document = JsonDocument.Parse(await detail.Content.ReadAsStringAsync());
            Assert.Equal(graph.Project.Id, document.RootElement.GetProperty("id").GetGuid());
            Assert.Equal(graph.Project.Name, document.RootElement.GetProperty("title").GetString());
            evidence.Observe(detail, "/api/projects/{projectId}", "AUTHORIZED_SAME_SCOPE", HttpStatusCode.OK,
                responseAssertion: "FINITE_PROJECT_OWNER_DETAIL_HAS_EXACT_ID_AND_TITLE", assertionCase: phase + "_OWNER_PROJECT_DETAIL");
        }
        Assert.Contains(graph.Project.Id, await SearchIdsAsync(app, data.TenantAOwner, data.TenantA.Slug,
            "Project", graph.Project.Id, data.WorkspaceA.Id, graph, phase, "OWNER", evidence));
        Assert.Contains(graph.Task.Id, await SearchIdsAsync(app, data.TenantAOwner, data.TenantA.Slug,
            "Task", graph.Project.Id, data.WorkspaceA.Id, graph, phase, "OWNER", evidence));
        Assert.Contains(graph.Artifact.Id, await SearchIdsAsync(app, data.TenantAOwner, data.TenantA.Slug,
            "Artifact", graph.Project.Id, data.WorkspaceA.Id, graph, phase, "OWNER", evidence));
        Assert.Contains(graph.ActivityLog.Id, await SearchIdsAsync(app, data.TenantAOwner, data.TenantA.Slug,
            "ActivityLog", graph.Project.Id, data.WorkspaceA.Id, graph, phase, "OWNER", evidence));
        Assert.Contains(graph.Comment.Id, await SearchIdsAsync(app, data.TenantAOwner, data.TenantA.Slug,
            "Comment", graph.Project.Id, data.WorkspaceA.Id, graph, phase, "OWNER", evidence));
        Assert.Contains(graph.Message.Id, await SearchIdsAsync(app, data.TenantAOwner, data.TenantA.Slug,
            "Message", graph.Project.Id, data.WorkspaceA.Id, graph, phase, "OWNER", evidence));
        using (var conversationList = await app.SendAsync(data.TenantAOwner, data.TenantA.Slug, "/api/conversations"))
        {
            Assert.Equal(HttpStatusCode.OK, conversationList.StatusCode);
            var body = await conversationList.Content.ReadAsStringAsync();
            Assert.Contains(graph.Conversation.Title!, body, StringComparison.Ordinal);
            Assert.Contains(graph.Message.Body, body, StringComparison.Ordinal);
            using var document = JsonDocument.Parse(body);
            var rows = document.RootElement.GetProperty("items").EnumerateArray().ToArray();
            Assert.InRange(rows.Length, 1, 50);
            var row = Assert.Single(rows, item => item.GetProperty("id").GetGuid() == graph.Conversation.Id);
            Assert.Equal(graph.Message.Id, row.GetProperty("lastMessage").GetProperty("id").GetGuid());
            evidence.Observe(conversationList, "/api/conversations", "AUTHORIZED_SAME_SCOPE", HttpStatusCode.OK,
                responseAssertion: "FINITE_PROJECT_OWNER_INBOX_HAS_EXACT_CONVERSATION_AND_MESSAGE",
                assertionCase: phase + "_OWNER_CONVERSATION_LIST");
        }
        using (var messages = await app.SendAsync(data.TenantAOwner, data.TenantA.Slug,
                   $"/api/conversations/{graph.Conversation.Id:D}/messages"))
        {
            Assert.Equal(HttpStatusCode.OK, messages.StatusCode);
            using var document = JsonDocument.Parse(await messages.Content.ReadAsStringAsync());
            var row = Assert.Single(document.RootElement.GetProperty("items").EnumerateArray());
            Assert.Equal(graph.Message.Id, row.GetProperty("id").GetGuid());
            Assert.Equal(graph.Message.Body, row.GetProperty("body").GetString());
            evidence.Observe(messages, "/api/conversations/{conversationId}/messages", "AUTHORIZED_SAME_SCOPE", HttpStatusCode.OK,
                responseAssertion: "FINITE_PROJECT_OWNER_MESSAGE_PAGE_HAS_EXACT_CURRENT_MESSAGE_AND_BODY",
                assertionCase: phase + "_OWNER_MESSAGES");
        }

        foreach (var (deniedActor, actorCase) in new[]
                 { (data.TenantAMember, "MEMBER"), (data.TenantAAdmin, "TENANT_ADMIN"), (data.PlatformAdmin, "PLATFORM_ADMIN") })
        {
            using var detail = await app.SendAsync(
                deniedActor,
                data.TenantA.Slug,
                $"/api/projects/{graph.Project.Id:D}");
            var detailBody = await detail.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.NotFound, detail.StatusCode);
            Assert.DoesNotContain(graph.Project.Name, detailBody, StringComparison.Ordinal);
            using (var detailDocument = JsonDocument.Parse(detailBody))
            {
                AssertCompleteErrorEnvelope(detailDocument.RootElement, 404, "NotFound", null, expectedRedactionApplied: true);
            }
            evidence.Observe(detail, "/api/projects/{projectId}", "SAME_TENANT_RESOURCE", HttpStatusCode.NotFound, "NotFound",
                "FINITE_PROJECT_NOT_FOUND_REDACTS_EXACT_TARGET_METADATA", phase + "_" + actorCase + "_PROJECT_DETAIL");

            Assert.DoesNotContain(
                graph.Project.Id,
                await SearchIdsAsync(app, deniedActor, data.TenantA.Slug, "Project", graph.Project.Id, data.WorkspaceA.Id, graph, phase, actorCase, evidence));
            Assert.DoesNotContain(
                graph.Task.Id,
                await SearchIdsAsync(app, deniedActor, data.TenantA.Slug, "Task", graph.Project.Id, data.WorkspaceA.Id, graph, phase, actorCase, evidence));
            Assert.DoesNotContain(
                graph.Artifact.Id,
                await SearchIdsAsync(app, deniedActor, data.TenantA.Slug, "Artifact", graph.Project.Id, data.WorkspaceA.Id, graph, phase, actorCase, evidence));
            Assert.DoesNotContain(
                graph.ActivityLog.Id,
                await SearchIdsAsync(app, deniedActor, data.TenantA.Slug, "ActivityLog", graph.Project.Id, data.WorkspaceA.Id, graph, phase, actorCase, evidence));
            Assert.DoesNotContain(
                graph.Comment.Id,
                await SearchIdsAsync(app, deniedActor, data.TenantA.Slug, "Comment", graph.Project.Id, data.WorkspaceA.Id, graph, phase, actorCase, evidence));

            using (var conversationList = await app.SendAsync(
                       deniedActor,
                       data.TenantA.Slug,
                       "/api/conversations"))
            {
                var body = await conversationList.Content.ReadAsStringAsync();
                Assert.Equal(HttpStatusCode.OK, conversationList.StatusCode);
                Assert.DoesNotContain(graph.Conversation.Title!, body, StringComparison.Ordinal);
                Assert.DoesNotContain(graph.Message.Body, body, StringComparison.Ordinal);
                using var document = JsonDocument.Parse(body);
                var rows = document.RootElement.GetProperty("items").EnumerateArray().ToArray();
                Assert.InRange(rows.Length, 0, 50);
                Assert.DoesNotContain(rows, row => row.GetProperty("id").GetGuid() == graph.Conversation.Id);
                evidence.Observe(conversationList, "/api/conversations", "SAME_TENANT_RESOURCE", HttpStatusCode.OK,
                    responseAssertion: "FINITE_PROJECT_INBOX_EXCLUDES_EXACT_CONVERSATION_AND_PROTECTED_GRAPH_TEXT",
                    assertionCase: phase + "_" + actorCase + "_CONVERSATION_LIST");
            }
            var beforeMessages = await app.GetPrivateMessagingSnapshotAsync(data.TenantA.Id, data.TenantA.Slug, "ConversationAccessDenied");
            using (var messages = await app.SendAsync(
                       deniedActor,
                       data.TenantA.Slug,
                       $"/api/conversations/{graph.Conversation.Id:D}/messages"))
            {
                var body = await messages.Content.ReadAsStringAsync();
                Assert.Equal(HttpStatusCode.BadRequest, messages.StatusCode);
                Assert.DoesNotContain(graph.Message.Body, body, StringComparison.Ordinal);
                using var document = JsonDocument.Parse(body);
                Assert.Single(document.RootElement.EnumerateObject());
                Assert.Equal("Conversation not found.", document.RootElement.GetProperty("error").GetString());
                await AssertPrivateMessagingUnchangedAsync(app, data, "ConversationAccessDenied", beforeMessages);
                evidence.Observe(messages, "/api/conversations/{conversationId}/messages", "SAME_TENANT_RESOURCE", HttpStatusCode.BadRequest,
                    responseAssertion: "FINITE_PROJECT_MESSAGES_HIDDEN_WITH_UNCHANGED_PRIVATE_STATE_AND_EXPECTED_DENIAL_AUDIT",
                    assertionCase: phase + "_" + actorCase + "_MESSAGES");
            }
            Assert.DoesNotContain(
                graph.Message.Id,
                await SearchIdsAsync(app, deniedActor, data.TenantA.Slug, "Message", graph.Project.Id, data.WorkspaceA.Id, graph, phase, actorCase, evidence));

            using var createChannel = await app.SendAsync(
                deniedActor,
                data.TenantA.Slug,
                "/api/conversations",
                HttpMethod.Post,
                JsonContent($$"""
                    {"type":"ProjectChannel","workspaceId":"{{data.WorkspaceA.Id:D}}","projectId":"{{graph.Project.Id:D}}","title":"unauthorized draft channel","memberUserIds":[]}
                    """));
            Assert.Equal(HttpStatusCode.BadRequest, createChannel.StatusCode);
        }

        using (var myTasks = await app.SendAsync(
                   data.TenantAAdmin,
                   data.TenantA.Slug,
                   $"/api/me/tasks?scope=CurrentWorkspace&workspaceId={data.WorkspaceA.Id:D}&projectId={graph.Project.Id:D}&view=Assigned"))
        {
            var body = await myTasks.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.NotFound, myTasks.StatusCode);
            Assert.DoesNotContain(graph.Task.Title, body, StringComparison.Ordinal);
        }

    }

    private static async Task<IReadOnlySet<Guid>> SearchIdsAsync(
        HttpTenantIsolationTestApp app,
        User actor,
        string tenantSlug,
        string type,
        Guid projectId,
        Guid workspaceId,
        PlanningProjectGraph graph,
        string phase,
        string actorCase,
        SecurityArchitectureHttpControlRecorder evidence)
    {
        var scope = type is "Comment" or "Message"
            ? $"workspaceId={workspaceId:D}"
            : $"projectId={projectId:D}";
        using var response = await app.SendAsync(
            actor,
            tenantSlug,
            $"/api/search?type={type}&{scope}&pageSize=50");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(body);
        var rows = document.RootElement.GetProperty("items").EnumerateArray().ToArray();
        Assert.InRange(rows.Length, 0, 50);
        var ids = rows.Select(item => item.GetProperty("id").GetGuid()).ToHashSet();
        var expectedId = type switch
        {
            "Project" => graph.Project.Id, "Task" => graph.Task.Id, "Artifact" => graph.Artifact.Id,
            "ActivityLog" => graph.ActivityLog.Id, "Comment" => graph.Comment.Id, "Message" => graph.Message.Id,
            _ => throw new InvalidOperationException("Unclassified finite Search entity.")
        };
        var authorized = actorCase == "OWNER";
        Assert.Equal(authorized, actor.Id == graph.Project.OwnerUserId);
        if (authorized)
        {
            Assert.Contains(expectedId, ids);
        }
        else
        {
            Assert.DoesNotContain(expectedId, ids);
            foreach (var text in new[] { graph.Project.Name, graph.Task.Title, graph.Artifact.Name, graph.ActivityLog.Body,
                         graph.Comment.Body, graph.Conversation.Title!, graph.Message.Body })
            {
                Assert.DoesNotContain(text, body, StringComparison.Ordinal);
            }
        }
        evidence.Observe(response, "/api/search", authorized ? "AUTHORIZED_SAME_SCOPE" : "SAME_TENANT_RESOURCE", HttpStatusCode.OK,
            responseAssertion: authorized ? "FINITE_PROJECT_OWNER_SEARCH_HAS_EXACT_TARGET_ID_IN_BOUNDED_PAGE" :
                "FINITE_PROJECT_SEARCH_EXCLUDES_EXACT_TARGET_ID_AND_PROTECTED_GRAPH_TEXT",
            assertionCase: phase + "_" + actorCase + "_SEARCH_" + type.ToUpperInvariant());
        return ids;
    }

    private static void AssertCompleteErrorEnvelope(
        JsonElement root,
        int expectedStatus,
        string expectedCode,
        string? expectedTarget,
        bool expectedRedactionApplied = false)
    {
        Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("requestId").GetString()));
        Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("traceId").GetString()));
        Assert.Equal(expectedStatus, root.GetProperty("status").GetInt32());
        var error = root.GetProperty("error");
        Assert.Equal(expectedCode, error.GetProperty("code").GetString());
        Assert.False(string.IsNullOrWhiteSpace(error.GetProperty("message").GetString()));
        if (expectedTarget is null)
            Assert.Equal(JsonValueKind.Null, error.GetProperty("target").ValueKind);
        else
            Assert.Equal(expectedTarget, error.GetProperty("target").GetString());
        Assert.Equal(0, error.GetProperty("details").GetArrayLength());
        Assert.Equal(expectedRedactionApplied, error.GetProperty("redactionApplied").GetBoolean());
    }

    [Fact]
    [Trait("Scope", "Issue409")]
    public async Task AuthenticatedHttpRequestsStayTenantScopedAcrossCoreWorkflows()
    {
        var controls = SecurityArchitectureHttpControlRecorder.Create(GetType(), "KESTREL_CURRENT_CONTROLLERS_INMEMORY_SYNTHETIC_AUTH");
        await using var app = await HttpTenantIsolationTestApp.CreateAsync();
        var data = app.Data;

        await AssertOkContainsOnlyAsync(app, data.CrossTenantUser, data.TenantA.Slug, "/api/tenants/current", data.TenantA.Slug, data.TenantB.Slug);
        await AssertWorkspaceProjectionUnavailableOnNonPostgreSqlAsync(
            app,
            data.CrossTenantUser,
            data.TenantA.Slug,
            "WorkspaceA",
            "WorkspaceB");
        await AssertCoreReadAsync(app, "Workspace", data.WorkspaceA.Id, "AUTHORIZED_SAME_SCOPE");
        await AssertCoreReadAsync(app, "Workspace", data.WorkspaceB.Id, "CROSS_TENANT");

        await AssertCoreReadAsync(app, "WorkspaceGroups", data.WorkspaceA.Id, "AUTHORIZED_SAME_SCOPE");
        await AssertCoreReadAsync(app, "WorkspaceGroups", data.WorkspaceB.Id, "CROSS_TENANT");
        using (var compatibility = await app.SendAsync(data.PlatformAdmin, data.TenantA.Slug,
                   $"/api/workspaces/{data.WorkspaceA.Id:D}/groups"))
        using (var document = JsonDocument.Parse(await compatibility.Content.ReadAsStringAsync()))
        {
            Assert.Equal(HttpStatusCode.OK, compatibility.StatusCode);
            Assert.Equal(data.GroupA.Id, Assert.Single(document.RootElement.EnumerateArray()).GetProperty("id").GetGuid());
            Assert.DoesNotContain(data.WorkspaceA.Members, member => member.UserId == data.PlatformAdmin.Id);
        }
        await AssertCoreReadAsync(app, "Group", data.GroupA.Id, "AUTHORIZED_SAME_SCOPE");
        await AssertCoreReadAsync(app, "Group", data.GroupB.Id, "CROSS_TENANT");

        await AssertOkContainsOnlyAsync(app, data.CrossTenantUser, data.TenantA.Slug, "/api/projects?archived=false", "ProjectA", "ProjectB");
        using (var filteredProjects = await app.SendAsync(
                   data.CrossTenantUser,
                   data.TenantA.Slug,
                   $"/api/projects?workspaceId={data.WorkspaceA.Id:D}"))
        using (var document = JsonDocument.Parse(await filteredProjects.Content.ReadAsStringAsync()))
        {
            Assert.Equal(HttpStatusCode.OK, filteredProjects.StatusCode);
            var project = Assert.Single(document.RootElement.GetProperty("items").EnumerateArray());
            Assert.Equal(data.ProjectA.Id, project.GetProperty("id").GetGuid());
            Assert.False(project.GetProperty("uiPermissions").GetProperty("canActivate").GetBoolean());
        }
        using (var crossWorkspaceFilter = await app.SendAsync(
                   data.CrossTenantUser,
                   data.TenantA.Slug,
                   $"/api/projects?workspaceId={data.WorkspaceB.Id:D}"))
        using (var document = JsonDocument.Parse(await crossWorkspaceFilter.Content.ReadAsStringAsync()))
        {
            Assert.Equal(HttpStatusCode.OK, crossWorkspaceFilter.StatusCode);
            Assert.Empty(document.RootElement.GetProperty("items").EnumerateArray());
        }
        await AssertCoreReadAsync(app, "Project", data.ProjectA.Id, "AUTHORIZED_SAME_SCOPE");
        await AssertCoreReadAsync(app, "Project", data.ProjectB.Id, "CROSS_TENANT");

        await AssertOkContainsOnlyAsync(app, data.CrossTenantUser, data.TenantA.Slug, $"/api/projects/{data.ProjectA.Id}/tasks", "TaskA", "TaskB");
        await AssertOkContainsOnlyAsync(app, data.CrossTenantUser, data.TenantA.Slug, $"/api/tasks/{data.TaskA.Id}", "TaskA", "TaskB");
        // Task commands use the canonical safe-not-found envelope so guessed cross-tenant IDs
        // do not reveal a resource outside the active tenant.
        await AssertStatusAsync(app, data.CrossTenantUser, data.TenantA.Slug, $"/api/tasks/{data.TaskB.Id}", HttpStatusCode.NotFound);

        await AssertOkContainsOnlyAsync(app, data.CrossTenantUser, data.TenantA.Slug, "/api/conversations", "ConversationA", "ConversationB");
        await AssertCoreReadAsync(app, "Conversation", data.ConversationA.Id, "AUTHORIZED_SAME_SCOPE");
        await AssertCoreReadAsync(app, "Conversation", data.ConversationB.Id, "CROSS_TENANT");

        using (var fileMetadata = await app.SendAsync(data.CrossTenantUser, data.TenantA.Slug, $"/api/files/{data.FileA.Id}"))
        {
            var fileBody = await fileMetadata.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.OK, fileMetadata.StatusCode);
            Assert.Contains("[redacted:file]", fileBody, StringComparison.Ordinal);
            Assert.DoesNotContain(data.FileA.OriginalFileName, fileBody, StringComparison.Ordinal);
            Assert.DoesNotContain(data.FileB.OriginalFileName, fileBody, StringComparison.Ordinal);
        }
        await AssertStatusAsync(app, data.CrossTenantUser, data.TenantA.Slug, $"/api/files/{data.FileA.Id}/download", HttpStatusCode.OK);
        await AssertBadRequestAsync(app, data.CrossTenantUser, data.TenantA.Slug, $"/api/files/{data.FileB.Id}");
        await AssertBadRequestAsync(app, data.CrossTenantUser, data.TenantA.Slug, $"/api/files/{data.FileB.Id}/download");
        await app.SetWorkspaceMembershipStatusAsync(data.TenantA.Id, data.TenantA.Slug, data.WorkspaceA.Id,
            data.CrossTenantUser.Id, MembershipStatus.Suspended);
        foreach (var (kind, id) in new[] { ("Workspace", data.WorkspaceA.Id), ("WorkspaceGroups", data.WorkspaceA.Id),
                     ("Group", data.GroupA.Id), ("Project", data.ProjectA.Id) })
        {
            await AssertCoreReadAsync(app, kind, id, "CURRENT_WORKSPACE_MEMBERSHIP_REVOKED");
        }
        await app.SetWorkspaceMembershipStatusAsync(data.TenantA.Id, data.TenantA.Slug, data.WorkspaceA.Id,
            data.CrossTenantUser.Id, MembershipStatus.Active);
        foreach (var (kind, id) in new[] { ("Workspace", data.WorkspaceA.Id), ("WorkspaceGroups", data.WorkspaceA.Id),
                     ("Group", data.GroupA.Id), ("Project", data.ProjectA.Id) })
        {
            await AssertCoreReadAsync(app, kind, id, "AUTHORIZED_RESTORED_SCOPE");
        }
        await app.UpdateConversationMemberAsync(data.TenantA.Id, data.TenantA.Slug, data.ConversationA.Id,
            data.CrossTenantUser.Id, member => member.CanRead = false);
        await AssertCoreReadAsync(app, "Conversation", data.ConversationA.Id, "CURRENT_CONVERSATION_AUTHORITY_REVOKED");
        await app.UpdateConversationMemberAsync(data.TenantA.Id, data.TenantA.Slug, data.ConversationA.Id,
            data.CrossTenantUser.Id, member => member.CanRead = true);
        await AssertCoreReadAsync(app, "Conversation", data.ConversationA.Id, "AUTHORIZED_RESTORED_SCOPE");
        await controls.SaveAsync();

        async Task AssertCoreReadAsync(HttpTenantIsolationTestApp currentApp, string kind, Guid id, string control)
        {
            var (route, path, allowedName, deniedName) = kind switch
            {
                "Workspace" => ("/api/workspaces/{workspaceId}", $"/api/workspaces/{id:D}", "WorkspaceA", "WorkspaceB"),
                "WorkspaceGroups" => ("/api/workspaces/{workspaceId}/groups", $"/api/workspaces/{id:D}/groups", "GroupA", "GroupB"),
                "Group" => ("/api/groups/{groupId}", $"/api/groups/{id:D}", "GroupA", "GroupB"),
                "Project" => ("/api/projects/{projectId}", $"/api/projects/{id:D}", "ProjectA", "ProjectB"),
                "Conversation" => ("/api/conversations/{conversationId}", $"/api/conversations/{id:D}", "ConversationA", "ConversationB"),
                _ => throw new InvalidOperationException("Unclassified core read fixture.")
            };
            var positive = control is "AUTHORIZED_SAME_SCOPE" or "AUTHORIZED_RESTORED_SCOPE";
            var before = kind == "Conversation" && !positive
                ? await currentApp.GetPrivateMessagingSnapshotAsync(data.TenantA.Id, data.TenantA.Slug, "ConversationAccessDenied")
                : ((string StateDigest, int SavedCount, int DenialAudits)?)null;
            using var response = await currentApp.SendAsync(data.CrossTenantUser, data.TenantA.Slug, path);
            var body = await response.Content.ReadAsStringAsync();
            using var document = JsonDocument.Parse(body);
            if (positive)
            {
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                Assert.Contains(allowedName, body, StringComparison.Ordinal);
                Assert.DoesNotContain(deniedName, body, StringComparison.Ordinal);
                var item = kind == "WorkspaceGroups" ? Assert.Single(document.RootElement.EnumerateArray()) : document.RootElement;
                Assert.Equal(kind == "WorkspaceGroups" ? data.GroupA.Id : id, item.GetProperty("id").GetGuid());
                controls.Observe(response, route, control, HttpStatusCode.OK,
                    responseAssertion: "CURRENT_SCOPED_CORE_ID_AND_NAME_WITHOUT_FOREIGN_NAME");
                return;
            }
            Assert.DoesNotContain(allowedName, body, StringComparison.Ordinal);
            Assert.DoesNotContain(deniedName, body, StringComparison.Ordinal);
            Assert.DoesNotContain(data.MessageA.Body, body, StringComparison.Ordinal);
            Assert.DoesNotContain(data.MessageB.Body, body, StringComparison.Ordinal);
            Assert.DoesNotContain(data.TenantAMember.Email, body, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(data.TenantBMember.Email, body, StringComparison.OrdinalIgnoreCase);
            if (kind is "Workspace" or "Project")
            {
                Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
                AssertCompleteErrorEnvelope(document.RootElement, 404, "NotFound", null, expectedRedactionApplied: true);
                controls.Observe(response, route, control, HttpStatusCode.NotFound, "NotFound",
                    "CORE_NOT_FOUND_ENVELOPE_WITHOUT_RESOURCE_NAME_BODY_OR_EMAIL");
            }
            else
            {
                await AssertPrivateMessagingErrorAsync(response, kind switch
                {
                    "Group" => "Group not found.", "WorkspaceGroups" => "Workspace not found.", _ => "Conversation not found."
                });
                if (before.HasValue)
                {
                    await AssertPrivateMessagingUnchangedAsync(currentApp, data, "ConversationAccessDenied", before.Value);
                }
                controls.Observe(response, route, control, HttpStatusCode.BadRequest,
                    responseAssertion: kind == "Conversation"
                        ? "CORE_CONVERSATION_HIDDEN_UNCHANGED_PRIVATE_STATE_WITH_EXPECTED_DENIAL_AUDIT"
                        : "CORE_HIDDEN_ERROR_WITHOUT_RESOURCE_NAME_BODY_OR_EMAIL");
            }
        }
    }

    [Fact]
    public async Task TaskListHttpContractUsesCanonicalStringStateAndBooleanArtifactSignal()
    {
        await using var app = await HttpTenantIsolationTestApp.CreateAsync();
        var data = app.Data;
        var artifactName = $"private-artifact-{Guid.NewGuid():N}";
        await app.BlockTaskAndAddArtifactAsync(
            data.TenantA.Id,
            data.TenantA.Slug,
            data.TaskA.Id,
            data.TenantAOwner.Id,
            artifactName);

        using var response = await app.SendAsync(
            data.CrossTenantUser,
            data.TenantA.Slug,
            $"/api/projects/{data.ProjectA.Id}/tasks");
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.DoesNotContain(artifactName, body, StringComparison.Ordinal);
        using var document = JsonDocument.Parse(body);
        var task = Assert.Single(
            document.RootElement.GetProperty("items").EnumerateArray(),
            item => item.GetProperty("id").GetGuid() == data.TaskA.Id);
        Assert.Equal(JsonValueKind.String, task.GetProperty("stageCategory").ValueKind);
        Assert.Contains(
            task.GetProperty("stageCategory").GetString(),
            new[] { "Backlog", "Todo", "InProgress", "Review", "Done", "Cancelled" });
        Assert.Contains(
            task.GetProperty("workflowStageId").ValueKind,
            new[] { JsonValueKind.Null, JsonValueKind.String });
        Assert.False(string.IsNullOrWhiteSpace(task.GetProperty("workflowStageName").GetString()));
        Assert.True(task.GetProperty("isBlocked").GetBoolean());
        Assert.True(task.GetProperty("hasArtifact").GetBoolean());
        Assert.Equal(JsonValueKind.String, task.GetProperty("createdAt").ValueKind);
        Assert.Equal(JsonValueKind.String, task.GetProperty("updatedAt").ValueKind);
    }

    [Fact]
    public async Task FileMetadataAndDeniedResponsesDoNotExposeStorageIdentifiers()
    {
        var controls = SecurityArchitectureHttpControlRecorder.Create(GetType(), "KESTREL_CURRENT_CONTROLLERS_INMEMORY_SYNTHETIC_AUTH");
        const string metadataRoute = "/api/files/{fileObjectId}";
        const string downloadRoute = "/api/files/{fileObjectId}/download";
        await using var app = await HttpTenantIsolationTestApp.CreateAsync();
        var data = app.Data;

        var allowedMetadata = await app.SendAsync(data.CrossTenantUser, data.TenantA.Slug, $"/api/files/{data.FileA.Id}");
        var allowedBody = await allowedMetadata.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, allowedMetadata.StatusCode);
        Assert.Contains("[redacted:file]", allowedBody, StringComparison.Ordinal);
        Assert.DoesNotContain(data.FileA.OriginalFileName, allowedBody, StringComparison.Ordinal);
        Assert.DoesNotContain("storageKey", allowedBody, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("storedFileName", allowedBody, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(data.FileA.StorageKey, allowedBody, StringComparison.Ordinal);
        controls.Observe(allowedMetadata, metadataRoute, "AUTHORIZED_SAME_SCOPE", HttpStatusCode.OK,
            responseAssertion: "REDACTED_FILE_METADATA_WITHOUT_NAME_OR_STORAGE_IDENTIFIERS");

        using (var allowedDownload = await app.SendAsync(data.CrossTenantUser, data.TenantA.Slug,
                   $"/api/files/{data.FileA.Id:D}/download"))
        {
            Assert.Equal(HttpStatusCode.OK, allowedDownload.StatusCode);
            Assert.Equal("test file"u8.ToArray(), await allowedDownload.Content.ReadAsByteArrayAsync());
            Assert.Contains("no-store", allowedDownload.Headers.CacheControl?.ToString(), StringComparison.OrdinalIgnoreCase);
            Assert.Contains(allowedDownload.Headers.Pragma, value => string.Equals(value.Name, "no-cache", StringComparison.OrdinalIgnoreCase));
            controls.Observe(allowedDownload, downloadRoute, "AUTHORIZED_SAME_SCOPE", HttpStatusCode.OK,
                responseAssertion: "SYNTHETIC_STORAGE_FILE_BYTES_WITH_PRIVATE_CACHE_HEADERS");
        }

        var deniedMetadata = await app.SendAsync(data.CrossTenantUser, data.TenantA.Slug, $"/api/files/{data.FileB.Id}");
        var deniedMetadataBody = await deniedMetadata.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.BadRequest, deniedMetadata.StatusCode);
        Assert.DoesNotContain(data.FileB.OriginalFileName, deniedMetadataBody, StringComparison.Ordinal);
        Assert.DoesNotContain(data.FileB.StorageKey, deniedMetadataBody, StringComparison.Ordinal);
        using (var error = JsonDocument.Parse(deniedMetadataBody))
            AssertCompleteErrorEnvelope(error.RootElement, 400, "FileMetadataFailed", null, expectedRedactionApplied: true);
        controls.Observe(deniedMetadata, metadataRoute, "CROSS_TENANT", HttpStatusCode.BadRequest,
            "FileMetadataFailed", "FOREIGN_FILE_HIDDEN_WITHOUT_NAME_OR_STORAGE_IDENTIFIERS");

        var deniedDownload = await app.SendAsync(data.CrossTenantUser, data.TenantA.Slug, $"/api/files/{data.FileB.Id}/download");
        var deniedDownloadBody = await deniedDownload.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.BadRequest, deniedDownload.StatusCode);
        Assert.DoesNotContain(data.FileB.OriginalFileName, deniedDownloadBody, StringComparison.Ordinal);
        Assert.DoesNotContain(data.FileB.StorageKey, deniedDownloadBody, StringComparison.Ordinal);
        using (var error = JsonDocument.Parse(deniedDownloadBody))
            AssertCompleteErrorEnvelope(error.RootElement, 400, "FileDownloadFailed", null, expectedRedactionApplied: true);
        controls.Observe(deniedDownload, downloadRoute, "CROSS_TENANT", HttpStatusCode.BadRequest,
            "FileDownloadFailed", "FOREIGN_FILE_HIDDEN_WITHOUT_NAME_OR_STORAGE_IDENTIFIERS");
        await controls.SaveAsync();
    }

    [Fact]
    public async Task AttachmentDetailRedactsConfidentialMetadataForAnAuthorizedReader()
    {
        await using var app = await HttpTenantIsolationTestApp.CreateAsync();
        var data = app.Data;
        var attachment = await app.GetAttachmentForFileAsync(data.TenantA, data.FileA.Id);
        Assert.NotEqual(data.CrossTenantUser.Id, attachment.UploadedByUserId);

        using var response = await app.SendAsync(data.CrossTenantUser, data.TenantA.Slug, $"/api/attachments/{attachment.Id:D}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var detail = await response.Content.ReadFromJsonAsync<AttachmentResponse>();
        Assert.NotNull(detail);
        Assert.Equal(attachment.Id, detail.Id);
        Assert.Equal(data.FileA.Id, detail.FileObjectId);
        Assert.Equal(attachment.OwnerId, detail.OwnerId);
        Assert.Equal(data.FileA.SizeBytes, detail.FileSize);
        Assert.Equal("[redacted:file]", detail.OriginalFileName);
        Assert.Null(detail.UploadedByUserId);

        using var denied = await app.SendAsync(data.CrossTenantUser, data.TenantB.Slug, $"/api/attachments/{attachment.Id:D}");
        Assert.Equal(HttpStatusCode.BadRequest, denied.StatusCode);
        using var error = JsonDocument.Parse(await denied.Content.ReadAsStringAsync());
        Assert.Equal("Attachment not found.", error.RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task FileDownloadResponsesUsePrivateCacheHeaders()
    {
        await using var app = await HttpTenantIsolationTestApp.CreateAsync();
        var data = app.Data;

        var response = await app.SendAsync(data.CrossTenantUser, data.TenantA.Slug, $"/api/files/{data.FileA.Id}/download");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("no-store", response.Headers.CacheControl?.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.Contains(response.Headers.Pragma, value => string.Equals(value.Name, "no-cache", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FileDownloadRechecksPersistedWorkspaceMembershipWithoutStorageOrDisclosure(bool useDownloadGrant)
    {
        using var logs = new CapturingRequestLoggerProvider();
        await using var app = await HttpTenantIsolationTestApp.CreateAsync(loggerProvider: logs);
        var data = app.Data;
        Guid grantId;
        string token;
        using (var issued = await app.SendAsync(data.TenantBMember, data.TenantB.Slug,
                   $"/api/files/{data.FileB.Id:D}/download-grants", HttpMethod.Post,
                   System.Net.Http.Json.JsonContent.Create(new { purpose = "runtime-regression" })))
        {
            Assert.Equal(HttpStatusCode.OK, issued.StatusCode);
            using var document = JsonDocument.Parse(await issued.Content.ReadAsStringAsync());
            grantId = document.RootElement.GetProperty("fileDownloadGrantId").GetGuid();
            token = document.RootElement.GetProperty("token").GetString()!;
            Assert.False(string.IsNullOrWhiteSpace(token));
        }

        Task<HttpResponseMessage> DownloadAsync(Guid targetId) => useDownloadGrant
            ? app.SendAsync(data.TenantBMember, data.TenantB.Slug,
                $"/api/file-download-grants/{targetId:D}/download", HttpMethod.Post,
                System.Net.Http.Json.JsonContent.Create(new { token }))
            : app.SendAsync(data.TenantBMember, data.TenantB.Slug, $"/api/files/{targetId:D}/download");
        var downloadTarget = useDownloadGrant ? grantId : data.FileB.Id;
        using (var positive = await DownloadAsync(downloadTarget))
        {
            Assert.Equal(HttpStatusCode.OK, positive.StatusCode);
            Assert.Equal("test file"u8.ToArray(), await positive.Content.ReadAsByteArrayAsync());
            Assert.Contains("no-store", positive.Headers.CacheControl?.ToString(), StringComparison.OrdinalIgnoreCase);
            Assert.Contains(positive.Headers.Pragma, value => string.Equals(value.Name, "no-cache", StringComparison.OrdinalIgnoreCase));
            Assert.Equal("0", Assert.Single(positive.Content.Headers.GetValues("Expires")));
        }
        Assert.Equal(1, app.FileStorageOpenReadCount);

        var originalFiles = await app.GetFileMutationDigestAsync(data.TenantB.Id, data.TenantB.Slug);
        var foreignFiles = await app.GetFileMutationDigestAsync(data.TenantA.Id, data.TenantA.Slug);
        await app.SetWorkspaceMembershipStatusAsync(data.TenantB.Id, data.TenantB.Slug,
            data.WorkspaceB.Id, data.TenantBMember.Id, MembershipStatus.Suspended);

        using (var denied = await DownloadAsync(downloadTarget))
        using (var missing = await DownloadAsync(Guid.NewGuid()))
        {
            Assert.Equal(HttpStatusCode.BadRequest, denied.StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
            Assert.Equal("application/json", denied.Content.Headers.ContentType?.MediaType);
            Assert.Null(denied.Content.Headers.ContentDisposition);
            var body = await denied.Content.ReadAsStringAsync();
            using var deniedDocument = JsonDocument.Parse(body);
            using var missingDocument = JsonDocument.Parse(await missing.Content.ReadAsStringAsync());
            AssertCompleteErrorEnvelope(deniedDocument.RootElement, 400, "FileDownloadFailed", null, expectedRedactionApplied: true);
            Assert.Equal(missingDocument.RootElement.GetProperty("error").GetRawText(),
                deniedDocument.RootElement.GetProperty("error").GetRawText());
            foreach (var protectedValue in new[] { token, data.FileB.StorageKey, data.FileB.OriginalFileName, "test file" })
                Assert.DoesNotContain(protectedValue, body, StringComparison.Ordinal);
        }

        using (var metadata = await app.SendAsync(data.TenantBMember, data.TenantB.Slug, $"/api/files/{data.FileB.Id:D}"))
        {
            Assert.Equal(HttpStatusCode.BadRequest, metadata.StatusCode);
            using var document = JsonDocument.Parse(await metadata.Content.ReadAsStringAsync());
            AssertCompleteErrorEnvelope(document.RootElement, 400, "FileMetadataFailed", null, expectedRedactionApplied: true);
        }
        Assert.Equal(1, app.FileStorageOpenReadCount);
        Assert.Equal(originalFiles, await app.GetFileMutationDigestAsync(data.TenantB.Id, data.TenantB.Slug));
        Assert.Equal(foreignFiles, await app.GetFileMutationDigestAsync(data.TenantA.Id, data.TenantA.Slug));

        var audit = await app.ListAuditLogsAsync(data.TenantB.Id, data.TenantB.Slug);
        Assert.Contains(audit, row => row.Action == (useDownloadGrant ? "file_download.grant_use_denied" : "file_download.grant_issue_denied"));
        Assert.Contains(audit, row => row.Action == "file_download.reauthorization_failed" &&
            row.MetadataJson?.Contains("current_authorization_failed", StringComparison.Ordinal) == true);
        var security = await app.ListSecurityEventsAsync(data.TenantB.Id, data.TenantB.Slug);
        Assert.Contains(security, row => row.EventType == SecurityEventType.AccessDenied && row.UserId == data.TenantBMember.Id);
        Assert.NotEmpty(logs.Entries);
        var diagnostics = JsonSerializer.Serialize(new
        {
            audit,
            security,
            logs = logs.Entries.Select(row => row.Message)
        });
        foreach (var protectedValue in new[] { token, data.FileB.StorageKey, data.FileB.OriginalFileName, "test file" })
            Assert.DoesNotContain(protectedValue, diagnostics, StringComparison.Ordinal);
        Assert.DoesNotContain(logs.Entries, row => row.Level >= LogLevel.Error || row.Exception is not null);

        await app.SetWorkspaceMembershipStatusAsync(data.TenantB.Id, data.TenantB.Slug,
            data.WorkspaceB.Id, data.TenantBMember.Id, MembershipStatus.Active);
        using var restored = await DownloadAsync(downloadTarget);
        Assert.Equal(HttpStatusCode.OK, restored.StatusCode);
        Assert.Equal("test file"u8.ToArray(), await restored.Content.ReadAsByteArrayAsync());
        Assert.Equal(2, app.FileStorageOpenReadCount);
    }

    [Fact]
    public async Task UploadSanitizesOriginalFileNameAndDoesNotReturnStorageIdentifiers()
    {
        await using var app = await HttpTenantIsolationTestApp.CreateAsync();
        var data = app.Data;

        using var content = new MultipartFormDataContent();
        content.Add(new StringContent(nameof(AttachmentOwnerType.TaskItem)), "OwnerType");
        content.Add(new StringContent(data.TaskB.Id.ToString("D")), "OwnerId");
        var file = new ByteArrayContent("hello"u8.ToArray());
        file.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/plain");
        content.Add(file, "File", @"..\secret.txt");

        var response = await app.SendAsync(data.TenantBMember, data.TenantB.Slug, "/api/files", HttpMethod.Post, content);
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("[redacted:file]", body, StringComparison.Ordinal);
        Assert.DoesNotContain("secret.txt", body, StringComparison.Ordinal);
        Assert.DoesNotContain("..", body, StringComparison.Ordinal);
        Assert.DoesNotContain("storageKey", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("storedFileName", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain($"tenants/{data.TenantB.Id:D}", body, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Scope", "Issue345")]
    public async Task WorkspaceFileDeleteCapabilityAndDirectMutationRemainOwnerScoped()
    {
        var controls = SecurityArchitectureHttpControlRecorder.Create(GetType(), "KESTREL_CURRENT_CONTROLLERS_INMEMORY_SYNTHETIC_AUTH");
        const string route = "/api/files/{fileObjectId}";
        await using var app = await HttpTenantIsolationTestApp.CreateAsync();
        var data = app.Data;
        var privateName = $"owner-only-{Guid.NewGuid():N}.txt";
        Guid fileObjectId;

        using (var upload = new MultipartFormDataContent())
        {
            upload.Add(new StringContent(nameof(AttachmentOwnerType.Workspace)), "OwnerType");
            upload.Add(new StringContent(data.WorkspaceB.Id.ToString("D")), "OwnerId");
            var file = new ByteArrayContent("file"u8.ToArray());
            file.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/plain");
            upload.Add(file, "File", privateName);
            using var response = await app.SendAsync(
                data.TenantBOwner,
                data.TenantB.Slug,
                "/api/files",
                HttpMethod.Post,
                upload);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            fileObjectId = document.RootElement.GetProperty("fileObjectId").GetGuid();
        }

        using (var ownerList = await app.SendAsync(
                   data.TenantBOwner,
                   data.TenantB.Slug,
                   $"/api/files?workspaceId={data.WorkspaceB.Id:D}&page=1&pageSize=20"))
        using (var document = JsonDocument.Parse(await ownerList.Content.ReadAsStringAsync()))
        {
            Assert.Equal(HttpStatusCode.OK, ownerList.StatusCode);
            var item = Assert.Single(
                document.RootElement.GetProperty("items").EnumerateArray(),
                candidate => candidate.GetProperty("fileObjectId").GetGuid() == fileObjectId);
            Assert.True(item.GetProperty("canDelete").GetBoolean());
            Assert.Equal("[redacted:file]", item.GetProperty("originalFileName").GetString());
            Assert.DoesNotContain(privateName, document.RootElement.GetRawText(), StringComparison.Ordinal);
        }

        // New direct Workspace uploads are intentionally Private. This
        // deletion-capability regression needs a visible shared file, so make
        // the owner-authorized policy transition explicit rather than relying
        // on the old implicit Workspace default.
        using (var shareWithWorkspace = await app.SendAsync(
                   data.TenantBOwner,
                   data.TenantB.Slug,
                   $"/api/files/{fileObjectId:D}/sharing",
                   HttpMethod.Put,
                   System.Net.Http.Json.JsonContent.Create(new { shareWithWorkspace = true, expectedSharingVersion = 1 })))
        using (var document = JsonDocument.Parse(await shareWithWorkspace.Content.ReadAsStringAsync()))
        {
            Assert.Equal(HttpStatusCode.OK, shareWithWorkspace.StatusCode);
            Assert.Equal("Workspace", document.RootElement.GetProperty("accessState").GetString());
            Assert.Equal(2, document.RootElement.GetProperty("sharingVersion").GetInt64());
        }

        using (var otherContributorList = await app.SendAsync(
                   data.CrossTenantUser,
                   data.TenantB.Slug,
                   $"/api/files?workspaceId={data.WorkspaceB.Id:D}&page=1&pageSize=20"))
        using (var document = JsonDocument.Parse(await otherContributorList.Content.ReadAsStringAsync()))
        {
            Assert.Equal(HttpStatusCode.OK, otherContributorList.StatusCode);
            var item = Assert.Single(
                document.RootElement.GetProperty("items").EnumerateArray(),
                candidate => candidate.GetProperty("fileObjectId").GetGuid() == fileObjectId);
            Assert.False(item.GetProperty("canDelete").GetBoolean());
            Assert.Equal("[redacted:file]", item.GetProperty("originalFileName").GetString());
            Assert.DoesNotContain(privateName, document.RootElement.GetRawText(), StringComparison.Ordinal);
        }

        var beforeMutation = await app.GetFileMutationDigestAsync(data.TenantB.Id, data.TenantB.Slug);
        var beforeForeignMutation = await app.GetFileMutationDigestAsync(data.TenantA.Id, data.TenantA.Slug);
        var beforeAuditIds = (await app.ListAuditLogsAsync(data.TenantB.Id, data.TenantB.Slug)).Select(row => row.Id).Order().ToArray();
        var beforeOutboxIds = (await app.ListOutboxEventsAsync(data.TenantB.Id, data.TenantB.Slug)).Select(row => row.Id).Order().ToArray();
        async Task AssertNoDeniedFileMutationAsync(HttpTenantIsolationTestApp currentApp)
        {
            Assert.Equal(beforeMutation, await currentApp.GetFileMutationDigestAsync(data.TenantB.Id, data.TenantB.Slug));
            Assert.Equal(beforeForeignMutation, await currentApp.GetFileMutationDigestAsync(data.TenantA.Id, data.TenantA.Slug));
            Assert.Equal(beforeAuditIds, (await currentApp.ListAuditLogsAsync(data.TenantB.Id, data.TenantB.Slug)).Select(row => row.Id).Order());
            Assert.Equal(beforeOutboxIds, (await currentApp.ListOutboxEventsAsync(data.TenantB.Id, data.TenantB.Slug)).Select(row => row.Id).Order());
        }

        using (var denied = await app.SendAsync(
                   data.CrossTenantUser,
                   data.TenantB.Slug,
                   $"/api/files/{fileObjectId:D}",
                   HttpMethod.Delete))
        {
            var body = await denied.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.BadRequest, denied.StatusCode);
            Assert.DoesNotContain(privateName, body, StringComparison.Ordinal);
            using var error = JsonDocument.Parse(body);
            AssertCompleteErrorEnvelope(error.RootElement, 400, "FileOperationFailed", null, expectedRedactionApplied: true);
            await AssertNoDeniedFileMutationAsync(app);
            controls.Observe(denied, route, "SAME_TENANT_RESOURCE", HttpStatusCode.BadRequest,
                "FileOperationFailed", "UNCHANGED_FILE_ATTACHMENTS_AUDIT_OUTBOX_AFTER_DENIED_DELETE");
        }

        using (var crossWorkspace = await app.SendAsync(
                   data.TenantBOwner,
                   data.TenantB.Slug,
                   $"/api/files/{data.FileA.Id:D}",
                   HttpMethod.Delete))
        {
            var body = await crossWorkspace.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.BadRequest, crossWorkspace.StatusCode);
            Assert.DoesNotContain(data.FileA.OriginalFileName, body, StringComparison.Ordinal);
            Assert.DoesNotContain(data.FileA.StorageKey, body, StringComparison.Ordinal);
            using var error = JsonDocument.Parse(body);
            AssertCompleteErrorEnvelope(error.RootElement, 400, "FileOperationFailed", null, expectedRedactionApplied: true);
            await AssertNoDeniedFileMutationAsync(app);
            controls.Observe(crossWorkspace, route, "CROSS_TENANT", HttpStatusCode.BadRequest,
                "FileOperationFailed", "UNCHANGED_FILE_ATTACHMENTS_AUDIT_OUTBOX_AFTER_DENIED_DELETE");
        }

        using (var stillAvailable = await app.SendAsync(
                   data.TenantBOwner,
                   data.TenantB.Slug,
                   $"/api/files/{fileObjectId:D}"))
        {
            Assert.Equal(HttpStatusCode.OK, stillAvailable.StatusCode);
        }

        using (var deleted = await app.SendAsync(
                   data.TenantBOwner,
                   data.TenantB.Slug,
                   $"/api/files/{fileObjectId:D}",
                   HttpMethod.Delete))
        {
            Assert.Equal(HttpStatusCode.OK, deleted.StatusCode);
            await app.AssertFileDeletedAsync(data.TenantB.Id, data.TenantB.Slug, fileObjectId, data.TenantBOwner.Id);
            Assert.NotEqual(beforeMutation, await app.GetFileMutationDigestAsync(data.TenantB.Id, data.TenantB.Slug));
            Assert.Contains(await app.ListAuditLogsAsync(data.TenantB.Id, data.TenantB.Slug),
                row => row.Action == "FileDeleted" && row.EntityId == fileObjectId && row.ActorUserId == data.TenantBOwner.Id);
            controls.Observe(deleted, route, "AUTHORIZED_SAME_SCOPE", HttpStatusCode.OK,
                responseAssertion: "OWNER_FILE_SOFT_DELETE_PERSISTED_WITH_DELETION_AUDIT");
        }

        using (var deletedRead = await app.SendAsync(
                   data.TenantBOwner,
                   data.TenantB.Slug,
                   $"/api/files/{fileObjectId:D}"))
        {
            Assert.Equal(HttpStatusCode.BadRequest, deletedRead.StatusCode);
        }
        await controls.SaveAsync();
    }

    [Fact]
    [Trait("Scope", "Issue348")]
    public async Task FileSearchSelectionSnapshotIsActorBoundConsumedOnceAndReauthorizesBatchDeletion()
    {
        await using var app = await HttpTenantIsolationTestApp.CreateAsync();
        var data = app.Data;
        Guid fileObjectId;

        using (var upload = new MultipartFormDataContent())
        {
            upload.Add(new StringContent(nameof(AttachmentOwnerType.Workspace)), "OwnerType");
            upload.Add(new StringContent(data.WorkspaceB.Id.ToString("D")), "OwnerId");
            var file = new ByteArrayContent("batch-selection"u8.ToArray());
            file.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/plain");
            upload.Add(file, "File", "batch-selection.txt");

            using var response = await app.SendAsync(
                data.TenantBOwner,
                data.TenantB.Slug,
                "/api/files",
                HttpMethod.Post,
                upload);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            fileObjectId = document.RootElement.GetProperty("fileObjectId").GetGuid();
        }

        Guid selectionSnapshotId;
        using (var capture = await app.SendAsync(
                   data.TenantBOwner,
                   data.TenantB.Slug,
                   $"/api/files/selection-snapshots?workspaceId={data.WorkspaceB.Id:D}&onlyMyUploads=true",
                   HttpMethod.Post))
        {
            Assert.Equal(HttpStatusCode.OK, capture.StatusCode);
            using var document = JsonDocument.Parse(await capture.Content.ReadAsStringAsync());
            Assert.Equal("Captured", document.RootElement.GetProperty("outcome").GetString());
            Assert.Equal(1, document.RootElement.GetProperty("selectedCount").GetInt32());
            selectionSnapshotId = document.RootElement.GetProperty("selectionSnapshotId").GetGuid();
        }

        using (var deleted = await app.SendAsync(
                   data.TenantBOwner,
                   data.TenantB.Slug,
                   $"/api/files/selection-snapshots/{selectionSnapshotId:D}/delete",
                   HttpMethod.Post))
        {
            Assert.Equal(HttpStatusCode.OK, deleted.StatusCode);
            using var document = JsonDocument.Parse(await deleted.Content.ReadAsStringAsync());
            Assert.Equal(1, document.RootElement.GetProperty("attemptedCount").GetInt32());
            Assert.Equal(1, document.RootElement.GetProperty("succeededCount").GetInt32());
            Assert.Equal(0, document.RootElement.GetProperty("failedCount").GetInt32());
        }

        using (var secondAttempt = await app.SendAsync(
                   data.TenantBOwner,
                   data.TenantB.Slug,
                   $"/api/files/selection-snapshots/{selectionSnapshotId:D}/delete",
                   HttpMethod.Post))
        {
            Assert.Equal(HttpStatusCode.BadRequest, secondAttempt.StatusCode);
        }

        using var deletedRead = await app.SendAsync(
            data.TenantBOwner,
            data.TenantB.Slug,
            $"/api/files/{fileObjectId:D}");
        Assert.Equal(HttpStatusCode.BadRequest, deletedRead.StatusCode);
    }

    [Fact]
    [Trait("Scope", "Issue360")]
    public async Task PrivateWorkspaceSharingReauthorizesApiReadsAndDoesNotLeakProtectedSharingMetadata()
    {
        var controls = SecurityArchitectureHttpControlRecorder.Create(GetType(), "KESTREL_CURRENT_CONTROLLERS_INMEMORY_SYNTHETIC_AUTH");
        const string route = "/api/files/{fileObjectId}/sharing";
        await using var app = await HttpTenantIsolationTestApp.CreateAsync();
        var data = app.Data;
        var privateName = $"sharing-private-{Guid.NewGuid():N}.txt";
        Guid fileObjectId;
        Guid grantId;

        using (var upload = new MultipartFormDataContent())
        {
            upload.Add(new StringContent(nameof(AttachmentOwnerType.Workspace)), "OwnerType");
            upload.Add(new StringContent(data.WorkspaceB.Id.ToString("D")), "OwnerId");
            var file = new ByteArrayContent("sharing boundary"u8.ToArray());
            file.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/plain");
            upload.Add(file, "File", privateName);
            using var response = await app.SendAsync(
                data.TenantBOwner,
                data.TenantB.Slug,
                "/api/files",
                HttpMethod.Post,
                upload);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            fileObjectId = document.RootElement.GetProperty("fileObjectId").GetGuid();
        }

        using (var list = await app.SendAsync(
                   data.TenantBMember,
                   data.TenantB.Slug,
                   $"/api/files?workspaceId={data.WorkspaceB.Id:D}&page=1&pageSize=20"))
        using (var document = JsonDocument.Parse(await list.Content.ReadAsStringAsync()))
        {
            Assert.Equal(HttpStatusCode.OK, list.StatusCode);
            Assert.DoesNotContain(
                document.RootElement.GetProperty("items").EnumerateArray(),
                item => item.GetProperty("fileObjectId").GetGuid() == fileObjectId);
            Assert.DoesNotContain(privateName, document.RootElement.GetRawText(), StringComparison.Ordinal);
        }

        using (var deniedRead = await app.SendAsync(
                   data.TenantBMember,
                   data.TenantB.Slug,
                   $"/api/files/{fileObjectId:D}/sharing"))
        {
            var body = await deniedRead.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.BadRequest, deniedRead.StatusCode);
            Assert.DoesNotContain(privateName, body, StringComparison.Ordinal);
            Assert.DoesNotContain("externalRecipientCount", body, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("recipients", body, StringComparison.OrdinalIgnoreCase);
            using var error = JsonDocument.Parse(body);
            AssertCompleteErrorEnvelope(error.RootElement, 400, "FILE_NOT_FOUND", null, expectedRedactionApplied: true);
            controls.Observe(deniedRead, route, "SAME_TENANT_RESOURCE", HttpStatusCode.BadRequest,
                "FILE_NOT_FOUND", "PRIVATE_SHARING_HIDDEN_WITHOUT_RECIPIENT_OR_EXTERNAL_COUNT");
        }

        using (var deniedMutation = await app.SendAsync(
                   data.TenantBMember,
                   data.TenantB.Slug,
                   $"/api/files/{fileObjectId:D}/sharing",
                   HttpMethod.Put,
                   System.Net.Http.Json.JsonContent.Create(new { shareWithWorkspace = true, expectedSharingVersion = 1 })))
        {
            var body = await deniedMutation.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.BadRequest, deniedMutation.StatusCode);
            Assert.DoesNotContain(privateName, body, StringComparison.Ordinal);
            Assert.DoesNotContain("recipients", body, StringComparison.OrdinalIgnoreCase);
        }

        using (var ownerProjection = await app.SendAsync(
                   data.TenantBOwner,
                   data.TenantB.Slug,
                   $"/api/files/{fileObjectId:D}/sharing"))
        using (var document = JsonDocument.Parse(await ownerProjection.Content.ReadAsStringAsync()))
        {
            Assert.Equal(HttpStatusCode.OK, ownerProjection.StatusCode);
            Assert.Equal("Private", document.RootElement.GetProperty("accessState").GetString());
            Assert.True(document.RootElement.GetProperty("canManageSharing").GetBoolean());
            Assert.True(document.RootElement.GetProperty("canInspectSharing").GetBoolean());
        }

        using (var grant = await app.SendAsync(
                   data.TenantBOwner,
                   data.TenantB.Slug,
                   $"/api/files/{fileObjectId:D}/sharing/recipients",
                   HttpMethod.Post,
                   System.Net.Http.Json.JsonContent.Create(new { recipientUserId = data.TenantBMember.Id, expectedSharingVersion = 1 })))
        using (var document = JsonDocument.Parse(await grant.Content.ReadAsStringAsync()))
        {
            Assert.Equal(HttpStatusCode.OK, grant.StatusCode);
            Assert.Equal("Private", document.RootElement.GetProperty("accessState").GetString());
            Assert.Equal(2, document.RootElement.GetProperty("sharingVersion").GetInt64());
            grantId = Assert.Single(document.RootElement.GetProperty("recipients").EnumerateArray())
                .GetProperty("grantId").GetGuid();
        }

        using (var grantedList = await app.SendAsync(
                   data.TenantBMember,
                   data.TenantB.Slug,
                   $"/api/files?workspaceId={data.WorkspaceB.Id:D}&page=1&pageSize=20"))
        using (var document = JsonDocument.Parse(await grantedList.Content.ReadAsStringAsync()))
        {
            Assert.Equal(HttpStatusCode.OK, grantedList.StatusCode);
            var item = Assert.Single(
                document.RootElement.GetProperty("items").EnumerateArray(),
                value => value.GetProperty("fileObjectId").GetGuid() == fileObjectId);
            Assert.Equal("Private", item.GetProperty("accessState").GetString());
            Assert.False(item.GetProperty("canManageSharing").GetBoolean());
            Assert.True(
                !item.TryGetProperty("externalRecipientCount", out var count) ||
                count.ValueKind == JsonValueKind.Null);
        }

        using (var readerProjection = await app.SendAsync(
                   data.TenantBMember,
                   data.TenantB.Slug,
                   $"/api/files/{fileObjectId:D}/sharing"))
        using (var document = JsonDocument.Parse(await readerProjection.Content.ReadAsStringAsync()))
        {
            Assert.Equal(HttpStatusCode.OK, readerProjection.StatusCode);
            Assert.Equal("Private", document.RootElement.GetProperty("accessState").GetString());
            Assert.False(document.RootElement.GetProperty("canManageSharing").GetBoolean());
            Assert.False(document.RootElement.GetProperty("canInspectSharing").GetBoolean());
            Assert.Empty(document.RootElement.GetProperty("recipients").EnumerateArray());
            Assert.Empty(document.RootElement.GetProperty("availableRecipients").EnumerateArray());
            Assert.True(
                !document.RootElement.TryGetProperty("externalRecipientCount", out var count) ||
                count.ValueKind == JsonValueKind.Null);
            controls.Observe(readerProjection, route, "AUTHORIZED_SAME_SCOPE", HttpStatusCode.OK,
                responseAssertion: "GRANTED_PRIVATE_READER_WITHOUT_MANAGEMENT_OR_RECIPIENT_METADATA");
        }

        using (var revoke = await app.SendAsync(
                   data.TenantBOwner,
                   data.TenantB.Slug,
                   $"/api/files/{fileObjectId:D}/sharing/recipients/{grantId:D}?expectedSharingVersion=2",
                   HttpMethod.Delete))
        using (var document = JsonDocument.Parse(await revoke.Content.ReadAsStringAsync()))
        {
            Assert.Equal(HttpStatusCode.OK, revoke.StatusCode);
            Assert.Equal("Private", document.RootElement.GetProperty("accessState").GetString());
            Assert.Equal(3, document.RootElement.GetProperty("sharingVersion").GetInt64());
        }

        using var postRevokeRead = await app.SendAsync(
            data.TenantBMember,
            data.TenantB.Slug,
            $"/api/files/{fileObjectId:D}/sharing");
        var postRevokeBody = await postRevokeRead.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.BadRequest, postRevokeRead.StatusCode);
        Assert.DoesNotContain(privateName, postRevokeBody, StringComparison.Ordinal);
        Assert.DoesNotContain("recipients", postRevokeBody, StringComparison.OrdinalIgnoreCase);
        using (var error = JsonDocument.Parse(postRevokeBody))
            AssertCompleteErrorEnvelope(error.RootElement, 400, "FILE_NOT_FOUND", null, expectedRedactionApplied: true);
        Assert.DoesNotContain("externalRecipientCount", postRevokeBody, StringComparison.OrdinalIgnoreCase);
        controls.Observe(postRevokeRead, route, "CURRENT_FILE_SHARING_GRANT_REVOKED", HttpStatusCode.BadRequest,
            "FILE_NOT_FOUND", "REVOKED_RECIPIENT_CANNOT_READ_PRIVATE_SHARING_METADATA");
        await controls.SaveAsync();
    }

    [Fact]
    public async Task AuthenticatedHttpNotificationsStayUserAndTenantScoped()
    {
        var controls = SecurityArchitectureHttpControlRecorder.Create(GetType(), "KESTREL_CURRENT_CONTROLLERS_INMEMORY_SYNTHETIC_AUTH");
        const string route = "/api/notifications/{notificationId}/read";
        await using var app = await HttpTenantIsolationTestApp.CreateAsync();
        var data = app.Data;

        await AssertOkContainsOnlyAsync(app, data.TenantAMember, data.TenantA.Slug, "/api/notifications?page=1&pageSize=20", "TenantA notification", "TenantB notification");
        await AssertOkContainsOnlyAsync(app, data.TenantBMember, data.TenantB.Slug, "/api/notifications?page=1&pageSize=20", "TenantB notification", "TenantA notification");
        var before = await app.GetNotificationStateAsync(data.TenantB.Id, data.TenantB.Slug, data.NotificationB.Id);
        Assert.False(before.IsRead);
        Assert.Null(before.ReadAt);
        using (var read = await app.SendAsync(data.TenantBMember, data.TenantB.Slug,
                   $"/api/notifications/{data.NotificationB.Id:D}/read", HttpMethod.Patch))
        using (var document = JsonDocument.Parse(await read.Content.ReadAsStringAsync()))
        {
            Assert.Equal(HttpStatusCode.OK, read.StatusCode);
            Assert.Single(document.RootElement.EnumerateObject());
            Assert.Equal("OK", document.RootElement.GetProperty("status").GetString());
            var after = await app.GetNotificationStateAsync(data.TenantB.Id, data.TenantB.Slug, data.NotificationB.Id);
            Assert.True(after.IsRead);
            Assert.NotNull(after.ReadAt);
            Assert.True(after.StateVersion > before.StateVersion);
            Assert.Equal(after.StateVersion, after.UserStateVersion);
            controls.Observe(read, route, "AUTHORIZED_SAME_SCOPE", HttpStatusCode.OK,
                responseAssertion: "CURRENT_SYSTEM_NOTIFICATION_RECIPIENT_READ_PERSISTS_TIMESTAMP_AND_STATE_VERSION");
        }
        await AssertRecipientDeniedAsync(app, data.TenantAMember, data.TenantA.Slug, "CROSS_TENANT");
        await AssertRecipientDeniedAsync(app, data.TenantBOwner, data.TenantB.Slug, "SAME_TENANT_RESOURCE");
        await controls.SaveAsync();

        async Task AssertRecipientDeniedAsync(HttpTenantIsolationTestApp currentApp, User actor, string tenantSlug, string control)
        {
            var snapshot = await currentApp.GetPrivateNotificationSnapshotAsync(data.TenantB.Id, data.TenantB.Slug);
            using var denied = await currentApp.SendAsync(actor, tenantSlug,
                $"/api/notifications/{data.NotificationB.Id:D}/read", HttpMethod.Patch);
            var body = await denied.Content.ReadAsStringAsync();
            using var document = JsonDocument.Parse(body);
            Assert.Equal(HttpStatusCode.BadRequest, denied.StatusCode);
            AssertCompleteErrorEnvelope(document.RootElement, 400, "NotificationUpdateFailed", null, expectedRedactionApplied: true);
            foreach (var protectedText in new[] { "TenantA notification", "TenantB notification", data.TenantAMember.Email,
                         data.TenantBMember.Email, data.TenantBOwner.Email })
            {
                Assert.DoesNotContain(protectedText, body, StringComparison.OrdinalIgnoreCase);
            }
            Assert.DoesNotContain(data.NotificationB.Id.ToString("D"), body, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(snapshot, await currentApp.GetPrivateNotificationSnapshotAsync(data.TenantB.Id, data.TenantB.Slug));
            controls.Observe(denied, route, control, HttpStatusCode.BadRequest, "NotificationUpdateFailed",
                "FOREIGN_NOTIFICATION_RECIPIENT_HIDDEN_WITH_UNCHANGED_NOTIFICATIONS_USER_STATE_AUDIT_AND_OUTBOX");
        }
    }

    [Fact]
    [Trait("Scope", "TaskV1PR07A")]
    public async Task TaskNotificationPreferencesUseCanonicalRoutesAndAcceptExactQuarterHours()
    {
        await using var app = await HttpTenantIsolationTestApp.CreateAsync();
        var data = app.Data;
        var path = $"/api/me/workspaces/{data.WorkspaceA.Id:D}/task-notification-preferences";

        var routes = app.GetHttpRoutes();
        Assert.Contains("GET api/me/workspaces/{workspaceId:guid}/task-notification-preferences", routes);
        Assert.Contains("PATCH api/me/workspaces/{workspaceId:guid}/task-notification-preferences", routes);

        using (var initial = await app.SendAsync(data.TenantAMember, data.TenantA.Slug, path))
        using (var document = JsonDocument.Parse(await initial.Content.ReadAsStringAsync()))
        {
            Assert.Equal(HttpStatusCode.OK, initial.StatusCode);
            Assert.Equal("\"1\"", initial.Headers.ETag?.Tag);
            Assert.Equal(JsonValueKind.Null, document.RootElement.GetProperty("deadlineDigestLocalTime").ValueKind);
            Assert.Equal("08:00", document.RootElement.GetProperty("effectiveDeadlineDigestLocalTime").GetString());
            Assert.Equal("UTC", document.RootElement.GetProperty("workspaceTimeZoneId").GetString());
            Assert.Equal(1L, document.RootElement.GetProperty("version").GetInt64());
        }

        var expectedVersion = 1L;
        foreach (var localTime in new[] { "00:00", "00:15", "23:45" })
        {
            using var content = JsonContent($$"""{"deadlineDigestLocalTime":"{{localTime}}","expectedVersion":{{expectedVersion}}}""");
            using var response = await app.SendAsync(data.TenantAMember, data.TenantA.Slug, path, HttpMethod.Patch, content);
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

            expectedVersion++;
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal($"\"{expectedVersion}\"", response.Headers.ETag?.Tag);
            Assert.Equal(localTime, document.RootElement.GetProperty("deadlineDigestLocalTime").GetString());
            Assert.Equal(localTime, document.RootElement.GetProperty("effectiveDeadlineDigestLocalTime").GetString());
            Assert.Equal(expectedVersion, document.RootElement.GetProperty("version").GetInt64());
        }

        using (var inherit = JsonContent($$"""{"deadlineDigestLocalTime":null,"expectedVersion":{{expectedVersion}}}"""))
        using (var response = await app.SendAsync(data.TenantAMember, data.TenantA.Slug, path, HttpMethod.Patch, inherit))
        using (var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync()))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(JsonValueKind.Null, document.RootElement.GetProperty("deadlineDigestLocalTime").ValueKind);
            Assert.Equal("08:00", document.RootElement.GetProperty("effectiveDeadlineDigestLocalTime").GetString());
            Assert.Equal(expectedVersion + 1, document.RootElement.GetProperty("version").GetInt64());
        }
    }

    [Fact]
    [Trait("Scope", "TaskV1PR07A")]
    public async Task TaskNotificationPreferencesRejectInvalidTimesAndProvideSafeConcurrencyRetryMetadata()
    {
        await using var app = await HttpTenantIsolationTestApp.CreateAsync();
        var data = app.Data;
        var path = $"/api/me/workspaces/{data.WorkspaceA.Id:D}/task-notification-preferences";

        foreach (var invalid in new[]
                 {
                     "", "0:00", "000:00", "00-00",
                     "a0:00", "0a:00", "00:a0", "00:0a",
                     "24:00", "99:00", "00:46", "00:59",
                     "00:01", "23:59"
                 })
        {
            using var content = JsonContent($$"""{"deadlineDigestLocalTime":"{{invalid}}","expectedVersion":1}""");
            using var response = await app.SendAsync(data.TenantAMember, data.TenantA.Slug, path, HttpMethod.Patch, content);
            await AssertTaskNotificationPreferenceErrorAsync(
                response,
                HttpStatusCode.BadRequest,
                "TASK_NOTIFICATION_PREFERENCE_INVALID_LOCAL_TIME");
        }

        using (var missingVersion = JsonContent("""{"deadlineDigestLocalTime":"00:00"}"""))
        using (var response = await app.SendAsync(data.TenantAMember, data.TenantA.Slug, path, HttpMethod.Patch, missingVersion))
        {
            await AssertTaskNotificationPreferenceErrorAsync(
                response,
                HttpStatusCode.Conflict,
                "TASK_NOTIFICATION_PREFERENCE_VERSION_CONFLICT",
                currentVersion: 1);
        }

        using (var winner = JsonContent("""{"deadlineDigestLocalTime":"00:15","expectedVersion":1}"""))
        using (var response = await app.SendAsync(data.TenantAMember, data.TenantA.Slug, path, HttpMethod.Patch, winner))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("\"2\"", response.Headers.ETag?.Tag);
        }

        using (var stale = JsonContent("""{"deadlineDigestLocalTime":"23:45","expectedVersion":1}"""))
        using (var response = await app.SendAsync(data.TenantAMember, data.TenantA.Slug, path, HttpMethod.Patch, stale))
        {
            await AssertTaskNotificationPreferenceErrorAsync(
                response,
                HttpStatusCode.Conflict,
                "TASK_NOTIFICATION_PREFERENCE_VERSION_CONFLICT",
                currentVersion: 2);
        }

        using (var retry = JsonContent("""{"deadlineDigestLocalTime":"23:45","expectedVersion":2}"""))
        using (var response = await app.SendAsync(data.TenantAMember, data.TenantA.Slug, path, HttpMethod.Patch, retry))
        using (var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync()))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("23:45", document.RootElement.GetProperty("deadlineDigestLocalTime").GetString());
            Assert.Equal(3L, document.RootElement.GetProperty("version").GetInt64());
        }
    }

    [Fact]
    [Trait("Scope", "TaskV1PR07A")]
    public async Task TaskNotificationPreferencesClassifyNumericVersionConflictsAndMalformedJsonSafelyWithoutMutation()
    {
        await using var app = await HttpTenantIsolationTestApp.CreateAsync();
        var data = app.Data;
        var path = $"/api/me/workspaces/{data.WorkspaceA.Id:D}/task-notification-preferences";

        foreach (var requestJson in new[]
                 {
                     """{"deadlineDigestLocalTime":"00:00"}""",
                     """{"deadlineDigestLocalTime":"00:00","expectedVersion":0}""",
                     """{"deadlineDigestLocalTime":"00:00","expectedVersion":-1}"""
                 })
        {
            using var content = JsonContent(requestJson);
            using var response = await app.SendAsync(data.TenantAMember, data.TenantA.Slug, path, HttpMethod.Patch, content);
            await AssertTaskNotificationPreferenceErrorAsync(
                response,
                HttpStatusCode.Conflict,
                "TASK_NOTIFICATION_PREFERENCE_VERSION_CONFLICT",
                currentVersion: 1);
            await AssertTaskNotificationPreferenceStateAsync(app, data, path, null, 1);
        }

        using (var winner = JsonContent("""{"deadlineDigestLocalTime":"00:00","expectedVersion":1}"""))
        using (var response = await app.SendAsync(data.TenantAMember, data.TenantA.Slug, path, HttpMethod.Patch, winner))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        using (var stale = JsonContent("""{"deadlineDigestLocalTime":"23:45","expectedVersion":1}"""))
        using (var response = await app.SendAsync(data.TenantAMember, data.TenantA.Slug, path, HttpMethod.Patch, stale))
        {
            await AssertTaskNotificationPreferenceErrorAsync(
                response,
                HttpStatusCode.Conflict,
                "TASK_NOTIFICATION_PREFERENCE_VERSION_CONFLICT",
                currentVersion: 2);
            await AssertTaskNotificationPreferenceStateAsync(app, data, path, "00:00", 2);
        }

        using (var incompatibleType = JsonContent("""{"deadlineDigestLocalTime":"23:45","expectedVersion":"abc"}"""))
        using (var response = await app.SendAsync(data.TenantAMember, data.TenantA.Slug, path, HttpMethod.Patch, incompatibleType))
        {
            await AssertSafeModelBindingErrorAsync(response, HttpStatusCode.BadRequest);
            await AssertTaskNotificationPreferenceStateAsync(app, data, path, "00:00", 2);
        }
    }

    [Fact]
    [Trait("Scope", "TaskV1PR07A")]
    public async Task TaskNotificationPreferencesArePrivateTenantScopedAndFailClosedForRevokedMembership()
    {
        var controls = SecurityArchitectureHttpControlRecorder.Create(GetType(), "KESTREL_CURRENT_CONTROLLERS_INMEMORY_SYNTHETIC_AUTH");
        const string route = "/api/me/workspaces/{workspaceId}/task-notification-preferences";
        await using var app = await HttpTenantIsolationTestApp.CreateAsync();
        var data = app.Data;
        var workspaceAPath = $"/api/me/workspaces/{data.WorkspaceA.Id:D}/task-notification-preferences";
        var workspaceBPath = $"/api/me/workspaces/{data.WorkspaceB.Id:D}/task-notification-preferences";

        using (var update = JsonContent("""{"deadlineDigestLocalTime":"23:45","expectedVersion":1}"""))
        using (var response = await app.SendAsync(data.TenantAMember, data.TenantA.Slug, workspaceAPath, HttpMethod.Patch, update))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            controls.Observe(response, route, "AUTHORIZED_SAME_SCOPE", HttpStatusCode.OK);
        }

        using (var anotherMember = await app.SendAsync(data.CrossTenantUser, data.TenantA.Slug, workspaceAPath))
        using (var document = JsonDocument.Parse(await anotherMember.Content.ReadAsStringAsync()))
        {
            Assert.Equal(HttpStatusCode.OK, anotherMember.StatusCode);
            Assert.Equal(JsonValueKind.Null, document.RootElement.GetProperty("deadlineDigestLocalTime").ValueKind);
            Assert.Equal(1L, document.RootElement.GetProperty("version").GetInt64());
            controls.Observe(anotherMember, route, "AUTHORIZED_SAME_SCOPE", HttpStatusCode.OK);
        }

        using (var wrongWorkspace = await app.SendAsync(data.TenantAMember, data.TenantA.Slug, workspaceBPath))
        {
            await AssertTaskNotificationPreferenceErrorAsync(
                wrongWorkspace,
                HttpStatusCode.NotFound,
                "TASK_NOTIFICATION_PREFERENCE_NOT_FOUND",
                redacted: true);
            controls.Observe(wrongWorkspace, route, "CROSS_TENANT", HttpStatusCode.NotFound, "TASK_NOTIFICATION_PREFERENCE_NOT_FOUND");
        }

        using (var wrongTenant = await app.SendAsync(data.TenantAMember, data.TenantB.Slug, workspaceBPath))
        {
            await AssertTaskNotificationPreferenceErrorAsync(
                wrongTenant,
                HttpStatusCode.NotFound,
                "TASK_NOTIFICATION_PREFERENCE_NOT_FOUND",
                redacted: true);
        }

        await app.SetWorkspaceAvailabilityAsync(
            data.TenantA.Id,
            data.TenantA.Slug,
            data.WorkspaceA.Id,
            WorkspaceStatus.Archived,
            softDeleted: true);
        using (var inactiveWorkspace = await app.SendAsync(data.CrossTenantUser, data.TenantA.Slug, workspaceAPath))
        {
            await AssertTaskNotificationPreferenceErrorAsync(
                inactiveWorkspace,
                HttpStatusCode.NotFound,
                "TASK_NOTIFICATION_PREFERENCE_NOT_FOUND",
                redacted: true);
        }
        await app.SetWorkspaceAvailabilityAsync(
            data.TenantA.Id,
            data.TenantA.Slug,
            data.WorkspaceA.Id,
            WorkspaceStatus.Active,
            softDeleted: false);

        await app.SetWorkspaceMembershipStatusAsync(
            data.TenantA.Id,
            data.TenantA.Slug,
            data.WorkspaceA.Id,
            data.TenantAMember.Id,
            MembershipStatus.Suspended);

        using (var revokedGet = await app.SendAsync(data.TenantAMember, data.TenantA.Slug, workspaceAPath))
        {
            await AssertTaskNotificationPreferenceErrorAsync(
                revokedGet,
                HttpStatusCode.NotFound,
                "TASK_NOTIFICATION_PREFERENCE_NOT_FOUND",
                redacted: true);
            controls.Observe(revokedGet, route, "CURRENT_WORKSPACE_MEMBERSHIP_REVOKED", HttpStatusCode.NotFound, "TASK_NOTIFICATION_PREFERENCE_NOT_FOUND");
        }

        using (var revokedPatch = JsonContent("""{"deadlineDigestLocalTime":"00:00","expectedVersion":2}"""))
        using (var response = await app.SendAsync(data.TenantAMember, data.TenantA.Slug, workspaceAPath, HttpMethod.Patch, revokedPatch))
        {
            await AssertTaskNotificationPreferenceErrorAsync(
                response,
                HttpStatusCode.NotFound,
                "TASK_NOTIFICATION_PREFERENCE_NOT_FOUND",
                redacted: true);
            controls.Observe(response, route, "CURRENT_WORKSPACE_MEMBERSHIP_REVOKED", HttpStatusCode.NotFound, "TASK_NOTIFICATION_PREFERENCE_NOT_FOUND");
        }
        await controls.SaveAsync();
    }

    [Fact]
    [Trait("Scope", "TaskV1PR07A")]
    public async Task GeneralWorkspaceDtosDoNotDisclosePrivateTaskNotificationPreferences()
    {
        await using var app = await HttpTenantIsolationTestApp.CreateAsync();
        var data = app.Data;

        using var members = await app.SendAsync(
            data.TenantAOwner,
            data.TenantA.Slug,
            $"/api/workspaces/{data.WorkspaceA.Id:D}/members");
        var membersBody = await members.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, members.StatusCode);
        Assert.DoesNotContain("taskDeadlineDigestLocalTime", membersBody, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("taskNotificationPreferenceVersion", membersBody, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(
            typeof(WorkspaceMemberResponse).GetProperties(),
            property => string.Equals(property.Name, "TaskDeadlineDigestLocalTime", StringComparison.Ordinal) ||
                        string.Equals(property.Name, "TaskNotificationPreferenceVersion", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CommunicationBodiesStayParticipantScopedAndDeniedResponsesAreGeneric()
    {
        var controls = SecurityArchitectureHttpControlRecorder.Create(GetType(), "KESTREL_CURRENT_CONTROLLERS_INMEMORY_SYNTHETIC_AUTH");
        const string route = "/api/conversations/{conversationId}/messages";
        await using var app = await HttpTenantIsolationTestApp.CreateAsync();
        var data = app.Data;

        var allowedMessages = await app.SendAsync(data.TenantAMember, data.TenantA.Slug, $"/api/conversations/{data.ConversationA.Id}/messages");
        var allowedBody = await allowedMessages.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, allowedMessages.StatusCode);
        Assert.Contains(data.MessageA.Body, allowedBody, StringComparison.Ordinal);
        Assert.DoesNotContain(data.MessageB.Body, allowedBody, StringComparison.Ordinal);
        controls.Observe(allowedMessages, route, "AUTHORIZED_SAME_SCOPE", HttpStatusCode.OK,
            responseAssertion: "PARTICIPANT_MESSAGE_BODY_PRESENT_WITHOUT_FOREIGN_BODY");

        var deniedOutsider = await app.SendAsync(data.Outsider, data.TenantA.Slug, $"/api/conversations/{data.ConversationA.Id}/messages");
        var deniedOutsiderBody = await deniedOutsider.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.BadRequest, deniedOutsider.StatusCode);
        Assert.DoesNotContain(data.MessageA.Body, deniedOutsiderBody, StringComparison.Ordinal);
        Assert.DoesNotContain(data.TenantAMember.Email, deniedOutsiderBody, StringComparison.OrdinalIgnoreCase);
        using (var error = JsonDocument.Parse(deniedOutsiderBody))
            Assert.Equal("Conversation not found.", error.RootElement.GetProperty("error").GetString());

        var deniedCrossTenant = await app.SendAsync(data.CrossTenantUser, data.TenantA.Slug, $"/api/conversations/{data.ConversationB.Id}/messages");
        var deniedCrossTenantBody = await deniedCrossTenant.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.BadRequest, deniedCrossTenant.StatusCode);
        Assert.DoesNotContain(data.MessageB.Body, deniedCrossTenantBody, StringComparison.Ordinal);
        using (var error = JsonDocument.Parse(deniedCrossTenantBody))
            Assert.Equal("Conversation not found.", error.RootElement.GetProperty("error").GetString());

        var auditLogs = await app.ListAuditLogsAsync(data.TenantA.Id, data.TenantA.Slug);
        var denialLogs = auditLogs.Where(log => log.Action == "ConversationAccessDenied").ToList();

        Assert.Contains(denialLogs, log => log.EntityId == data.ConversationA.Id);
        Assert.Contains(denialLogs, log => log.EntityId == data.ConversationB.Id);
        foreach (var log in denialLogs)
        {
            Assert.Equal("Conversation access denied.", log.Summary);
            Assert.DoesNotContain(data.MessageA.Body, log.MetadataJson ?? string.Empty, StringComparison.Ordinal);
            Assert.DoesNotContain(data.MessageB.Body, log.MetadataJson ?? string.Empty, StringComparison.Ordinal);
            Assert.DoesNotContain(data.TenantAMember.Email, log.MetadataJson ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(data.FileA.StorageKey, log.MetadataJson ?? string.Empty, StringComparison.Ordinal);
        }
        controls.Observe(deniedOutsider, route, "SAME_TENANT_RESOURCE", HttpStatusCode.BadRequest,
            responseAssertion: "CONVERSATION_HIDDEN_NO_BODY_OR_PARTICIPANT_DATA_WITH_DENIAL_AUDIT");
        controls.Observe(deniedCrossTenant, route, "CROSS_TENANT", HttpStatusCode.BadRequest,
            responseAssertion: "CONVERSATION_HIDDEN_NO_BODY_OR_PARTICIPANT_DATA_WITH_DENIAL_AUDIT");
        await controls.SaveAsync();
    }

    [Fact]
    [Trait("Scope", "Issue362")]
    public async Task MessageThreadRoutesKeepRepliesOutOfMainTimelineAndPublishBoundedMetadata()
    {
        await using var app = await HttpTenantIsolationTestApp.CreateAsync();
        var data = app.Data;
        var clientRequestId = Guid.NewGuid();
        const string replyBody = "Issue 362 private reply";

        Assert.Contains("GET api/messages/{messageId:guid}/thread", app.GetHttpRoutes());
        Assert.Contains("POST api/messages/{messageId:guid}/thread/messages", app.GetHttpRoutes());

        using var createContent = JsonContent(JsonSerializer.Serialize(new { body = replyBody, clientRequestId }));
        using var createResponse = await app.SendAsync(
            data.CrossTenantUser,
            data.TenantA.Slug,
            $"/api/messages/{data.MessageA.Id:D}/thread/messages",
            HttpMethod.Post,
            createContent);
        using var createDocument = JsonDocument.Parse(await createResponse.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.OK, createResponse.StatusCode);
        var createdMessage = createDocument.RootElement.GetProperty("message");
        var replyId = createdMessage.GetProperty("id").GetGuid();
        Assert.Equal(data.MessageA.Id, createdMessage.GetProperty("threadRootMessageId").GetGuid());
        Assert.Equal(1, createDocument.RootElement.GetProperty("summary").GetProperty("replyCount").GetInt32());
        Assert.Contains(
            data.CrossTenantUser.DisplayName,
            createDocument.RootElement.GetProperty("summary").GetProperty("participantDisplayNames")
                .EnumerateArray().Select(value => value.GetString()));

        using var replayContent = JsonContent(JsonSerializer.Serialize(new { body = replyBody, clientRequestId }));
        using var replayResponse = await app.SendAsync(
            data.CrossTenantUser,
            data.TenantA.Slug,
            $"/api/messages/{data.MessageA.Id:D}/thread/messages",
            HttpMethod.Post,
            replayContent);
        using var replayDocument = JsonDocument.Parse(await replayResponse.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.OK, replayResponse.StatusCode);
        Assert.Equal(replyId, replayDocument.RootElement.GetProperty("message").GetProperty("id").GetGuid());
        Assert.Equal(1, replayDocument.RootElement.GetProperty("summary").GetProperty("replyCount").GetInt32());

        using var threadResponse = await app.SendAsync(
            data.TenantAMember,
            data.TenantA.Slug,
            $"/api/messages/{data.MessageA.Id:D}/thread");
        using var threadDocument = JsonDocument.Parse(await threadResponse.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.OK, threadResponse.StatusCode);
        Assert.Equal(data.MessageA.Body, threadDocument.RootElement.GetProperty("rootMessage").GetProperty("body").GetString());
        Assert.Equal(replyBody, Assert.Single(threadDocument.RootElement.GetProperty("replies").EnumerateArray()).GetProperty("body").GetString());
        Assert.Equal(1, threadDocument.RootElement.GetProperty("summary").GetProperty("replyCount").GetInt32());
        Assert.False(threadDocument.RootElement.GetProperty("hasMore").GetBoolean());
        Assert.Equal(100, threadDocument.RootElement.GetProperty("maximumReplies").GetInt32());

        using var timelineResponse = await app.SendAsync(
            data.TenantAMember,
            data.TenantA.Slug,
            $"/api/conversations/{data.ConversationA.Id:D}/messages");
        var timelineBody = await timelineResponse.Content.ReadAsStringAsync();
        using var timelineDocument = JsonDocument.Parse(timelineBody);
        Assert.Equal(HttpStatusCode.OK, timelineResponse.StatusCode);
        Assert.Contains(data.MessageA.Body, timelineBody, StringComparison.Ordinal);
        Assert.DoesNotContain(replyBody, timelineBody, StringComparison.Ordinal);
        var rootItem = Assert.Single(timelineDocument.RootElement.GetProperty("items").EnumerateArray());
        Assert.Equal(1, rootItem.GetProperty("thread").GetProperty("replyCount").GetInt32());

        using var targetIsolationContent = JsonContent(JsonSerializer.Serialize(new
        {
            body = "must not change targets",
            clientRequestId
        }));
        using var targetIsolationResponse = await app.SendAsync(
            data.CrossTenantUser,
            data.TenantA.Slug,
            $"/api/conversations/{data.ConversationA.Id:D}/messages",
            HttpMethod.Post,
            targetIsolationContent);
        Assert.Equal(HttpStatusCode.BadRequest, targetIsolationResponse.StatusCode);

        var outbox = await app.ListOutboxEventsAsync(data.TenantA.Id, data.TenantA.Slug);
        var messageCreated = Assert.Single(outbox, item =>
            item.EventType == "Messaging.MessageCreated.v1" && item.AggregateId == replyId);
        Assert.Contains(data.MessageA.Id.ToString("D"), messageCreated.PayloadJson, StringComparison.OrdinalIgnoreCase);
        var threadChanged = Assert.Single(outbox, item =>
            item.EventType == "Messaging.ThreadChanged.v1" && item.AggregateId == data.MessageA.Id);
        Assert.Null(threadChanged.AggregateVersion);
        Assert.Contains("\"replyCount\":1", threadChanged.PayloadJson, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"requiresRefetch\":true", threadChanged.PayloadJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(replyBody, threadChanged.PayloadJson, StringComparison.Ordinal);
        Assert.DoesNotContain("participantDisplayNames", threadChanged.PayloadJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("displayName", threadChanged.PayloadJson, StringComparison.OrdinalIgnoreCase);

        var audits = await app.ListAuditLogsAsync(data.TenantA.Id, data.TenantA.Slug);
        var threadAudit = Assert.Single(audits, item =>
            item.Action == "communication.thread_reply_posted" && item.EntityId == replyId);
        Assert.DoesNotContain(replyBody, threadAudit.MetadataJson ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Scope", "Issue362")]
    public async Task MessageThreadAuthorityRequiresReadPostAndCreateThreadWithoutLeakingSummary()
    {
        var controls = SecurityArchitectureHttpControlRecorder.Create(GetType(), "KESTREL_CURRENT_CONTROLLERS_INMEMORY_SYNTHETIC_AUTH");
        const string readRoute = "/api/messages/{messageId}/thread";
        const string postRoute = "/api/messages/{messageId}/thread/messages";
        await using var app = await HttpTenantIsolationTestApp.CreateAsync();
        var data = app.Data;

        await app.UpdateConversationMemberAsync(
            data.TenantA.Id,
            data.TenantA.Slug,
            data.ConversationA.Id,
            data.TenantAMember.Id,
            member =>
            {
                member.CanPost = true;
                member.CanCreateThread = false;
            });

        using (var deniedFirstContent = JsonContent("""{"body":"cannot create first reply"}"""))
        using (var deniedFirst = await app.SendAsync(
                   data.TenantAMember,
                   data.TenantA.Slug,
                   $"/api/messages/{data.MessageA.Id:D}/thread/messages",
                   HttpMethod.Post,
                   deniedFirstContent))
        {
            Assert.Equal(HttpStatusCode.BadRequest, deniedFirst.StatusCode);
        }

        using (var firstContent = JsonContent("""{"body":"authorized first reply"}"""))
        using (var first = await app.SendAsync(
                   data.CrossTenantUser,
                   data.TenantA.Slug,
                   $"/api/messages/{data.MessageA.Id:D}/thread/messages",
                   HttpMethod.Post,
                   firstContent))
        {
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        }

        using (var laterContent = JsonContent("""{"body":"posting authority is enough later"}"""))
        using (var later = await app.SendAsync(
                   data.TenantAMember,
                   data.TenantA.Slug,
                   $"/api/messages/{data.MessageA.Id:D}/thread/messages",
                   HttpMethod.Post,
                   laterContent))
        {
            Assert.Equal(HttpStatusCode.OK, later.StatusCode);
            using var created = JsonDocument.Parse(await later.Content.ReadAsStringAsync());
            var message = created.RootElement.GetProperty("message");
            Assert.Equal("posting authority is enough later", message.GetProperty("body").GetString());
            Assert.Equal(data.MessageA.Id, message.GetProperty("threadRootMessageId").GetGuid());
            Assert.Equal(data.ConversationA.Id, message.GetProperty("conversationId").GetGuid());
            Assert.Equal(2, created.RootElement.GetProperty("summary").GetProperty("replyCount").GetInt32());
            var persisted = await app.GetMessageAsync(data.TenantA.Id, data.TenantA.Slug, message.GetProperty("id").GetGuid());
            Assert.NotNull(persisted);
            Assert.Equal("posting authority is enough later", persisted.Body);
            controls.Observe(later, postRoute, "AUTHORIZED_SAME_SCOPE", HttpStatusCode.OK,
                responseAssertion: "PARTICIPANT_THREAD_REPLY_PERSISTED_WITH_CURRENT_ROOT_AND_SUMMARY");
        }

        async Task AssertThreadHiddenAsync(HttpResponseMessage response, string control)
        {
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            var body = await response.Content.ReadAsStringAsync();
            using var error = JsonDocument.Parse(body);
            Assert.Equal("Message thread not found.", error.RootElement.GetProperty("error").GetString());
            Assert.DoesNotContain(data.MessageA.Body, body, StringComparison.Ordinal);
            Assert.DoesNotContain(data.MessageB.Body, body, StringComparison.Ordinal);
            Assert.DoesNotContain("replyCount", body, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(data.CrossTenantUser.DisplayName, body, StringComparison.Ordinal);
            controls.Observe(response, readRoute, control, HttpStatusCode.BadRequest,
                responseAssertion: "THREAD_HIDDEN_ERROR_WITHOUT_BODY_REPLY_SUMMARY_OR_SENDER");
        }

        async Task AssertThreadPostDeniedAsync(HttpTenantIsolationTestApp currentApp, HttpResponseMessage response, Guid rootId, Guid actorId,
            string beforeState, Guid[] beforeAuditIds, string control)
        {
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            using var error = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal("Message thread not found.", error.RootElement.GetProperty("error").GetString());
            Assert.Equal(beforeState, await currentApp.GetCommunicationMutationDigestAsync(data.TenantA.Id, data.TenantA.Slug));
            var newAudit = Assert.Single(await currentApp.ListAuditLogsAsync(data.TenantA.Id, data.TenantA.Slug),
                row => !beforeAuditIds.Contains(row.Id));
            Assert.Equal("MessageThreadReplyDenied", newAudit.Action);
            Assert.Equal(rootId, newAudit.EntityId);
            Assert.Equal(actorId, newAudit.ActorUserId);
            Assert.Equal("Conversation access denied.", newAudit.Summary);
            Assert.DoesNotContain("read only denial", newAudit.MetadataJson ?? string.Empty, StringComparison.Ordinal);
            Assert.DoesNotContain("revoked denial", newAudit.MetadataJson ?? string.Empty, StringComparison.Ordinal);
            controls.Observe(response, postRoute, control, HttpStatusCode.BadRequest,
                responseAssertion: "UNCHANGED_MESSAGES_NOTIFICATIONS_OUTBOX_WITH_NEW_THREAD_DENIAL_AUDIT");
        }

        await app.UpdateConversationMemberAsync(
            data.TenantA.Id,
            data.TenantA.Slug,
            data.ConversationA.Id,
            data.TenantAMember.Id,
            member => member.CanPost = false);
        var beforeReadOnly = await app.GetCommunicationMutationDigestAsync(data.TenantA.Id, data.TenantA.Slug);
        var beforeReadOnlyAudits = (await app.ListAuditLogsAsync(data.TenantA.Id, data.TenantA.Slug)).Select(row => row.Id).ToArray();
        using (var readOnlyContent = JsonContent("""{"body":"read only denial"}"""))
        using (var readOnlyPost = await app.SendAsync(
                   data.TenantAMember,
                   data.TenantA.Slug,
                   $"/api/messages/{data.MessageA.Id:D}/thread/messages",
                   HttpMethod.Post,
                   readOnlyContent))
        {
            Assert.Equal(HttpStatusCode.BadRequest, readOnlyPost.StatusCode);
            await AssertThreadPostDeniedAsync(app, readOnlyPost, data.MessageA.Id, data.TenantAMember.Id,
                beforeReadOnly, beforeReadOnlyAudits, "CURRENT_CONVERSATION_AUTHORITY_REVOKED");
        }
        using (var readOnlyGet = await app.SendAsync(
                   data.TenantAMember,
                   data.TenantA.Slug,
                   $"/api/messages/{data.MessageA.Id:D}/thread"))
        {
            Assert.Equal(HttpStatusCode.OK, readOnlyGet.StatusCode);
            using var thread = JsonDocument.Parse(await readOnlyGet.Content.ReadAsStringAsync());
            Assert.Equal(data.MessageA.Id, thread.RootElement.GetProperty("rootMessage").GetProperty("id").GetGuid());
            Assert.Equal(data.MessageA.Body, thread.RootElement.GetProperty("rootMessage").GetProperty("body").GetString());
            Assert.Equal(2, thread.RootElement.GetProperty("replies").GetArrayLength());
            Assert.Equal(2, thread.RootElement.GetProperty("summary").GetProperty("replyCount").GetInt32());
            Assert.False(thread.RootElement.GetProperty("hasMore").GetBoolean());
            controls.Observe(readOnlyGet, readRoute, "AUTHORIZED_SAME_SCOPE", HttpStatusCode.OK,
                responseAssertion: "READ_ONLY_PARTICIPANT_RETAINS_CURRENT_THREAD_ROOT_REPLIES_AND_SUMMARY");
        }

        foreach (var deniedUser in new[] { data.Outsider, data.TenantAAdmin })
        {
            using var denied = await app.SendAsync(
                deniedUser,
                data.TenantA.Slug,
                $"/api/messages/{data.MessageA.Id:D}/thread");
            var deniedBody = await denied.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.BadRequest, denied.StatusCode);
            Assert.DoesNotContain("authorized first reply", deniedBody, StringComparison.Ordinal);
            Assert.DoesNotContain("replyCount", deniedBody, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(data.CrossTenantUser.DisplayName, deniedBody, StringComparison.Ordinal);
            if (deniedUser.Id == data.Outsider.Id)
                await AssertThreadHiddenAsync(denied, "SAME_TENANT_RESOURCE");
        }

        using (var crossTenant = await app.SendAsync(
                   data.CrossTenantUser,
                   data.TenantA.Slug,
                   $"/api/messages/{data.MessageB.Id:D}/thread"))
        {
            var body = await crossTenant.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.BadRequest, crossTenant.StatusCode);
            Assert.DoesNotContain(data.MessageB.Body, body, StringComparison.Ordinal);
            Assert.DoesNotContain("replyCount", body, StringComparison.OrdinalIgnoreCase);
            await AssertThreadHiddenAsync(crossTenant, "CROSS_TENANT");
        }

        await app.UpdateConversationMemberAsync(
            data.TenantA.Id,
            data.TenantA.Slug,
            data.ConversationA.Id,
            data.TenantAMember.Id,
            member =>
            {
                member.LeftAt = DateTimeOffset.UtcNow;
                member.RemovedAt = member.LeftAt;
                member.RemovedByUserId = data.CrossTenantUser.Id;
            });
        using var removed = await app.SendAsync(
            data.TenantAMember,
            data.TenantA.Slug,
            $"/api/messages/{data.MessageA.Id:D}/thread");
        var removedBody = await removed.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.BadRequest, removed.StatusCode);
        Assert.DoesNotContain("authorized first reply", removedBody, StringComparison.Ordinal);
        Assert.DoesNotContain("replyCount", removedBody, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(data.CrossTenantUser.DisplayName, removedBody, StringComparison.Ordinal);
        await AssertThreadHiddenAsync(removed, "CURRENT_CONVERSATION_AUTHORITY_REVOKED");

        var otherWorkspaceId = await app.AddWorkspaceAsync(
            data.TenantA.Id,
            data.TenantA.Slug,
            data.TenantAOwner.Id);
        var workspaceScoped = await app.AddScopedConversationWithRootAsync(
            data.TenantA.Id,
            data.TenantA.Slug,
            otherWorkspaceId,
            projectId: null,
            ConversationType.WorkspaceChannel,
            data.TenantAOwner.Id,
            [data.CrossTenantUser.Id],
            "workspace-scoped root must not leak");

        using (var workspaceReadDenied = await app.SendAsync(
                   data.CrossTenantUser,
                   data.TenantA.Slug,
                   $"/api/messages/{workspaceScoped.Message.Id:D}/thread"))
        {
            var body = await workspaceReadDenied.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.BadRequest, workspaceReadDenied.StatusCode);
            Assert.DoesNotContain(workspaceScoped.Message.Body, body, StringComparison.Ordinal);
            Assert.DoesNotContain("replyCount", body, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(data.TenantAOwner.DisplayName, body, StringComparison.Ordinal);
        }

        using (var workspacePostContent = JsonContent("""{"body":"workspace denial"}"""))
        using (var workspacePostDenied = await app.SendAsync(
                   data.CrossTenantUser,
                   data.TenantA.Slug,
                   $"/api/messages/{workspaceScoped.Message.Id:D}/thread/messages",
                   HttpMethod.Post,
                   workspacePostContent))
        {
            var body = await workspacePostDenied.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.BadRequest, workspacePostDenied.StatusCode);
            Assert.DoesNotContain(workspaceScoped.Message.Body, body, StringComparison.Ordinal);
            Assert.DoesNotContain("replyCount", body, StringComparison.OrdinalIgnoreCase);
        }

        var projectScoped = await app.AddScopedConversationWithRootAsync(
            data.TenantA.Id,
            data.TenantA.Slug,
            data.WorkspaceA.Id,
            data.ProjectA.Id,
            ConversationType.DirectMessage,
            data.CrossTenantUser.Id,
            [data.CrossTenantUser.Id, data.TenantAStaff.Id],
            "project-scoped root must not leak");

        using (var authorizedProjectPostContent = JsonContent("""{"body":"authorized project reply"}"""))
        using (var authorizedProjectPost = await app.SendAsync(
                   data.CrossTenantUser,
                   data.TenantA.Slug,
                   $"/api/messages/{projectScoped.Message.Id:D}/thread/messages",
                   HttpMethod.Post,
                   authorizedProjectPostContent))
        {
            Assert.Equal(HttpStatusCode.OK, authorizedProjectPost.StatusCode);
        }
        using (var authorizedProjectRead = await app.SendAsync(data.CrossTenantUser, data.TenantA.Slug,
                   $"/api/messages/{projectScoped.Message.Id:D}/thread"))
        {
            Assert.Equal(HttpStatusCode.OK, authorizedProjectRead.StatusCode);
            using var thread = JsonDocument.Parse(await authorizedProjectRead.Content.ReadAsStringAsync());
            Assert.Equal(projectScoped.Message.Id, thread.RootElement.GetProperty("rootMessage").GetProperty("id").GetGuid());
            Assert.Equal("authorized project reply", Assert.Single(thread.RootElement.GetProperty("replies").EnumerateArray())
                .GetProperty("body").GetString());
        }

        using (var projectReadDenied = await app.SendAsync(
                   data.TenantAStaff,
                   data.TenantA.Slug,
                   $"/api/messages/{projectScoped.Message.Id:D}/thread"))
        {
            var body = await projectReadDenied.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.BadRequest, projectReadDenied.StatusCode);
            Assert.DoesNotContain(projectScoped.Message.Body, body, StringComparison.Ordinal);
            Assert.DoesNotContain("authorized project reply", body, StringComparison.Ordinal);
            Assert.DoesNotContain("replyCount", body, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(data.CrossTenantUser.DisplayName, body, StringComparison.Ordinal);
        }

        using (var projectPostContent = JsonContent("""{"body":"project denial"}"""))
        using (var projectPostDenied = await app.SendAsync(
                   data.TenantAStaff,
                   data.TenantA.Slug,
                   $"/api/messages/{projectScoped.Message.Id:D}/thread/messages",
                   HttpMethod.Post,
                   projectPostContent))
        {
            var body = await projectPostDenied.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.BadRequest, projectPostDenied.StatusCode);
            Assert.DoesNotContain(projectScoped.Message.Body, body, StringComparison.Ordinal);
            Assert.DoesNotContain("replyCount", body, StringComparison.OrdinalIgnoreCase);
        }

        await app.SetWorkspaceMembershipStatusAsync(
            data.TenantA.Id,
            data.TenantA.Slug,
            data.WorkspaceA.Id,
            data.CrossTenantUser.Id,
            MembershipStatus.Suspended);

        using (var revokedRead = await app.SendAsync(
                   data.CrossTenantUser,
                   data.TenantA.Slug,
                   $"/api/messages/{projectScoped.Message.Id:D}/thread"))
        {
            var body = await revokedRead.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.BadRequest, revokedRead.StatusCode);
            Assert.DoesNotContain(projectScoped.Message.Body, body, StringComparison.Ordinal);
            Assert.DoesNotContain("authorized project reply", body, StringComparison.Ordinal);
            Assert.DoesNotContain("replyCount", body, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(data.CrossTenantUser.DisplayName, body, StringComparison.Ordinal);
            await AssertThreadHiddenAsync(revokedRead, "CURRENT_WORKSPACE_MEMBERSHIP_REVOKED");
        }

        var beforeRevokedPost = await app.GetCommunicationMutationDigestAsync(data.TenantA.Id, data.TenantA.Slug);
        var beforeRevokedPostAudits = (await app.ListAuditLogsAsync(data.TenantA.Id, data.TenantA.Slug)).Select(row => row.Id).ToArray();
        using (var revokedPostContent = JsonContent("""{"body":"revoked denial"}"""))
        using (var revokedPost = await app.SendAsync(
                   data.CrossTenantUser,
                   data.TenantA.Slug,
                   $"/api/messages/{projectScoped.Message.Id:D}/thread/messages",
                   HttpMethod.Post,
                   revokedPostContent))
        {
            var body = await revokedPost.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.BadRequest, revokedPost.StatusCode);
            Assert.DoesNotContain(projectScoped.Message.Body, body, StringComparison.Ordinal);
            Assert.DoesNotContain("replyCount", body, StringComparison.OrdinalIgnoreCase);
            await AssertThreadPostDeniedAsync(app, revokedPost, projectScoped.Message.Id, data.CrossTenantUser.Id,
                beforeRevokedPost, beforeRevokedPostAudits, "CURRENT_WORKSPACE_MEMBERSHIP_REVOKED");
        }
        await controls.SaveAsync();
    }

    [Fact]
    [Trait("Scope", "Issue362")]
    public async Task DeletedThreadMessagesRemainBodylessStableTombstonesAndDeletedRootRejectsPosts()
    {
        await using var app = await HttpTenantIsolationTestApp.CreateAsync();
        var data = app.Data;

        using var createContent = JsonContent("""{"body":"reply that becomes a tombstone"}""");
        using var create = await app.SendAsync(
            data.CrossTenantUser,
            data.TenantA.Slug,
            $"/api/messages/{data.MessageA.Id:D}/thread/messages",
            HttpMethod.Post,
            createContent);
        using var createDocument = JsonDocument.Parse(await create.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);
        var replyId = createDocument.RootElement.GetProperty("message").GetProperty("id").GetGuid();

        using (var deleteReply = await app.SendAsync(
                   data.CrossTenantUser,
                   data.TenantA.Slug,
                   $"/api/messages/{replyId:D}",
                   HttpMethod.Delete))
        {
            Assert.Equal(HttpStatusCode.OK, deleteReply.StatusCode);
        }

        using (var afterReplyDelete = await app.SendAsync(
                   data.TenantAMember,
                   data.TenantA.Slug,
                   $"/api/messages/{data.MessageA.Id:D}/thread"))
        using (var document = JsonDocument.Parse(await afterReplyDelete.Content.ReadAsStringAsync()))
        {
            Assert.Equal(HttpStatusCode.OK, afterReplyDelete.StatusCode);
            var reply = Assert.Single(document.RootElement.GetProperty("replies").EnumerateArray());
            Assert.Equal(replyId, reply.GetProperty("id").GetGuid());
            Assert.True(reply.GetProperty("isDeleted").GetBoolean());
            Assert.Equal(string.Empty, reply.GetProperty("body").GetString());
            Assert.Empty(reply.GetProperty("attachments").EnumerateArray());
            Assert.Equal(1, document.RootElement.GetProperty("summary").GetProperty("replyCount").GetInt32());
        }

        using (var deleteRoot = await app.SendAsync(
                   data.TenantAMember,
                   data.TenantA.Slug,
                   $"/api/messages/{data.MessageA.Id:D}",
                   HttpMethod.Delete))
        {
            Assert.Equal(HttpStatusCode.OK, deleteRoot.StatusCode);
        }

        using (var tombstoneThread = await app.SendAsync(
                   data.CrossTenantUser,
                   data.TenantA.Slug,
                   $"/api/messages/{data.MessageA.Id:D}/thread"))
        using (var document = JsonDocument.Parse(await tombstoneThread.Content.ReadAsStringAsync()))
        {
            Assert.Equal(HttpStatusCode.OK, tombstoneThread.StatusCode);
            var root = document.RootElement.GetProperty("rootMessage");
            Assert.True(root.GetProperty("isDeleted").GetBoolean());
            Assert.Equal(string.Empty, root.GetProperty("body").GetString());
            Assert.Empty(root.GetProperty("attachments").EnumerateArray());
            Assert.Equal(1, document.RootElement.GetProperty("summary").GetProperty("replyCount").GetInt32());
        }

        using (var tombstoneTimeline = await app.SendAsync(
                   data.TenantAMember,
                   data.TenantA.Slug,
                   $"/api/conversations/{data.ConversationA.Id:D}/messages"))
        using (var document = JsonDocument.Parse(await tombstoneTimeline.Content.ReadAsStringAsync()))
        {
            Assert.Equal(HttpStatusCode.OK, tombstoneTimeline.StatusCode);
            var root = Assert.Single(
                document.RootElement.GetProperty("items").EnumerateArray(),
                item => item.GetProperty("id").GetGuid() == data.MessageA.Id);
            Assert.True(root.GetProperty("isDeleted").GetBoolean());
            Assert.Equal(string.Empty, root.GetProperty("body").GetString());
            Assert.Empty(root.GetProperty("attachments").EnumerateArray());
            Assert.Equal(1, root.GetProperty("thread").GetProperty("replyCount").GetInt32());
            Assert.DoesNotContain(
                document.RootElement.GetProperty("items").EnumerateArray(),
                item => item.GetProperty("id").GetGuid() == replyId);
        }

        using var deniedContent = JsonContent("""{"body":"cannot reply to deleted root"}""");
        using var denied = await app.SendAsync(
            data.CrossTenantUser,
            data.TenantA.Slug,
            $"/api/messages/{data.MessageA.Id:D}/thread/messages",
            HttpMethod.Post,
            deniedContent);
        var deniedBody = await denied.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.BadRequest, denied.StatusCode);
        Assert.DoesNotContain("replyCount", deniedBody, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(data.TenantAMember.DisplayName, deniedBody, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Scope", "Issue362")]
    public async Task ThreadReadIsTruthfullyBoundedAndRejectsCorruptCrossConversationOrTenantLinks()
    {
        await using var app = await HttpTenantIsolationTestApp.CreateAsync();
        var data = app.Data;
        var seeded = await app.SeedBoundedMessageThreadAsync(data);

        using var response = await app.SendAsync(
            data.CrossTenantUser,
            data.TenantA.Slug,
            $"/api/messages/{data.MessageA.Id:D}/thread");
        var body = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(body);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(101, document.RootElement.GetProperty("summary").GetProperty("replyCount").GetInt32());
        Assert.Equal(100, document.RootElement.GetProperty("replies").GetArrayLength());
        Assert.True(document.RootElement.GetProperty("hasMore").GetBoolean());
        Assert.Equal(100, document.RootElement.GetProperty("maximumReplies").GetInt32());
        Assert.DoesNotContain(seeded.CrossConversationBody, body, StringComparison.Ordinal);
        Assert.DoesNotContain(seeded.CrossTenantBody, body, StringComparison.Ordinal);
        Assert.DoesNotContain(data.TenantAStaff.DisplayName, body, StringComparison.Ordinal);
        Assert.DoesNotContain(data.TenantBMember.DisplayName, body, StringComparison.Ordinal);
        var tombstone = Assert.Single(
            document.RootElement.GetProperty("replies").EnumerateArray(),
            reply => reply.GetProperty("id").GetGuid() == seeded.TombstoneReplyId);
        Assert.True(tombstone.GetProperty("isDeleted").GetBoolean());
        Assert.Equal(string.Empty, tombstone.GetProperty("body").GetString());

        using var replyAsRoot = await app.SendAsync(
            data.CrossTenantUser,
            data.TenantA.Slug,
            $"/api/messages/{seeded.TombstoneReplyId:D}/thread");
        Assert.Equal(HttpStatusCode.BadRequest, replyAsRoot.StatusCode);
    }

    [Fact]
    [Trait("Scope", "Issue368")]
    public async Task ThreadReplyAnchorIncludesAnOlderExactReplyAndRejectsDeletedOrMismatchedAnchorsWithoutDisclosure()
    {
        await using var app = await HttpTenantIsolationTestApp.CreateAsync();
        var data = app.Data;
        var seeded = await app.SeedBoundedMessageThreadAsync(data);

        string readCursorBefore;
        int unreadBefore;
        using (var stateBefore = await app.SendAsync(
                   data.CrossTenantUser,
                   data.TenantA.Slug,
                   $"/api/conversations/{data.ConversationA.Id:D}/state"))
        using (var stateDocument = JsonDocument.Parse(await stateBefore.Content.ReadAsStringAsync()))
        {
            Assert.Equal(HttpStatusCode.OK, stateBefore.StatusCode);
            readCursorBefore = stateDocument.RootElement.GetProperty("lastReadMessageId").GetRawText();
            unreadBefore = stateDocument.RootElement.GetProperty("unreadCount").GetInt32();
        }

        Guid[] ordinaryReplyIds;
        using (var ordinary = await app.SendAsync(
                   data.CrossTenantUser,
                   data.TenantA.Slug,
                   $"/api/messages/{data.MessageA.Id:D}/thread"))
        using (var ordinaryDocument = JsonDocument.Parse(await ordinary.Content.ReadAsStringAsync()))
        {
            Assert.Equal(HttpStatusCode.OK, ordinary.StatusCode);
            ordinaryReplyIds = ordinaryDocument.RootElement
                .GetProperty("replies")
                .EnumerateArray()
                .Select(reply => reply.GetProperty("id").GetGuid())
                .ToArray();
            Assert.Equal(100, ordinaryReplyIds.Length);
            Assert.DoesNotContain(seeded.OldestReplyId, ordinaryReplyIds);
        }

        using (var response = await app.SendAsync(
                   data.CrossTenantUser,
                   data.TenantA.Slug,
                   $"/api/messages/{data.MessageA.Id:D}/thread?anchorReplyMessageId={seeded.OldestReplyId:D}"))
        using (var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync()))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var replies = document.RootElement.GetProperty("replies").EnumerateArray().ToArray();
            Assert.Equal(100, replies.Length);
            Assert.Equal(101, document.RootElement.GetProperty("summary").GetProperty("replyCount").GetInt32());
            Assert.True(document.RootElement.GetProperty("hasMore").GetBoolean());
            Assert.Equal(100, document.RootElement.GetProperty("maximumReplies").GetInt32());
            var anchor = Assert.Single(
                replies,
                reply => reply.GetProperty("id").GetGuid() == seeded.OldestReplyId);
            Assert.Equal("bounded authorized reply 0", anchor.GetProperty("body").GetString());
            var anchoredReplyIds = replies.Select(reply => reply.GetProperty("id").GetGuid()).ToArray();
            Assert.Equal(99, ordinaryReplyIds.Intersect(anchoredReplyIds).Count());
            Assert.Single(ordinaryReplyIds.Except(anchoredReplyIds));
        }

        foreach (var deniedAnchorId in new[]
                 {
                     seeded.TombstoneReplyId,
                     data.MessageA.Id,
                     seeded.WrongRootReplyId,
                     seeded.CrossConversationReplyId,
                     seeded.CrossTenantReplyId,
                     Guid.NewGuid()
                 })
        {
            using var denied = await app.SendAsync(
                data.CrossTenantUser,
                data.TenantA.Slug,
                $"/api/messages/{data.MessageA.Id:D}/thread?anchorReplyMessageId={deniedAnchorId:D}");
            var deniedBody = await denied.Content.ReadAsStringAsync();

            Assert.Equal(HttpStatusCode.BadRequest, denied.StatusCode);
            Assert.Contains("Message thread not found.", deniedBody, StringComparison.Ordinal);
            Assert.DoesNotContain("replyCount", deniedBody, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("bounded authorized reply", deniedBody, StringComparison.Ordinal);
            Assert.DoesNotContain(seeded.CrossConversationBody, deniedBody, StringComparison.Ordinal);
            Assert.DoesNotContain(seeded.CrossTenantBody, deniedBody, StringComparison.Ordinal);
            Assert.DoesNotContain(seeded.WrongRootBody, deniedBody, StringComparison.Ordinal);
        }

        using (var stateAfter = await app.SendAsync(
                   data.CrossTenantUser,
                   data.TenantA.Slug,
                   $"/api/conversations/{data.ConversationA.Id:D}/state"))
        using (var stateDocument = JsonDocument.Parse(await stateAfter.Content.ReadAsStringAsync()))
        {
            Assert.Equal(HttpStatusCode.OK, stateAfter.StatusCode);
            Assert.Equal(readCursorBefore, stateDocument.RootElement.GetProperty("lastReadMessageId").GetRawText());
            Assert.Equal(unreadBefore, stateDocument.RootElement.GetProperty("unreadCount").GetInt32());
        }
    }

    [Fact]
    public async Task DmBodyAndMessageListStayParticipantOnlyEvenForElevatedTenantUsers()
    {
        await using var app = await HttpTenantIsolationTestApp.CreateAsync();
        var data = app.Data;

        var deniedAdminMessages = await app.SendAsync(data.TenantAAdmin, data.TenantA.Slug, $"/api/conversations/{data.ConversationA.Id}/messages");
        var deniedAdminMessagesBody = await deniedAdminMessages.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.BadRequest, deniedAdminMessages.StatusCode);
        Assert.DoesNotContain(data.MessageA.Body, deniedAdminMessagesBody, StringComparison.Ordinal);
        Assert.DoesNotContain(data.TenantAMember.Email, deniedAdminMessagesBody, StringComparison.OrdinalIgnoreCase);

        var deniedAdminDetail = await app.SendAsync(data.TenantAAdmin, data.TenantA.Slug, $"/api/conversations/{data.ConversationA.Id}");
        var deniedAdminDetailBody = await deniedAdminDetail.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.BadRequest, deniedAdminDetail.StatusCode);
        Assert.DoesNotContain(data.MessageA.Body, deniedAdminDetailBody, StringComparison.Ordinal);
        Assert.DoesNotContain(data.TenantAMember.Email, deniedAdminDetailBody, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ReadOnlyAndRemovedParticipantsCannotPostOrCreateThreads()
    {
        await using var app = await HttpTenantIsolationTestApp.CreateAsync();
        var data = app.Data;

        using (var allowedContent = JsonContent("""{"body":"positive posting control","attachments":[]}"""))
        using (var allowed = await app.SendAsync(data.TenantAMember, data.TenantA.Slug,
                   $"/api/conversations/{data.ConversationA.Id}/messages", HttpMethod.Post, allowedContent))
        {
            Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        }
        var outboxBefore = await app.ListOutboxEventsAsync(data.TenantA.Id, data.TenantA.Slug);

        await app.UpdateConversationMemberAsync(data.TenantA.Id, data.TenantA.Slug, data.ConversationA.Id, data.TenantAMember.Id, member =>
        {
            member.Role = ConversationMemberRole.ReadOnly;
            member.CanPost = false;
            member.CanCreateThread = false;
        });

        using var postContent = JsonContent("""{"body":"B-07 readonly post body","attachments":[]}""");
        var postResponse = await app.SendAsync(data.TenantAMember, data.TenantA.Slug, $"/api/conversations/{data.ConversationA.Id}/messages", HttpMethod.Post, postContent);
        var postBody = await postResponse.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.Forbidden, postResponse.StatusCode);
        Assert.Equal("You are not allowed to send messages.",
            JsonSerializer.Deserialize<JsonElement>(postBody).GetProperty("error").GetString());
        Assert.DoesNotContain("B-07 readonly post body", postBody, StringComparison.Ordinal);
        using (var messages = await app.SendAsync(data.TenantAMember, data.TenantA.Slug,
                   $"/api/conversations/{data.ConversationA.Id}/messages"))
        {
            Assert.Equal(HttpStatusCode.OK, messages.StatusCode);
            var body = await messages.Content.ReadAsStringAsync();
            Assert.Contains("positive posting control", body, StringComparison.Ordinal);
            Assert.DoesNotContain("B-07 readonly post body", body, StringComparison.Ordinal);
        }
        var outboxAfter = await app.ListOutboxEventsAsync(data.TenantA.Id, data.TenantA.Slug);
        Assert.Equal(outboxBefore.Select(item => item.Id).Order(), outboxAfter.Select(item => item.Id).Order());
        Assert.Contains(await app.ListAuditLogsAsync(data.TenantA.Id, data.TenantA.Slug),
            log => log.Action == "communication.message_post_denied" && log.ActorUserId == data.TenantAMember.Id);

        using var threadContent = JsonContent($$"""
            {"type":"Thread","workspaceId":"{{data.WorkspaceA.Id:D}}","parentConversationId":"{{data.ConversationA.Id:D}}","title":"B-07 readonly thread","memberUserIds":[]}
            """);
        var threadResponse = await app.SendAsync(data.TenantAMember, data.TenantA.Slug, "/api/conversations", HttpMethod.Post, threadContent);
        var threadBody = await threadResponse.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.BadRequest, threadResponse.StatusCode);
        Assert.DoesNotContain("B-07 readonly thread", threadBody, StringComparison.Ordinal);

        await app.UpdateConversationMemberAsync(data.TenantA.Id, data.TenantA.Slug, data.ConversationA.Id, data.TenantAMember.Id, member =>
        {
            member.Role = ConversationMemberRole.Member;
            member.CanPost = true;
            member.CanCreateThread = true;
            member.LeftAt = DateTimeOffset.UtcNow;
            member.RemovedAt = DateTimeOffset.UtcNow;
            member.RemovedByUserId = data.CrossTenantUser.Id;
        });

        using var removedPostContent = JsonContent("""{"body":"B-07 removed post body","attachments":[]}""");
        var removedPostResponse = await app.SendAsync(data.TenantAMember, data.TenantA.Slug, $"/api/conversations/{data.ConversationA.Id}/messages", HttpMethod.Post, removedPostContent);
        var removedPostBody = await removedPostResponse.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.BadRequest, removedPostResponse.StatusCode);
        Assert.DoesNotContain("B-07 removed post body", removedPostBody, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ThreadAccessRequiresParentConversationParticipantBoundary()
    {
        await using var app = await HttpTenantIsolationTestApp.CreateAsync();
        var data = app.Data;

        using var threadContent = JsonContent($$"""
            {"type":"Thread","workspaceId":"{{data.WorkspaceA.Id:D}}","parentConversationId":"{{data.ConversationA.Id:D}}","title":"B-07 parent scoped thread","memberUserIds":[]}
            """);
        var threadResponse = await app.SendAsync(data.CrossTenantUser, data.TenantA.Slug, "/api/conversations", HttpMethod.Post, threadContent);
        var threadBody = await threadResponse.Content.ReadAsStringAsync();
        var threadId = ReadResponseId(threadBody);

        Assert.Equal(HttpStatusCode.OK, threadResponse.StatusCode);

        using var threadMessageContent = JsonContent("""{"body":"B-07 thread private body","attachments":[]}""");
        var sendThreadMessage = await app.SendAsync(data.CrossTenantUser, data.TenantA.Slug, $"/api/conversations/{threadId}/messages", HttpMethod.Post, threadMessageContent);
        Assert.Equal(HttpStatusCode.OK, sendThreadMessage.StatusCode);

        await app.UpdateConversationMemberAsync(data.TenantA.Id, data.TenantA.Slug, data.ConversationA.Id, data.CrossTenantUser.Id, member =>
        {
            member.LeftAt = DateTimeOffset.UtcNow;
            member.RemovedAt = DateTimeOffset.UtcNow;
            member.RemovedByUserId = data.TenantAMember.Id;
        });

        var deniedThreadRead = await app.SendAsync(data.CrossTenantUser, data.TenantA.Slug, $"/api/conversations/{threadId}/messages");
        var deniedThreadReadBody = await deniedThreadRead.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.BadRequest, deniedThreadRead.StatusCode);
        Assert.DoesNotContain("B-07 thread private body", deniedThreadReadBody, StringComparison.Ordinal);
        Assert.DoesNotContain(data.MessageA.Body, deniedThreadReadBody, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProjectChannelBodyStillRequiresConversationParticipantMembership()
    {
        await using var app = await HttpTenantIsolationTestApp.CreateAsync();
        var data = app.Data;

        using var projectContent = JsonContent($$"""
            {"type":"ProjectChannel","workspaceId":"{{data.WorkspaceA.Id:D}}","projectId":"{{data.ProjectA.Id:D}}","title":"B-07 Project Channel","memberUserIds":[]}
            """);
        var projectResponse = await app.SendAsync(data.CrossTenantUser, data.TenantA.Slug, "/api/conversations", HttpMethod.Post, projectContent);
        var projectBody = await projectResponse.Content.ReadAsStringAsync();
        var projectChannelId = ReadResponseId(projectBody);

        Assert.Equal(HttpStatusCode.OK, projectResponse.StatusCode);

        using var messageContent = JsonContent("""{"body":"B-07 project channel private body","attachments":[]}""");
        var sendResponse = await app.SendAsync(data.CrossTenantUser, data.TenantA.Slug, $"/api/conversations/{projectChannelId}/messages", HttpMethod.Post, messageContent);
        Assert.Equal(HttpStatusCode.OK, sendResponse.StatusCode);

        var deniedProjectMember = await app.SendAsync(data.TenantAMember, data.TenantA.Slug, $"/api/conversations/{projectChannelId}/messages");
        var deniedProjectMemberBody = await deniedProjectMember.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.BadRequest, deniedProjectMember.StatusCode);
        Assert.DoesNotContain("B-07 project channel private body", deniedProjectMemberBody, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ConversationCreateSupportsOnlyMvpTypesAndKeepsScopeFields()
    {
        await using var app = await HttpTenantIsolationTestApp.CreateAsync();
        var data = app.Data;

        using var directContent = JsonContent($$"""
            {"type":"DirectMessage","workspaceId":"{{data.WorkspaceA.Id:D}}","title":"direct title must not be stored","memberUserIds":["{{data.TenantAMember.Id:D}}"]}
            """);
        var directResponse = await app.SendAsync(data.TenantAOwner, data.TenantA.Slug, "/api/conversations", HttpMethod.Post, directContent);
        var directBody = await directResponse.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, directResponse.StatusCode);
        Assert.Contains("DirectMessage", directBody, StringComparison.Ordinal);
        Assert.DoesNotContain("ProjectChannel", directBody, StringComparison.Ordinal);
        Assert.DoesNotContain("direct title must not be stored", directBody, StringComparison.Ordinal);

        using var projectContent = JsonContent($$"""
            {"type":"ProjectChannel","workspaceId":"{{data.WorkspaceA.Id:D}}","projectId":"{{data.ProjectA.Id:D}}","title":"Project Alpha","memberUserIds":[]}
            """);
        var projectResponse = await app.SendAsync(data.TenantAOwner, data.TenantA.Slug, "/api/conversations", HttpMethod.Post, projectContent);
        var projectBody = await projectResponse.Content.ReadAsStringAsync();
        var projectConversationId = ReadResponseId(projectBody);

        Assert.Equal(HttpStatusCode.OK, projectResponse.StatusCode);
        Assert.Contains("ProjectChannel", projectBody, StringComparison.Ordinal);
        Assert.Contains(data.ProjectA.Id.ToString("D"), projectBody, StringComparison.OrdinalIgnoreCase);

        var storedProjectChannel = await app.GetConversationAsync(data.TenantA.Id, data.TenantA.Slug, projectConversationId);
        Assert.NotNull(storedProjectChannel);
        Assert.Equal(ConversationType.ProjectChannel, storedProjectChannel.Type);
        Assert.Equal(data.WorkspaceA.Id, storedProjectChannel.WorkspaceId);
        Assert.Equal(data.ProjectA.Id, storedProjectChannel.ProjectId);
    }

    [Fact]
    public async Task DirectConversationMvpCanSearchCreateReuseSendAndPersistWithinTenant()
    {
        await using var app = await HttpTenantIsolationTestApp.CreateAsync();
        var data = app.Data;

        var recipients = await app.SendAsync(data.TenantAOwner, data.TenantA.Slug, "/api/conversations/recipients?query=Staff");
        var recipientsBody = await recipients.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, recipients.StatusCode);
        Assert.Contains(data.TenantAStaff.DisplayName, recipientsBody, StringComparison.Ordinal);
        Assert.DoesNotContain(data.TenantAStaff.Email, recipientsBody, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(data.TenantBMember.DisplayName, recipientsBody, StringComparison.Ordinal);

        using var createContent = JsonContent($$"""{"recipientUserId":"{{data.TenantAStaff.Id:D}}"}""");
        var createResponse = await app.SendAsync(data.TenantAOwner, data.TenantA.Slug, "/api/conversations/direct", HttpMethod.Post, createContent);
        var createBody = await createResponse.Content.ReadAsStringAsync();
        var conversationId = ReadResponseId(createBody);

        Assert.Equal(HttpStatusCode.OK, createResponse.StatusCode);
        Assert.Contains(data.TenantAStaff.DisplayName, createBody, StringComparison.Ordinal);

        var storedConversation = await app.GetConversationAsync(data.TenantA.Id, data.TenantA.Slug, conversationId);
        Assert.NotNull(storedConversation);
        Assert.Equal(ConversationType.DirectMessage, storedConversation.Type);
        Assert.Equal(data.WorkspaceA.Id, storedConversation.WorkspaceId);
        Assert.Equal(
            new[] { data.TenantAOwner.Id, data.TenantAStaff.Id }.Order().ToArray(),
            storedConversation.Members.Select(member => member.UserId).Order().ToArray());

        using var duplicateContent = JsonContent($$"""{"recipientUserId":"{{data.TenantAStaff.Id:D}}"}""");
        var duplicateResponse = await app.SendAsync(data.TenantAOwner, data.TenantA.Slug, "/api/conversations/direct", HttpMethod.Post, duplicateContent);
        var duplicateBody = await duplicateResponse.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, duplicateResponse.StatusCode);
        Assert.Equal(conversationId, ReadResponseId(duplicateBody));

        using var messageContent = JsonContent("""{"body":"MVP direct message persisted","attachments":[]}""");
        var messageResponse = await app.SendAsync(data.TenantAOwner, data.TenantA.Slug, $"/api/conversations/{conversationId}/messages", HttpMethod.Post, messageContent);
        var messageBody = await messageResponse.Content.ReadAsStringAsync();
        var messageId = ReadResponseId(messageBody);

        Assert.Equal(HttpStatusCode.OK, messageResponse.StatusCode);
        Assert.Contains("MVP direct message persisted", messageBody, StringComparison.Ordinal);

        var storedMessage = await app.GetMessageAsync(data.TenantA.Id, data.TenantA.Slug, messageId);
        Assert.NotNull(storedMessage);
        Assert.Equal(conversationId, storedMessage.ConversationId);
        Assert.Equal(data.TenantAOwner.Id, storedMessage.AuthorUserId);
        Assert.Equal("MVP direct message persisted", storedMessage.Body);
    }

    [Fact]
    [Trait("Scope", "WPC01")]
    public async Task UnscopedDirectCreateDoesNotReuseProjectBoundConversationForDeniedActor()
    {
        await using var app = await HttpTenantIsolationTestApp.CreateAsync();
        var data = app.Data;
        var protectedConversation = await app.AddProjectBoundDirectConversationAsync(
            data.TenantA.Id,
            data.TenantA.Slug,
            data.WorkspaceA.Id,
            data.ProjectA.Id,
            data.TenantAStaff.Id,
            data.TenantAOwner.Id);

        using (var deniedDetail = await app.SendAsync(
                   data.TenantAStaff,
                   data.TenantA.Slug,
                   $"/api/conversations/{protectedConversation.Id:D}"))
        {
            var deniedBody = await deniedDetail.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.BadRequest, deniedDetail.StatusCode);
            Assert.DoesNotContain(protectedConversation.Title!, deniedBody, StringComparison.Ordinal);
            Assert.DoesNotContain(data.ProjectA.Id.ToString("D"), deniedBody, StringComparison.OrdinalIgnoreCase);
        }

        using var createContent = JsonContent($$"""{"recipientUserId":"{{data.TenantAOwner.Id:D}}"}""");
        using var createResponse = await app.SendAsync(
            data.TenantAStaff,
            data.TenantA.Slug,
            "/api/conversations/direct",
            HttpMethod.Post,
            createContent);
        var createBody = await createResponse.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, createResponse.StatusCode);
        Assert.DoesNotContain(protectedConversation.Title!, createBody, StringComparison.Ordinal);
        Assert.DoesNotContain(data.ProjectA.Id.ToString("D"), createBody, StringComparison.OrdinalIgnoreCase);
        var unscopedConversationId = ReadResponseId(createBody);
        Assert.NotEqual(protectedConversation.Id, unscopedConversationId);

        var unscopedConversation = await app.GetConversationAsync(
            data.TenantA.Id,
            data.TenantA.Slug,
            unscopedConversationId);
        Assert.NotNull(unscopedConversation);
        Assert.Null(unscopedConversation.ProjectId);
    }

    [Fact]
    [Trait("Scope", "WPC01")]
    public async Task GenericDirectCreateReusesOnlyAnExactlyMatchingProjectScope()
    {
        await using var app = await HttpTenantIsolationTestApp.CreateAsync();
        var data = app.Data;
        var projectBound = await app.AddProjectBoundDirectConversationAsync(
            data.TenantA.Id,
            data.TenantA.Slug,
            data.WorkspaceA.Id,
            data.ProjectA.Id,
            data.TenantAMember.Id,
            data.TenantAOwner.Id);

        using var sameProject = JsonContent($$"""
            {"type":"DirectMessage","workspaceId":"{{data.WorkspaceA.Id:D}}","projectId":"{{data.ProjectA.Id:D}}","memberUserIds":["{{data.TenantAMember.Id:D}}"]}
            """);
        using var sameProjectResponse = await app.SendAsync(
            data.TenantAOwner,
            data.TenantA.Slug,
            "/api/conversations",
            HttpMethod.Post,
            sameProject);
        Assert.Equal(HttpStatusCode.OK, sameProjectResponse.StatusCode);
        Assert.Equal(
            projectBound.Id,
            ReadResponseId(await sameProjectResponse.Content.ReadAsStringAsync()));

        using var unscoped = JsonContent($$"""
            {"type":"DirectMessage","workspaceId":"{{data.WorkspaceA.Id:D}}","memberUserIds":["{{data.TenantAMember.Id:D}}"]}
            """);
        using var unscopedResponse = await app.SendAsync(
            data.TenantAOwner,
            data.TenantA.Slug,
            "/api/conversations",
            HttpMethod.Post,
            unscoped);
        Assert.Equal(HttpStatusCode.OK, unscopedResponse.StatusCode);
        var unscopedId = ReadResponseId(await unscopedResponse.Content.ReadAsStringAsync());
        Assert.NotEqual(projectBound.Id, unscopedId);
        Assert.Null((await app.GetConversationAsync(
            data.TenantA.Id,
            data.TenantA.Slug,
            unscopedId))!.ProjectId);
    }

    [Fact]
    public async Task DirectConversationMvpRejectsSelfAndCrossTenantRecipients()
    {
        await using var app = await HttpTenantIsolationTestApp.CreateAsync();
        var data = app.Data;

        using var selfContent = JsonContent($$"""{"recipientUserId":"{{data.TenantAOwner.Id:D}}"}""");
        var selfResponse = await app.SendAsync(data.TenantAOwner, data.TenantA.Slug, "/api/conversations/direct", HttpMethod.Post, selfContent);
        Assert.Equal(HttpStatusCode.BadRequest, selfResponse.StatusCode);

        using var crossTenantContent = JsonContent($$"""{"recipientUserId":"{{data.TenantBMember.Id:D}}"}""");
        var crossTenantResponse = await app.SendAsync(data.TenantAOwner, data.TenantA.Slug, "/api/conversations/direct", HttpMethod.Post, crossTenantContent);
        var crossTenantBody = await crossTenantResponse.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.BadRequest, crossTenantResponse.StatusCode);
        Assert.DoesNotContain(data.TenantBMember.DisplayName, crossTenantBody, StringComparison.Ordinal);
        Assert.DoesNotContain(data.TenantBMember.Email, crossTenantBody, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ConversationThreadCreationInheritsParentScopeAndMembers()
    {
        await using var app = await HttpTenantIsolationTestApp.CreateAsync();
        var data = app.Data;

        using var content = JsonContent($$"""
            {"type":"Thread","workspaceId":"{{data.WorkspaceA.Id:D}}","parentConversationId":"{{data.ConversationA.Id:D}}","title":"Thread A","memberUserIds":[]}
            """);
        var response = await app.SendAsync(data.CrossTenantUser, data.TenantA.Slug, "/api/conversations", HttpMethod.Post, content);
        var body = await response.Content.ReadAsStringAsync();
        var threadId = ReadResponseId(body);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("Thread", body, StringComparison.Ordinal);
        Assert.Contains(data.ConversationA.Id.ToString("D"), body, StringComparison.OrdinalIgnoreCase);

        var thread = await app.GetConversationAsync(data.TenantA.Id, data.TenantA.Slug, threadId);
        Assert.NotNull(thread);
        Assert.Equal(ConversationType.Thread, thread.Type);
        Assert.Equal(data.WorkspaceA.Id, thread.WorkspaceId);
        Assert.Null(thread.ProjectId);
        Assert.Equal(data.ConversationA.Id, thread.ParentConversationId);
        Assert.Equal(data.ConversationA.Id, thread.RootConversationId);
        Assert.Equal(
            new[] { data.CrossTenantUser.Id, data.TenantAMember.Id }.Order().ToArray(),
            thread.Members.Select(member => member.UserId).Order().ToArray());
    }

    [Fact]
    [Trait("Scope", "WPC01")]
    public async Task ConversationThreadCreationRejectsChildBeyondReadableDepthWithoutSuccessMutation()
    {
        await using var app = await HttpTenantIsolationTestApp.CreateAsync();
        var data = app.Data;
        var deepestReadableThreadId = await app.AddConversationThreadChainAsync(
            data.TenantA.Id,
            data.TenantA.Slug,
            data.ConversationA.Id,
            data.WorkspaceA.Id,
            data.CrossTenantUser.Id,
            depth: 32);
        var before = await app.GetConversationThreadCreationCountsAsync(
            data.TenantA.Id,
            data.TenantA.Slug);

        using var content = JsonContent($$"""
            {"type":"Thread","workspaceId":"{{data.WorkspaceA.Id:D}}","parentConversationId":"{{deepestReadableThreadId:D}}","title":"unreadable level 33","memberUserIds":[]}
            """);
        using var response = await app.SendAsync(
            data.CrossTenantUser,
            data.TenantA.Slug,
            "/api/conversations",
            HttpMethod.Post,
            content);
        var responseBody = await response.Content.ReadAsStringAsync();
        var after = await app.GetConversationThreadCreationCountsAsync(
            data.TenantA.Id,
            data.TenantA.Slug);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.DoesNotContain("unreadable level 33", responseBody, StringComparison.Ordinal);
        Assert.Equal(before.Conversations, after.Conversations);
        Assert.Equal(before.SuccessAudits, after.SuccessAudits);
    }

    [Fact]
    public async Task ConversationCreateRejectsDisabledTypesAndInvalidThreadBoundariesWithoutBodyLeak()
    {
        await using var app = await HttpTenantIsolationTestApp.CreateAsync();
        var data = app.Data;
        var otherWorkspaceId = await app.AddWorkspaceAsync(data.TenantA.Id, data.TenantA.Slug, data.TenantAOwner.Id);

        foreach (var disabledType in new[] { "CommitteeChannel", "AnnouncementThread", "ExternalSharedChannel", "LegalHoldConversation" })
        {
            using var content = JsonContent($$"""
                {"type":"{{disabledType}}","workspaceId":"{{data.WorkspaceA.Id:D}}","projectId":"{{data.ProjectA.Id:D}}","title":"secret disabled title","memberUserIds":["{{data.TenantAMember.Id:D}}"]}
                """);
            var response = await app.SendAsync(data.TenantAOwner, data.TenantA.Slug, "/api/conversations", HttpMethod.Post, content);
            var body = await response.Content.ReadAsStringAsync();

            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.DoesNotContain("secret disabled title", body, StringComparison.Ordinal);
        }

        await AssertConversationCreateRejectedWithoutLeakAsync(
            app,
            data,
            $$"""{"type":"Thread","workspaceId":"{{data.WorkspaceA.Id:D}}","title":"secret missing parent","memberUserIds":[]}""",
            "secret missing parent");
        await AssertConversationCreateRejectedWithoutLeakAsync(
            app,
            data,
            $$"""{"type":"Thread","workspaceId":"{{data.WorkspaceA.Id:D}}","parentConversationId":"{{Guid.NewGuid():D}}","title":"secret missing parent row","memberUserIds":[]}""",
            "secret missing parent row");
        await AssertConversationCreateRejectedWithoutLeakAsync(
            app,
            data,
            $$"""{"type":"Thread","workspaceId":"{{otherWorkspaceId:D}}","parentConversationId":"{{data.ConversationA.Id:D}}","title":"secret workspace mismatch","memberUserIds":[]}""",
            "secret workspace mismatch");
        await AssertConversationCreateRejectedWithoutLeakAsync(
            app,
            data,
            $$"""{"type":"Thread","workspaceId":"{{data.WorkspaceA.Id:D}}","projectId":"{{data.ProjectA.Id:D}}","parentConversationId":"{{data.ConversationA.Id:D}}","title":"secret project expansion","memberUserIds":[]}""",
            "secret project expansion");
        await AssertConversationCreateRejectedWithoutLeakAsync(
            app,
            data,
            $$"""{"type":"Thread","workspaceId":"{{data.WorkspaceA.Id:D}}","parentConversationId":"{{data.ConversationA.Id:D}}","title":"secret member expansion","memberUserIds":["{{data.Outsider.Id:D}}"]}""",
            "secret member expansion");
    }

    [Fact]
    public async Task RemovedConversationParticipantCannotReadEditOrDeleteExistingMessage()
    {
        await using var app = await HttpTenantIsolationTestApp.CreateAsync();
        var data = app.Data;

        await AssertStatusAsync(app, data.TenantAMember, data.TenantA.Slug, $"/api/conversations/{data.ConversationA.Id}/leave", HttpStatusCode.OK, HttpMethod.Post);

        var deniedRead = await app.SendAsync(data.TenantAMember, data.TenantA.Slug, $"/api/conversations/{data.ConversationA.Id}/messages");
        var deniedReadBody = await deniedRead.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.BadRequest, deniedRead.StatusCode);
        Assert.DoesNotContain(data.MessageA.Body, deniedReadBody, StringComparison.Ordinal);

        using var editContent = JsonContent("""{"body":"A-08 edited body should not be accepted"}""");
        var deniedEdit = await app.SendAsync(data.TenantAMember, data.TenantA.Slug, $"/api/messages/{data.MessageA.Id}", HttpMethod.Patch, editContent);
        var deniedEditBody = await deniedEdit.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.BadRequest, deniedEdit.StatusCode);
        Assert.DoesNotContain(data.MessageA.Body, deniedEditBody, StringComparison.Ordinal);
        Assert.DoesNotContain("A-08 edited body should not be accepted", deniedEditBody, StringComparison.Ordinal);

        var deniedDelete = await app.SendAsync(data.TenantAMember, data.TenantA.Slug, $"/api/messages/{data.MessageA.Id}", HttpMethod.Delete);

        Assert.Equal(HttpStatusCode.BadRequest, deniedDelete.StatusCode);
    }

    [Fact]
    public async Task CommunicationSafetyBaselineEnforcesPostValidationSpamRateLimitAndClosedStates()
    {
        await using var app = await HttpTenantIsolationTestApp.CreateAsync();
        var data = app.Data;

        using var activeContent = JsonContent("""{"body":"B-10 active participant post","attachments":[]}""");
        var activePost = await app.SendAsync(data.CrossTenantUser, data.TenantA.Slug, $"/api/conversations/{data.ConversationA.Id}/messages", HttpMethod.Post, activeContent);
        Assert.Equal(HttpStatusCode.OK, activePost.StatusCode);

        using var emptyContent = JsonContent("""{"body":"   ","attachments":[]}""");
        var emptyPost = await app.SendAsync(data.CrossTenantUser, data.TenantA.Slug, $"/api/conversations/{data.ConversationA.Id}/messages", HttpMethod.Post, emptyContent);
        Assert.Equal(HttpStatusCode.BadRequest, emptyPost.StatusCode);

        using var oversizedContent = JsonContent($$"""{"body":"{{new string('x', 121)}}","attachments":[]}""");
        var oversizedPost = await app.SendAsync(data.CrossTenantUser, data.TenantA.Slug, $"/api/conversations/{data.ConversationA.Id}/messages", HttpMethod.Post, oversizedContent);
        Assert.Equal(HttpStatusCode.BadRequest, oversizedPost.StatusCode);

        await using var duplicateApp = await HttpTenantIsolationTestApp.CreateAsync();
        var duplicateData = duplicateApp.Data;
        using var duplicateOne = JsonContent("""{"body":"B-10 duplicate body","attachments":[]}""");
        var firstDuplicate = await duplicateApp.SendAsync(duplicateData.CrossTenantUser, duplicateData.TenantA.Slug, $"/api/conversations/{duplicateData.ConversationA.Id}/messages", HttpMethod.Post, duplicateOne);
        Assert.Equal(HttpStatusCode.OK, firstDuplicate.StatusCode);
        using var duplicateTwo = JsonContent("""{"body":"B-10 duplicate body","attachments":[]}""");
        var secondDuplicate = await duplicateApp.SendAsync(duplicateData.CrossTenantUser, duplicateData.TenantA.Slug, $"/api/conversations/{duplicateData.ConversationA.Id}/messages", HttpMethod.Post, duplicateTwo);
        var secondDuplicateBody = await secondDuplicate.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.BadRequest, secondDuplicate.StatusCode);
        Assert.DoesNotContain("B-10 duplicate body", secondDuplicateBody, StringComparison.Ordinal);

        await using var rateApp = await HttpTenantIsolationTestApp.CreateAsync();
        var rateData = rateApp.Data;
        for (var index = 0; index < 3; index++)
        {
            using var rateContent = JsonContent($$"""{"body":"B-10 rate {{index}}","attachments":[]}""");
            var response = await rateApp.SendAsync(rateData.CrossTenantUser, rateData.TenantA.Slug, $"/api/conversations/{rateData.ConversationA.Id}/messages", HttpMethod.Post, rateContent);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        using var limitedContent = JsonContent("""{"body":"B-10 rate limited body","attachments":[]}""");
        var limited = await rateApp.SendAsync(rateData.CrossTenantUser, rateData.TenantA.Slug, $"/api/conversations/{rateData.ConversationA.Id}/messages", HttpMethod.Post, limitedContent);
        var limitedBody = await limited.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.BadRequest, limited.StatusCode);
        Assert.DoesNotContain("B-10 rate limited body", limitedBody, StringComparison.Ordinal);

        await app.UpdateConversationAsync(data.TenantA.Id, data.TenantA.Slug, data.ConversationA.Id, conversation => conversation.IsLocked = true);
        using var lockedContent = JsonContent("""{"body":"B-10 locked body","attachments":[]}""");
        var lockedPost = await app.SendAsync(data.CrossTenantUser, data.TenantA.Slug, $"/api/conversations/{data.ConversationA.Id}/messages", HttpMethod.Post, lockedContent);
        var lockedBody = await lockedPost.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.BadRequest, lockedPost.StatusCode);
        Assert.DoesNotContain("B-10 locked body", lockedBody, StringComparison.Ordinal);

        await app.UpdateConversationAsync(data.TenantA.Id, data.TenantA.Slug, data.ConversationA.Id, conversation =>
        {
            conversation.IsLocked = false;
            conversation.IsArchived = true;
        });
        using var archivedContent = JsonContent("""{"body":"B-10 archived body","attachments":[]}""");
        var archivedPost = await app.SendAsync(data.CrossTenantUser, data.TenantA.Slug, $"/api/conversations/{data.ConversationA.Id}/messages", HttpMethod.Post, archivedContent);
        Assert.Equal(HttpStatusCode.BadRequest, archivedPost.StatusCode);

        await app.UpdateConversationAsync(data.TenantA.Id, data.TenantA.Slug, data.ConversationA.Id, conversation =>
        {
            conversation.IsArchived = false;
            conversation.Type = ConversationType.ExternalSharedChannel;
        });
        using var unsupportedContent = JsonContent("""{"body":"B-10 unsupported type body","attachments":[]}""");
        var unsupportedPost = await app.SendAsync(data.CrossTenantUser, data.TenantA.Slug, $"/api/conversations/{data.ConversationA.Id}/messages", HttpMethod.Post, unsupportedContent);
        var unsupportedBody = await unsupportedPost.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.BadRequest, unsupportedPost.StatusCode);
        Assert.DoesNotContain("B-10 unsupported type body", unsupportedBody, StringComparison.Ordinal);

        var auditLogs = await app.ListAuditLogsAsync(data.TenantA.Id, data.TenantA.Slug);
        var auditJson = JsonSerializer.Serialize(auditLogs.Select(log => new { log.Action, log.Summary, log.MetadataJson }));
        Assert.Contains("communication.message_post_denied", auditJson, StringComparison.Ordinal);
        Assert.Contains("communication.rate_limited", JsonSerializer.Serialize(await rateApp.ListAuditLogsAsync(rateData.TenantA.Id, rateData.TenantA.Slug)), StringComparison.Ordinal);
        Assert.Contains("communication.spam_guard_triggered", JsonSerializer.Serialize(await duplicateApp.ListAuditLogsAsync(duplicateData.TenantA.Id, duplicateData.TenantA.Slug)), StringComparison.Ordinal);
        Assert.DoesNotContain("B-10 locked body", auditJson, StringComparison.Ordinal);
        Assert.DoesNotContain("B-10 unsupported type body", auditJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CommunicationEditDeleteReportAndLockStayParticipantBoundedAndMetadataOnly()
    {
        var controls = SecurityArchitectureHttpControlRecorder.Create(GetType(), "KESTREL_CURRENT_CONTROLLERS_INMEMORY_SYNTHETIC_AUTH");
        const string reportRoute = "/api/messages/{messageId}/report";
        await using var app = await HttpTenantIsolationTestApp.CreateAsync();
        var data = app.Data;

        using var editContent = JsonContent("""{"body":"B-10 edited body"}""");
        var edit = await app.SendAsync(data.TenantAMember, data.TenantA.Slug, $"/api/messages/{data.MessageA.Id}", HttpMethod.Patch, editContent);
        Assert.Equal(HttpStatusCode.OK, edit.StatusCode);
        using (var editDocument = JsonDocument.Parse(await edit.Content.ReadAsStringAsync()))
        {
            Assert.Equal(data.MessageA.Id, editDocument.RootElement.GetProperty("id").GetGuid());
            Assert.Equal("B-10 edited body", editDocument.RootElement.GetProperty("body").GetString());
            Assert.True(editDocument.RootElement.GetProperty("editedAt").GetDateTimeOffset() > DateTimeOffset.MinValue);
            Assert.True(editDocument.RootElement.GetProperty("version").GetInt64() > 0);
        }

        using var deniedEditContent = JsonContent("""{"body":"B-10 non-author edit body"}""");
        var deniedEdit = await app.SendAsync(data.CrossTenantUser, data.TenantA.Slug, $"/api/messages/{data.MessageA.Id}", HttpMethod.Patch, deniedEditContent);
        var deniedEditBody = await deniedEdit.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.BadRequest, deniedEdit.StatusCode);
        Assert.DoesNotContain("B-10 edited body", deniedEditBody, StringComparison.Ordinal);
        Assert.DoesNotContain("B-10 non-author edit body", deniedEditBody, StringComparison.Ordinal);

        using var reportContent = JsonContent("""{"reasonCode":"abuse","reason":"raw report text token storage/path DM body"}""");
        var beforeReport = await app.GetPrivateMessagingSnapshotAsync(data.TenantA.Id, data.TenantA.Slug, "communication.message_reported");
        using var report = await app.SendAsync(data.CrossTenantUser, data.TenantA.Slug, $"/api/messages/{data.MessageA.Id}/report", HttpMethod.Post, reportContent);
        Assert.Equal(HttpStatusCode.OK, report.StatusCode);
        using (var reportDocument = JsonDocument.Parse(await report.Content.ReadAsStringAsync()))
        {
            Assert.Equal("OK", reportDocument.RootElement.GetProperty("status").GetString());
            Assert.Single(reportDocument.RootElement.EnumerateObject());
        }
        await AssertPrivateMessagingUnchangedAsync(app, data, "communication.message_reported", beforeReport);
        Assert.Contains(await app.ListAuditLogsAsync(data.TenantA.Id, data.TenantA.Slug),
            log => log.Action == "communication.message_reported" && log.ActorUserId == data.CrossTenantUser.Id && log.EntityId == data.MessageA.Id);
        controls.Observe(report, reportRoute, "AUTHORIZED_SAME_SCOPE", HttpStatusCode.OK,
            responseAssertion: "PARTICIPANT_REPORT_OK_WITH_EXACT_TARGET_AUDIT_AND_UNCHANGED_PRIVATE_STATE");

        var beforeDeniedReport = await app.GetPrivateMessagingSnapshotAsync(data.TenantA.Id, data.TenantA.Slug, "communication.message_report_denied");
        using var deniedReportContent = JsonContent("""{"reasonCode":"abuse","reason":"raw report text token storage/path DM body"}""");
        using var deniedReport = await app.SendAsync(data.TenantAAdmin, data.TenantA.Slug, $"/api/messages/{data.MessageA.Id}/report", HttpMethod.Post, deniedReportContent);
        var deniedReportBody = await deniedReport.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.BadRequest, deniedReport.StatusCode);
        Assert.DoesNotContain(data.MessageA.Body, deniedReportBody, StringComparison.Ordinal);
        await AssertPrivateMessagingErrorAsync(deniedReport, "Message not found.");
        await AssertPrivateMessagingUnchangedAsync(app, data, "communication.message_report_denied", beforeDeniedReport);
        controls.Observe(deniedReport, reportRoute, "SAME_TENANT_RESOURCE", HttpStatusCode.BadRequest,
            responseAssertion: "REPORT_TARGET_HIDDEN_UNCHANGED_PRIVATE_STATE_WITH_EXPECTED_DENIAL_AUDIT");
        await AssertReportScopeAsync(app, data.MessageB.Id, "CROSS_TENANT");
        await app.UpdateConversationMemberAsync(data.TenantA.Id, data.TenantA.Slug, data.ConversationA.Id,
            data.CrossTenantUser.Id, member => member.CanRead = false);
        await AssertReportScopeAsync(app, data.MessageA.Id, "CURRENT_CONVERSATION_AUTHORITY_REVOKED");
        await app.UpdateConversationMemberAsync(data.TenantA.Id, data.TenantA.Slug, data.ConversationA.Id,
            data.CrossTenantUser.Id, member => member.CanRead = true);
        await AssertReportScopeAsync(app, data.MessageA.Id, "AUTHORIZED_RESTORED_SCOPE");

        var deniedAdminLock = await app.SendAsync(data.TenantAAdmin, data.TenantA.Slug, $"/api/conversations/{data.ConversationA.Id}/lock", HttpMethod.Post, JsonContent("""{"reasonCode":"admin-non-participant"}"""));
        var deniedAdminLockBody = await deniedAdminLock.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.BadRequest, deniedAdminLock.StatusCode);
        Assert.DoesNotContain(data.MessageA.Body, deniedAdminLockBody, StringComparison.Ordinal);

        await app.UpdateConversationMemberAsync(data.TenantA.Id, data.TenantA.Slug, data.ConversationA.Id, data.CrossTenantUser.Id, member =>
        {
            member.Role = ConversationMemberRole.Admin;
            member.CanManageMembers = true;
        });

        var lockResponse = await app.SendAsync(data.CrossTenantUser, data.TenantA.Slug, $"/api/conversations/{data.ConversationA.Id}/lock", HttpMethod.Post, JsonContent("""{"reasonCode":"moderation_lock"}"""));
        Assert.Equal(HttpStatusCode.OK, lockResponse.StatusCode);

        using var lockedEditContent = JsonContent("""{"body":"B-10 locked edit body"}""");
        var lockedEdit = await app.SendAsync(data.TenantAMember, data.TenantA.Slug, $"/api/messages/{data.MessageA.Id}", HttpMethod.Patch, lockedEditContent);
        Assert.Equal(HttpStatusCode.BadRequest, lockedEdit.StatusCode);

        var unlockResponse = await app.SendAsync(data.CrossTenantUser, data.TenantA.Slug, $"/api/conversations/{data.ConversationA.Id}/unlock", HttpMethod.Post, JsonContent("""{"reasonCode":"moderation_unlock"}"""));
        Assert.Equal(HttpStatusCode.OK, unlockResponse.StatusCode);

        var deleteResponse = await app.SendAsync(data.CrossTenantUser, data.TenantA.Slug, $"/api/messages/{data.MessageA.Id}", HttpMethod.Delete);
        Assert.Equal(HttpStatusCode.OK, deleteResponse.StatusCode);
        using (var deleteDocument = JsonDocument.Parse(await deleteResponse.Content.ReadAsStringAsync()))
        {
            Assert.Equal("OK", deleteDocument.RootElement.GetProperty("status").GetString());
        }

        var deletedRead = await app.SendAsync(data.CrossTenantUser, data.TenantA.Slug, $"/api/conversations/{data.ConversationA.Id}/messages");
        var deletedReadBody = await deletedRead.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, deletedRead.StatusCode);
        Assert.DoesNotContain("B-10 edited body", deletedReadBody, StringComparison.Ordinal);
        Assert.DoesNotContain(data.MessageA.Body, deletedReadBody, StringComparison.Ordinal);

        var storedMessage = await app.GetMessageAsync(data.TenantA.Id, data.TenantA.Slug, data.MessageA.Id);
        Assert.NotNull(storedMessage);
        Assert.NotNull(storedMessage.DeletedAt);
        Assert.Equal(data.CrossTenantUser.Id, storedMessage.DeletedByUserId);
        Assert.Equal(string.Empty, storedMessage.Body);

        var auditLogs = await app.ListAuditLogsAsync(data.TenantA.Id, data.TenantA.Slug);
        var auditJson = JsonSerializer.Serialize(auditLogs.Select(log => new { log.Action, log.Summary, log.MetadataJson }));
        Assert.Contains("communication.message_edited", auditJson, StringComparison.Ordinal);
        Assert.Contains("communication.message_edit_denied", auditJson, StringComparison.Ordinal);
        Assert.Contains("communication.message_reported", auditJson, StringComparison.Ordinal);
        Assert.Contains("communication.message_report_denied", auditJson, StringComparison.Ordinal);
        Assert.Contains("communication.conversation_locked", auditJson, StringComparison.Ordinal);
        Assert.Contains("communication.message_deleted", auditJson, StringComparison.Ordinal);
        Assert.DoesNotContain("B-10 edited body", auditJson, StringComparison.Ordinal);
        Assert.DoesNotContain("B-10 non-author edit body", auditJson, StringComparison.Ordinal);
        Assert.DoesNotContain("raw report text", auditJson, StringComparison.Ordinal);
        Assert.DoesNotContain(data.FileA.StorageKey, auditJson, StringComparison.Ordinal);
        Assert.DoesNotContain("StudentRecordRestricted", auditJson, StringComparison.Ordinal);
        await controls.SaveAsync();

        async Task AssertReportScopeAsync(HttpTenantIsolationTestApp currentApp, Guid messageId, string control)
        {
            var positive = control == "AUTHORIZED_RESTORED_SCOPE";
            var action = positive ? "communication.message_reported" : "communication.message_report_denied";
            var before = await currentApp.GetPrivateMessagingSnapshotAsync(data.TenantA.Id, data.TenantA.Slug, action);
            using var content = JsonContent("""{"reasonCode":"abuse","reason":"private report retry fixture"}""");
            using var response = await currentApp.SendAsync(data.CrossTenantUser, data.TenantA.Slug,
                $"/api/messages/{messageId:D}/report", HttpMethod.Post, content);
            if (positive)
            {
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                Assert.Single(document.RootElement.EnumerateObject());
                Assert.Equal("OK", document.RootElement.GetProperty("status").GetString());
                Assert.Contains(await currentApp.ListAuditLogsAsync(data.TenantA.Id, data.TenantA.Slug),
                    log => log.Action == action && log.ActorUserId == data.CrossTenantUser.Id && log.EntityId == messageId);
            }
            else
            {
                await AssertPrivateMessagingErrorAsync(response, "Message not found.");
            }
            await AssertPrivateMessagingUnchangedAsync(currentApp, data, action, before);
            controls.Observe(response, reportRoute, control, positive ? HttpStatusCode.OK : HttpStatusCode.BadRequest,
                responseAssertion: positive ? "PARTICIPANT_REPORT_OK_WITH_EXACT_TARGET_AUDIT_AND_UNCHANGED_PRIVATE_STATE"
                    : "REPORT_TARGET_HIDDEN_UNCHANGED_PRIVATE_STATE_WITH_EXPECTED_DENIAL_AUDIT");
        }
    }

    [Fact]
    public async Task ConversationReadCursorMustReferenceMessageInSameConversation()
    {
        await using var app = await HttpTenantIsolationTestApp.CreateAsync();
        var data = app.Data;

        using var content = JsonContent($$"""{"lastReadMessageId":"{{data.MessageB.Id:D}}"}""");
        var response = await app.SendAsync(data.CrossTenantUser, data.TenantA.Slug, $"/api/conversations/{data.ConversationA.Id}/read", HttpMethod.Post, content);
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.DoesNotContain(data.MessageB.Body, body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ParticipantStateIsOwnStateOnlyAndDoesNotExposeOtherParticipantMetadata()
    {
        await using var app = await HttpTenantIsolationTestApp.CreateAsync();
        var data = app.Data;

        var ownState = await app.SendAsync(data.CrossTenantUser, data.TenantA.Slug, $"/api/conversations/{data.ConversationA.Id}/state");
        var ownStateBody = await ownState.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, ownState.StatusCode);
        Assert.Contains($@"""userId"":""{data.CrossTenantUser.Id:D}""", ownStateBody, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(data.TenantAMember.Email, ownStateBody, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(data.MessageA.Body, ownStateBody, StringComparison.Ordinal);

        using var updateContent = JsonContent($$"""
            {"lastReadMessageId":"{{data.MessageA.Id:D}}","unreadCursorMessageId":"{{data.MessageA.Id:D}}","isMuted":true,"isArchived":true}
            """);
        var updateState = await app.SendAsync(data.CrossTenantUser, data.TenantA.Slug, $"/api/conversations/{data.ConversationA.Id}/state", HttpMethod.Patch, updateContent);
        var updateStateBody = await updateState.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, updateState.StatusCode);
        Assert.Contains($@"""lastReadMessageId"":""{data.MessageA.Id:D}""", updateStateBody, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(@"""isMuted"":true", updateStateBody, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(@"""isArchived"":true", updateStateBody, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(data.TenantAMember.Email, updateStateBody, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(data.MessageA.Body, updateStateBody, StringComparison.Ordinal);

        var list = await app.SendAsync(data.CrossTenantUser, data.TenantA.Slug, "/api/conversations");
        var listBody = await list.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        Assert.Contains(@"""isMuted"":true", listBody, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(@"""isArchived"":true", listBody, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(data.TenantAMember.Email, listBody, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    [Trait("Scope", "Issue355")]
    public async Task InboxViewsUseCurrentReadableConversationsAndKeepLaterIndependentFromReadState()
    {
        await using var app = await HttpTenantIsolationTestApp.CreateAsync();
        var data = app.Data;

        using (var mentionContent = JsonContent($$"""
            {"body":"Issue 355 mention","mentionedUserIds":["{{data.CrossTenantUser.Id:D}}"]}
            """))
        using (var mentionResponse = await app.SendAsync(
                   data.TenantAMember,
                   data.TenantA.Slug,
                   $"/api/conversations/{data.ConversationA.Id:D}/messages",
                   HttpMethod.Post,
                   mentionContent))
        {
            Assert.Equal(HttpStatusCode.OK, mentionResponse.StatusCode);
        }

        using (var allResponse = await app.SendAsync(
                   data.CrossTenantUser,
                   data.TenantA.Slug,
                   "/api/conversations?view=All"))
        using (var allDocument = JsonDocument.Parse(await allResponse.Content.ReadAsStringAsync()))
        {
            Assert.Equal(HttpStatusCode.OK, allResponse.StatusCode);
            var root = allDocument.RootElement;
            Assert.Equal(1, root.GetProperty("counts").GetProperty("all").GetInt32());
            Assert.Equal(1, root.GetProperty("counts").GetProperty("unread").GetInt32());
            Assert.Equal(1, root.GetProperty("counts").GetProperty("mentions").GetInt32());
            Assert.Equal(0, root.GetProperty("counts").GetProperty("later").GetInt32());
            Assert.Equal(data.ConversationA.Id, Assert.Single(root.GetProperty("items").EnumerateArray()).GetProperty("id").GetGuid());
        }

        int unreadBeforeLater;
        using (var unreadResponse = await app.SendAsync(
                   data.CrossTenantUser,
                   data.TenantA.Slug,
                   "/api/conversations?view=Unread"))
        using (var unreadDocument = JsonDocument.Parse(await unreadResponse.Content.ReadAsStringAsync()))
        {
            Assert.Equal(HttpStatusCode.OK, unreadResponse.StatusCode);
            unreadBeforeLater = Assert.Single(unreadDocument.RootElement.GetProperty("items").EnumerateArray())
                .GetProperty("unreadCount")
                .GetInt32();
            Assert.True(unreadBeforeLater > 0);
        }

        using (var laterContent = JsonContent("""{"isLater":true}"""))
        using (var laterResponse = await app.SendAsync(
                   data.CrossTenantUser,
                   data.TenantA.Slug,
                   $"/api/conversations/{data.ConversationA.Id:D}/state",
                   HttpMethod.Patch,
                   laterContent))
        using (var laterState = JsonDocument.Parse(await laterResponse.Content.ReadAsStringAsync()))
        {
            Assert.Equal(HttpStatusCode.OK, laterResponse.StatusCode);
            Assert.True(laterState.RootElement.GetProperty("isLater").GetBoolean());
            Assert.Equal(unreadBeforeLater, laterState.RootElement.GetProperty("unreadCount").GetInt32());
            Assert.Equal(JsonValueKind.Null, laterState.RootElement.GetProperty("lastReadMessageId").ValueKind);
        }

        using (var laterListResponse = await app.SendAsync(
                   data.CrossTenantUser,
                   data.TenantA.Slug,
                   "/api/conversations?view=Later"))
        using (var laterList = JsonDocument.Parse(await laterListResponse.Content.ReadAsStringAsync()))
        {
            Assert.Equal(HttpStatusCode.OK, laterListResponse.StatusCode);
            Assert.Equal(1, laterList.RootElement.GetProperty("counts").GetProperty("later").GetInt32());
            var item = Assert.Single(laterList.RootElement.GetProperty("items").EnumerateArray());
            Assert.Equal(data.ConversationA.Id, item.GetProperty("id").GetGuid());
            Assert.True(item.GetProperty("isLater").GetBoolean());
            Assert.Equal(unreadBeforeLater, item.GetProperty("unreadCount").GetInt32());
        }

        using (var deniedListResponse = await app.SendAsync(
                   data.TenantAAdmin,
                   data.TenantA.Slug,
                   "/api/conversations?view=All"))
        {
            var deniedBody = await deniedListResponse.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.OK, deniedListResponse.StatusCode);
            Assert.Contains("\"all\":0", deniedBody, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(data.ConversationA.Title!, deniedBody, StringComparison.Ordinal);
            Assert.DoesNotContain("Issue 355 mention", deniedBody, StringComparison.Ordinal);
            Assert.DoesNotContain(data.ConversationB.Title!, deniedBody, StringComparison.Ordinal);
            Assert.DoesNotContain(data.MessageB.Body, deniedBody, StringComparison.Ordinal);
        }

        using (var invalidViewResponse = await app.SendAsync(
                   data.CrossTenantUser,
                   data.TenantA.Slug,
                   "/api/conversations?view=99"))
        {
            var invalidViewBody = await invalidViewResponse.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.BadRequest, invalidViewResponse.StatusCode);
            Assert.DoesNotContain(data.ConversationA.Title!, invalidViewBody, StringComparison.Ordinal);
            Assert.DoesNotContain("Issue 355 mention", invalidViewBody, StringComparison.Ordinal);
        }
    }

    [Fact]
    [Trait("Scope", "Issue368")]
    public async Task MessageFollowUpsArePrivateIdempotentReauthorizedAndDoNotMutateReadState()
    {
        var controls = SecurityArchitectureHttpControlRecorder.Create(GetType(), "KESTREL_CURRENT_CONTROLLERS_INMEMORY_SYNTHETIC_AUTH");
        const string itemRoute = "/api/me/message-follow-ups/{messageId}";
        const string listRoute = "/api/me/message-follow-ups";
        await using var app = await HttpTenantIsolationTestApp.CreateAsync();
        var data = app.Data;

        using (var readContent = JsonContent($$"""{"lastReadMessageId":"{{data.MessageA.Id:D}}"}"""))
        using (var readResponse = await app.SendAsync(
                   data.CrossTenantUser,
                   data.TenantA.Slug,
                   $"/api/conversations/{data.ConversationA.Id:D}/read",
                   HttpMethod.Post,
                   readContent))
        {
            Assert.Equal(HttpStatusCode.OK, readResponse.StatusCode);
        }

        using var stateBeforeResponse = await app.SendAsync(
            data.CrossTenantUser,
            data.TenantA.Slug,
            $"/api/conversations/{data.ConversationA.Id:D}/state");
        using var stateBefore = JsonDocument.Parse(await stateBeforeResponse.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.OK, stateBeforeResponse.StatusCode);
        var readMessageBefore = stateBefore.RootElement.GetProperty("lastReadMessageId").GetGuid();
        var unreadBefore = stateBefore.RootElement.GetProperty("unreadCount").GetInt32();

        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var saveContent = JsonContent("{}");
            using var saveResponse = await app.SendAsync(
                data.CrossTenantUser,
                data.TenantA.Slug,
                $"/api/me/message-follow-ups/{data.MessageA.Id:D}",
                HttpMethod.Put,
                saveContent);
            using var saved = JsonDocument.Parse(await saveResponse.Content.ReadAsStringAsync());
            Assert.Equal(HttpStatusCode.OK, saveResponse.StatusCode);
            Assert.Equal(data.MessageA.Id, saved.RootElement.GetProperty("messageId").GetGuid());
            Assert.True(saved.RootElement.GetProperty("isSaved").GetBoolean());
            Assert.Equal(1, (await app.GetPrivateMessagingSnapshotAsync(data.TenantA.Id, data.TenantA.Slug, "MessageFollowUpSaveDenied")).SavedCount);
            if (attempt == 0) controls.Observe(saveResponse, itemRoute, "AUTHORIZED_SAME_SCOPE", HttpStatusCode.OK,
                responseAssertion: "OWN_FOLLOW_UP_SAVE_PERSISTED_WITH_EXACT_MESSAGE");
        }

        using (var listResponse = await app.SendAsync(
                   data.CrossTenantUser,
                   data.TenantA.Slug,
                   "/api/me/message-follow-ups?page=1&pageSize=20"))
        using (var list = JsonDocument.Parse(await listResponse.Content.ReadAsStringAsync()))
        {
            Assert.Equal(HttpStatusCode.OK, listResponse.StatusCode);
            Assert.Equal(1, list.RootElement.GetProperty("totalCount").GetInt32());
            var item = Assert.Single(list.RootElement.GetProperty("items").EnumerateArray());
            Assert.Equal(data.MessageA.Id, item.GetProperty("messageId").GetGuid());
            Assert.Equal(data.ConversationA.Id, item.GetProperty("conversationId").GetGuid());
            Assert.Equal(data.MessageA.Body, item.GetProperty("body").GetString());
            controls.Observe(listResponse, listRoute, "AUTHORIZED_SAME_SCOPE", HttpStatusCode.OK,
                responseAssertion: "OWN_FOLLOW_UP_PAGE_HAS_EXACT_CURRENT_MESSAGE_CONVERSATION_AND_BODY");
        }

        using (var otherParticipantList = await app.SendAsync(
                   data.TenantAMember,
                   data.TenantA.Slug,
                   "/api/me/message-follow-ups?page=1&pageSize=20"))
        using (var otherParticipantDocument = JsonDocument.Parse(await otherParticipantList.Content.ReadAsStringAsync()))
        {
            Assert.Equal(HttpStatusCode.OK, otherParticipantList.StatusCode);
            Assert.Equal(0, otherParticipantDocument.RootElement.GetProperty("totalCount").GetInt32());
            Assert.Empty(otherParticipantDocument.RootElement.GetProperty("items").EnumerateArray());
        }

        using (var anchorResponse = await app.SendAsync(
                   data.CrossTenantUser,
                   data.TenantA.Slug,
                   $"/api/conversations/{data.ConversationA.Id:D}/messages?anchorMessageId={data.MessageA.Id:D}"))
        using (var anchorDocument = JsonDocument.Parse(await anchorResponse.Content.ReadAsStringAsync()))
        {
            Assert.Equal(HttpStatusCode.OK, anchorResponse.StatusCode);
            Assert.Contains(
                anchorDocument.RootElement.GetProperty("items").EnumerateArray(),
                item => item.GetProperty("id").GetGuid() == data.MessageA.Id);
        }

        using (var stateAfterSaveResponse = await app.SendAsync(
                   data.CrossTenantUser,
                   data.TenantA.Slug,
                   $"/api/conversations/{data.ConversationA.Id:D}/state"))
        using (var stateAfterSave = JsonDocument.Parse(await stateAfterSaveResponse.Content.ReadAsStringAsync()))
        {
            Assert.Equal(readMessageBefore, stateAfterSave.RootElement.GetProperty("lastReadMessageId").GetGuid());
            Assert.Equal(unreadBefore, stateAfterSave.RootElement.GetProperty("unreadCount").GetInt32());
        }

        var beforeForeignSave = await app.GetPrivateMessagingSnapshotAsync(data.TenantA.Id, data.TenantA.Slug, "MessageFollowUpSaveDenied");
        using (var foreignContent = JsonContent("{}"))
        using (var crossTenantSave = await app.SendAsync(
                   data.CrossTenantUser,
                   data.TenantA.Slug,
                   $"/api/me/message-follow-ups/{data.MessageB.Id:D}",
                   HttpMethod.Put,
                   foreignContent))
        {
            var deniedBody = await crossTenantSave.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.BadRequest, crossTenantSave.StatusCode);
            Assert.DoesNotContain(data.MessageB.Body, deniedBody, StringComparison.Ordinal);
            Assert.DoesNotContain(data.ConversationB.Title!, deniedBody, StringComparison.Ordinal);
            await AssertPrivateMessagingErrorAsync(crossTenantSave, "Message not found.");
            await AssertPrivateMessagingUnchangedAsync(app, data, "MessageFollowUpSaveDenied", beforeForeignSave);
            controls.Observe(crossTenantSave, itemRoute, "CROSS_TENANT", HttpStatusCode.BadRequest,
                responseAssertion: "FOLLOW_UP_HIDDEN_UNCHANGED_PRIVATE_STATE_WITH_EXPECTED_DENIAL_AUDIT");
        }

        var beforeOutsiderSave = await app.GetPrivateMessagingSnapshotAsync(data.TenantA.Id, data.TenantA.Slug, "MessageFollowUpSaveDenied");
        using (var outsiderContent = JsonContent("{}"))
        using (var nonParticipantSave = await app.SendAsync(
                   data.TenantAAdmin,
                   data.TenantA.Slug,
                   $"/api/me/message-follow-ups/{data.MessageA.Id:D}",
                   HttpMethod.Put,
                   outsiderContent))
        {
            var deniedBody = await nonParticipantSave.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.BadRequest, nonParticipantSave.StatusCode);
            Assert.DoesNotContain(data.MessageA.Body, deniedBody, StringComparison.Ordinal);
            Assert.DoesNotContain(data.ConversationA.Title!, deniedBody, StringComparison.Ordinal);
            await AssertPrivateMessagingErrorAsync(nonParticipantSave, "Message not found.");
            await AssertPrivateMessagingUnchangedAsync(app, data, "MessageFollowUpSaveDenied", beforeOutsiderSave);
            controls.Observe(nonParticipantSave, itemRoute, "SAME_TENANT_RESOURCE", HttpStatusCode.BadRequest,
                responseAssertion: "FOLLOW_UP_HIDDEN_UNCHANGED_PRIVATE_STATE_WITH_EXPECTED_DENIAL_AUDIT");
        }

        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var removeResponse = await app.SendAsync(
                data.CrossTenantUser,
                data.TenantA.Slug,
                $"/api/me/message-follow-ups/{data.MessageA.Id:D}",
                HttpMethod.Delete);
            using var removed = JsonDocument.Parse(await removeResponse.Content.ReadAsStringAsync());
            Assert.Equal(HttpStatusCode.OK, removeResponse.StatusCode);
            Assert.False(removed.RootElement.GetProperty("isSaved").GetBoolean());
            Assert.Equal(0, (await app.GetPrivateMessagingSnapshotAsync(data.TenantA.Id, data.TenantA.Slug, "MessageFollowUpRemoveDenied")).SavedCount);
            if (attempt == 0) controls.Observe(removeResponse, itemRoute, "AUTHORIZED_SAME_SCOPE", HttpStatusCode.OK,
                responseAssertion: "OWN_FOLLOW_UP_REMOVAL_PERSISTED");
        }

        using (var resaveContent = JsonContent("{}"))
        using (var resaveResponse = await app.SendAsync(
                   data.CrossTenantUser,
                   data.TenantA.Slug,
                   $"/api/me/message-follow-ups/{data.MessageA.Id:D}",
                   HttpMethod.Put,
                   resaveContent))
        {
            Assert.Equal(HttpStatusCode.OK, resaveResponse.StatusCode);
        }
        await app.UpdateConversationMemberAsync(
            data.TenantA.Id,
            data.TenantA.Slug,
            data.ConversationA.Id,
            data.CrossTenantUser.Id,
            member =>
            {
                member.CanRead = false;
                member.RemovedAt = DateTimeOffset.UtcNow;
            });

        var beforeRevokedList = await app.GetPrivateMessagingSnapshotAsync(data.TenantA.Id, data.TenantA.Slug, "MessageFollowUpRemoveDenied");
        Assert.Equal(1, beforeRevokedList.SavedCount);
        using (var revokedListResponse = await app.SendAsync(
                   data.CrossTenantUser,
                   data.TenantA.Slug,
                   "/api/me/message-follow-ups?page=1&pageSize=20"))
        using (var revokedList = JsonDocument.Parse(await revokedListResponse.Content.ReadAsStringAsync()))
        {
            var revokedBody = await revokedListResponse.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.OK, revokedListResponse.StatusCode);
            Assert.Equal(0, revokedList.RootElement.GetProperty("totalCount").GetInt32());
            Assert.Empty(revokedList.RootElement.GetProperty("items").EnumerateArray());
            Assert.DoesNotContain(data.MessageA.Body, revokedBody, StringComparison.Ordinal);
            Assert.DoesNotContain(data.ConversationA.Title!, revokedBody, StringComparison.Ordinal);
            await AssertPrivateMessagingUnchangedAsync(app, data, "MessageFollowUpRemoveDenied", beforeRevokedList, denialAudit: false);
            controls.Observe(revokedListResponse, listRoute, "CURRENT_CONVERSATION_AUTHORITY_REVOKED", HttpStatusCode.OK,
                responseAssertion: "REVOKED_FOLLOW_UP_PAGE_EMPTY_BODYLESS_WITH_DURABLE_PRIVATE_STATE_UNCHANGED");
        }

        var beforeRevokedRemove = await app.GetPrivateMessagingSnapshotAsync(data.TenantA.Id, data.TenantA.Slug, "MessageFollowUpRemoveDenied");
        using (var revokedRemove = await app.SendAsync(
                   data.CrossTenantUser,
                   data.TenantA.Slug,
                   $"/api/me/message-follow-ups/{data.MessageA.Id:D}",
                   HttpMethod.Delete))
        {
            var deniedBody = await revokedRemove.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.BadRequest, revokedRemove.StatusCode);
            Assert.DoesNotContain(data.MessageA.Body, deniedBody, StringComparison.Ordinal);
            await AssertPrivateMessagingErrorAsync(revokedRemove, "Message not found.");
            await AssertPrivateMessagingUnchangedAsync(app, data, "MessageFollowUpRemoveDenied", beforeRevokedRemove);
            controls.Observe(revokedRemove, itemRoute, "CURRENT_CONVERSATION_AUTHORITY_REVOKED", HttpStatusCode.BadRequest,
                responseAssertion: "FOLLOW_UP_HIDDEN_UNCHANGED_PRIVATE_STATE_WITH_EXPECTED_DENIAL_AUDIT");
        }
        await app.UpdateConversationMemberAsync(data.TenantA.Id, data.TenantA.Slug, data.ConversationA.Id,
            data.CrossTenantUser.Id, member => { member.CanRead = true; member.RemovedAt = null; });
        using (var restoredListResponse = await app.SendAsync(data.CrossTenantUser, data.TenantA.Slug, "/api/me/message-follow-ups?page=1&pageSize=20"))
        using (var restoredList = JsonDocument.Parse(await restoredListResponse.Content.ReadAsStringAsync()))
        {
            Assert.Equal(HttpStatusCode.OK, restoredListResponse.StatusCode);
            Assert.Equal(1, restoredList.RootElement.GetProperty("totalCount").GetInt32());
            var item = Assert.Single(restoredList.RootElement.GetProperty("items").EnumerateArray());
            Assert.Equal(data.MessageA.Id, item.GetProperty("messageId").GetGuid());
            Assert.Equal(data.ConversationA.Id, item.GetProperty("conversationId").GetGuid());
            Assert.Equal(data.MessageA.Body, item.GetProperty("body").GetString());
            controls.Observe(restoredListResponse, listRoute, "AUTHORIZED_RESTORED_SCOPE", HttpStatusCode.OK,
                responseAssertion: "OWN_FOLLOW_UP_PAGE_HAS_EXACT_CURRENT_MESSAGE_CONVERSATION_AND_BODY");
        }
        using (var restoredRemove = await app.SendAsync(data.CrossTenantUser, data.TenantA.Slug,
                   $"/api/me/message-follow-ups/{data.MessageA.Id:D}", HttpMethod.Delete))
        using (var removed = JsonDocument.Parse(await restoredRemove.Content.ReadAsStringAsync()))
        {
            Assert.Equal(HttpStatusCode.OK, restoredRemove.StatusCode);
            Assert.False(removed.RootElement.GetProperty("isSaved").GetBoolean());
            Assert.Equal(0, (await app.GetPrivateMessagingSnapshotAsync(data.TenantA.Id, data.TenantA.Slug, "MessageFollowUpRemoveDenied")).SavedCount);
            controls.Observe(restoredRemove, itemRoute, "AUTHORIZED_RESTORED_SCOPE", HttpStatusCode.OK,
                responseAssertion: "OWN_FOLLOW_UP_REMOVAL_PERSISTED");
        }
        await controls.SaveAsync();
    }

    [Fact]
    public async Task ParticipantStateDeniesNonParticipantsRemovedParticipantsAndCrossConversationCursors()
    {
        var controls = SecurityArchitectureHttpControlRecorder.Create(GetType(), "KESTREL_CURRENT_CONTROLLERS_INMEMORY_SYNTHETIC_AUTH");
        const string route = "/api/conversations/{conversationId}/state";
        await using var app = await HttpTenantIsolationTestApp.CreateAsync();
        var data = app.Data;
        await OwnStateAsync(app, HttpMethod.Get, "AUTHORIZED_SAME_SCOPE", false);
        await OwnStateAsync(app, HttpMethod.Patch, "AUTHORIZED_SAME_SCOPE", true);

        var beforeOutsiderRead = await app.GetPrivateMessagingSnapshotAsync(data.TenantA.Id, data.TenantA.Slug, "ParticipantStateReadDenied");
        using var deniedAdminState = await app.SendAsync(data.TenantAAdmin, data.TenantA.Slug, $"/api/conversations/{data.ConversationA.Id}/state");
        var deniedAdminStateBody = await deniedAdminState.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.BadRequest, deniedAdminState.StatusCode);
        Assert.DoesNotContain(data.MessageA.Body, deniedAdminStateBody, StringComparison.Ordinal);
        Assert.DoesNotContain(data.TenantAMember.Email, deniedAdminStateBody, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("isMuted", deniedAdminStateBody, StringComparison.OrdinalIgnoreCase);
        await AssertPrivateMessagingErrorAsync(deniedAdminState, "Conversation not found.");
        await AssertPrivateMessagingUnchangedAsync(app, data, "ParticipantStateReadDenied", beforeOutsiderRead);
        controls.Observe(deniedAdminState, route, "SAME_TENANT_RESOURCE", HttpStatusCode.BadRequest,
            responseAssertion: "PARTICIPANT_STATE_HIDDEN_UNCHANGED_PRIVATE_STATE_WITH_EXPECTED_DENIAL_AUDIT");

        var beforeOutsiderUpdate = await app.GetPrivateMessagingSnapshotAsync(data.TenantA.Id, data.TenantA.Slug, "ParticipantStateUpdateDenied");
        using var deniedAdminUpdateContent = JsonContent("""{"isMuted":true,"isArchived":true}""");
        using var deniedAdminUpdate = await app.SendAsync(data.TenantAAdmin, data.TenantA.Slug, $"/api/conversations/{data.ConversationA.Id}/state", HttpMethod.Patch, deniedAdminUpdateContent);
        var deniedAdminUpdateBody = await deniedAdminUpdate.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.BadRequest, deniedAdminUpdate.StatusCode);
        Assert.DoesNotContain("isMuted", deniedAdminUpdateBody, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("isArchived", deniedAdminUpdateBody, StringComparison.OrdinalIgnoreCase);
        await AssertPrivateMessagingErrorAsync(deniedAdminUpdate, "Conversation not found.");
        await AssertPrivateMessagingUnchangedAsync(app, data, "ParticipantStateUpdateDenied", beforeOutsiderUpdate);
        controls.Observe(deniedAdminUpdate, route, "SAME_TENANT_RESOURCE", HttpStatusCode.BadRequest,
            responseAssertion: "PARTICIPANT_STATE_HIDDEN_UNCHANGED_PRIVATE_STATE_WITH_EXPECTED_DENIAL_AUDIT");

        using var cursorMismatchContent = JsonContent($$"""{"unreadCursorMessageId":"{{data.MessageB.Id:D}}"}""");
        using var cursorMismatch = await app.SendAsync(data.CrossTenantUser, data.TenantA.Slug, $"/api/conversations/{data.ConversationA.Id}/state", HttpMethod.Patch, cursorMismatchContent);
        var cursorMismatchBody = await cursorMismatch.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.BadRequest, cursorMismatch.StatusCode);
        Assert.DoesNotContain(data.MessageB.Body, cursorMismatchBody, StringComparison.Ordinal);

        await app.UpdateConversationMemberAsync(data.TenantA.Id, data.TenantA.Slug, data.ConversationA.Id, data.CrossTenantUser.Id, member =>
        {
            member.LeftAt = DateTimeOffset.UtcNow;
            member.RemovedAt = DateTimeOffset.UtcNow;
            member.RemovedByUserId = data.TenantAMember.Id;
        });

        var beforeRemovedRead = await app.GetPrivateMessagingSnapshotAsync(data.TenantA.Id, data.TenantA.Slug, "ParticipantStateReadDenied");
        using var deniedRemovedState = await app.SendAsync(data.CrossTenantUser, data.TenantA.Slug, $"/api/conversations/{data.ConversationA.Id}/state");
        var deniedRemovedStateBody = await deniedRemovedState.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.BadRequest, deniedRemovedState.StatusCode);
        Assert.DoesNotContain(data.MessageA.Body, deniedRemovedStateBody, StringComparison.Ordinal);
        Assert.DoesNotContain("lastReadMessageId", deniedRemovedStateBody, StringComparison.OrdinalIgnoreCase);
        await AssertPrivateMessagingErrorAsync(deniedRemovedState, "Conversation not found.");
        await AssertPrivateMessagingUnchangedAsync(app, data, "ParticipantStateReadDenied", beforeRemovedRead);
        controls.Observe(deniedRemovedState, route, "CURRENT_CONVERSATION_AUTHORITY_REVOKED", HttpStatusCode.BadRequest,
            responseAssertion: "PARTICIPANT_STATE_HIDDEN_UNCHANGED_PRIVATE_STATE_WITH_EXPECTED_DENIAL_AUDIT");
        var beforeRemovedUpdate = await app.GetPrivateMessagingSnapshotAsync(data.TenantA.Id, data.TenantA.Slug, "ParticipantStateUpdateDenied");
        using (var removedContent = JsonContent("""{"isMuted":false,"isArchived":false}"""))
        using (var removedUpdate = await app.SendAsync(data.CrossTenantUser, data.TenantA.Slug,
                   $"/api/conversations/{data.ConversationA.Id}/state", HttpMethod.Patch, removedContent))
        {
            await AssertPrivateMessagingErrorAsync(removedUpdate, "Conversation not found.");
            await AssertPrivateMessagingUnchangedAsync(app, data, "ParticipantStateUpdateDenied", beforeRemovedUpdate);
            controls.Observe(removedUpdate, route, "CURRENT_CONVERSATION_AUTHORITY_REVOKED", HttpStatusCode.BadRequest,
                responseAssertion: "PARTICIPANT_STATE_HIDDEN_UNCHANGED_PRIVATE_STATE_WITH_EXPECTED_DENIAL_AUDIT");
        }
        await app.UpdateConversationMemberAsync(data.TenantA.Id, data.TenantA.Slug, data.ConversationA.Id,
            data.CrossTenantUser.Id, member => { member.LeftAt = null; member.RemovedAt = null; member.RemovedByUserId = null; });
        await OwnStateAsync(app, HttpMethod.Get, "AUTHORIZED_RESTORED_SCOPE", true);
        await OwnStateAsync(app, HttpMethod.Patch, "AUTHORIZED_RESTORED_SCOPE", false);
        await controls.SaveAsync();

        async Task OwnStateAsync(HttpTenantIsolationTestApp currentApp, HttpMethod method, string control, bool muted)
        {
            using var content = method == HttpMethod.Patch ? JsonContent(JsonSerializer.Serialize(new { isMuted = muted, isArchived = muted })) : null;
            using var response = await currentApp.SendAsync(data.CrossTenantUser, data.TenantA.Slug,
                $"/api/conversations/{data.ConversationA.Id}/state", method, content);
            await AssertOwnStateAsync(response);
            if (method == HttpMethod.Patch)
            {
                using var persisted = await currentApp.SendAsync(data.CrossTenantUser, data.TenantA.Slug, $"/api/conversations/{data.ConversationA.Id}/state");
                await AssertOwnStateAsync(persisted);
            }
            controls.Observe(response, route, control, HttpStatusCode.OK,
                responseAssertion: "OWN_PARTICIPANT_STATE_CURRENT_FLAGS_WITHOUT_FOREIGN_EMAIL_OR_MESSAGE_BODY");

            async Task AssertOwnStateAsync(HttpResponseMessage actual)
            {
                var body = await actual.Content.ReadAsStringAsync();
                using var document = JsonDocument.Parse(body);
                Assert.Equal(HttpStatusCode.OK, actual.StatusCode);
                Assert.Equal(data.CrossTenantUser.Id, document.RootElement.GetProperty("userId").GetGuid());
                Assert.Equal(data.ConversationA.Id, document.RootElement.GetProperty("conversationId").GetGuid());
                Assert.Equal(muted, document.RootElement.GetProperty("isMuted").GetBoolean());
                Assert.Equal(muted, document.RootElement.GetProperty("isArchived").GetBoolean());
                Assert.DoesNotContain(data.TenantAMember.Email, body, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(data.MessageA.Body, body, StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public async Task MessageNotificationDoesNotEmbedPrivateMessageBody()
    {
        await using var app = await HttpTenantIsolationTestApp.CreateAsync();
        var data = app.Data;
        const string privateMessageBody = "A-08 synthetic private notification body";

        using var sendContent = JsonContent($$"""{"body":"{{privateMessageBody}}","attachments":[]}""");
        var sendResponse = await app.SendAsync(data.CrossTenantUser, data.TenantA.Slug, $"/api/conversations/{data.ConversationA.Id}/messages", HttpMethod.Post, sendContent);

        Assert.Equal(HttpStatusCode.OK, sendResponse.StatusCode);

        var notifications = await app.SendAsync(data.TenantAMember, data.TenantA.Slug, "/api/notifications?page=1&pageSize=20");
        var body = await notifications.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, notifications.StatusCode);
        Assert.Contains("New direct message", body, StringComparison.Ordinal);
        Assert.Contains("You have a new message.", body, StringComparison.Ordinal);
        Assert.DoesNotContain(privateMessageBody, body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TenantHeaderDoesNotGrantAccessWithoutResourceMembership()
    {
        await using var app = await HttpTenantIsolationTestApp.CreateAsync();
        var data = app.Data;

        await AssertWorkspaceProjectionUnavailableOnNonPostgreSqlAsync(
            app,
            data.Outsider,
            data.TenantA.Slug,
            "WorkspaceA",
            "WorkspaceB");
        await AssertStatusAsync(app, data.Outsider, data.TenantA.Slug, $"/api/workspaces/{data.WorkspaceA.Id}", HttpStatusCode.NotFound);
        await AssertStatusAsync(app, data.Outsider, data.TenantA.Slug, $"/api/projects/{data.ProjectA.Id}", HttpStatusCode.NotFound);
        await AssertBadRequestAsync(app, data.Outsider, data.TenantA.Slug, $"/api/conversations/{data.ConversationA.Id}");
        await AssertBadRequestAsync(app, data.Outsider, data.TenantA.Slug, $"/api/files/{data.FileA.Id}/download");
    }

    [Fact]
    public async Task MissingAuthenticationIsRejectedBeforeTenantDataIsReturned()
    {
        await using var app = await HttpTenantIsolationTestApp.CreateAsync();

        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/workspaces");
        request.Headers.TryAddWithoutValidation("X-Tenant-Slug", app.Data.TenantA.Slug);
        var response = await app.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Theory]
    [InlineData("/api/me/tasks")]
    [InlineData("/api/me/tasks/counts")]
    [Trait("Scope", "TaskV1PR04")]
    public async Task MyTasksHttpContractRejectsNulSearchAfterAuthentication(string path)
    {
        await using var app = await HttpTenantIsolationTestApp.CreateAsync();
        var data = app.Data;
        var queryPath = $"{path}?scope=AllWorkspaces&Search=needle%00suffix";

        using (var unauthenticated = new HttpRequestMessage(HttpMethod.Get, queryPath))
        {
            unauthenticated.Headers.TryAddWithoutValidation("X-Tenant-Slug", data.TenantA.Slug);
            using var response = await app.Client.SendAsync(unauthenticated);
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }

        using var rejected = await app.SendAsync(data.TenantAOwner, data.TenantA.Slug, queryPath);
        await AssertMyTasksErrorAsync(rejected, HttpStatusCode.BadRequest, "MY_TASKS_INVALID_QUERY");
        var body = await rejected.Content.ReadAsStringAsync();
        Assert.DoesNotContain("needle", body, StringComparison.Ordinal);
        Assert.DoesNotContain(data.TaskA.Title, body, StringComparison.Ordinal);

        using var valid = await app.SendAsync(
            data.TenantAOwner,
            data.TenantA.Slug,
            $"{path}?scope=AllWorkspaces&Search=needle");
        Assert.Equal(HttpStatusCode.OK, valid.StatusCode);
    }

    [Fact]
    [Trait("Scope", "TaskV1PR04")]
    public async Task MyTasksHttpContractUsesExplicitWorkspaceScopeSafeErrorsAndRevocation()
    {
        var controls = SecurityArchitectureHttpControlRecorder.Create(GetType(), "KESTREL_CURRENT_CONTROLLERS_INMEMORY_SYNTHETIC_AUTH");
        const string tasksRoute = "/api/me/tasks";
        const string countsRoute = "/api/me/tasks/counts";
        await using var app = await HttpTenantIsolationTestApp.CreateAsync();
        var data = app.Data;

        using (var unauthenticated = new HttpRequestMessage(HttpMethod.Get, "/api/me/tasks?view=Created"))
        {
            unauthenticated.Headers.TryAddWithoutValidation("X-Tenant-Slug", data.TenantA.Slug);
            using var response = await app.Client.SendAsync(unauthenticated);
            controls.Observe(response, tasksRoute, "ANONYMOUS", HttpStatusCode.Unauthorized);
        }

        var sole = await app.SendAsync(data.TenantAOwner, data.TenantA.Slug, "/api/me/tasks?view=Created");
        Assert.Equal(HttpStatusCode.OK, sole.StatusCode);
        using (var document = JsonDocument.Parse(await sole.Content.ReadAsStringAsync()))
        {
            Assert.Equal(1, document.RootElement.GetProperty("totalCount").GetInt32());
            Assert.Equal(data.WorkspaceA.Id, document.RootElement.GetProperty("workspaceId").GetGuid());
            Assert.Equal("Created", document.RootElement.GetProperty("view").GetString());
            Assert.Equal("CurrentWorkspace", document.RootElement.GetProperty("scope").GetString());
            var item = Assert.Single(document.RootElement.GetProperty("items").EnumerateArray());
            Assert.Equal(data.TaskA.Id, item.GetProperty("taskId").GetGuid());
            Assert.Equal(JsonValueKind.String, item.GetProperty("kind").ValueKind);
            Assert.Equal(JsonValueKind.String, item.GetProperty("stageCategory").ValueKind);
            Assert.Equal(JsonValueKind.String, item.GetProperty("priority").ValueKind);
            controls.Observe(sole, tasksRoute, "AUTHORIZED_SAME_SCOPE", HttpStatusCode.OK);
        }

        var soleCounts = await app.SendAsync(data.TenantAOwner, data.TenantA.Slug, "/api/me/tasks/counts?view=Created");
        Assert.Equal(HttpStatusCode.OK, soleCounts.StatusCode);
        using (var document = JsonDocument.Parse(await soleCounts.Content.ReadAsStringAsync()))
        {
            Assert.Equal(data.WorkspaceA.Id, document.RootElement.GetProperty("workspaceId").GetGuid());
            Assert.Equal(
                1,
                document.RootElement.GetProperty("views").EnumerateArray()
                    .Single(item => item.GetProperty("view").GetString() == "Created")
                    .GetProperty("count").GetInt32());
            controls.Observe(soleCounts, countsRoute, "AUTHORIZED_SAME_SCOPE", HttpStatusCode.OK);
        }

        await AssertSafeModelBindingErrorAsync(
            await app.SendAsync(data.TenantAOwner, data.TenantA.Slug, "/api/me/tasks?view=999"),
            HttpStatusCode.BadRequest);
        await AssertMyTasksErrorAsync(
            await app.SendAsync(data.CrossTenantUser, data.TenantA.Slug, $"/api/me/tasks?view=Created&projectId={data.ProjectB.Id:D}"),
            HttpStatusCode.NotFound,
            "MY_TASKS_PROJECT_NOT_FOUND", controls, "CROSS_TENANT");
        await AssertMyTasksErrorAsync(
            await app.SendAsync(data.CrossTenantUser, data.TenantA.Slug, $"/api/me/tasks?view=Created&workspaceId={data.WorkspaceB.Id:D}"),
            HttpStatusCode.Forbidden,
            "MY_TASKS_WORKSPACE_FORBIDDEN");

        var projectScopedPath = $"/api/me/tasks?view=Assigned&workspaceId={data.WorkspaceA.Id:D}&projectId={data.ProjectA.Id:D}";
        foreach (var visibleUser in new[] { data.TenantAOwner, data.TenantAAdmin, data.TenantAMember })
        {
            Assert.Equal(
                HttpStatusCode.OK,
                (await app.SendAsync(visibleUser, data.TenantA.Slug, projectScopedPath)).StatusCode);
        }
        await AssertMyTasksErrorAsync(
            await app.SendAsync(data.TenantAStaff, data.TenantA.Slug, projectScopedPath),
            HttpStatusCode.NotFound,
            "MY_TASKS_PROJECT_NOT_FOUND", controls, "SAME_TENANT_RESOURCE");

        await app.AddGroupMemberAsync(
            data.TenantA.Id,
            data.TenantA.Slug,
            data.GroupA.Id,
            data.TenantAGuest.Id);
        Assert.Equal(
            HttpStatusCode.OK,
            (await app.SendAsync(data.TenantAGuest, data.TenantA.Slug, projectScopedPath)).StatusCode);

        await app.AddWorkspaceAsync(data.TenantA.Id, data.TenantA.Slug, data.TenantAOwner.Id);
        await AssertMyTasksErrorAsync(
            await app.SendAsync(data.TenantAOwner, data.TenantA.Slug, "/api/me/tasks?view=Created"),
            HttpStatusCode.BadRequest,
            "MY_TASKS_INVALID_WORKSPACE_SCOPE");

        var explicitWorkspace = await app.SendAsync(
            data.TenantAOwner,
            data.TenantA.Slug,
            $"/api/me/tasks?view=Created&workspaceId={data.WorkspaceA.Id:D}");
        Assert.Equal(HttpStatusCode.OK, explicitWorkspace.StatusCode);

        var allWorkspaces = await app.SendAsync(
            data.TenantAOwner,
            data.TenantA.Slug,
            "/api/me/tasks?view=Created&scope=AllWorkspaces");
        Assert.Equal(HttpStatusCode.OK, allWorkspaces.StatusCode);
        using (var document = JsonDocument.Parse(await allWorkspaces.Content.ReadAsStringAsync()))
        {
            Assert.Equal(1, document.RootElement.GetProperty("totalCount").GetInt32());
            Assert.Equal(2, document.RootElement.GetProperty("availableWorkspaceCount").GetInt32());
        }

        await app.SetWorkspaceMembershipStatusAsync(
            data.TenantA.Id,
            data.TenantA.Slug,
            data.WorkspaceA.Id,
            data.TenantAOwner.Id,
            MembershipStatus.Suspended);

        var afterRevocation = await app.SendAsync(
            data.TenantAOwner,
            data.TenantA.Slug,
            "/api/me/tasks?view=Created&scope=AllWorkspaces");
        Assert.Equal(HttpStatusCode.OK, afterRevocation.StatusCode);
        using (var document = JsonDocument.Parse(await afterRevocation.Content.ReadAsStringAsync()))
        {
            Assert.Equal(0, document.RootElement.GetProperty("totalCount").GetInt32());
            Assert.Empty(document.RootElement.GetProperty("items").EnumerateArray());
            controls.Observe(afterRevocation, tasksRoute, "CURRENT_WORKSPACE_REVOKED_EMPTY_PAGE", HttpStatusCode.OK,
                responseAssertion: "TOTAL_COUNT_ZERO_AND_ITEMS_EMPTY");
        }

        var countsAfterRevocation = await app.SendAsync(
            data.TenantAOwner,
            data.TenantA.Slug,
            "/api/me/tasks/counts?view=Created&scope=AllWorkspaces");
        Assert.Equal(HttpStatusCode.OK, countsAfterRevocation.StatusCode);
        using (var document = JsonDocument.Parse(await countsAfterRevocation.Content.ReadAsStringAsync()))
        {
            Assert.Equal(
                0,
                document.RootElement.GetProperty("views").EnumerateArray()
                    .Single(item => item.GetProperty("view").GetString() == "Created")
                    .GetProperty("count").GetInt32());
            controls.Observe(countsAfterRevocation, countsRoute, "CURRENT_WORKSPACE_REVOKED_ZERO_CREATED_COUNT", HttpStatusCode.OK,
                responseAssertion: "CREATED_VIEW_COUNT_ZERO");
        }

        await AssertMyTasksErrorAsync(
            await app.SendAsync(
                data.TenantAOwner,
                data.TenantA.Slug,
                $"/api/me/tasks?view=Created&workspaceId={data.WorkspaceA.Id:D}"),
            HttpStatusCode.Forbidden,
            "MY_TASKS_WORKSPACE_FORBIDDEN", controls, "CURRENT_WORKSPACE_MEMBERSHIP_REVOKED");
        await controls.SaveAsync();
    }

    [Fact]
    [Trait("Scope", "TaskV1PR07B")]
    public async Task TaskDeadlinePatchIsServerAuthoritativeAndSeparateFromPlannedSchedule()
    {
        await using var app = await HttpTenantIsolationTestApp.CreateAsync();
        var data = app.Data;
        var taskPath = $"/api/tasks/{data.TaskA.Id:D}";

        using var initialResponse = await app.SendAsync(
            data.TenantAOwner,
            data.TenantA.Slug,
            taskPath);
        using var initialDocument = JsonDocument.Parse(
            await initialResponse.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.OK, initialResponse.StatusCode);
        var version = initialDocument.RootElement
            .GetProperty("task")
            .GetProperty("version")
            .GetInt64();

        using (var reviewer = JsonContent(
                   $$"""{"userId":"{{data.TenantAMember.Id:D}}","expectedVersion":{{version}}}"""))
        using (var reviewerResponse = await app.SendAsync(
                   data.TenantAOwner,
                   data.TenantA.Slug,
                   $"{taskPath}/reviewer",
                   HttpMethod.Put,
                   reviewer))
        using (var reviewerDocument = JsonDocument.Parse(
                   await reviewerResponse.Content.ReadAsStringAsync()))
        {
            Assert.Equal(HttpStatusCode.OK, reviewerResponse.StatusCode);
            version = reviewerDocument.RootElement
                .GetProperty("task")
                .GetProperty("version")
                .GetInt64();
        }

        const string deadlineText = "2026-08-03T00:15:00+09:00";
        var expectedDeadline = new DateTimeOffset(
            2026,
            8,
            3,
            0,
            15,
            0,
            TimeSpan.FromHours(9));
        using (var validDeadline = JsonContent(
                   $$"""{"title":"TaskA","description":null,"priority":1,"plannedStartDate":null,"plannedEndDate":null,"progressPercent":0,"expectedVersion":{{version}},"deadlineAt":"{{deadlineText}}"}"""))
        using (var validResponse = await app.SendAsync(
                   data.TenantAOwner,
                   data.TenantA.Slug,
                   taskPath,
                   HttpMethod.Patch,
                   validDeadline))
        using (var validDocument = JsonDocument.Parse(
                   await validResponse.Content.ReadAsStringAsync()))
        {
            Assert.Equal(HttpStatusCode.OK, validResponse.StatusCode);
            var responseDeadline = validDocument.RootElement
                .GetProperty("deadlineAt")
                .GetDateTimeOffset();
            Assert.Equal(expectedDeadline.ToUniversalTime(), responseDeadline);
            Assert.Equal(TimeSpan.Zero, responseDeadline.Offset);
            version = validDocument.RootElement.GetProperty("version").GetInt64();
        }

        var afterValidDeadline = await app.GetTaskMutationStateAsync(
            data.TenantA.Id,
            data.TenantA.Slug,
            data.TaskA.Id);
        Assert.Equal(expectedDeadline.ToUniversalTime(), afterValidDeadline.DeadlineAt);
        Assert.Equal(TimeSpan.Zero, afterValidDeadline.DeadlineAt!.Value.Offset);
        Assert.Equal(version, afterValidDeadline.Version);
        // tasks.notificationsV1 remains disabled in this application's seeded tenant.
        Assert.Equal(0, afterValidDeadline.TaskNotificationCount);

        foreach (var clientHint in new[]
                 {
                     "\"isMajorDeadlineChange\":true",
                     "\"deadlineChangeClassification\":\"None\"",
                     "\"suppressDeadlineNotification\":true"
                 })
        {
            using var untrustedHint = JsonContent(
                $$"""{"title":"TaskA","description":null,"priority":1,"plannedStartDate":null,"plannedEndDate":null,"progressPercent":0,"expectedVersion":{{version}},"deadlineAt":"2026-08-05T00:15:00+09:00",{{clientHint}}}""");
            using var response = await app.SendAsync(
                data.TenantAOwner,
                data.TenantA.Slug,
                taskPath,
                HttpMethod.Patch,
                untrustedHint);

            await AssertSafeRejectedJsonContractAsync(response, HttpStatusCode.BadRequest);
            Assert.Equal(
                afterValidDeadline,
                await app.GetTaskMutationStateAsync(
                    data.TenantA.Id,
                    data.TenantA.Slug,
                    data.TaskA.Id));
        }

        var plannedEnd = new DateOnly(2026, 8, 6);
        using (var plannedEndOnly = JsonContent(
                   $$"""{"plannedStartDate":null,"plannedEndDate":"{{plannedEnd:yyyy-MM-dd}}","milestoneDate":null,"expectedVersion":{{version}}}"""))
        using (var scheduleResponse = await app.SendAsync(
                   data.TenantAOwner,
                   data.TenantA.Slug,
                   $"{taskPath}/schedule",
                   HttpMethod.Patch,
                   plannedEndOnly))
        using (var scheduleDocument = JsonDocument.Parse(
                   await scheduleResponse.Content.ReadAsStringAsync()))
        {
            Assert.Equal(HttpStatusCode.OK, scheduleResponse.StatusCode);
            Assert.Equal(
                plannedEnd,
                DateOnly.FromDateTime(
                    scheduleDocument.RootElement.GetProperty("plannedEndDate").GetDateTime()));
            Assert.False(scheduleDocument.RootElement.TryGetProperty("deadlineAt", out _));
            version = scheduleDocument.RootElement.GetProperty("version").GetInt64();
        }

        var afterPlannedEnd = await app.GetTaskMutationStateAsync(
            data.TenantA.Id,
            data.TenantA.Slug,
            data.TaskA.Id);
        Assert.Equal(expectedDeadline, afterPlannedEnd.DeadlineAt);
        Assert.Equal(plannedEnd, afterPlannedEnd.PlannedEndDate);
        Assert.Equal(version, afterPlannedEnd.Version);
        Assert.Equal(
            afterValidDeadline.TaskNotificationCount,
            afterPlannedEnd.TaskNotificationCount);

        using var deadlineOnSchedule = JsonContent(
            $$"""{"plannedStartDate":null,"plannedEndDate":"2026-08-07","milestoneDate":null,"expectedVersion":{{version}},"deadlineAt":"2026-08-07T00:15:00+09:00"}""");
        using var rejectedSchedule = await app.SendAsync(
            data.TenantAOwner,
            data.TenantA.Slug,
            $"{taskPath}/schedule",
            HttpMethod.Patch,
            deadlineOnSchedule);
        await AssertSafeRejectedJsonContractAsync(
            rejectedSchedule,
            HttpStatusCode.BadRequest);
        Assert.Equal(
            afterPlannedEnd,
            await app.GetTaskMutationStateAsync(
                data.TenantA.Id,
                data.TenantA.Slug,
                data.TaskA.Id));
    }

    [Fact]
    [Trait("Scope", "TaskV1PR03C")]
    public async Task TaskDetailHttpContractUsesCanonicalRoutesSafeErrorsAndBoundedAggregate()
    {
        var controls = SecurityArchitectureHttpControlRecorder.Create(GetType(), "KESTREL_CURRENT_CONTROLLERS_INMEMORY_SYNTHETIC_AUTH");
        const string route = "/api/tasks/{taskItemId}";
        await using var app = await HttpTenantIsolationTestApp.CreateAsync();
        var data = app.Data;
        var expectedRoutes = new[]
        {
            "GET api/tasks/{taskItemId:guid}", "PATCH api/tasks/{taskItemId:guid}",
            "GET api/tasks/{taskItemId:guid}/subtasks", "POST api/tasks/{taskItemId:guid}/subtasks",
            "GET api/tasks/{taskItemId:guid}/checklist", "POST api/tasks/{taskItemId:guid}/checklist",
            "PATCH api/tasks/{taskItemId:guid}/checklist/{itemId:guid}", "DELETE api/tasks/{taskItemId:guid}/checklist/{itemId:guid}", "PUT api/tasks/{taskItemId:guid}/checklist/order",
            "GET api/tasks/{taskItemId:guid}/comments", "POST api/tasks/{taskItemId:guid}/comments",
            "PATCH api/task-comments/{commentId:guid}", "DELETE api/task-comments/{commentId:guid}",
            "GET api/tasks/{taskItemId:guid}/mention-candidates",
            "GET api/projects/{projectId:guid}/task-labels", "POST api/projects/{projectId:guid}/task-labels", "PATCH api/projects/{projectId:guid}/task-labels/{labelId:guid}",
            "POST api/projects/{projectId:guid}/task-labels/{labelId:guid}/archive", "POST api/projects/{projectId:guid}/task-labels/{labelId:guid}/restore",
            "PUT api/tasks/{taskItemId:guid}/labels/{labelId:guid}", "DELETE api/tasks/{taskItemId:guid}/labels/{labelId:guid}",
            "GET api/tasks/{taskItemId:guid}/watch-state", "PUT api/tasks/{taskItemId:guid}/watch", "DELETE api/tasks/{taskItemId:guid}/watch",
            "GET api/tasks/{taskItemId:guid}/activity",
            "GET api/tasks/{taskItemId:guid}/files", "POST api/tasks/{taskItemId:guid}/files", "DELETE api/tasks/{taskItemId:guid}/files/{associationId:guid}",
            "POST api/attachments/{attachmentId:guid}/download-grants", "POST api/attachment-download-grants/{fileDownloadGrantId:guid}/download"
        };
        var routes = app.GetHttpRoutes();
        Assert.All(expectedRoutes, expectedRoute => Assert.Contains(expectedRoute, routes));

        using (var unauthenticated = new HttpRequestMessage(HttpMethod.Get, $"/api/tasks/{data.TaskA.Id:D}"))
        {
            unauthenticated.Headers.TryAddWithoutValidation("X-Tenant-Slug", data.TenantA.Slug);
            var response = await app.Client.SendAsync(unauthenticated);
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            controls.Observe(response, route, "ANONYMOUS", HttpStatusCode.Unauthorized);
        }

        var detailResponse = await app.SendAsync(data.TenantAOwner, data.TenantA.Slug, $"/api/tasks/{data.TaskA.Id:D}");
        var detailJson = await detailResponse.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, detailResponse.StatusCode);
        Assert.DoesNotContain("storageKey", detailJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("filePath", detailJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("tokenHash", detailJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("signedUrl", detailJson, StringComparison.OrdinalIgnoreCase);

        using var detail = JsonDocument.Parse(detailJson);
        var root = detail.RootElement;
        AssertDetailAggregateShape(root, data);
        using (var fileResponse = await app.SendAsync(data.TenantAOwner, data.TenantA.Slug, $"/api/tasks/{data.TaskA.Id:D}/files"))
        {
            Assert.Equal(HttpStatusCode.OK, fileResponse.StatusCode);
            using var filePage = JsonDocument.Parse(await fileResponse.Content.ReadAsStringAsync());
            var embeddedFiles = root.GetProperty("files");
            var file = Assert.Single(embeddedFiles.GetProperty("items").EnumerateArray());
            Assert.Equal(data.FileA.Id, file.GetProperty("fileObjectId").GetGuid());
            Assert.Equal("[redacted:file]", file.GetProperty("fileName").GetString());
            Assert.True(JsonElement.DeepEquals(filePage.RootElement, embeddedFiles));
        }

        var taskVersion = root.GetProperty("task").GetProperty("version").GetInt64();
        Assert.True(taskVersion > 0);
        controls.Observe(detailResponse, route, "AUTHORIZED_SAME_SCOPE", HttpStatusCode.OK,
            responseAssertion: "BOUNDED_TASK_AGGREGATE_WITHOUT_STORAGE_OR_TOKEN_FIELDS");

        using (var invalidUpdate = JsonContent("""{"title":"TaskA","description":null,"priority":1,"plannedStartDate":null,"plannedEndDate":null,"progressPercent":0}"""))
        {
            var response = await app.SendAsync(data.TenantAOwner, data.TenantA.Slug, $"/api/tasks/{data.TaskA.Id:D}", HttpMethod.Patch, invalidUpdate);
            await AssertTaskErrorAsync(response, HttpStatusCode.BadRequest, "TASK_INVALID_EXPECTED_VERSION");
        }

        using (var invalidChecklistOrder = JsonContent("""{"orderedItemIds":[],"expectedTaskVersion":0}"""))
        {
            var response = await app.SendAsync(data.TenantAOwner, data.TenantA.Slug, $"/api/tasks/{data.TaskA.Id:D}/checklist/order", HttpMethod.Put, invalidChecklistOrder);
            await AssertTaskErrorAsync(response, HttpStatusCode.BadRequest, "TASK_INVALID_EXPECTED_VERSION");
        }

        using (var invalidFileAssociation = JsonContent("""{"attachmentId":"00000000-0000-0000-0000-000000000001","expectedVersion":-1}"""))
        {
            var response = await app.SendAsync(data.TenantAOwner, data.TenantA.Slug, $"/api/tasks/{data.TaskA.Id:D}/files", HttpMethod.Post, invalidFileAssociation);
            await AssertTaskErrorAsync(response, HttpStatusCode.BadRequest, "TASK_INVALID_EXPECTED_VERSION");
        }

        using (var staleUpdate = JsonContent("""{"title":"TaskA","description":null,"priority":1,"plannedStartDate":null,"plannedEndDate":null,"progressPercent":0,"expectedVersion":99999}"""))
        {
            var response = await app.SendAsync(data.TenantAOwner, data.TenantA.Slug, $"/api/tasks/{data.TaskA.Id:D}", HttpMethod.Patch, staleUpdate);
            await AssertTaskErrorAsync(response, HttpStatusCode.Conflict, "TASK_STALE_VERSION");
        }

        using (var deniedUpdate = JsonContent($$"""{"title":"TaskA","description":null,"priority":1,"plannedStartDate":null,"plannedEndDate":null,"progressPercent":0,"expectedVersion":{{taskVersion}}}"""))
        {
            var response = await app.SendAsync(data.TenantAMember, data.TenantA.Slug, $"/api/tasks/{data.TaskA.Id:D}", HttpMethod.Patch, deniedUpdate);
            var body = await response.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            Assert.DoesNotContain(data.TaskA.Title, body, StringComparison.Ordinal);
        }

        var crossTenant = await app.SendAsync(data.CrossTenantUser, data.TenantA.Slug, $"/api/tasks/{data.TaskB.Id:D}");
        var crossTenantBody = await crossTenant.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.NotFound, crossTenant.StatusCode);
        Assert.DoesNotContain(data.TaskB.Title, crossTenantBody, StringComparison.Ordinal);
        Assert.DoesNotContain(data.FileB.StorageKey, crossTenantBody, StringComparison.Ordinal);
        await AssertTaskErrorAsync(crossTenant, HttpStatusCode.NotFound, "TASK_NOT_FOUND");
        controls.Observe(crossTenant, route, "CROSS_TENANT", HttpStatusCode.NotFound, "TASK_NOT_FOUND",
            "TASK_HIDDEN_WITHOUT_FOREIGN_TITLE_OR_STORAGE_KEY");

        for (var index = 0; index < 3; index++)
        {
            using var comment = JsonContent($$"""{"bodyPlainText":"contract-rate-{{index}}","isImportant":false}""");
            var response = await app.SendAsync(data.TenantAOwner, data.TenantA.Slug, $"/api/tasks/{data.TaskA.Id:D}/comments", HttpMethod.Post, comment);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        using (var rateLimitedComment = JsonContent("""{"bodyPlainText":"contract-rate-limited","isImportant":false}"""))
        {
            var response = await app.SendAsync(data.TenantAOwner, data.TenantA.Slug, $"/api/tasks/{data.TaskA.Id:D}/comments", HttpMethod.Post, rateLimitedComment);
            var body = await response.Content.ReadAsStringAsync();
            Assert.Equal((HttpStatusCode)429, response.StatusCode);
            Assert.True(response.Headers.TryGetValues("Retry-After", out var retryAfter));
            Assert.True(int.TryParse(Assert.Single(retryAfter), out var retryAfterSeconds) && retryAfterSeconds > 0);
            using var problem = JsonDocument.Parse(body);
            Assert.Equal("TASK_COMMENT_RATE_LIMITED", problem.RootElement.GetProperty("code").GetString());
            Assert.True(problem.RootElement.GetProperty("retryAfterSeconds").GetInt32() > 0);
            Assert.DoesNotContain("StackTrace", body, StringComparison.OrdinalIgnoreCase);
        }
        await controls.SaveAsync();
    }

    [Fact]
    [Trait("Scope", "Issue357")]
    public async Task TaskExecutionScopeHttpContractUsesStrictJsonAndTheManagerOnlySafeBoundary()
    {
        var controls = SecurityArchitectureHttpControlRecorder.Create(GetType(), "KESTREL_CURRENT_CONTROLLERS_INMEMORY_SYNTHETIC_AUTH");
        const string projectRoute = "/api/projects/{projectId}/execution-scope";
        const string taskRoute = "/api/tasks/{taskItemId}/execution-scope";
        await using var app = await HttpTenantIsolationTestApp.CreateAsync();
        var data = app.Data;
        var projectPath = $"/api/projects/{data.ProjectA.Id:D}/execution-scope";
        var taskPath = $"/api/tasks/{data.TaskA.Id:D}/execution-scope";

        var expectedRoutes = new[]
        {
            "GET api/projects/{projectId:guid}/execution-scope",
            "PUT api/projects/{projectId:guid}/execution-scope",
            "GET api/tasks/{taskItemId:guid}/execution-scope",
            "PUT api/tasks/{taskItemId:guid}/execution-scope-override",
            "DELETE api/tasks/{taskItemId:guid}/execution-scope-override",
            "POST api/tasks/{taskItemId:guid}/execution-runs"
        };
        Assert.All(expectedRoutes, route => Assert.Contains(route, app.GetHttpRoutes()));

        using (var anonymous = new HttpRequestMessage(HttpMethod.Get, taskPath))
        {
            anonymous.Headers.TryAddWithoutValidation("X-Tenant-Slug", data.TenantA.Slug);
            using var response = await app.Client.SendAsync(anonymous);
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            controls.Observe(response, taskRoute, "ANONYMOUS", HttpStatusCode.Unauthorized);
        }

        using (var denied = await app.SendAsync(
                   data.TenantAMember,
                   data.TenantA.Slug,
                   projectPath,
                   HttpMethod.Put,
                   JsonContent("""{"webEnabled":true,"projectFilesEnabled":true,"expectedVersion":1}""")))
        {
            var body = await denied.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
            Assert.Contains("TASK_EXECUTION_NOT_FOUND", body, StringComparison.Ordinal);
            Assert.Contains("\"redactionApplied\":true", body, StringComparison.Ordinal);
            Assert.DoesNotContain(data.TaskA.Title, body, StringComparison.Ordinal);
            await AssertTaskErrorAsync(denied, HttpStatusCode.NotFound, "TASK_EXECUTION_NOT_FOUND");
            controls.Observe(denied, projectRoute, "SAME_TENANT_RESOURCE", HttpStatusCode.NotFound, "TASK_EXECUTION_NOT_FOUND");
        }

        using (var crossTenant = await app.SendAsync(
                   data.CrossTenantUser,
                   data.TenantA.Slug,
                   $"/api/tasks/{data.TaskB.Id:D}/execution-scope"))
        {
            var body = await crossTenant.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.NotFound, crossTenant.StatusCode);
            Assert.DoesNotContain(data.TaskB.Title, body, StringComparison.Ordinal);
            Assert.DoesNotContain(data.FileB.StorageKey, body, StringComparison.Ordinal);
            await AssertTaskErrorAsync(crossTenant, HttpStatusCode.NotFound, "TASK_EXECUTION_NOT_FOUND");
            controls.Observe(crossTenant, taskRoute, "CROSS_TENANT", HttpStatusCode.NotFound, "TASK_EXECUTION_NOT_FOUND");
        }

        using (var unknownMember = await app.SendAsync(
                   data.TenantAOwner,
                   data.TenantA.Slug,
                   projectPath,
                   HttpMethod.Put,
                   JsonContent("""{"webEnabled":true,"projectFilesEnabled":false,"expectedVersion":1,"unapprovedSourceSelector":"never"}""")))
        {
            Assert.Equal(HttpStatusCode.BadRequest, unknownMember.StatusCode);
        }

        using (var managerUpdate = await app.SendAsync(
                   data.TenantAOwner,
                   data.TenantA.Slug,
                   projectPath,
                   HttpMethod.Put,
                   JsonContent("""{"webEnabled":true,"projectFilesEnabled":false,"expectedVersion":1}""")))
        using (var document = JsonDocument.Parse(await managerUpdate.Content.ReadAsStringAsync()))
        {
            Assert.Equal(HttpStatusCode.OK, managerUpdate.StatusCode);
            Assert.True(document.RootElement.GetProperty("policy").GetProperty("webEnabled").GetBoolean());
            Assert.False(document.RootElement.GetProperty("policy").GetProperty("projectFilesEnabled").GetBoolean());
            Assert.Equal(2, document.RootElement.GetProperty("version").GetInt64());
            Assert.True(document.RootElement.GetProperty("canManage").GetBoolean());
            controls.Observe(managerUpdate, projectRoute, "AUTHORIZED_SAME_SCOPE", HttpStatusCode.OK);
        }

        using (var inherited = await app.SendAsync(data.TenantAOwner, data.TenantA.Slug, taskPath))
        {
            var body = await inherited.Content.ReadAsStringAsync();
            using var document = JsonDocument.Parse(body);
            Assert.Equal(HttpStatusCode.OK, inherited.StatusCode);
            Assert.Equal("ProjectDefault", document.RootElement.GetProperty("origin").GetString());
            Assert.Equal(2, document.RootElement.GetProperty("projectDefaultVersion").GetInt64());
            Assert.Equal(JsonValueKind.Null, document.RootElement.GetProperty("taskOverrideVersion").ValueKind);
            Assert.True(document.RootElement.GetProperty("effectivePolicy").GetProperty("webEnabled").GetBoolean());
            Assert.False(document.RootElement.GetProperty("effectivePolicy").GetProperty("projectFilesEnabled").GetBoolean());
            Assert.Equal("nextRun", document.RootElement.GetProperty("changesApplyTo").GetString());
            Assert.Equal(JsonValueKind.Null, document.RootElement.GetProperty("latestRun").ValueKind);
            Assert.DoesNotContain("storageKey", body, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("signedUrl", body, StringComparison.OrdinalIgnoreCase);
            controls.Observe(inherited, taskRoute, "AUTHORIZED_SAME_SCOPE", HttpStatusCode.OK);
        }
        await controls.SaveAsync();
    }

    [Fact]
    [Trait("Scope", "Issue369")]
    public async Task TaskActivityHttpContractIsIndependentBoundedStableAndFailClosed()
    {
        var controls = SecurityArchitectureHttpControlRecorder.Create(GetType(), "KESTREL_CURRENT_CONTROLLERS_INMEMORY_SYNTHETIC_AUTH");
        const string route = "/api/tasks/{taskItemId}/activity";
        await using var app = await HttpTenantIsolationTestApp.CreateAsync();
        var data = app.Data;
        var occurredAt = new DateTimeOffset(2026, 8, 24, 3, 0, 0, TimeSpan.Zero);
        var firstId = Guid.Parse("36900000-0000-0000-0000-000000000001");
        var secondId = Guid.Parse("36900000-0000-0000-0000-000000000002");
        var thirdId = Guid.Parse("36900000-0000-0000-0000-000000000003");
        await app.AddTaskActivityAsync(data.TenantA.Id, data.TenantA.Slug, data.TaskA, data.TenantAOwner.Id, firstId, ActivityLogType.Note, "first activity", occurredAt);
        await app.AddTaskActivityAsync(data.TenantA.Id, data.TenantA.Slug, data.TaskA, data.TenantAOwner.Id, secondId, ActivityLogType.Issue, "needs attention", occurredAt);
        await app.AddTaskActivityAsync(data.TenantA.Id, data.TenantA.Slug, data.TaskA, data.TenantAOwner.Id, thirdId, ActivityLogType.StatusUpdate, "status update", occurredAt);
        await app.AddTaskActivityAsync(data.TenantB.Id, data.TenantB.Slug, data.TaskB, data.CrossTenantUser.Id, Guid.NewGuid(), ActivityLogType.Decision, "tenant B secret", occurredAt.AddMinutes(1));

        using (var detailResponse = await app.SendAsync(data.TenantAOwner, data.TenantA.Slug, $"/api/tasks/{data.TaskA.Id:D}"))
        {
            Assert.Equal(HttpStatusCode.OK, detailResponse.StatusCode);
            using var detail = JsonDocument.Parse(await detailResponse.Content.ReadAsStringAsync());
            Assert.False(detail.RootElement.TryGetProperty("activity", out _));
            Assert.True(detail.RootElement.GetProperty("task").TryGetProperty("workflowStageName", out _));
            Assert.True(detail.RootElement.GetProperty("task").TryGetProperty("stageCategory", out _));
        }

        using (var pageOneResponse = await app.SendAsync(data.TenantAOwner, data.TenantA.Slug, $"/api/tasks/{data.TaskA.Id:D}/activity?page=1&pageSize=2"))
        {
            Assert.Equal(HttpStatusCode.OK, pageOneResponse.StatusCode);
            using var pageOne = JsonDocument.Parse(await pageOneResponse.Content.ReadAsStringAsync());
            var root = pageOne.RootElement;
            Assert.Equal(1, root.GetProperty("page").GetInt32());
            Assert.Equal(2, root.GetProperty("pageSize").GetInt32());
            Assert.Equal(3, root.GetProperty("totalCount").GetInt32());
            Assert.True(root.GetProperty("hasMore").GetBoolean());
            var items = root.GetProperty("items").EnumerateArray().ToArray();
            Assert.Equal([thirdId, secondId], items.Select(item => item.GetProperty("id").GetGuid()));
            Assert.Equal("StatusUpdate", items[0].GetProperty("activityType").GetString());
            Assert.Equal(data.TenantAOwner.DisplayName, items[0].GetProperty("author").GetProperty("displayName").GetString());
            controls.Observe(pageOneResponse, route, "AUTHORIZED_SAME_SCOPE", HttpStatusCode.OK,
                responseAssertion: "STABLE_BOUNDED_TASK_ACTIVITY_PAGE_AND_CURRENT_AUTHOR");
        }

        using (var pageTwoResponse = await app.SendAsync(data.TenantAOwner, data.TenantA.Slug, $"/api/tasks/{data.TaskA.Id:D}/activity?page=2&pageSize=2"))
        {
            Assert.Equal(HttpStatusCode.OK, pageTwoResponse.StatusCode);
            using var pageTwo = JsonDocument.Parse(await pageTwoResponse.Content.ReadAsStringAsync());
            Assert.Equal(firstId, Assert.Single(pageTwo.RootElement.GetProperty("items").EnumerateArray()).GetProperty("id").GetGuid());
            Assert.False(pageTwo.RootElement.GetProperty("hasMore").GetBoolean());
        }

        using (var unauthenticated = new HttpRequestMessage(HttpMethod.Get, $"/api/tasks/{data.TaskA.Id:D}/activity"))
        {
            unauthenticated.Headers.TryAddWithoutValidation("X-Tenant-Slug", data.TenantA.Slug);
            using var response = await app.Client.SendAsync(unauthenticated);
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            controls.Observe(response, route, "ANONYMOUS", HttpStatusCode.Unauthorized);
        }

        using (var crossTenantResponse = await app.SendAsync(data.TenantAOwner, data.TenantA.Slug, $"/api/tasks/{data.TaskB.Id:D}/activity"))
        {
            var body = await crossTenantResponse.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.NotFound, crossTenantResponse.StatusCode);
            Assert.DoesNotContain("tenant B secret", body, StringComparison.Ordinal);
            await AssertTaskErrorAsync(crossTenantResponse, HttpStatusCode.NotFound, "TASK_NOT_FOUND");
            controls.Observe(crossTenantResponse, route, "CROSS_TENANT", HttpStatusCode.NotFound, "TASK_NOT_FOUND",
                "TASK_ACTIVITY_HIDDEN_WITHOUT_PROTECTED_ACTIVITY_BODY");
        }

        await app.SetWorkspaceMembershipStatusAsync(data.TenantA.Id, data.TenantA.Slug, data.WorkspaceA.Id,
            data.TenantAOwner.Id, MembershipStatus.Suspended);
        using (var revoked = await app.SendAsync(data.TenantAOwner, data.TenantA.Slug, $"/api/tasks/{data.TaskA.Id:D}/activity"))
        {
            await AssertTaskErrorAsync(revoked, HttpStatusCode.NotFound, "TASK_NOT_FOUND");
            var body = await revoked.Content.ReadAsStringAsync();
            Assert.DoesNotContain("status update", body, StringComparison.Ordinal);
            Assert.DoesNotContain("needs attention", body, StringComparison.Ordinal);
            controls.Observe(revoked, route, "CURRENT_WORKSPACE_MEMBERSHIP_REVOKED", HttpStatusCode.NotFound,
                "TASK_NOT_FOUND", "TASK_ACTIVITY_HIDDEN_WITHOUT_PROTECTED_ACTIVITY_BODY");
        }
        await app.SetWorkspaceMembershipStatusAsync(data.TenantA.Id, data.TenantA.Slug, data.WorkspaceA.Id,
            data.TenantAOwner.Id, MembershipStatus.Active);
        using (var restored = await app.SendAsync(data.TenantAOwner, data.TenantA.Slug,
                   $"/api/tasks/{data.TaskA.Id:D}/activity?page=1&pageSize=2"))
        {
            Assert.Equal(HttpStatusCode.OK, restored.StatusCode);
            using var page = JsonDocument.Parse(await restored.Content.ReadAsStringAsync());
            Assert.Equal(3, page.RootElement.GetProperty("totalCount").GetInt32());
            Assert.Equal([thirdId, secondId], page.RootElement.GetProperty("items").EnumerateArray()
                .Select(item => item.GetProperty("id").GetGuid()));
            controls.Observe(restored, route, "AUTHORIZED_RESTORED_SCOPE", HttpStatusCode.OK,
                responseAssertion: "STABLE_BOUNDED_TASK_ACTIVITY_PAGE_AND_CURRENT_AUTHOR");
        }
        await controls.SaveAsync();
    }

    [Fact]
    [Trait("Scope", "TaskV1PR07B")]
    public async Task RevokedTaskCommentAuthorReceivesSafeForbiddenForCanonicalUpdateAndDelete()
    {
        var controls = SecurityArchitectureHttpControlRecorder.Create(GetType(), "KESTREL_CURRENT_CONTROLLERS_INMEMORY_SYNTHETIC_AUTH");
        const string route = "/api/task-comments/{commentId}";
        await using var app = await HttpTenantIsolationTestApp.CreateAsync();
        var data = app.Data;
        Guid commentId;
        long commentVersion;

        using (var create = JsonContent("""{"bodyPlainText":"author comment","isImportant":false}"""))
        using (var response = await app.SendAsync(data.TenantAMember, data.TenantA.Slug, $"/api/tasks/{data.TaskA.Id:D}/comments", HttpMethod.Post, create))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var created = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            commentId = created.RootElement.GetProperty("id").GetGuid();
            commentVersion = created.RootElement.GetProperty("version").GetInt64();
        }

        using (var update = JsonContent($$"""{"bodyPlainText":"authorized author edit","isImportant":false,"expectedVersion":{{commentVersion}}}"""))
        using (var response = await app.SendAsync(data.TenantAMember, data.TenantA.Slug,
                   $"/api/task-comments/{commentId:D}", HttpMethod.Patch, update))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var edited = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal(commentId, edited.RootElement.GetProperty("id").GetGuid());
            Assert.Equal("authorized author edit", edited.RootElement.GetProperty("bodyPlainText").GetString());
            Assert.Equal(commentVersion + 1, edited.RootElement.GetProperty("version").GetInt64());
            commentVersion++;
            Assert.Equal("authorized author edit", (await app.GetTaskCommentStateAsync(
                data.TenantA.Id, data.TenantA.Slug, commentId)).Body);
            controls.Observe(response, route, "AUTHORIZED_SAME_SCOPE", HttpStatusCode.OK,
                responseAssertion: "AUTHOR_COMMENT_EDIT_PERSISTED_WITH_ADVANCED_VERSION");
        }

        Guid deletedCommentId;
        long deletedCommentVersion;
        using (var create = JsonContent("""{"bodyPlainText":"authorized deletion control","isImportant":false}"""))
        using (var response = await app.SendAsync(data.TenantAMember, data.TenantA.Slug,
                   $"/api/tasks/{data.TaskA.Id:D}/comments", HttpMethod.Post, create))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var created = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            deletedCommentId = created.RootElement.GetProperty("id").GetGuid();
            deletedCommentVersion = created.RootElement.GetProperty("version").GetInt64();
        }
        using (var response = await app.SendAsync(data.TenantAMember, data.TenantA.Slug,
                   $"/api/task-comments/{deletedCommentId:D}?expectedVersion={deletedCommentVersion}", HttpMethod.Delete))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            await app.AssertTaskCommentDeletedAsync(data.TenantA.Id, data.TenantA.Slug, deletedCommentId,
                data.TenantAMember.Id, deletedCommentVersion + 1);
            controls.Observe(response, route, "AUTHORIZED_SAME_SCOPE", HttpStatusCode.OK,
                responseAssertion: "AUTHOR_COMMENT_SOFT_DELETE_PERSISTED_WITH_ADVANCED_VERSION");
        }

        var beforeComment = await app.GetTaskCommentStateAsync(data.TenantA.Id, data.TenantA.Slug, commentId);
        var beforeTask = await app.GetTaskMutationStateAsync(data.TenantA.Id, data.TenantA.Slug, data.TaskA.Id);
        var beforeAuditIds = (await app.ListAuditLogsAsync(data.TenantA.Id, data.TenantA.Slug)).Select(row => row.Id).Order().ToArray();
        var beforeOutboxIds = (await app.ListOutboxEventsAsync(data.TenantA.Id, data.TenantA.Slug)).Select(row => row.Id).Order().ToArray();

        async Task AssertNoDeniedMutationAsync(HttpTenantIsolationTestApp currentApp)
        {
            Assert.Equal(beforeComment, await currentApp.GetTaskCommentStateAsync(data.TenantA.Id, data.TenantA.Slug, commentId));
            Assert.Equal(beforeTask, await currentApp.GetTaskMutationStateAsync(data.TenantA.Id, data.TenantA.Slug, data.TaskA.Id));
            Assert.Equal(beforeAuditIds, (await currentApp.ListAuditLogsAsync(data.TenantA.Id, data.TenantA.Slug)).Select(row => row.Id).Order());
            Assert.Equal(beforeOutboxIds, (await currentApp.ListOutboxEventsAsync(data.TenantA.Id, data.TenantA.Slug)).Select(row => row.Id).Order());
        }

        await app.SetWorkspaceMembershipStatusAsync(
            data.TenantA.Id,
            data.TenantA.Slug,
            data.WorkspaceA.Id,
            data.TenantAMember.Id,
            MembershipStatus.Suspended);

        using (var update = JsonContent($$"""{"bodyPlainText":"must not change","isImportant":true,"expectedVersion":{{commentVersion}}}"""))
        using (var response = await app.SendAsync(data.TenantAMember, data.TenantA.Slug, $"/api/task-comments/{commentId:D}", HttpMethod.Patch, update))
        {
            await AssertTaskErrorAsync(response, HttpStatusCode.Forbidden, "TASK_COMMENT_FORBIDDEN");
            await AssertNoDeniedMutationAsync(app);
            controls.Observe(response, route, "CURRENT_WORKSPACE_MEMBERSHIP_REVOKED", HttpStatusCode.Forbidden,
                "TASK_COMMENT_FORBIDDEN", "UNCHANGED_COMMENT_TASK_AUDIT_OUTBOX_AFTER_AUTHOR_MEMBERSHIP_REVOCATION");
        }

        using (var response = await app.SendAsync(data.TenantAMember, data.TenantA.Slug, $"/api/task-comments/{commentId:D}?expectedVersion={commentVersion}", HttpMethod.Delete))
        {
            await AssertTaskErrorAsync(response, HttpStatusCode.Forbidden, "TASK_COMMENT_FORBIDDEN");
            await AssertNoDeniedMutationAsync(app);
            controls.Observe(response, route, "CURRENT_WORKSPACE_MEMBERSHIP_REVOKED", HttpStatusCode.Forbidden,
                "TASK_COMMENT_FORBIDDEN", "UNCHANGED_COMMENT_TASK_AUDIT_OUTBOX_AFTER_AUTHOR_MEMBERSHIP_REVOCATION");
        }
        await controls.SaveAsync();
    }

    [Fact]
    [Trait("Scope", "TaskV1PR07B")]
    public async Task ImportantOnlyTaskCommentPatchIsRateLimitedWithRetryAfterAndNoPersistenceDelta()
    {
        await using var app = await HttpTenantIsolationTestApp.CreateAsync();
        var data = app.Data;
        var comments = new List<TaskComment>();
        for (var index = 0; index < 4; index++)
        {
            comments.Add(await app.AddTaskCommentAsync(
                data.TenantA.Id,
                data.TenantA.Slug,
                data.TaskA,
                data.TenantAOwner.Id,
                $"important-only-{index}"));
        }

        foreach (var comment in comments.Take(3))
        {
            using var update = JsonContent($$"""{"bodyPlainText":null,"isImportant":true,"expectedVersion":{{comment.VersionNo}}}""");
            using var response = await app.SendAsync(data.TenantAOwner, data.TenantA.Slug, $"/api/task-comments/{comment.Id:D}", HttpMethod.Patch, update);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        var beforeTask = await app.GetTaskMutationStateAsync(data.TenantA.Id, data.TenantA.Slug, data.TaskA.Id);
        var beforeComment = await app.GetTaskCommentStateAsync(data.TenantA.Id, data.TenantA.Slug, comments[3].Id);
        using (var update = JsonContent($$"""{"bodyPlainText":null,"isImportant":true,"expectedVersion":{{comments[3].VersionNo}}}"""))
        using (var response = await app.SendAsync(data.TenantAOwner, data.TenantA.Slug, $"/api/task-comments/{comments[3].Id:D}", HttpMethod.Patch, update))
        {
            Assert.Equal((HttpStatusCode)429, response.StatusCode);
            Assert.True(response.Headers.TryGetValues("Retry-After", out var retryAfter));
            Assert.True(int.TryParse(Assert.Single(retryAfter), out var retryAfterSeconds) && retryAfterSeconds >= 1);
            using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal("TASK_COMMENT_RATE_LIMITED", problem.RootElement.GetProperty("code").GetString());
        }

        Assert.Equal(beforeTask, await app.GetTaskMutationStateAsync(data.TenantA.Id, data.TenantA.Slug, data.TaskA.Id));
        Assert.Equal(beforeComment, await app.GetTaskCommentStateAsync(data.TenantA.Id, data.TenantA.Slug, comments[3].Id));
    }

    [Fact]
    [Trait("Scope", "TaskV1PR07B")]
    public async Task RevokedMemberIsExcludedFromMentionCandidatesAndDirectMentions()
    {
        using var logs = new CapturingRequestLoggerProvider();
        await using var app = await HttpTenantIsolationTestApp.CreateAsync(loggerProvider: logs);
        var data = app.Data;
        Guid commentId;
        long commentVersion;

        using (var create = JsonContent("""{"bodyPlainText":"update target","isImportant":false}"""))
        using (var response = await app.SendAsync(data.TenantAOwner, data.TenantA.Slug, $"/api/tasks/{data.TaskA.Id:D}/comments", HttpMethod.Post, create))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var created = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            commentId = created.RootElement.GetProperty("id").GetGuid();
            commentVersion = created.RootElement.GetProperty("version").GetInt64();
        }

        await app.SetWorkspaceMembershipStatusAsync(
            data.TenantA.Id,
            data.TenantA.Slug,
            data.WorkspaceA.Id,
            data.TenantAMember.Id,
            MembershipStatus.Suspended);

        using (var candidates = await app.SendAsync(data.TenantAOwner, data.TenantA.Slug, $"/api/tasks/{data.TaskA.Id:D}/mention-candidates?query=TenantAMember"))
        {
            Assert.Equal(HttpStatusCode.OK, candidates.StatusCode);
            var body = await candidates.Content.ReadAsStringAsync();
            Assert.DoesNotContain(data.TenantAMember.DisplayName, body, StringComparison.Ordinal);
            using var json = JsonDocument.Parse(body);
            Assert.Equal(0, json.RootElement.GetArrayLength());
        }

        var mentionBody = $"@{{{data.TenantAMember.Id:D}}}";
        using (var create = JsonContent($$"""{"bodyPlainText":"{{mentionBody}}","isImportant":false}"""))
        using (var response = await app.SendAsync(data.TenantAOwner, data.TenantA.Slug, $"/api/tasks/{data.TaskA.Id:D}/comments", HttpMethod.Post, create))
        {
            // Publish only a finite failure class; never render exception text or request data.
            Assert.Empty(MentionFailureClasses(logs));
            await AssertTaskErrorAsync(response, HttpStatusCode.BadRequest, "TASK_MENTION_NOT_ELIGIBLE");
        }

        using (var update = JsonContent($$"""{"bodyPlainText":"please review {{mentionBody}}","isImportant":false,"expectedVersion":{{commentVersion}}}"""))
        using (var response = await app.SendAsync(data.TenantAOwner, data.TenantA.Slug, $"/api/task-comments/{commentId:D}", HttpMethod.Patch, update))
        {
            // Publish only a finite failure class; never render exception text or request data.
            Assert.Empty(MentionFailureClasses(logs));
            await AssertTaskErrorAsync(response, HttpStatusCode.BadRequest, "TASK_MENTION_NOT_ELIGIBLE");
        }
    }

    [Theory]
    [InlineData("regex", "REGEX_TIMEOUT")]
    [InlineData("other", "OTHER_LOGGED_EXCEPTION")]
    [InlineData("wrapped", "OTHER_LOGGED_EXCEPTION")]
    public void MentionFailureDiagnosticsRenderOnlyFiniteExceptionClasses(string kind, string expected)
    {
        using var logs = new CapturingRequestLoggerProvider();
        Exception exception = kind switch
        {
            "regex" => new System.Text.RegularExpressions.RegexMatchTimeoutException("private diagnostic sample"),
            "wrapped" => new InvalidOperationException("private diagnostic sample",
                new System.Text.RegularExpressions.RegexMatchTimeoutException("private nested sample")),
            _ => new InvalidOperationException("private diagnostic sample")
        };
        logs.CreateLogger(nameof(MentionFailureDiagnosticsRenderOnlyFiniteExceptionClasses))
            .LogError(exception, "private formatted sample");

        var failure = Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => Assert.Empty(MentionFailureClasses(logs)));
        Assert.Contains(expected, failure.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("private diagnostic sample", failure.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("private nested sample", failure.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("private formatted sample", failure.Message, StringComparison.Ordinal);
    }

    // Keep only finite labels in assertion output; cumulative logs do not attribute a failing request.
    private static IEnumerable<string> MentionFailureClasses(CapturingRequestLoggerProvider logs) =>
        logs.Entries.Where(row => row.Exception is not null).Select(row =>
            row.Exception is System.Text.RegularExpressions.RegexMatchTimeoutException ? "REGEX_TIMEOUT" : "OTHER_LOGGED_EXCEPTION");

    private static async Task AssertPrivateMessagingErrorAsync(HttpResponseMessage response, string expected)
    {
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Single(document.RootElement.EnumerateObject());
        Assert.Equal(expected, document.RootElement.GetProperty("error").GetString());
    }

    private static async Task AssertPrivateMessagingUnchangedAsync(HttpTenantIsolationTestApp app, TenantIsolationTestData data,
        string denialAction, (string StateDigest, int SavedCount, int DenialAudits) before, bool denialAudit = true)
    {
        var after = await app.GetPrivateMessagingSnapshotAsync(data.TenantA.Id, data.TenantA.Slug, denialAction);
        Assert.Equal(before.StateDigest, after.StateDigest);
        Assert.Equal(before.SavedCount, after.SavedCount);
        Assert.Equal(before.DenialAudits + (denialAudit ? 1 : 0), after.DenialAudits);
    }

    private static async Task AssertOkContainsOnlyAsync(
        HttpTenantIsolationTestApp app,
        User user,
        string tenantSlug,
        string path,
        string expected,
        string unexpected)
    {
        var response = await app.SendAsync(user, tenantSlug, path);
        var body = await response.Content.ReadAsStringAsync();

        Assert.True(response.StatusCode == HttpStatusCode.OK, $"Expected OK from {path}, got {response.StatusCode}: {body}");
        if (!string.IsNullOrEmpty(expected))
        {
            Assert.Contains(expected, body, StringComparison.Ordinal);
        }

        Assert.DoesNotContain(unexpected, body, StringComparison.Ordinal);
    }

    private static async Task AssertWorkspaceProjectionUnavailableOnNonPostgreSqlAsync(
        HttpTenantIsolationTestApp app,
        User user,
        string tenantSlug,
        params string[] hiddenWorkspaceNames)
    {
        using var response = await app.SendAsync(user, tenantSlug, "/api/workspaces");
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        using var document = JsonDocument.Parse(body);
        AssertCompleteErrorEnvelope(
            document.RootElement,
            StatusCodes.Status503ServiceUnavailable,
            "DependencyUnavailable",
            expectedTarget: null);
        Assert.All(hiddenWorkspaceNames, workspaceName =>
            Assert.DoesNotContain(workspaceName, body, StringComparison.Ordinal));
    }

    private static Task AssertBadRequestAsync(
        HttpTenantIsolationTestApp app,
        User user,
        string tenantSlug,
        string path,
        HttpMethod? method = null)
    {
        return AssertStatusAsync(app, user, tenantSlug, path, HttpStatusCode.BadRequest, method);
    }

    private static StringContent JsonContent(string json) => new(json, Encoding.UTF8, "application/json");

    private static async Task<HttpResponseMessage> SendWorkspaceCreateAsync(
        HttpTenantIsolationTestApp app,
        User user,
        string tenantSlug,
        string? idempotencyKey,
        string name)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/workspaces");
        request.Headers.TryAddWithoutValidation("X-Test-User-Id", user.Id.ToString("D"));
        request.Headers.TryAddWithoutValidation("X-Test-Email", user.Email);
        request.Headers.TryAddWithoutValidation("X-Test-System-Role", user.SystemRole.ToString());
        request.Headers.TryAddWithoutValidation("X-Tenant-Slug", tenantSlug);
        if (idempotencyKey is not null)
        {
            request.Headers.TryAddWithoutValidation("Idempotency-Key", idempotencyKey);
        }
        request.Content = JsonContent(JsonSerializer.Serialize(new
        {
            name,
            description = (string?)null,
            icon = (string?)null
        }));
        return await app.Client.SendAsync(request);
    }

    private static void AssertDetailAggregateShape(JsonElement root, TenantIsolationTestData data)
    {
        var task = root.GetProperty("task");
        foreach (var field in new[] { "id", "tenantId", "workspaceId", "projectId", "kind", "parentTaskId", "title", "description", "workflowStageId", "workflowStageName", "stageCategory", "priority", "plannedStartDate", "plannedEndDate", "deadlineAt", "progressPercent", "progressIsDerived", "version", "reviewStatus", "subresources" })
            Assert.True(task.TryGetProperty(field, out _), $"Missing canonical task field '{field}'.");
        Assert.Equal(data.TaskA.Id, task.GetProperty("id").GetGuid());
        Assert.Equal(data.TenantA.Id, task.GetProperty("tenantId").GetGuid());
        Assert.Equal(data.ProjectA.Id, task.GetProperty("projectId").GetGuid());
        Assert.Equal(JsonValueKind.String, task.GetProperty("priority").ValueKind);
        Assert.Equal(JsonValueKind.Number, task.GetProperty("stageCategory").ValueKind);
        Assert.Equal(JsonValueKind.Number, task.GetProperty("reviewStatus").ValueKind);

        foreach (var field in new[] { "relationships", "permissions", "checklist", "labels", "watchState", "subtasks", "comments", "files" })
            Assert.True(root.TryGetProperty(field, out _), $"Missing task detail aggregate field '{field}'.");
        foreach (var field in new[] { "canCreateSubtask", "canCreateChecklistItem", "canUpdateChecklistItems", "canDeleteChecklistItems", "canReorderChecklist", "canCreateComment", "canMarkCommentImportant", "canApplyLabels", "canManageLabelDefinitions", "canAssociateFiles", "canRemoveFiles", "canChangeWatch" })
            Assert.True(root.GetProperty("permissions").TryGetProperty(field, out _), $"Missing task detail permission '{field}'.");
        foreach (var pageName in new[] { "subtasks", "comments", "files" })
        {
            var page = root.GetProperty(pageName);
            foreach (var field in new[] { "items", "page", "pageSize", "totalCount", "hasMore" })
                Assert.True(page.TryGetProperty(field, out _), $"Missing {pageName} page field '{field}'.");
        }
        Assert.Equal(50, root.GetProperty("subtasks").GetProperty("pageSize").GetInt32());
        Assert.Equal(20, root.GetProperty("comments").GetProperty("pageSize").GetInt32());
        Assert.Equal(20, root.GetProperty("files").GetProperty("pageSize").GetInt32());
        Assert.Equal(JsonValueKind.Array, root.GetProperty("watchState").GetProperty("automaticSources").ValueKind);
    }

    private static async Task AssertTaskErrorAsync(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.Equal(status, response.StatusCode);
        using var document = JsonDocument.Parse(body);
        Assert.Equal(code, document.RootElement.GetProperty("error").GetProperty("code").GetString());
        Assert.True(document.RootElement.TryGetProperty("requestId", out _));
    }

    private static async Task AssertTaskNotificationPreferenceErrorAsync(
        HttpResponseMessage response,
        HttpStatusCode status,
        string code,
        long? currentVersion = null,
        bool redacted = false)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.Equal(status, response.StatusCode);
        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        Assert.Equal(code, root.GetProperty("error").GetProperty("code").GetString());
        Assert.Equal(redacted, root.GetProperty("error").GetProperty("redactionApplied").GetBoolean());
        Assert.True(root.TryGetProperty("requestId", out _));
        Assert.DoesNotContain("StackTrace", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SELECT ", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("INSERT INTO", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("UPDATE ", body, StringComparison.OrdinalIgnoreCase);
        Assert.False(root.TryGetProperty("deadlineDigestLocalTime", out _));
        Assert.False(root.TryGetProperty("effectiveDeadlineDigestLocalTime", out _));

        if (currentVersion.HasValue)
        {
            Assert.Equal(currentVersion.Value, root.GetProperty("currentVersion").GetInt64());
            Assert.Equal($"\"{currentVersion.Value}\"", response.Headers.ETag?.Tag);
        }
    }

    private static async Task AssertTaskNotificationPreferenceStateAsync(
        HttpTenantIsolationTestApp app,
        TenantIsolationTestData data,
        string path,
        string? expectedLocalTime,
        long expectedVersion)
    {
        using var response = await app.SendAsync(data.TenantAMember, data.TenantA.Slug, path);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal($"\"{expectedVersion}\"", response.Headers.ETag?.Tag);
        Assert.Equal(expectedVersion, document.RootElement.GetProperty("version").GetInt64());
        if (expectedLocalTime is null)
        {
            Assert.Equal(JsonValueKind.Null, document.RootElement.GetProperty("deadlineDigestLocalTime").ValueKind);
        }
        else
        {
            Assert.Equal(expectedLocalTime, document.RootElement.GetProperty("deadlineDigestLocalTime").GetString());
        }
    }

    private static async Task AssertMyTasksErrorAsync(HttpResponseMessage response, HttpStatusCode status, string code,
        SecurityArchitectureHttpControlRecorder? controls = null, string? control = null)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.Equal(status, response.StatusCode);
        using var document = JsonDocument.Parse(body);
        Assert.Equal(code, document.RootElement.GetProperty("error").GetProperty("code").GetString());
        Assert.True(document.RootElement.TryGetProperty("requestId", out _));
        Assert.DoesNotContain("StackTrace", body, StringComparison.OrdinalIgnoreCase);
        if (controls is not null && control is not null)
            controls.Observe(response, "/api/me/tasks", control, status, code);
    }

    private static async Task AssertSafeModelBindingErrorAsync(HttpResponseMessage response, HttpStatusCode status)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.Equal(status, response.StatusCode);
        using var document = JsonDocument.Parse(body);
        Assert.Equal((int)status, document.RootElement.GetProperty("status").GetInt32());
        Assert.True(document.RootElement.TryGetProperty("traceId", out _));
        Assert.DoesNotContain("StackTrace", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SELECT ", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("INSERT INTO", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("UPDATE ", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("currentVersion", body, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task AssertSafeRejectedJsonContractAsync(
        HttpResponseMessage response,
        HttpStatusCode status)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.Equal(status, response.StatusCode);
        using var document = JsonDocument.Parse(body);
        if (document.RootElement.TryGetProperty("status", out var responseStatus))
        {
            Assert.Equal((int)status, responseStatus.GetInt32());
        }
        Assert.True(
            document.RootElement.TryGetProperty("traceId", out _) ||
            document.RootElement.TryGetProperty("requestId", out _));
        Assert.DoesNotContain("StackTrace", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SELECT ", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("INSERT INTO", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("UPDATE ", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("currentVersion", body, StringComparison.OrdinalIgnoreCase);
    }

    private static Guid ReadResponseId(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.GetProperty("id").GetGuid();
    }

    private static async Task AssertConversationCreateRejectedWithoutLeakAsync(
        HttpTenantIsolationTestApp app,
        TenantIsolationTestData data,
        string json,
        string leakedValue)
    {
        using var content = JsonContent(json);
        var response = await app.SendAsync(data.CrossTenantUser, data.TenantA.Slug, "/api/conversations", HttpMethod.Post, content);
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.DoesNotContain(leakedValue, body, StringComparison.Ordinal);
        Assert.DoesNotContain(data.MessageA.Body, body, StringComparison.Ordinal);
        Assert.DoesNotContain(data.MessageB.Body, body, StringComparison.Ordinal);
    }

    private static async Task AssertStatusAsync(
        HttpTenantIsolationTestApp app,
        User user,
        string tenantSlug,
        string path,
        HttpStatusCode expectedStatus,
        HttpMethod? method = null)
    {
        var response = await app.SendAsync(user, tenantSlug, path, method);
        Assert.Equal(expectedStatus, response.StatusCode);
    }

    private sealed class HttpTenantIsolationTestApp : IAsyncDisposable
    {
        private HttpTenantIsolationTestApp(WebApplication app, HttpClient client, TenantIsolationTestData data,
            AdminPolicyObservationHandler? adminPolicyObserver)
        {
            App = app;
            Client = client;
            Data = data;
            _adminPolicyObserver = adminPolicyObserver;
        }

        private WebApplication App { get; }
        public HttpClient Client { get; }
        public TenantIsolationTestData Data { get; }
        private readonly AdminPolicyObservationHandler? _adminPolicyObserver;

        public static async Task<HttpTenantIsolationTestApp> CreateAsync(
            bool workspaceInitializationAvailable = false,
            bool enableCsrfProtection = false,
            bool captureAdminPolicyDecisions = false,
            ILoggerProvider? loggerProvider = null)
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                EnvironmentName = Environments.Development
            });
            builder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");
            builder.Logging.ClearProviders();
            if (loggerProvider is not null)
                builder.Logging.AddProvider(loggerProvider);
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Tenancy:AppMode"] = "SaaS",
                ["Tenancy:TenantResolutionStrategy"] = "HeaderForDevelopmentOnly",
                ["Tenancy:AllowDevelopmentHeaderTenantResolution"] = "true",
                ["Tenancy:AllowDevelopmentHeaderInProduction"] = "false",
                ["Tenancy:DevelopmentTenantHeaderName"] = "X-Tenant-Slug",
                ["Security:CookieSecurePolicy"] = "SameAsRequest",
                ["Security:RequireHttps"] = "false",
                ["Security:EnableHsts"] = "false",
                ["Security:EnableCsrfProtection"] = enableCsrfProtection.ToString(),
                ["Security:EnableRateLimiting"] = "false",
                ["CommunicationSafety:MaxMessageLength"] = "120",
                ["CommunicationSafety:MaxAttachmentsPerMessage"] = "2",
                ["CommunicationSafety:MaxPostsPerMinutePerUser"] = "3",
                ["CommunicationSafety:MaxPostsPerMinutePerConversation"] = "30",
                ["CommunicationSafety:MaxThreadCreatesPerMinutePerUser"] = "3",
                ["CommunicationSafety:MaxReportsPerHourPerUser"] = "3",
                ["CommunicationSafety:DuplicatePostWindowSeconds"] = "60",
                ["FileStorage:Provider"] = "LocalFileSystem",
                ["FileStorage:RootPath"] = Path.Combine(Path.GetTempPath(), "coglatas-http-tenant-tests", Guid.NewGuid().ToString("N")),
                ["FileStorage:MaxFileSizeBytes"] = "10485760",
                ["FileStorage:AllowedExtensions:0"] = ".txt",
                ["FileStorage:AllowedContentTypes:0"] = "text/plain"
            });

            builder.Services
                .AddApplication()
                .AddWebServices(builder.Configuration);
            builder.Services.AddControllers().AddApplicationPart(typeof(WorkspacesController).Assembly);
            builder.Services
                .AddAuthentication(TestAuthHandler.SchemeName)
                .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(TestAuthHandler.SchemeName, _ => { });
            builder.Services.AddAuthorization();
            var adminPolicyObserver = captureAdminPolicyDecisions ? new AdminPolicyObservationHandler() : null;
            if (adminPolicyObserver is not null)
                builder.Services.AddSingleton<IAuthorizationMiddlewareResultHandler>(adminPolicyObserver);
            var databaseName = Guid.NewGuid().ToString("N");
            builder.Services.AddDbContext<AppDbContext>(options =>
                options.UseInMemoryDatabase(databaseName));
            AddInfrastructureLikeServices(builder.Services, builder.Configuration);
            if (workspaceInitializationAvailable)
            {
                builder.Services.AddScoped<IWorkspaceRequiredInitialization, NoopWorkspaceInitializationForCoordinatorTests>();
            }

            var app = builder.Build();
            app.UseMiddleware<GlobalExceptionHandlingMiddleware>();
            app.UseMiddleware<WpcApiContractMiddleware>();
            app.UseMiddleware<TenantResolutionMiddleware>();
            app.UseAuthentication();
            if (enableCsrfProtection)
            {
                app.Services.GetRequiredService<CsrfProtectionState>().MarkMiddlewareActive();
                app.UseMiddleware<CsrfProtectionMiddleware>();
            }
            app.UseAuthorization();
            app.MapControllers();

            await app.StartAsync();

            TenantIsolationTestData data;
            await using (var scope = app.Services.CreateAsyncScope())
            {
                var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var currentTenant = scope.ServiceProvider.GetRequiredService<CurrentTenantService>();
                data = await TenantIsolationTestData.SeedAsync(dbContext, currentTenant);
            }

            var addresses = app.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()?.Addresses;
            var address = addresses?.Single() ?? throw new InvalidOperationException("Test server address was not available.");
            return new HttpTenantIsolationTestApp(app, new HttpClient { BaseAddress = new Uri(address) }, data, adminPolicyObserver);
        }

        public Task<HttpResponseMessage> SendAsync(User user, string tenantSlug, string path, HttpMethod? method = null, HttpContent? content = null)
        {
            var request = new HttpRequestMessage(method ?? HttpMethod.Get, path);
            request.Headers.TryAddWithoutValidation("X-Test-User-Id", user.Id.ToString("D"));
            request.Headers.TryAddWithoutValidation("X-Test-Email", user.Email);
            request.Headers.TryAddWithoutValidation("X-Test-System-Role", user.SystemRole.ToString());
            request.Headers.TryAddWithoutValidation("X-Tenant-Slug", tenantSlug);
            if (_adminPolicyObserver is not null)
                request.Headers.Add(AdminPolicyObservationHandler.Header, Guid.NewGuid().ToString("D"));
            request.Content = content;
            return Client.SendAsync(request);
        }

        public void AssertAdminPolicyDecision(HttpResponseMessage response, User actor, bool success)
        {
            var observer = _adminPolicyObserver ?? throw new InvalidOperationException("Admin policy observer unavailable.");
            var identity = Guid.Parse(Assert.Single(response.RequestMessage!.Headers.GetValues(AdminPolicyObservationHandler.Header)));
            var decision = observer.Take(identity);
            Assert.Equal(actor.Id.ToString("D"), decision.Subject);
            Assert.True(decision.Authenticated);
            Assert.Equal(success, decision.Succeeded);
            Assert.Equal(!success, decision.Forbidden);
            Assert.False(decision.Challenged);
            Assert.Equal(["PlatformAdmin", "SystemAdmin"], decision.AllowedRoles);
            Assert.Equal(success ? 0 : 1, decision.FailedRoleRequirementCount);
            Assert.Equal(success ? 0 : 1, decision.FailedRequirementCount);
        }

        public IReadOnlySet<string> GetHttpRoutes() => App.Services.GetServices<EndpointDataSource>()
            .SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>()
            .SelectMany(endpoint => (endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? [])
                .Select(method => $"{method} {endpoint.RoutePattern.RawText}"))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        public async Task SeedAdminInvitesAsync()
        {
            await using var scope = App.Services.CreateAsyncScope();
            var currentTenant = scope.ServiceProvider.GetRequiredService<CurrentTenantService>();
            currentTenant.SetPlatformScope();
            var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            foreach (var (tenant, workspace, email) in new[]
            {
                (Data.TenantA, Data.WorkspaceA, "invite-alpha@example.invalid"),
                (Data.TenantB, Data.WorkspaceB, "invite-beta@example.invalid")
            })
            {
                dbContext.Invites.Add(new Invite
                {
                    Id = Guid.NewGuid(), TenantId = tenant.Id, WorkspaceId = workspace.Id,
                    Email = email, NormalizedEmail = email.ToUpperInvariant(),
                    TokenHash = "synthetic-invite-secret", Role = WorkspaceRole.Member,
                    ExpiresAt = DateTimeOffset.UtcNow.AddDays(1), InvitedByUserId = Data.PlatformAdmin.Id
                });
            }
            await dbContext.SaveChangesAsync();
        }

        public async Task<IReadOnlyList<AuditLog>> ListAuditLogsAsync(Guid tenantId, string tenantSlug)
        {
            await using var scope = App.Services.CreateAsyncScope();
            var currentTenant = scope.ServiceProvider.GetRequiredService<CurrentTenantService>();
            currentTenant.SetTenant(tenantId, tenantSlug);
            var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            return await dbContext.AuditLogs.AsNoTracking().ToListAsync();
        }

        public async Task<IReadOnlyList<SecurityEvent>> ListSecurityEventsAsync(Guid tenantId, string tenantSlug)
        {
            await using var scope = App.Services.CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService<CurrentTenantService>().SetTenant(tenantId, tenantSlug);
            var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            return await dbContext.SecurityEvents.AsNoTracking().ToListAsync();
        }

        public int FileStorageOpenReadCount => App.Services.GetRequiredService<FileStorageReadObserver>().Count;

        public async Task<int> CountWorkspacesAsync(Guid tenantId, string tenantSlug, string name)
        {
            await using var scope = App.Services.CreateAsyncScope();
            var currentTenant = scope.ServiceProvider.GetRequiredService<CurrentTenantService>();
            currentTenant.SetTenant(tenantId, tenantSlug);
            var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            return await dbContext.Workspaces.CountAsync(item => item.Name == name);
        }

        public async Task<Guid> AddConversationThreadChainAsync(
            Guid tenantId,
            string tenantSlug,
            Guid rootConversationId,
            Guid workspaceId,
            Guid userId,
            int depth)
        {
            await using var scope = App.Services.CreateAsyncScope();
            var currentTenant = scope.ServiceProvider.GetRequiredService<CurrentTenantService>();
            currentTenant.SetTenant(tenantId, tenantSlug);
            var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var parentId = rootConversationId;

            for (var level = 1; level <= depth; level++)
            {
                var conversation = new Conversation
                {
                    TenantId = tenantId,
                    WorkspaceId = workspaceId,
                    Type = ConversationType.Thread,
                    Title = $"Depth {level}",
                    ParentConversationId = parentId,
                    RootConversationId = rootConversationId,
                    CreatedByUserId = userId
                };
                dbContext.Conversations.Add(conversation);
                dbContext.ConversationMembers.Add(new ConversationMember
                {
                    TenantId = tenantId,
                    ConversationId = conversation.Id,
                    UserId = userId,
                    Role = ConversationMemberRole.Member,
                    CanRead = true,
                    CanPost = true,
                    CanCreateThread = true,
                    JoinedAt = DateTimeOffset.UtcNow
                });
                parentId = conversation.Id;
            }

            await dbContext.SaveChangesAsync();
            return parentId;
        }

        public async Task<(int Conversations, int SuccessAudits)> GetConversationThreadCreationCountsAsync(
            Guid tenantId,
            string tenantSlug)
        {
            await using var scope = App.Services.CreateAsyncScope();
            var currentTenant = scope.ServiceProvider.GetRequiredService<CurrentTenantService>();
            currentTenant.SetTenant(tenantId, tenantSlug);
            var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            return (
                await dbContext.Conversations.CountAsync(),
                await dbContext.AuditLogs.CountAsync(log => log.Action == "ConversationThreadCreated"));
        }

        public async Task<(int Workspaces, int WorkspaceMembers, int Conversations, int ConversationMembers, int Audits, int Outbox, int Idempotency)>
            GetWorkspaceCreateCountsAsync(Guid tenantId, string tenantSlug)
        {
            await using var scope = App.Services.CreateAsyncScope();
            var currentTenant = scope.ServiceProvider.GetRequiredService<CurrentTenantService>();
            currentTenant.SetTenant(tenantId, tenantSlug);
            var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            return (
                await dbContext.Workspaces.CountAsync(),
                await dbContext.WorkspaceMembers.CountAsync(),
                await dbContext.Conversations.CountAsync(),
                await dbContext.ConversationMembers.CountAsync(),
                await dbContext.AuditLogs.CountAsync(),
                await dbContext.OutboxEvents.CountAsync(),
                await dbContext.IdempotencyRecords.CountAsync());
        }

        public async Task BlockTaskAndAddArtifactAsync(
            Guid tenantId,
            string tenantSlug,
            Guid taskId,
            Guid actorUserId,
            string artifactName)
        {
            await using var scope = App.Services.CreateAsyncScope();
            var currentTenant = scope.ServiceProvider.GetRequiredService<CurrentTenantService>();
            currentTenant.SetTenant(tenantId, tenantSlug);
            var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var task = await dbContext.TaskItems.SingleAsync(item => item.Id == taskId);
            task.IsBlocked = true;
            dbContext.Artifacts.Add(new Artifact
            {
                TenantId = tenantId,
                ProjectId = task.ProjectId,
                TaskItemId = task.Id,
                Name = artifactName,
                CreatedByUserId = actorUserId
            });
            await dbContext.SaveChangesAsync();
        }

        public async Task<PlanningProjectGraph> AddPlanningProjectGraphAsync(
                Guid tenantId,
                string tenantSlug,
                Guid workspaceId,
                Guid groupId,
                Guid ownerUserId,
                Guid relationshipUserId,
                IReadOnlyCollection<Guid> staleConversationMemberUserIds,
                ProjectStatus status = ProjectStatus.Planning)
        {
            await using var scope = App.Services.CreateAsyncScope();
            var currentTenant = scope.ServiceProvider.GetRequiredService<CurrentTenantService>();
            currentTenant.SetTenant(tenantId, tenantSlug);
            var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var project = new Project
            {
                TenantId = tenantId,
                WorkspaceId = workspaceId,
                GroupId = groupId,
                OwnerUserId = ownerUserId,
                CreatedByUserId = ownerUserId,
                Name = $"WPC draft {Guid.NewGuid():N}",
                Slug = $"wpc-draft-{Guid.NewGuid():N}",
                Description = "WPC planning project",
                Status = status
            };
            var task = new TaskItem
            {
                TenantId = tenantId,
                WorkspaceId = workspaceId,
                ProjectId = project.Id,
                CreatedByUserId = ownerUserId,
                Title = "WPC draft task",
                PrimaryAssigneeUserId = relationshipUserId
            };
            var artifact = new Artifact
            {
                TenantId = tenantId,
                ProjectId = project.Id,
                TaskItemId = task.Id,
                CreatedByUserId = ownerUserId,
                Name = "WPC draft artifact"
            };
            var activityLog = new ActivityLog
            {
                TenantId = tenantId,
                ProjectId = project.Id,
                TaskItemId = task.Id,
                AuthorUserId = ownerUserId,
                ActivityType = ActivityLogType.Note,
                Body = "WPC draft activity",
                OccurredAt = DateTimeOffset.UtcNow
            };
            var comment = new Comment
            {
                TenantId = tenantId,
                WorkspaceId = workspaceId,
                AuthorUserId = ownerUserId,
                TargetType = CommentTargetType.Project,
                TargetId = project.Id,
                Body = "WPC draft comment"
            };
            var conversation = new Conversation
            {
                TenantId = tenantId,
                WorkspaceId = workspaceId,
                ProjectId = project.Id,
                Type = ConversationType.ProjectChannel,
                Title = "WPC protected draft conversation",
                CreatedByUserId = ownerUserId
            };
            var message = new Message
            {
                TenantId = tenantId,
                WorkspaceId = workspaceId,
                ConversationId = conversation.Id,
                AuthorUserId = ownerUserId,
                Body = "WPC protected draft message"
            };
            dbContext.Projects.Add(project);
            dbContext.ProjectMembers.Add(new ProjectMember
            {
                TenantId = tenantId,
                ProjectId = project.Id,
                UserId = ownerUserId,
                Role = ProjectRole.Owner,
                JoinedAt = DateTimeOffset.UtcNow
            });
            dbContext.TaskItems.Add(task);
            dbContext.Artifacts.Add(artifact);
            dbContext.ActivityLogs.Add(activityLog);
            dbContext.Comments.Add(comment);
            dbContext.Conversations.Add(conversation);
            foreach (var memberUserId in staleConversationMemberUserIds.Append(ownerUserId).Distinct())
            {
                dbContext.ConversationMembers.Add(new ConversationMember
                {
                    TenantId = tenantId,
                    ConversationId = conversation.Id,
                    UserId = memberUserId,
                    Role = memberUserId == ownerUserId
                        ? ConversationMemberRole.Admin
                        : ConversationMemberRole.Member,
                    CanRead = true,
                    CanPost = true,
                    CanCreateThread = true,
                    JoinedAt = DateTimeOffset.UtcNow
                });
            }
            dbContext.Messages.Add(message);
            await dbContext.SaveChangesAsync();
            return new PlanningProjectGraph(project, task, artifact, activityLog, comment, conversation, message);
        }

        public async Task<(ProjectStatus Status, DateTimeOffset? DeletedAt)> GetProjectLifecycleAsync(
            Guid tenantId,
            string tenantSlug,
            Guid projectId)
        {
            await using var scope = App.Services.CreateAsyncScope();
            var currentTenant = scope.ServiceProvider.GetRequiredService<CurrentTenantService>();
            currentTenant.SetTenant(tenantId, tenantSlug);
            var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var project = await dbContext.Projects
                .AsNoTracking()
                .SingleAsync(item => item.Id == projectId);
            return (project.Status, project.DeletedAt);
        }

        public async Task<Conversation> AddProjectBoundDirectConversationAsync(
            Guid tenantId,
            string tenantSlug,
            Guid workspaceId,
            Guid projectId,
            Guid userAId,
            Guid userBId)
        {
            await using var scope = App.Services.CreateAsyncScope();
            var currentTenant = scope.ServiceProvider.GetRequiredService<CurrentTenantService>();
            currentTenant.SetTenant(tenantId, tenantSlug);
            var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var conversation = new Conversation
            {
                TenantId = tenantId,
                WorkspaceId = workspaceId,
                ProjectId = projectId,
                Type = ConversationType.DirectMessage,
                Title = "WPC protected Project-bound direct conversation",
                CreatedByUserId = userBId
            };
            dbContext.Conversations.Add(conversation);
            dbContext.ConversationMembers.AddRange(
                new ConversationMember
                {
                    TenantId = tenantId,
                    ConversationId = conversation.Id,
                    UserId = userAId,
                    Role = ConversationMemberRole.Member,
                    CanRead = true,
                    CanPost = true,
                    JoinedAt = DateTimeOffset.UtcNow
                },
                new ConversationMember
                {
                    TenantId = tenantId,
                    ConversationId = conversation.Id,
                    UserId = userBId,
                    Role = ConversationMemberRole.Admin,
                    CanRead = true,
                    CanPost = true,
                    JoinedAt = DateTimeOffset.UtcNow
                });
            await dbContext.SaveChangesAsync();
            return conversation;
        }

        public async Task<(Conversation Conversation, Message Message)> AddScopedConversationWithRootAsync(
            Guid tenantId,
            string tenantSlug,
            Guid workspaceId,
            Guid? projectId,
            ConversationType type,
            Guid createdByUserId,
            IReadOnlyCollection<Guid> participantUserIds,
            string body)
        {
            await using var scope = App.Services.CreateAsyncScope();
            var currentTenant = scope.ServiceProvider.GetRequiredService<CurrentTenantService>();
            currentTenant.SetTenant(tenantId, tenantSlug);
            var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var conversation = new Conversation
            {
                TenantId = tenantId,
                WorkspaceId = workspaceId,
                ProjectId = projectId,
                Type = type,
                Title = "Issue 362 scoped authorization fixture",
                CreatedByUserId = createdByUserId
            };
            var message = new Message
            {
                TenantId = tenantId,
                WorkspaceId = workspaceId,
                ConversationId = conversation.Id,
                AuthorUserId = createdByUserId,
                Body = body
            };
            dbContext.Conversations.Add(conversation);
            foreach (var participantUserId in participantUserIds.Distinct())
            {
                dbContext.ConversationMembers.Add(new ConversationMember
                {
                    TenantId = tenantId,
                    ConversationId = conversation.Id,
                    UserId = participantUserId,
                    Role = ConversationMemberRole.Member,
                    CanRead = true,
                    CanPost = true,
                    CanCreateThread = true,
                    JoinedAt = DateTimeOffset.UtcNow
                });
            }

            dbContext.Messages.Add(message);
            await dbContext.SaveChangesAsync();
            return (conversation, message);
        }

        public async Task<Conversation?> GetConversationAsync(Guid tenantId, string tenantSlug, Guid conversationId)
        {
            await using var scope = App.Services.CreateAsyncScope();
            var currentTenant = scope.ServiceProvider.GetRequiredService<CurrentTenantService>();
            currentTenant.SetTenant(tenantId, tenantSlug);
            var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            return await dbContext.Conversations
                .AsNoTracking()
                .Include(conversation => conversation.Members)
                .FirstOrDefaultAsync(conversation => conversation.Id == conversationId);
        }

        public async Task<Message?> GetMessageAsync(Guid tenantId, string tenantSlug, Guid messageId)
        {
            await using var scope = App.Services.CreateAsyncScope();
            var currentTenant = scope.ServiceProvider.GetRequiredService<CurrentTenantService>();
            currentTenant.SetTenant(tenantId, tenantSlug);
            var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            return await dbContext.Messages
                .AsNoTracking()
                .FirstOrDefaultAsync(message => message.Id == messageId);
        }

        public async Task<(bool IsRead, DateTimeOffset? ReadAt, long StateVersion, long? UserStateVersion)> GetNotificationStateAsync(
            Guid tenantId, string tenantSlug, Guid notificationId)
        {
            await using var scope = App.Services.CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService<CurrentTenantService>().SetTenant(tenantId, tenantSlug);
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var notification = await db.Notifications.AsNoTracking().SingleAsync(row => row.Id == notificationId);
            var userState = await db.NotificationUserStates.AsNoTracking().SingleOrDefaultAsync(row => row.UserId == notification.UserId);
            return (notification.IsRead, notification.ReadAt, notification.StateVersion, userState?.Version);
        }

        public async Task<string> GetPrivateNotificationSnapshotAsync(Guid tenantId, string tenantSlug)
        {
            await using var scope = App.Services.CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService<CurrentTenantService>().SetTenant(tenantId, tenantSlug);
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var notifications = await db.Notifications.IgnoreQueryFilters().AsNoTracking().OrderBy(row => row.Id)
                .Select(row => new { row.Id, row.TenantId, row.UserId, row.LogicalKey, row.NotificationType, row.Title, row.Body,
                    row.RelatedEntityType, row.RelatedEntityId, row.IsRead, row.ReadAt, row.CreatedAt, row.DeletedAt, row.StateVersion }).Take(101).ToArrayAsync();
            var states = await db.NotificationUserStates.IgnoreQueryFilters().AsNoTracking().OrderBy(row => row.Id)
                .Select(row => new { row.Id, row.TenantId, row.UserId, row.Version, row.UpdatedAt }).Take(101).ToArrayAsync();
            var audit = await db.AuditLogs.IgnoreQueryFilters().AsNoTracking().OrderBy(row => row.Id)
                .Select(row => new { row.Id, row.TenantId, row.ActorUserId, row.Action, row.EntityType, row.EntityId,
                    row.WorkspaceId, row.GroupId, row.ProjectId, row.Summary, row.MetadataJson, row.CorrelationId, row.CreatedAt }).Take(101).ToArrayAsync();
            var outbox = await db.OutboxEvents.IgnoreQueryFilters().AsNoTracking().OrderBy(row => row.Id)
                .Select(row => new { row.Id, row.TenantId, row.EventType, row.PayloadSchemaVersion, row.AggregateType, row.AggregateId,
                    row.AggregateVersion, row.OccurredAt, row.PayloadJson, row.RoutingJson, row.CorrelationId, row.CausationId,
                    row.Status, row.AttemptCount }).Take(101).ToArrayAsync();
            foreach (var count in new[] { notifications.Length, states.Length, audit.Length, outbox.Length })
            {
                Assert.InRange(count, 0, 100);
            }
            return Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { notifications, states, audit, outbox })));
        }

        public async Task<(string StateDigest, int SavedCount, int DenialAudits)> GetPrivateMessagingSnapshotAsync(
            Guid tenantId, string tenantSlug, string denialAction)
        {
            await using var scope = App.Services.CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService<CurrentTenantService>().SetTenant(tenantId, tenantSlug);
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var members = await db.ConversationMembers.IgnoreQueryFilters().AsNoTracking().OrderBy(row => row.Id)
                .Select(row => new { row.Id, row.TenantId, row.UserId, row.ConversationId, row.CanRead, row.CanPost, row.LeftAt,
                    row.RemovedAt, row.RemovedByUserId, row.LastOpenedAt, row.LastReadMessageId, row.LastReadAt,
                    row.UnreadCursorMessageId, row.IsMuted, row.IsArchived, row.IsLater, row.UpdatedAt }).Take(101).ToArrayAsync();
            var readStates = await db.ReadStates.IgnoreQueryFilters().AsNoTracking().OrderBy(row => row.Id)
                .Select(row => new { row.Id, row.TenantId, row.UserId, row.ScopeType, row.ScopeId, row.LastReadItemId,
                    row.LastReadMessageId, row.LastReadSequence, row.StateVersion, row.LastReadAt, row.UpdatedAt }).Take(101).ToArrayAsync();
            var followUps = await db.MessageFollowUps.IgnoreQueryFilters().AsNoTracking().OrderBy(row => row.Id)
                .Select(row => new { row.Id, row.TenantId, row.UserId, row.MessageId, row.CreatedAt, row.UpdatedAt }).Take(101).ToArrayAsync();
            var messages = await db.Messages.IgnoreQueryFilters().AsNoTracking().OrderBy(row => row.Id)
                .Select(row => new { row.Id, row.Body, row.Version, row.EditedAt, row.DeletedAt }).Take(101).ToArrayAsync();
            var notifications = await db.Notifications.IgnoreQueryFilters().AsNoTracking().OrderBy(row => row.Id)
                .Select(row => new { row.Id, row.IsRead, row.ReadAt, row.Title, row.Body }).Take(101).ToArrayAsync();
            var outbox = await db.OutboxEvents.IgnoreQueryFilters().AsNoTracking().OrderBy(row => row.Id)
                .Select(row => new { row.Id, row.PayloadJson, row.Status, row.AttemptCount }).Take(101).ToArrayAsync();
            foreach (var count in new[] { members.Length, readStates.Length, followUps.Length, messages.Length, notifications.Length, outbox.Length })
                Assert.InRange(count, 0, 100);
            return (Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { members, readStates, followUps, messages, notifications, outbox }))),
                followUps.Length, await db.AuditLogs.CountAsync(row => row.Action == denialAction));
        }

        public async Task<string> GetCommunicationMutationDigestAsync(Guid tenantId, string tenantSlug)
        {
            await using var scope = App.Services.CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService<CurrentTenantService>().SetTenant(tenantId, tenantSlug);
            var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var messages = await dbContext.Messages.IgnoreQueryFilters().AsNoTracking()
                .Where(row => row.TenantId == tenantId).OrderBy(row => row.Id)
                .Select(row => new { row.Id, row.Body, row.Version, row.EditedAt, row.DeletedAt, row.ThreadRootMessageId }).Take(101).ToArrayAsync();
            var notifications = await dbContext.Notifications.AsNoTracking().OrderBy(row => row.Id)
                .Select(row => new { row.Id, row.UserId, row.Title, row.Body, row.RelatedEntityId, row.IsRead, row.ReadAt }).Take(101).ToArrayAsync();
            var outbox = await dbContext.OutboxEvents.AsNoTracking().OrderBy(row => row.Id)
                .Select(row => new { row.Id, row.PayloadJson, row.Status, row.AttemptCount }).Take(101).ToArrayAsync();
            Assert.InRange(messages.Length, 0, 100);
            Assert.InRange(notifications.Length, 0, 100);
            Assert.InRange(outbox.Length, 0, 100);
            return Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { messages, notifications, outbox })));
        }

        public async Task<Attachment> GetAttachmentForFileAsync(Tenant tenant, Guid fileObjectId)
        {
            await using var scope = App.Services.CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService<CurrentTenantService>().SetTenant(tenant.Id, tenant.Slug);
            var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            return await dbContext.Attachments.AsNoTracking().SingleAsync(row => row.FileObjectId == fileObjectId);
        }

        public async Task<string> GetFileMutationDigestAsync(Guid tenantId, string tenantSlug)
        {
            await using var scope = App.Services.CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService<CurrentTenantService>().SetTenant(tenantId, tenantSlug);
            var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var files = await dbContext.FileObjects.IgnoreQueryFilters().AsNoTracking()
                .Where(row => row.TenantId == tenantId).OrderBy(row => row.Id)
                .Select(row => new { row.Id, row.Status, row.DeletedAt, row.DeletedByUserId, row.SharingPolicy, row.SharingVersion }).Take(101).ToArrayAsync();
            var attachments = await dbContext.Attachments.IgnoreQueryFilters().AsNoTracking()
                .Where(row => row.TenantId == tenantId).OrderBy(row => row.Id)
                .Select(row => new { row.Id, row.FileObjectId, row.DeletedAt, row.DeletedByUserId }).Take(101).ToArrayAsync();
            Assert.InRange(files.Length, 0, 100);
            Assert.InRange(attachments.Length, 0, 100);
            return Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { files, attachments })));
        }

        public async Task AssertFileDeletedAsync(Guid tenantId, string tenantSlug, Guid fileObjectId, Guid actorId)
        {
            await using var scope = App.Services.CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService<CurrentTenantService>().SetTenant(tenantId, tenantSlug);
            var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var file = await dbContext.FileObjects.IgnoreQueryFilters().AsNoTracking()
                .SingleAsync(row => row.TenantId == tenantId && row.Id == fileObjectId);
            Assert.Equal(FileObjectStatus.Deleted, file.Status);
            Assert.NotNull(file.DeletedAt);
            Assert.Equal(actorId, file.DeletedByUserId);
            var attachment = await dbContext.Attachments.IgnoreQueryFilters().AsNoTracking()
                .SingleAsync(row => row.TenantId == tenantId && row.FileObjectId == fileObjectId);
            Assert.NotNull(attachment.DeletedAt);
            // The current use case retains the deletion actor on the FileObject and Audit entry.
            Assert.Null(attachment.DeletedByUserId);
        }

        public async Task<IReadOnlyList<OutboxEvent>> ListOutboxEventsAsync(Guid tenantId, string tenantSlug)
        {
            await using var scope = App.Services.CreateAsyncScope();
            var currentTenant = scope.ServiceProvider.GetRequiredService<CurrentTenantService>();
            currentTenant.SetTenant(tenantId, tenantSlug);
            var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            return await dbContext.OutboxEvents
                .AsNoTracking()
                .OrderBy(item => item.CreatedAt)
                .ToListAsync();
        }

        public async Task<(
            Guid OldestReplyId,
            Guid TombstoneReplyId,
            Guid WrongRootReplyId,
            Guid CrossConversationReplyId,
            Guid CrossTenantReplyId,
            string WrongRootBody,
            string CrossConversationBody,
            string CrossTenantBody)>
            SeedBoundedMessageThreadAsync(TenantIsolationTestData data)
        {
            await using var scope = App.Services.CreateAsyncScope();
            var currentTenant = scope.ServiceProvider.GetRequiredService<CurrentTenantService>();
            currentTenant.SetPlatformScope();
            var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var baseTime = new DateTimeOffset(2026, 8, 28, 0, 0, 0, TimeSpan.Zero);
            var replies = Enumerable.Range(0, 101)
                .Select(index => new Message
                {
                    TenantId = data.TenantA.Id,
                    WorkspaceId = data.WorkspaceA.Id,
                    ConversationId = data.ConversationA.Id,
                    ThreadRootMessageId = data.MessageA.Id,
                    AuthorUserId = index % 2 == 0 ? data.TenantAMember.Id : data.CrossTenantUser.Id,
                    Body = $"bounded authorized reply {index}",
                    CreatedAt = baseTime.AddSeconds(index),
                    Version = 1
                })
                .ToList();
            var tombstone = replies[^1];
            tombstone.MarkDeleted(baseTime.AddMinutes(3), data.CrossTenantUser.Id, "author_delete");
            tombstone.Body = string.Empty;

            var otherConversation = new Conversation
            {
                TenantId = data.TenantA.Id,
                WorkspaceId = data.WorkspaceA.Id,
                Type = ConversationType.DirectMessage,
                Title = "Corrupt-link isolation fixture",
                CreatedByUserId = data.TenantAStaff.Id
            };
            const string crossConversationBody = "cross-conversation corrupt reply must never project";
            const string crossTenantBody = "cross-tenant corrupt reply must never project";
            const string wrongRootBody = "same-conversation wrong-root reply must never project";
            var otherRoot = new Message
            {
                TenantId = data.TenantA.Id,
                WorkspaceId = data.WorkspaceA.Id,
                ConversationId = data.ConversationA.Id,
                AuthorUserId = data.TenantAMember.Id,
                Body = "other bounded thread root",
                CreatedAt = baseTime.AddMinutes(8),
                Version = 1
            };
            var wrongRootReply = new Message
            {
                TenantId = data.TenantA.Id,
                WorkspaceId = data.WorkspaceA.Id,
                ConversationId = data.ConversationA.Id,
                ThreadRootMessageId = otherRoot.Id,
                AuthorUserId = data.TenantAMember.Id,
                Body = wrongRootBody,
                CreatedAt = baseTime.AddMinutes(9),
                Version = 1
            };
            var crossConversationReply = new Message
            {
                TenantId = data.TenantA.Id,
                WorkspaceId = data.WorkspaceA.Id,
                ConversationId = otherConversation.Id,
                ThreadRootMessageId = data.MessageA.Id,
                AuthorUserId = data.TenantAStaff.Id,
                Body = crossConversationBody,
                CreatedAt = baseTime.AddMinutes(10),
                Version = 1
            };
            var crossTenantReply = new Message
            {
                TenantId = data.TenantB.Id,
                WorkspaceId = data.WorkspaceB.Id,
                ConversationId = data.ConversationB.Id,
                ThreadRootMessageId = data.MessageA.Id,
                AuthorUserId = data.TenantBMember.Id,
                Body = crossTenantBody,
                CreatedAt = baseTime.AddMinutes(11),
                Version = 1
            };

            dbContext.Conversations.Add(otherConversation);
            dbContext.Messages.AddRange(replies);
            dbContext.Messages.AddRange(otherRoot, wrongRootReply, crossConversationReply, crossTenantReply);
            await dbContext.SaveChangesAsync();
            for (var index = 0; index < replies.Count; index++)
            {
                // AppDbContext stamps newly added audited rows with one current
                // time. Reapply the fixture ordering after insertion so the
                // oldest reply is deterministically outside the latest 100.
                replies[index].CreatedAt = baseTime.AddSeconds(index);
            }
            crossConversationReply.CreatedAt = baseTime.AddMinutes(10);
            crossTenantReply.CreatedAt = baseTime.AddMinutes(11);
            otherRoot.CreatedAt = baseTime.AddMinutes(8);
            wrongRootReply.CreatedAt = baseTime.AddMinutes(9);
            await dbContext.SaveChangesAsync();
            return (
                replies[0].Id,
                tombstone.Id,
                wrongRootReply.Id,
                crossConversationReply.Id,
                crossTenantReply.Id,
                wrongRootBody,
                crossConversationBody,
                crossTenantBody);
        }

        public async Task<(
            DateTimeOffset? DeadlineAt,
            DateOnly? PlannedEndDate,
            long Version,
            int TaskNotificationCount,
            int TaskOutboxCount)> GetTaskMutationStateAsync(
                Guid tenantId,
                string tenantSlug,
                Guid taskId)
        {
            await using var scope = App.Services.CreateAsyncScope();
            var currentTenant = scope.ServiceProvider.GetRequiredService<CurrentTenantService>();
            currentTenant.SetTenant(tenantId, tenantSlug);
            var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var task = await dbContext.TaskItems
                .AsNoTracking()
                .SingleAsync(item => item.Id == taskId);
            var notificationCount = await dbContext.Notifications
                .AsNoTracking()
                .CountAsync(item =>
                    item.RelatedEntityType == "TaskItem" &&
                    item.RelatedEntityId == taskId);
            var outboxCount = await dbContext.OutboxEvents
                .AsNoTracking()
                .CountAsync(item =>
                    item.AggregateType == "Task" &&
                    item.AggregateId == taskId);
            return (
                task.DeadlineAt,
                task.PlannedEndDate,
                task.VersionNo,
                notificationCount,
                outboxCount);
        }

        public async Task<TaskComment> AddTaskCommentAsync(
            Guid tenantId,
            string tenantSlug,
            TaskItem task,
            Guid authorUserId,
            string body)
        {
            await using var scope = App.Services.CreateAsyncScope();
            var currentTenant = scope.ServiceProvider.GetRequiredService<CurrentTenantService>();
            currentTenant.SetTenant(tenantId, tenantSlug);
            var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var comment = new TaskComment
            {
                TenantId = tenantId,
                WorkspaceId = task.WorkspaceId,
                ProjectId = task.ProjectId,
                TaskItemId = task.Id,
                AuthorUserId = authorUserId,
                BodyPlainText = body,
                CreatedAt = DateTimeOffset.UtcNow,
                VersionNo = 1
            };
            dbContext.TaskComments.Add(comment);
            await dbContext.SaveChangesAsync();
            return comment;
        }

        public async Task AddTaskActivityAsync(
            Guid tenantId,
            string tenantSlug,
            TaskItem task,
            Guid authorUserId,
            Guid activityId,
            ActivityLogType activityType,
            string body,
            DateTimeOffset occurredAt)
        {
            await using var scope = App.Services.CreateAsyncScope();
            var currentTenant = scope.ServiceProvider.GetRequiredService<CurrentTenantService>();
            currentTenant.SetTenant(tenantId, tenantSlug);
            var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            dbContext.ActivityLogs.Add(new ActivityLog
            {
                Id = activityId,
                TenantId = tenantId,
                ProjectId = task.ProjectId,
                TaskItemId = task.Id,
                AuthorUserId = authorUserId,
                ActivityType = activityType,
                Body = body,
                OccurredAt = occurredAt
            });
            await dbContext.SaveChangesAsync();
        }

        public async Task<(string Body, bool IsImportant, long Version, DateTimeOffset? UpdatedAt)> GetTaskCommentStateAsync(
            Guid tenantId,
            string tenantSlug,
            Guid commentId)
        {
            await using var scope = App.Services.CreateAsyncScope();
            var currentTenant = scope.ServiceProvider.GetRequiredService<CurrentTenantService>();
            currentTenant.SetTenant(tenantId, tenantSlug);
            var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            return await dbContext.TaskComments.AsNoTracking()
                .Where(comment => comment.Id == commentId)
                .Select(comment => new ValueTuple<string, bool, long, DateTimeOffset?>(
                    comment.BodyPlainText,
                    comment.IsImportant,
                    comment.VersionNo,
                    comment.UpdatedAt))
                .SingleAsync();
        }

        public async Task AssertTaskCommentDeletedAsync(Guid tenantId, string tenantSlug, Guid commentId,
            Guid actorUserId, long expectedVersion)
        {
            await using var scope = App.Services.CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService<CurrentTenantService>().SetTenant(tenantId, tenantSlug);
            var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var comment = await dbContext.TaskComments.IgnoreQueryFilters().AsNoTracking()
                .SingleAsync(row => row.TenantId == tenantId && row.Id == commentId);
            Assert.NotNull(comment.DeletedAt);
            Assert.Equal(actorUserId, comment.DeletedByUserId);
            Assert.Equal(expectedVersion, comment.VersionNo);
        }

        public async Task<Guid> AddWorkspaceAsync(Guid tenantId, string tenantSlug, Guid userId)
        {
            await using var scope = App.Services.CreateAsyncScope();
            var currentTenant = scope.ServiceProvider.GetRequiredService<CurrentTenantService>();
            currentTenant.SetTenant(tenantId, tenantSlug);
            var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var workspace = new Workspace
            {
                TenantId = tenantId,
                Name = "WorkspaceA-ThreadMismatch",
                Slug = $"workspace-a-thread-mismatch-{Guid.NewGuid():N}",
                CreatedByUserId = userId,
                Status = WorkspaceStatus.Active
            };
            dbContext.Workspaces.Add(workspace);
            dbContext.WorkspaceMembers.Add(new WorkspaceMember
            {
                TenantId = tenantId,
                WorkspaceId = workspace.Id,
                UserId = userId,
                Role = WorkspaceRole.Owner,
                Status = MembershipStatus.Active,
                JoinedAt = DateTimeOffset.UtcNow
            });
            await dbContext.SaveChangesAsync();
            return workspace.Id;
        }

        public async Task SetWorkspaceMembershipStatusAsync(
            Guid tenantId,
            string tenantSlug,
            Guid workspaceId,
            Guid userId,
            MembershipStatus status)
        {
            await using var scope = App.Services.CreateAsyncScope();
            var currentTenant = scope.ServiceProvider.GetRequiredService<CurrentTenantService>();
            currentTenant.SetTenant(tenantId, tenantSlug);
            var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var member = await dbContext.WorkspaceMembers
                .FirstAsync(item => item.WorkspaceId == workspaceId && item.UserId == userId);
            member.Status = status;
            await dbContext.SaveChangesAsync();
        }

        public async Task SetWorkspaceAvailabilityAsync(
            Guid tenantId,
            string tenantSlug,
            Guid workspaceId,
            WorkspaceStatus status,
            bool softDeleted)
        {
            await using var scope = App.Services.CreateAsyncScope();
            var currentTenant = scope.ServiceProvider.GetRequiredService<CurrentTenantService>();
            currentTenant.SetTenant(tenantId, tenantSlug);
            var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var workspace = await dbContext.Workspaces.FirstAsync(item => item.Id == workspaceId);
            workspace.Status = status;
            if (softDeleted)
            {
                workspace.MarkDeleted(DateTimeOffset.UtcNow);
            }
            else
            {
                workspace.Restore();
            }

            await dbContext.SaveChangesAsync();
        }

        public async Task SetStoredPostPinnedAsync(Guid tenantId, string tenantSlug, Guid postId, Guid actorUserId)
        {
            await using var scope = App.Services.CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService<CurrentTenantService>().SetTenant(tenantId, tenantSlug);
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var post = await db.Posts.SingleAsync(row => row.Id == postId);
            post.PinnedAt = DateTimeOffset.UtcNow;
            post.PinnedByUserId = actorUserId;
            await db.SaveChangesAsync();
        }

        public async Task<string> GetPrivateChannelSnapshotAsync(Guid tenantId, string tenantSlug)
        {
            await using var scope = App.Services.CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService<CurrentTenantService>().SetTenant(tenantId, tenantSlug);
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var channels = await db.Channels.IgnoreQueryFilters().AsNoTracking().OrderBy(row => row.Id)
                .Select(row => new { row.Id, row.GroupId, row.Name, row.Status, row.Type, row.UpdatedAt }).Take(101).ToArrayAsync();
            var members = await db.WorkspaceMembers.IgnoreQueryFilters().AsNoTracking().OrderBy(row => row.Id)
                .Select(row => new { row.Id, row.WorkspaceId, row.UserId, row.Status, row.Role }).Take(101).ToArrayAsync();
            var channelMembers = await db.ChannelMembers.IgnoreQueryFilters().AsNoTracking().OrderBy(row => row.Id)
                .Select(row => new { row.Id, row.ChannelId, row.UserId, row.Role }).Take(101).ToArrayAsync();
            var posts = await db.Posts.IgnoreQueryFilters().AsNoTracking().OrderBy(row => row.Id)
                .Select(row => new { row.Id, row.ChannelId, row.Body, row.UpdatedAt, row.DeletedAt, row.PinnedAt }).Take(101).ToArrayAsync();
            var threads = await db.PostThreads.IgnoreQueryFilters().AsNoTracking().OrderBy(row => row.Id)
                .Select(row => new { row.Id, row.PostId, row.Body, row.UpdatedAt, row.DeletedAt }).Take(101).ToArrayAsync();
            var audits = await db.AuditLogs.IgnoreQueryFilters().AsNoTracking().OrderBy(row => row.Id)
                .Select(row => new { row.Id, row.Action }).Take(101).ToArrayAsync();
            var outbox = await db.OutboxEvents.IgnoreQueryFilters().AsNoTracking().OrderBy(row => row.Id)
                .Select(row => new { row.Id, row.PayloadJson, row.Status, row.AttemptCount }).Take(101).ToArrayAsync();
            Assert.All([channels.Length, members.Length, channelMembers.Length, posts.Length,
                threads.Length, audits.Length, outbox.Length], count => Assert.InRange(count, 0, 100));
            return Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
                new { channels, members, channelMembers, posts, threads, audits, outbox })));
        }

        public async Task AddGroupMemberAsync(Guid tenantId, string tenantSlug, Guid groupId, Guid userId)
        {
            await using var scope = App.Services.CreateAsyncScope();
            var currentTenant = scope.ServiceProvider.GetRequiredService<CurrentTenantService>();
            currentTenant.SetTenant(tenantId, tenantSlug);
            var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            if (!await dbContext.GroupMembers.AnyAsync(item => item.GroupId == groupId && item.UserId == userId))
            {
                dbContext.GroupMembers.Add(new GroupMember
                {
                    TenantId = tenantId,
                    GroupId = groupId,
                    UserId = userId,
                    Role = GroupRole.Member,
                    JoinedAt = DateTimeOffset.UtcNow
                });
                await dbContext.SaveChangesAsync();
            }
        }

        public async Task UpdateConversationMemberAsync(Guid tenantId, string tenantSlug, Guid conversationId, Guid userId, Action<ConversationMember> update)
        {
            await using var scope = App.Services.CreateAsyncScope();
            var currentTenant = scope.ServiceProvider.GetRequiredService<CurrentTenantService>();
            currentTenant.SetTenant(tenantId, tenantSlug);
            var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var member = await dbContext.ConversationMembers.FirstAsync(item => item.ConversationId == conversationId && item.UserId == userId);
            update(member);
            await dbContext.SaveChangesAsync();
        }

        public async Task UpdateConversationAsync(Guid tenantId, string tenantSlug, Guid conversationId, Action<Conversation> update)
        {
            await using var scope = App.Services.CreateAsyncScope();
            var currentTenant = scope.ServiceProvider.GetRequiredService<CurrentTenantService>();
            currentTenant.SetTenant(tenantId, tenantSlug);
            var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var conversation = await dbContext.Conversations.FirstAsync(item => item.Id == conversationId);
            update(conversation);
            await dbContext.SaveChangesAsync();
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await App.DisposeAsync();
        }

        private static void AddInfrastructureLikeServices(IServiceCollection services, IConfiguration configuration)
        {
            services.Configure<FileStorageOptions>(configuration.GetSection("FileStorage"));
            services.AddScoped<IUserRepository, UserRepository>();
            services.AddScoped<ITenantRepository, TenantRepository>();
            services.AddScoped<ITenantExportRepository, TenantExportRepository>();
            services.AddScoped<IIntegrationRepository, IntegrationRepository>();
            services.AddScoped<Coglatas.Application.Admin.IAdminRepository, AdminRepository>();
            services.AddScoped<IInviteRepository, InviteRepository>();
            services.AddScoped<ISessionRepository, SessionRepository>();
            services.AddScoped<IWorkspaceRepository, WorkspaceRepository>();
            services.AddScoped<IWorkspaceMemberManagementReadRepository, WorkspaceMemberManagementReadRepository>();
            services.AddScoped<ITaskNotificationPreferenceRepository, TaskNotificationPreferenceRepository>();
            services.AddScoped<IGroupRepository, GroupRepository>();
            services.AddScoped<IChannelRepository, ChannelRepository>();
            services.AddScoped<IMessagingRepository, MessagingRepository>();
            services.AddScoped<IMessageFollowUpRepository, MessageFollowUpRepository>();
            services.AddScoped<IProjectRepository, ProjectRepository>();
            services.AddScoped<ITaskExecutionScopeRepository, TaskExecutionScopeRepository>();
            services.AddScoped<IEventRepository, EventRepository>();
            services.AddScoped<IFormRepository, FormRepository>();
            services.AddScoped<IFileRepository, FileRepository>();
            services.AddScoped<IFileAccessGrantRepository, FileAccessGrantRepository>();
            services.AddScoped<IFileDownloadGrantRepository, FileDownloadGrantRepository>();
            services.AddScoped<IFileSelectionSnapshotService, FileSelectionSnapshotService>();
            services.AddScoped<IStudentRecordExportGrantRepository, StudentRecordExportGrantRepository>();
            services.AddScoped<ITenantPlanRepository, TenantPlanRepository>();
            services.AddScoped<IArtifactRepository, ArtifactRepository>();
            services.AddScoped<IPlanningRepository, PlanningRepository>();
            services.AddScoped<IUiShellRepository, UiShellRepository>();
            services.AddScoped<IAnnouncementRepository, AnnouncementRepository>();
            services.AddScoped<IAnnouncementDistributionStore, AnnouncementDistributionStore>();
            services.AddScoped<Coglatas.Application.Realtime.IOutboxEventRepository, OutboxEventRepository>();
            services.AddScoped<Coglatas.Application.Realtime.ITransactionalOutbox, Coglatas.Application.Realtime.TransactionalOutbox>();
            services.AddScoped<IUnitOfWork, EfUnitOfWork>();
            services.AddScoped<ICreateIdempotencyCoordinator, EfCreateIdempotencyCoordinator>();
            services.AddScoped<IFileUploadPolicy, ConfiguredFileUploadPolicy>();
            services.AddSingleton<FileStorageReadObserver>();
            services.AddScoped<IFileStorageService, InMemoryFileStorageService>();
            services.AddScoped<IPasswordHasher, Pbkdf2PasswordHasher>();
            services.AddScoped<ITokenHasher, Sha256TokenHasher>();
            services.AddScoped<IAuditLogger, DbAuditLogger>();
            // The hosted fixture uses EF InMemory, while the production store is
            // intentionally a PostgreSQL sidecar and has dedicated PostgreSQL
            // coverage. Keep delivery enabled here so the real preference-aware
            // wrapper and pre-save Message path are still exercised end to end.
            services.AddScoped<IMessageNotificationPreferenceStore, EnabledMessageNotificationPreferenceStore>();
            services.AddScoped<DbNotificationService>();
            services.AddScoped<INotificationService, PreferenceAwareNotificationService>();
            services.AddScoped<CurrentAuthorizationTargetResolver>();
            services.AddScoped<INotificationTargetResolver>(provider => provider.GetRequiredService<CurrentAuthorizationTargetResolver>());
            services.AddScoped<INotificationOpenService, NotificationOpenService>();
            services.AddScoped<Application.Search.ISearchService, DbSearchService>();
            services.AddScoped<Coglatas.Application.Audit.IAuditQueryService, DbAuditQueryService>();
            services.AddSingleton<IClock, Coglatas.Infrastructure.Security.SystemClock>();
            services.AddScoped<IStudentRecordRepository, StudentRecordRepository>();
        }
    }

    private sealed class EnabledMessageNotificationPreferenceStore : IMessageNotificationPreferenceStore
    {
        public Task<bool?> GetEnabledAsync(
            Guid tenantId,
            Guid userId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<bool?>(true);

        public Task<bool> SetEnabledAsync(
            Guid tenantId,
            Guid userId,
            bool value,
            DateTimeOffset updatedAt,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(true);
    }

    private sealed class NoopWorkspaceInitializationForCoordinatorTests : IWorkspaceRequiredInitialization
    {
        public bool IsAvailable => true;

        public Task<Result> StageAsync(
            Workspace workspace,
            Guid creatorUserId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Result.Success());
    }

    // This opt-in test observer delegates unchanged middleware behavior. Its request ID is
    // fixture correlation only; the synthetic authentication headers remain untrusted product evidence.
    private sealed class AdminPolicyObservationHandler : IAuthorizationMiddlewareResultHandler
    {
        public const string Header = "X-Test-Authorization-Observation";
        private readonly AuthorizationMiddlewareResultHandler _default = new();
        private readonly ConcurrentDictionary<Guid, AdminPolicyObservation> _decisions = new();

        public async Task HandleAsync(RequestDelegate next, HttpContext context, AuthorizationPolicy policy,
            PolicyAuthorizationResult authorizeResult)
        {
            if (context.Request.Method == "GET" && context.Request.Path == "/api/admin/invites")
            {
                Assert.True(Guid.TryParse(context.Request.Headers[Header], out var identity));
                var role = Assert.Single(policy.Requirements.OfType<RolesAuthorizationRequirement>());
                var failures = authorizeResult.AuthorizationFailure?.FailedRequirements.ToArray() ?? [];
                Assert.True(_decisions.TryAdd(identity, new AdminPolicyObservation(
                    context.User.FindFirstValue(ClaimTypes.NameIdentifier), context.User.Identity?.IsAuthenticated == true,
                    authorizeResult.Succeeded, authorizeResult.Forbidden, authorizeResult.Challenged,
                    role.AllowedRoles.Order(StringComparer.Ordinal).ToArray(), failures.Length,
                    failures.OfType<RolesAuthorizationRequirement>().Count())));
            }
            await _default.HandleAsync(next, context, policy, authorizeResult);
        }

        public AdminPolicyObservation Take(Guid identity) => _decisions.TryRemove(identity, out var decision)
            ? decision : throw new InvalidOperationException("Actual Admin policy observation missing.");
    }

    private sealed record AdminPolicyObservation(string? Subject, bool Authenticated, bool Succeeded, bool Forbidden,
        bool Challenged, string[] AllowedRoles, int FailedRequirementCount, int FailedRoleRequirementCount);

    private sealed class TestAuthHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        public const string SchemeName = "Test";

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.TryGetValue("X-Test-User-Id", out var userId) ||
                !Guid.TryParse(userId.ToString(), out var parsedUserId))
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            var email = Request.Headers.TryGetValue("X-Test-Email", out var emailHeader)
                ? emailHeader.ToString()
                : "test@example.test";
            var systemRole = Request.Headers.TryGetValue("X-Test-System-Role", out var roleHeader)
                ? roleHeader.ToString()
                : SystemRole.User.ToString();

            var claims = new List<Claim>
            {
                new(ClaimTypes.NameIdentifier, parsedUserId.ToString("D")),
                new(ClaimTypes.Email, email),
                new("system_role", systemRole),
                new(ClaimTypes.Role, systemRole)
            };
            var identity = new ClaimsIdentity(claims, Scheme.Name);
            var ticket = new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name);
            return Task.FromResult(AuthenticateResult.Success(ticket));
        }
    }

    private sealed record RequestLogEntry(LogLevel Level, string Message, Exception? Exception);

    private sealed class CapturingRequestLoggerProvider : ILoggerProvider
    {
        public ConcurrentQueue<RequestLogEntry> Entries { get; } = new();
        public ILogger CreateLogger(string categoryName) => new CapturingRequestLogger(Entries);
        public void Dispose() { }

        private sealed class CapturingRequestLogger(ConcurrentQueue<RequestLogEntry> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter) => entries.Enqueue(new(logLevel, formatter(state, exception), exception));
        }
    }

    private sealed class FileStorageReadObserver
    {
        private int _count;
        public int Count => Volatile.Read(ref _count);
        public void RecordRead() => Interlocked.Increment(ref _count);
    }

    private sealed class InMemoryFileStorageService(FileStorageReadObserver reads) : IFileStorageService
    {
        private readonly Dictionary<string, byte[]> _files = new(StringComparer.Ordinal);

        public async Task<Result> SaveAsync(string storageKey, Stream stream, string contentType, CancellationToken cancellationToken = default)
        {
            using var memory = new MemoryStream();
            await stream.CopyToAsync(memory, cancellationToken);
            _files[storageKey] = memory.ToArray();
            return Result.Success();
        }

        public Task<Stream> OpenReadAsync(string storageKey, CancellationToken cancellationToken = default)
        {
            reads.RecordRead();
            _files.TryGetValue(storageKey, out var bytes);
            return Task.FromResult<Stream>(new MemoryStream(bytes ?? "test file"u8.ToArray()));
        }

        public Task DeleteAsync(string storageKey, CancellationToken cancellationToken = default)
        {
            _files.Remove(storageKey);
            return Task.CompletedTask;
        }

        public Task<bool> ExistsAsync(string storageKey, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(true);
        }

        public Task<string?> CreateSignedReadUrlAsync(string storageKey, TimeSpan expiresIn, CancellationToken cancellationToken = default)
        {
            return Task.FromResult<string?>(null);
        }
    }
}
