using Coglatas.Application.Forms.PublicSurveys;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace Coglatas.Web.OpenApi;

/// <summary>Describes the strictly parsed public survey command.</summary>
public sealed class AqPublicOpenApiOperationTransformer : IOpenApiOperationTransformer
{
    public Task TransformAsync(
        OpenApiOperation operation, OpenApiOperationTransformerContext context,
        CancellationToken cancellationToken)
    {
        var path = context.Description.RelativePath;
        if (path == "api/v1/public/events/{code}/presentations")
        {
            operation.OperationId = "getPublishedSurveyProgram";
            ConfigureProgramQuery(operation, "cursor", Text(1), "Continuation token for this published program.");
            ConfigureProgramQuery(operation, "pageSize", new OpenApiSchema
            {
                Type = JsonSchemaType.Integer,
                Minimum = "1",
                Maximum = AqPublicSurveyService.MaximumPageSize.ToString(System.Globalization.CultureInfo.InvariantCulture)
            });
            ConfigureProgramQuery(operation, "search", Text(maximum: AqProgramFilters.MaximumTextLength), "Search the published presentation title.");
            ConfigureProgramQuery(operation, "venue", Text(maximum: AqProgramFilters.MaximumTextLength), "Search the published venue.");
            ConfigureProgramQuery(operation, "from", new OpenApiSchema { Type = JsonSchemaType.String, Format = "date-time" },
                "Inclusive scheduled start bound as a UTC date and time ending in Z.");
            ConfigureProgramQuery(operation, "until", new OpenApiSchema { Type = JsonSchemaType.String, Format = "date-time" },
                "Exclusive scheduled start bound as a UTC date and time ending in Z.");
            return Task.CompletedTask;
        }

        if (path == "api/v1/public/surveys/{code}")
        {
            operation.OperationId = "getPublishedSurveyForm";
            AllowOptionalSession(operation, context);
            return Task.CompletedTask;
        }

        if (path != "api/v1/public/surveys/{code}/submissions" ||
            !string.Equals(context.Description.HttpMethod, HttpMethods.Post, StringComparison.OrdinalIgnoreCase))
        {
            return Task.CompletedTask;
        }

        operation.OperationId = "submitPublicSurvey";
        AllowOptionalSession(operation, context);

        operation.Parameters ??= [];
        operation.Parameters.Add(Header("X-CSRF-Token", Text(1),
            "Send the request token and matching antiforgery cookie from the guest-capable bootstrap."));
        var key = Text(8, 128, "[!-~]");
        key.Not = Text(pattern: "[^ -~]");
        operation.Parameters.Add(Header("Idempotency-Key", key,
            "Use a fresh unpredictable key for this intent and reuse it for retries."));

        operation.RequestBody = new OpenApiRequestBody
        {
            Required = true,
            Content = new Dictionary<string, IOpenApiMediaType>
            {
                ["application/json"] = new OpenApiMediaType()
                {
                    Schema = ClosedObject(new Dictionary<string, IOpenApiSchema>
                    {
                        ["versionRef"] = Text(1),
                        ["schemaDigest"] = Text(64, 64, "^[0-9a-f]{64}$"),
                        ["answers"] = new OpenApiSchema
                        {
                            Type = JsonSchemaType.Array,
                            Items = ClosedObject(new Dictionary<string, IOpenApiSchema>
                            {
                                ["fieldKey"] = Text(1),
                                ["value"] = new OpenApiSchema
                                {
                                    OneOf =
                                    [
                                        Text(),
                                        new OpenApiSchema { Type = JsonSchemaType.Number },
                                        new OpenApiSchema { Type = JsonSchemaType.Boolean },
                                        new OpenApiSchema
                                        {
                                            Type = JsonSchemaType.Array, Items = Text(1), UniqueItems = true
                                        }
                                    ]
                                }
                            }, "fieldKey", "value")
                        },
                        ["name"] = Text(1),
                        ["accountOptIn"] = new OpenApiSchema { Type = JsonSchemaType.Boolean }
                    }, "versionRef", "schemaDigest", "answers")
                }
            }
        };

        return Task.CompletedTask;
    }

    private static void ConfigureProgramQuery(
        OpenApiOperation operation, string name, IOpenApiSchema schema, string? description = null)
    {
        operation.Parameters ??= [];
        var parameter = operation.Parameters.OfType<OpenApiParameter>().SingleOrDefault(parameter =>
            parameter.In == ParameterLocation.Query && parameter.Name == name);
        if (parameter is null)
        {
            parameter = new OpenApiParameter { Name = name, In = ParameterLocation.Query };
            operation.Parameters.Add(parameter);
        }
        parameter.Schema = schema;
        parameter.Description = description;
    }

    private static void AllowOptionalSession(OpenApiOperation operation, OpenApiOperationTransformerContext context)
    {
        var document = context.Document ??
            throw new InvalidOperationException("OpenAPI operation requires its document context.");
        operation.Security =
        [
            new OpenApiSecurityRequirement(),
            new OpenApiSecurityRequirement
            {
                [new OpenApiSecuritySchemeReference(SecurityOpenApiOperationTransformer.CookieSchemeName, document)] = []
            }
        ];
    }

    private static OpenApiParameter Header(string name, IOpenApiSchema schema, string description) =>
        new() { In = ParameterLocation.Header, Name = name, Required = true, Schema = schema, Description = description };

    private static OpenApiSchema Text(int? minimum = null, int? maximum = null, string? pattern = null) =>
        new() { Type = JsonSchemaType.String, MinLength = minimum, MaxLength = maximum, Pattern = pattern };

    private static OpenApiSchema ClosedObject(
        Dictionary<string, IOpenApiSchema> properties, params string[] required) =>
        new()
        {
            Type = JsonSchemaType.Object, AdditionalPropertiesAllowed = false,
            Properties = properties, Required = required.ToHashSet(StringComparer.Ordinal)
        };
}
