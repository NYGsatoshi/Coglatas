using System.Text.Json.Nodes;
using Coglatas.Web.Controllers;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace Coglatas.Web.OpenApi;

public sealed class FeedbackExportOpenApiOperationTransformer : IOpenApiOperationTransformer
{
    public Task TransformAsync(OpenApiOperation operation, OpenApiOperationTransformerContext context,
        CancellationToken cancellationToken)
    {
        if (context.Description.RelativePath != "api/v1/core/presentation-feedback-exports/{id}/download-grants/{grantId}/content" ||
            context.Description.HttpMethod != HttpMethods.Get ||
            operation.Responses?.TryGetValue("200", out var response) != true ||
            response is not OpenApiResponse attachment)
            return Task.CompletedTask;

        attachment.Description = "CSV attachment by default. Select JSON, XLSX or PDF with the format parameter.";
        attachment.Content ??= new Dictionary<string, IOpenApiMediaType>();
        attachment.Content["application/json"] = new OpenApiMediaType { Schema = JsonAttachmentSchema() };
        attachment.Content[FeedbackCsvController.WorkbookContentType] = new OpenApiMediaType
        {
            Schema = new OpenApiSchema { Type = JsonSchemaType.String, Format = "binary" }
        };
        attachment.Content["application/pdf"] = new OpenApiMediaType
        {
            Schema = new OpenApiSchema { Type = JsonSchemaType.String, Format = "binary" }
        };
        var format = operation.Parameters?.OfType<OpenApiParameter>().SingleOrDefault(parameter =>
            parameter.In == ParameterLocation.Query && parameter.Name == "format");
        if (format is not null)
        {
            format.Description = "Attachment format. CSV is the default.";
            format.Schema = new OpenApiSchema
            {
                Type = JsonSchemaType.String,
                Enum = [JsonValue.Create("csv"), JsonValue.Create("json"), JsonValue.Create("xlsx"), JsonValue.Create("pdf")],
                Default = JsonValue.Create("csv")
            };
        }

        return Task.CompletedTask;
    }

    private static OpenApiSchema JsonAttachmentSchema() =>
        new()
        {
            Type = JsonSchemaType.Object,
            AdditionalPropertiesAllowed = false,
            Required = new HashSet<string>(["schemaVersion", "mode", "timeZone", "columns", "rows"], StringComparer.Ordinal),
            Properties = new Dictionary<string, IOpenApiSchema>
            {
                ["schemaVersion"] = new OpenApiSchema { Type = JsonSchemaType.Integer, Enum = [JsonValue.Create(1)] },
                ["mode"] = new OpenApiSchema
                {
                    Type = JsonSchemaType.String,
                    Enum = [JsonValue.Create("aggregate"), JsonValue.Create("detail")]
                },
                ["timeZone"] = new OpenApiSchema { Type = JsonSchemaType.String, Enum = [JsonValue.Create("UTC")] },
                ["columns"] = ArrayOf(new OpenApiSchema { Type = JsonSchemaType.String }),
                ["rows"] = ArrayOf(new OpenApiSchema
                {
                    Type = JsonSchemaType.Object,
                    AdditionalProperties = new OpenApiSchema
                    {
                        Type = JsonSchemaType.String | JsonSchemaType.Number | JsonSchemaType.Boolean |
                            JsonSchemaType.Array | JsonSchemaType.Null,
                        Items = new OpenApiSchema { Type = JsonSchemaType.String }
                    }
                })
            }
        };

    private static OpenApiSchema ArrayOf(IOpenApiSchema items) =>
        new() { Type = JsonSchemaType.Array, Items = items };
}
