using System.Reflection;
using System.Text.Json;
using Coglatas.Web.Controllers;
using Coglatas.Web.OpenApi;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.Extensions.DependencyInjection;

namespace Coglatas.Tests.Aq;

[Trait("Feature", "AQ")]
public sealed class AqManagementOpenApiTests
{
    private static readonly HttpClient Http = new();

    [Fact]
    public async Task PublishesOperatorResponsesWithWireStatusesEnvelopesAndQrMedia()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddControllers().ConfigureApplicationPartManager(manager =>
        {
            manager.ApplicationParts.Clear();
            manager.ApplicationParts.Add(new OperatorControllers());
        });
        builder.Services.AddOpenApi(options =>
        {
            options.AddOperationTransformer<SecurityOpenApiOperationTransformer>();
            options.AddSchemaTransformer<SecurityOpenApiSchemaTransformer>();
        });
        await using var host = builder.Build();
        host.MapControllers();
        host.MapOpenApi();
        await host.StartAsync();

        var documentUri = new Uri(new Uri(host.Urls.Single()), "/openapi/v1.json");
        using var document = JsonDocument.Parse(await Http.GetStringAsync(documentUri));
        var root = document.RootElement;
        var paths = root.GetProperty("paths");
        var operations = paths.EnumerateObject().SelectMany(path => path.Value.EnumerateObject()).ToArray();
        Assert.Equal(47, operations.Length);
        foreach (var operation in operations)
        {
            var responses = operation.Value.GetProperty("responses");
            Assert.NotEqual(responses.TryGetProperty("200", out _), responses.TryGetProperty("201", out _));
            Assert.True(JsonSchema(root, responses.GetProperty("400")).TryGetProperty("error", out _));
        }
        var forms = paths.GetProperty("/api/v1/core/forms");
        var create = forms.GetProperty("post").GetProperty("responses");
        Assert.False(create.TryGetProperty("200", out _));
        Assert.True(EnvelopeData(root, create, "201").TryGetProperty("versionNo", out _));
        Assert.True(JsonSchema(root, create.GetProperty("409")).TryGetProperty("error", out _));
        Assert.True(JsonSchema(root, create.GetProperty("413")).TryGetProperty("code", out _));
        Assert.True(create.GetProperty("415").GetProperty("content").TryGetProperty("application/problem+json", out _));
        Assert.True(EnvelopeData(root, forms.GetProperty("get").GetProperty("responses"), "200").TryGetProperty("items", out _));
        var workspaceForms = paths.GetProperty("/api/v1/core/workspaces/{workspaceId}/survey-forms")
            .GetProperty("get").GetProperty("responses");
        var workspaceForm = Resolve(root, EnvelopeData(root, workspaceForms, "200").GetProperty("items").GetProperty("items"));
        Assert.True(workspaceForm.GetProperty("properties").TryGetProperty("canPublishFirstVersion", out _));

        foreach (var owner in new[] { "/api/v1/core/forms/{formId}", "/api/v1/core/survey-targets/{targetId}" })
        {
            var draft = paths.GetProperty(owner + "/question-draft");
            var readDraft = EnvelopeData(root, draft.GetProperty("get").GetProperty("responses"), "200");
            Assert.True(readDraft.TryGetProperty("revision", out _));
            Assert.True(readDraft.TryGetProperty("questions", out _));
            Assert.True(readDraft.TryGetProperty("archiveEnabled", out _));
            var updateDraft = draft.GetProperty("put");
            Assert.True(updateDraft.GetProperty("responses").TryGetProperty("409", out _));
            var draftRequest = JsonSchema(root, updateDraft.GetProperty("requestBody"));
            Assert.True(draftRequest.TryGetProperty("restoreFromVersionId", out _));
            Assert.True(draftRequest.TryGetProperty("archive", out _));
            var patchQuestion = paths.GetProperty(owner + "/question-draft/questions").GetProperty("patch");
            Assert.True(patchQuestion.GetProperty("responses").TryGetProperty("409", out _));
        }
        var readiness = paths.GetProperty("/api/v1/core/events/{eventId}/program-readiness")
            .GetProperty("get").GetProperty("responses");
        var readinessData = EnvelopeData(root, readiness, "200");
        Assert.True(readinessData.TryGetProperty("expectedVersionNo", out _));
        Assert.True(readinessData.TryGetProperty("ready", out _));
        Assert.True(readinessData.TryGetProperty("issues", out _));
        Assert.True(JsonSchema(root, readiness.GetProperty("404")).TryGetProperty("requestId", out _));

        const string presentations = "/api/v1/core/events/{eventId}/presentations";
        var preview = paths.GetProperty(presentations + "/import-preview").GetProperty("post");
        Assert.True(preview.GetProperty("requestBody").GetProperty("content").TryGetProperty("multipart/form-data", out _));
        Assert.True(EnvelopeData(root, preview.GetProperty("responses"), "200").TryGetProperty("proposedAssignments", out _));
        var commit = paths.GetProperty(presentations + "/import-commit").GetProperty("post").GetProperty("responses");
        Assert.True(EnvelopeData(root, commit, "200").TryGetProperty("assignmentsApplied", out _));
        Assert.True(JsonSchema(root, commit.GetProperty("409")).TryGetProperty("error", out _));

        foreach (var operatorPath in new[] { "/api/v1/core/survey-campaigns/{campaignId}", "/api/v1/core/survey-targets/{targetId}" })
        {
            var read = paths.GetProperty(operatorPath).GetProperty("get").GetProperty("responses");
            var capacity = Resolve(root, EnvelopeData(root, read, "200").GetProperty("responseCapacity"));
            const string name = "cumulativeAcceptedCount";
            var schema = capacity.GetProperty("properties").GetProperty(name);
            var type = schema.GetProperty("type");
            if (type.ValueKind == JsonValueKind.Array)
                Assert.Contains(type.EnumerateArray(), item => item.GetString() == "string");
            else
                Assert.Equal("string", type.GetString());
            if (capacity.TryGetProperty("required", out var required))
                Assert.DoesNotContain(required.EnumerateArray(), item => item.GetString() == name);
        }

        var rotate = paths.GetProperty("/api/v1/core/events/{eventId}/program-code/rotate")
            .GetProperty("post").GetProperty("responses");
        Assert.True(EnvelopeData(root, rotate, "200").TryGetProperty("entryRef", out _));
        var programQrOperation = paths.GetProperty("/api/v1/core/events/{eventId}/program-code/qr-export").GetProperty("get");
        Assert.Contains(programQrOperation.GetProperty("parameters").EnumerateArray(), item =>
            item.GetProperty("name").GetString() == "layout" && item.GetProperty("in").GetString() == "query");
        var programQr = programQrOperation.GetProperty("responses").GetProperty("200").GetProperty("content");
        Assert.Equal(["application/pdf", "image/png", "image/svg+xml"],
            programQr.EnumerateObject().Select(item => item.Name).Order(StringComparer.Ordinal));
        foreach (var programImage in programQr.EnumerateObject())
            Assert.Equal("binary", Resolve(root, programImage.Value.GetProperty("schema")).GetProperty("format").GetString());
        foreach (var path in new[] { "/api/v1/core/events/{eventId}/program-code/qr-history", "/api/v1/core/survey-campaigns/{campaignId}/qr-history" })
        {
            var history = paths.GetProperty(path).GetProperty("get").GetProperty("responses");
            var historyData = EnvelopeData(root, history, "200");
            var historyRow = Resolve(root, historyData.GetProperty("items").GetProperty("items")).GetProperty("properties");
            Assert.True(historyRow.TryGetProperty("actorRef", out _));
            Assert.True(historyRow.TryGetProperty("codeGenerationRefs", out _));
            Assert.True(historyData.TryGetProperty("nextCursor", out _));
        }
        var programShare = paths.GetProperty("/api/v1/core/events/{eventId}/program-code/qr-share")
            .GetProperty("get").GetProperty("responses");
        Assert.True(EnvelopeData(root, programShare, "200").TryGetProperty("programUrl", out _));
        var share = paths.GetProperty("/api/v1/core/survey-campaigns/{campaignId}/qr-share")
            .GetProperty("get").GetProperty("responses");
        var shareData = EnvelopeData(root, share, "200");
        Assert.True(shareData.TryGetProperty("title", out _));
        Assert.True(shareData.TryGetProperty("surveyUrl", out _));
        Assert.True(shareData.TryGetProperty("pngBase64", out _));
        Assert.Equal("uuid", shareData.GetProperty("codeGenerationRef").GetProperty("format").GetString());
        var copy = paths.GetProperty("/api/v1/core/survey-campaigns/{campaignId}/targets/{targetId}/link-copy")
            .GetProperty("post");
        var copyRequest = JsonSchema(root, copy.GetProperty("requestBody"));
        Assert.Equal("codeGenerationRef", Assert.Single(copyRequest.EnumerateObject()).Name);
        Assert.Equal("uuid", copyRequest.GetProperty("codeGenerationRef").GetProperty("format").GetString());
        var copyResponses = copy.GetProperty("responses");
        var copyEnvelope = JsonSchema(root, copyResponses.GetProperty("200"));
        Assert.Equal("boolean", Resolve(root, copyEnvelope.GetProperty("data")).GetProperty("type").GetString());
        Assert.True(JsonSchema(root, copyResponses.GetProperty("404")).TryGetProperty("error", out _));
        var qr = paths.GetProperty("/api/v1/core/survey-campaigns/{campaignId}/qr-export")
            .GetProperty("get").GetProperty("responses");
        var media = qr.GetProperty("200").GetProperty("content");
        Assert.Equal(["application/pdf", "image/png", "image/svg+xml"],
            media.EnumerateObject().Select(item => item.Name).Order(StringComparer.Ordinal));
        foreach (var item in media.EnumerateObject())
        {
            var schema = Resolve(root, item.Value.GetProperty("schema"));
            Assert.Equal("string", schema.GetProperty("type").GetString());
            Assert.Equal("binary", schema.GetProperty("format").GetString());
        }
        Assert.True(JsonSchema(root, qr.GetProperty("413")).TryGetProperty("error", out _));
    }

    private static JsonElement EnvelopeData(JsonElement root, JsonElement responses, string status)
    {
        var envelope = JsonSchema(root, responses.GetProperty(status));
        Assert.True(envelope.TryGetProperty("requestId", out _));
        Assert.True(envelope.TryGetProperty("warnings", out _));
        return Resolve(root, envelope.GetProperty("data")).GetProperty("properties");
    }

    private static JsonElement JsonSchema(JsonElement root, JsonElement response) =>
        Resolve(root, response.GetProperty("content").GetProperty("application/json").GetProperty("schema"))
            .GetProperty("properties");

    private static JsonElement Resolve(JsonElement root, JsonElement schema)
    {
        if (schema.TryGetProperty("$ref", out var reference))
        {
            var component = root.GetProperty("components").GetProperty("schemas")
                .GetProperty(reference.GetString()!.Split('/')[^1]);
            return Resolve(root, component);
        }
        if (schema.TryGetProperty("oneOf", out var variants))
        {
            var dto = Assert.Single(variants.EnumerateArray(), item => item.TryGetProperty("$ref", out _));
            Assert.Contains(variants.EnumerateArray(), item =>
                item.TryGetProperty("type", out var type) && type.GetString() == "null");
            return Resolve(root, dto);
        }
        return schema;
    }

    private sealed class OperatorControllers : ApplicationPart, IApplicationPartTypeProvider
    {
        public override string Name => "AQ operator controllers";

        public IEnumerable<TypeInfo> Types =>
        [
            typeof(AqSurveyManagementController).GetTypeInfo(),
            typeof(AqRosterImportController).GetTypeInfo(),
            typeof(AqSurveyEntryCodesController).GetTypeInfo()
        ];
    }
}
