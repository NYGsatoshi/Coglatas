using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Xml.Linq;
using Coglatas.Application.SurveyFeedback;
using Coglatas.Web.Controllers;

namespace Coglatas.Tests.SecurityArchitecture;

public sealed class SecurityArchitectureApiInventoryTests
{
    private const int PreAqProtectedHttpEndpointCount = 387;

    private static readonly (Type Controller, int EndpointCount)[] AqProtectedControllers =
    [
        (typeof(AqRosterImportController), 2),
        (typeof(AqSurveyEntryCodesController), 11),
        (typeof(AqSurveyManagementController), 34),
        (typeof(FeedbackCsvController), 4),
        (typeof(FeedbackInvitationsController), 8),
        (typeof(FeedbackModerationController), 8),
        (typeof(FeedbackNotesController), 4),
        (typeof(PresentationFeedbackController), 6)
    ];

    internal static int ExpectedProtectedHttpEndpointCount =>
        PreAqProtectedHttpEndpointCount + AqProtectedControllers.Sum(controller => controller.EndpointCount);

    [Fact]
    public async Task ActualComposedHostInventoryPreservesAnonymousAndProtectedMetadataWithoutAcceptance() =>
        await ObserveAsync();

    internal static async Task<JsonElement> ObserveAsync(bool savePrivateOutput = true)
    {
        var directory = Path.Combine(Path.GetTempPath(), "coglatas-sec-arch-inventory-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var root = FindRepositoryRoot();
            var frameworkDirectory = new DirectoryInfo(AppContext.BaseDirectory);
            var webAssembly = Path.Combine(root, "src/Coglatas.Web/bin", frameworkDirectory.Parent!.Name,
                frameworkDirectory.Name, "Coglatas.Web.dll");
            var binding = await SecurityArchitectureInventoryAssemblyBinding.CaptureAsync(typeof(AuthController).Assembly, webAssembly);
            var start = new ProcessStartInfo("dotnet")
            {
                WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true
            };
            start.ArgumentList.Add(webAssembly);
            foreach (var argument in new[] { "--AvMigContractVerify", "true", "--AvMigContractPolicy",
                         Path.Combine(root, "docs/migration/avalonia/p0-api-boundary.json"),
                         "--AvMigContractInventoryDirectory", directory })
                start.ArgumentList.Add(argument);
            var inherited = new Dictionary<string, string?>();
            foreach (var key in new[] { "PATH", "SystemRoot", "WINDIR", "TEMP", "TMP", "DOTNET_ROOT", "HOME" })
                inherited[key] = Environment.GetEnvironmentVariable(key);
            start.Environment.Clear();
            foreach (var (key, value) in inherited)
                if (value is not null) start.Environment[key] = value;
            foreach (var (key, value) in new Dictionary<string, string>
            {
                ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1", ["DOTNET_NOLOGO"] = "1",
                ["ASPNETCORE_ENVIRONMENT"] = "Test", ["DOTNET_ENVIRONMENT"] = "Test",
                ["ConnectionStrings__DefaultConnection"] = "Host=127.0.0.1;Port=1;Database=synthetic_inventory;Username=unused;Password=unused;Timeout=1",
                ["Tenancy__AppMode"] = "SaaS", ["Tenancy__SeedOnStartup"] = "false",
                ["UiShell__SeedOnStartup"] = "false", ["Security__EvaluationMode"] = "Disabled"
            }) start.Environment[key] = value;
            start.Environment["ASPNETCORE_CONTENTROOT"] = Path.Combine(root, "src/Coglatas.Web");
            var openApiPath = await GenerateOpenApiAsync(start, root, directory, webAssembly, binding.ProducerDigest);
            start.ArgumentList.Add("--AvMigContractOpenApi");
            start.ArgumentList.Add(openApiPath);
            using var process = new Process();
            process.StartInfo = start;
            Assert.True(process.Start());
            // Drain without exposing inherited configuration, user paths or diagnostic bodies.
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(45)); }
            finally
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }
            await Task.WhenAll(output, error);
            Assert.Equal(0, process.ExitCode);
            var path = Path.Combine(directory, "composed-host-inventory.json");
            using var document = JsonDocument.Parse(await File.ReadAllTextAsync(path));
            var report = document.RootElement;
            Assert.Equal(binding.ProducerDigest, report.GetProperty("webAssemblyDigest").GetString());
            Assert.Equal("DRAFT", report.GetProperty("approval").GetString());
            Assert.Equal("UNVERIFIED", report.GetProperty("completion").GetString());
            Assert.Equal("Cookies", report.GetProperty("defaultAuthenticateScheme").GetString());
            Assert.Equal(JsonValueKind.Null, report.GetProperty("fallbackPolicy").ValueKind);
            Assert.Empty(report.GetProperty("duplicateSurfaceKeys").EnumerateArray());
            var endpoints = report.GetProperty("endpoints").EnumerateArray().ToArray();
            Assert.Equal(report.GetProperty("endpointCount").GetInt32(), endpoints.Length);
            Assert.True(endpoints.Length > 393);
            var login = Assert.Single(endpoints, row => row.GetProperty("normalizedPath").GetString() == "/api/auth/login" &&
                row.GetProperty("method").GetString() == "POST");
            // Login is implicit anonymous access through a null fallback, without AllowAnonymous metadata.
            Assert.False(login.GetProperty("allowAnonymous").GetBoolean());
            Assert.Equal("NONE", login.GetProperty("policySource").GetString());
            Assert.Equal(JsonValueKind.Null, login.GetProperty("effectivePolicy").ValueKind);
            Assert.False(login.GetProperty("authenticatedUserRequired").GetBoolean());
            // Invitation bootstrap routes are intentionally public: authentication is
            // established only after application-owned current-token validation.
            foreach (var (route, method) in new[]
            {
                ("/api/invites/validate", "GET"),
                ("/api/invites/accept", "POST")
            })
            {
                var invite = Assert.Single(endpoints, row =>
                    row.GetProperty("normalizedPath").GetString() == route &&
                    row.GetProperty("method").GetString() == method);
                Assert.True(invite.GetProperty("allowAnonymous").GetBoolean());
                Assert.False(invite.GetProperty("authorizationRequired").GetBoolean());
                Assert.False(invite.GetProperty("authenticatedUserRequired").GetBoolean());
                Assert.Equal(JsonValueKind.Null, invite.GetProperty("effectivePolicy").ValueKind);
            }
            var logout = Assert.Single(endpoints, row => row.GetProperty("normalizedPath").GetString() == "/api/auth/logout" &&
                row.GetProperty("method").GetString() == "POST");
            Assert.True(logout.GetProperty("authenticatedUserRequired").GetBoolean());
            var hub = Assert.Single(endpoints, row => row.GetProperty("normalizedPath").GetString() == "/hubs/app/negotiate");
            Assert.True(hub.GetProperty("authenticatedUserRequired").GetBoolean());
            var live = Assert.Single(endpoints, row => row.GetProperty("normalizedPath").GetString() == "/health/live");
            Assert.Equal("MINIMAL_OR_FALLBACK", live.GetProperty("kind").GetString());
            Assert.False(live.GetProperty("authenticatedUserRequired").GetBoolean());
            Assert.All(endpoints, row => Assert.Equal("UNVERIFIED", row.GetProperty("runtimeAuthorizationOutcome").GetString()));
            foreach (var suffix in new[] { "options", "candidates" })
            {
                var memberRead = Assert.Single(endpoints, row =>
                    row.GetProperty("normalizedPath").GetString() ==
                    $"/api/workspaces/{{workspaceId}}/members/management/{suffix}" &&
                    row.GetProperty("method").GetString() == "GET");
                Assert.False(memberRead.GetProperty("allowAnonymous").GetBoolean());
                Assert.True(memberRead.GetProperty("authorizationRequired").GetBoolean());
                Assert.True(memberRead.GetProperty("authenticatedUserRequired").GetBoolean());
                Assert.Equal("UNVERIFIED", memberRead.GetProperty("runtimeAuthorizationOutcome").GetString());
            }
            foreach (var (routePath, method) in new[]
            {
                ("/api/workspaces/{workspaceId}/chat-channels", "GET"),
                ("/api/workspaces/{workspaceId}/chat-channels", "POST"),
                ("/api/workspaces/{workspaceId}/chat-channels/{conversationId}/join", "POST"),
                ("/api/workspaces/{workspaceId}/chat-channels/{conversationId}/members", "POST")
            })
            {
                var channelOperation = Assert.Single(endpoints, row =>
                    row.GetProperty("normalizedPath").GetString() == routePath && row.GetProperty("method").GetString() == method);
                Assert.True(channelOperation.GetProperty("authorizationRequired").GetBoolean());
                Assert.True(channelOperation.GetProperty("authenticatedUserRequired").GetBoolean());
                Assert.False(channelOperation.GetProperty("allowAnonymous").GetBoolean());
            }
            var protectedHttp = endpoints.Where(row => row.GetProperty("authorizationRequired").GetBoolean() &&
                row.GetProperty("kind").GetString() != "HUB").ToArray();
            var aqControllers = AqProtectedControllers.Select(controller => controller.Controller.FullName!).ToHashSet(StringComparer.Ordinal);
            Assert.Equal(PreAqProtectedHttpEndpointCount,
                protectedHttp.Count(row => !aqControllers.Contains(row.GetProperty("controller").GetString()!)));
            foreach (var (controller, count) in AqProtectedControllers)
            {
                var operations = endpoints.Where(row => row.GetProperty("controller").GetString() == controller.FullName).ToArray();
                Assert.Equal(count, operations.Length);
                Assert.All(operations, row =>
                {
                    Assert.StartsWith("/api/v1/core/", row.GetProperty("normalizedPath").GetString());
                    Assert.False(row.GetProperty("allowAnonymous").GetBoolean());
                    Assert.True(row.GetProperty("authorizationRequired").GetBoolean());
                    Assert.True(row.GetProperty("authenticatedUserRequired").GetBoolean());
                });
            }
            var qrShare = Assert.Single(protectedHttp, row =>
                row.GetProperty("normalizedPath").GetString() == "/api/v1/core/survey-campaigns/{campaignId}/qr-share" &&
                row.GetProperty("method").GetString() == "GET");
            Assert.Equal(typeof(AqSurveyEntryCodesController).FullName, qrShare.GetProperty("controller").GetString());
            Assert.False(qrShare.GetProperty("allowAnonymous").GetBoolean());
            Assert.True(qrShare.GetProperty("authenticatedUserRequired").GetBoolean());
            var targetReportCount = Assert.Single(protectedHttp, row =>
                row.GetProperty("normalizedPath").GetString() ==
                    "/api/v1/core/presentations/{presentationId}/survey-targets/{targetId}/feedback-report-count" &&
                row.GetProperty("method").GetString() == "GET");
            Assert.Equal(typeof(PresentationFeedbackController).FullName, targetReportCount.GetProperty("controller").GetString());
            Assert.Equal(ExpectedProtectedHttpEndpointCount, protectedHttp.Length);
            Assert.Equal(28, endpoints.Count(row => row.GetProperty("authorizationRequired").GetBoolean() &&
                !row.GetProperty("authenticatedUserRequired").GetBoolean()));
            var openApi = report.GetProperty("openApi");
            Assert.Equal("METADATA_OBSERVED", openApi.GetProperty("outcome").GetString());
            Assert.Equal("SUPPLIED_OPENAPI_3_DOCUMENT", openApi.GetProperty("source").GetString());
            Assert.Empty(openApi.GetProperty("documentationOnly").EnumerateArray());
            var runtimeOnly = openApi.GetProperty("runtimeOnly").EnumerateArray().ToArray();
            Assert.Equal(5, runtimeOnly.Length);
            Assert.All(runtimeOnly, row =>
            {
                Assert.NotEqual("UNKNOWN_REQUIRES_REVIEW", row.GetProperty("observedPurpose").GetString());
                Assert.Equal("UNVERIFIED", row.GetProperty("normativeClassification").GetString());
                Assert.Equal("DRAFT", row.GetProperty("approval").GetString());
            });
            Assert.Equal(endpoints.Length, openApi.GetProperty("operationCount").GetInt32() + runtimeOnly.Length);
            var runtimeOnlyKeys = runtimeOnly.Select(row => (row.GetProperty("path").GetString(), row.GetProperty("method").GetString())).ToHashSet();
            var noPolicyOperations = endpoints.Where(row => !row.GetProperty("authorizationRequired").GetBoolean() &&
                !runtimeOnlyKeys.Contains((row.GetProperty("normalizedPath").GetString(), row.GetProperty("method").GetString()))).ToArray();
            var aqPublicOperations = new[]
            {
                ("/api/v1/public/events/{code}/presentations", "GET", "PUBLIC_SURVEY_PUBLISHED_PROJECTION", "SURVEY_STORE_TYPED_CODE_CURRENT_PUBLICATION"),
                ("/api/v1/public/surveys/{code}", "GET", "PUBLIC_SURVEY_PUBLISHED_PROJECTION", "SURVEY_STORE_TYPED_CODE_CURRENT_PUBLICATION"),
                ("/api/v1/public/surveys/{code}/submissions", "POST", "PUBLIC_SURVEY_GUEST_SUBMISSION", "SURVEY_STORE_TYPED_CODE_CURRENT_ADMISSION_AND_ANTIFORGERY")
            };
            var aqPublic = noPolicyOperations.Where(row =>
                row.GetProperty("controller").GetString() == typeof(AqPublicSurveyController).FullName).ToArray();
            Assert.Equal(aqPublicOperations.Length, aqPublic.Length);
            Assert.Equal(17, noPolicyOperations.Length - aqPublic.Length);
            foreach (var (route, method, accessPath, authority) in aqPublicOperations)
            {
                var operation = Assert.Single(aqPublic, row => row.GetProperty("normalizedPath").GetString() == route &&
                    row.GetProperty("method").GetString() == method);
                Assert.True(operation.GetProperty("allowAnonymous").GetBoolean());
                Assert.False(operation.GetProperty("authenticatedUserRequired").GetBoolean());
                Assert.Equal("ANONYMOUS_BYPASS", operation.GetProperty("policySource").GetString());
                Assert.Equal(JsonValueKind.Null, operation.GetProperty("effectivePolicy").ValueKind);
                var access = operation.GetProperty("accessPathObservation");
                Assert.Equal(accessPath, access.GetProperty("observedAccessPath").GetString());
                Assert.Equal(authority, access.GetProperty("authenticationAuthority").GetString());
            }
            Assert.Equal(6, noPolicyOperations.Count(row => row.GetProperty("accessPathObservation")
                .GetProperty("observedAccessPath").GetString() == "APPLICATION_OWNED_AUTHENTICATION_AND_RESOURCE_AUTHORIZATION"));
            Assert.All(noPolicyOperations, row =>
            {
                var observation = row.GetProperty("accessPathObservation");
                Assert.NotEqual("UNKNOWN_REQUIRES_REVIEW", observation.GetProperty("observedAccessPath").GetString());
                Assert.Equal("UNVERIFIED", observation.GetProperty("normativeClassification").GetString());
                Assert.Equal("DRAFT", observation.GetProperty("approval").GetString());
            });
            var realtime = report.GetProperty("realtime");
            Assert.Equal(8, realtime.GetProperty("methods").GetArrayLength());
            Assert.Equal(5, realtime.GetProperty("subscriptionTypes").GetArrayLength());
            Assert.Equal("DurableEvent", Assert.Single(realtime.GetProperty("serverEvents").EnumerateArray()).GetString());
            Assert.All(realtime.GetProperty("methods").EnumerateArray(), row =>
            {
                Assert.NotEqual("UNKNOWN_REQUIRES_REVIEW", row.GetProperty("observedBoundary").GetString());
                Assert.Empty(row.GetProperty("specIds").EnumerateArray());
            });
            Assert.Equal("AQ_ADDITIVE_V2", realtime.GetProperty("eventCatalogueGeneration").GetString());
            var realtimeEvents = realtime.GetProperty("events").EnumerateArray().ToArray();
            var aqInvalidation = Assert.Single(realtimeEvents,
                row => row.GetProperty("eventType").GetString() == SurveyFeedbackInvalidation.EventName);
            Assert.Equal(15, realtimeEvents.Length - 1);
            Assert.Equal(1, aqInvalidation.GetProperty("payloadSchemaVersion").GetInt32());
            Assert.Equal("CURRENT_SESSION_USER_ROUTE_AND_CURRENT_PRESENTATION_FEEDBACK_AUTHORITY_METADATA_ONLY",
                aqInvalidation.GetProperty("observedDeliveryBoundary").GetString());
            Assert.All(realtimeEvents, row =>
            {
                Assert.NotEqual("UNKNOWN_REQUIRES_REVIEW", row.GetProperty("observedDeliveryBoundary").GetString());
                Assert.Equal("UNVERIFIED", row.GetProperty("runtimeOutcome").GetString());
            });
            var topology = report.GetProperty("serviceTopology");
            var workers = topology.GetProperty("hostedServices").EnumerateArray()
                .Select(row => row.GetProperty("type").GetString()).ToArray();
            Assert.Contains("Coglatas.Web.Realtime.OutboxDispatcher", workers);
            Assert.Contains("Coglatas.Web.Notifications.TaskDeadlineDigestWorker", workers);
            Assert.Contains("Coglatas.Web.Notifications.AnnouncementPublisherWorker", workers);
            Assert.Empty(topology.GetProperty("kafkaServiceTypes").EnumerateArray());
            var database = topology.GetProperty("database");
            Assert.Equal("Npgsql.EntityFrameworkCore.PostgreSQL", database.GetProperty("provider").GetString());
            Assert.Equal("Scoped", Assert.Single(database.GetProperty("lifetimes").EnumerateArray()).GetString());
            Assert.Equal("UNVERIFIED", database.GetProperty("applicationRoleOutcome").GetString());
            Assert.Equal("UNVERIFIED", database.GetProperty("workerRoleOutcome").GetString());
            var privateOutput = Environment.GetEnvironmentVariable("COGLATAS_SEC_ARCH_PRIVATE_INVENTORY_DIRECTORY");
            if (savePrivateOutput && !string.IsNullOrWhiteSpace(privateOutput))
            {
                Directory.CreateDirectory(privateOutput);
                File.Copy(path, Path.Combine(privateOutput, "composed-host-inventory.json"));
                await SecurityArchitectureInventoryTests.WritePrivateInventoryAsync(
                    "inventory-assembly-binding-" + Guid.NewGuid().ToString("N") + ".json", new
                    {
                        schemaVersion = 1, binding, ownerApproval = (string?)null,
                        limits = new[] { "The inspector and OpenAPI generator execute the canonical producer Web module.",
                            "Collector original-byte equality does not attest the instrumented transformation or test execution.",
                            "This inventory-only observation cannot replace six-assembly runtime reconciliation." }
                    });
            }
            return report.Clone();
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private static async Task<string> GenerateOpenApiAsync(ProcessStartInfo inspection, string root, string directory,
        string webAssembly, string producerDigest)
    {
        var webProject = Path.Combine(root, "src/Coglatas.Web/Coglatas.Web.csproj");
        var version = XDocument.Load(webProject).Descendants("PackageReference")
            .Single(element => (string?)element.Attribute("Include") == "Microsoft.Extensions.ApiDescription.Server")
            .Attribute("Version")!.Value;
        var assetsPath = Path.Combine(root, "src/Coglatas.Web/obj/project.assets.json");
        using var assets = JsonDocument.Parse(await File.ReadAllTextAsync(assetsPath));
        var tool = assets.RootElement.GetProperty("packageFolders").EnumerateObject()
            .Select(folder => Path.Combine(folder.Name, "microsoft.extensions.apidescription.server", version,
                "tools/dotnet-getdocument.dll")).Single(File.Exists);
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        start.Environment.Clear();
        foreach (var pair in inspection.Environment) start.Environment[pair.Key] = pair.Value;
        // The official prebuilt generator initializes minimal API exploration.
        // The inspection's pre-start provider alone omits those operations.
        Assert.Equal(producerDigest, Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(webAssembly))));
        foreach (var argument in new[] { tool, "--assembly", webAssembly,
            "--file-list", Path.Combine(directory, "openapi-files.cache"), "--framework", ".NETCoreApp,Version=v11.0",
            "--output", directory, "--project", "Coglatas.Web", "--assets-file", assetsPath,
            "--platform", "AnyCPU", "--file-name", "composed-host-openapi", "--openapi-version", "OpenApi3_1" })
            start.ArgumentList.Add(argument);
        using var process = new Process();
        process.StartInfo = start;
        Assert.True(process.Start());
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(45)); }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
        }
        await Task.WhenAll(output, error);
        Assert.Equal(0, process.ExitCode);
        var path = Path.Combine(directory, "composed-host-openapi.json");
        Assert.True(File.Exists(path));
        return path;
    }

    private static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "docs/migration/avalonia/p0-api-boundary.json")))
                return directory.FullName;
        throw new InvalidOperationException("Repository contract policy unavailable.");
    }
}
