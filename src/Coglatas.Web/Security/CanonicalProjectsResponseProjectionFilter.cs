using System.Text.Json;
using System.Text.Json.Nodes;
using Coglatas.Application.Projects;
using Coglatas.Application.Security.Redaction;
using Coglatas.Web.Controllers;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Coglatas.Web.Security;

/// <summary>
/// ProjectsController has a large compatibility surface. Enforce the canonical
/// response projection once at the MVC result boundary so individual actions
/// cannot accidentally return a successful DTO without FieldAccessPolicy.
/// Task File responses use the stricter FileMetadata profile because filename,
/// uploader, target label, and classification are independently protected even
/// after record-level Task authorization succeeds.
/// </summary>
public sealed class CanonicalProjectsResponseProjectionFilter : IAsyncResultFilter
{
    private static readonly JsonSerializerOptions ProjectionJson = new(JsonSerializerDefaults.Web);

    public async Task OnResultExecutionAsync(
        ResultExecutingContext context,
        ResultExecutionDelegate next)
    {
        if (context.Controller is ProjectsController &&
            context.Result is ObjectResult objectResult &&
            objectResult.Value is not null &&
            IsSuccess(objectResult.StatusCode))
        {
            var source = objectResult.Value;
            var projected = Project(context.HttpContext, source);
            if (source is CanonicalTaskDetailResponse detail)
            {
                var files = Project(context.HttpContext, detail.Files);
                if (!ReferenceEquals(files, detail.Files))
                {
                    // Keep UiDetail for the aggregate and use the same policy as
                    // the dedicated file endpoint for its embedded file page.
                    var aggregate = projected as JsonObject
                        ?? JsonSerializer.SerializeToNode(projected, ProjectionJson)!.AsObject();
                    aggregate["files"] = JsonSerializer.SerializeToNode(files, ProjectionJson);
                    projected = aggregate;
                }
            }

            objectResult.Value = projected;
        }

        await next();
    }

    private static object Project(HttpContext httpContext, object source) =>
        CanonicalRedactionProjection.Apply(
            httpContext,
            source,
            ProfileFor(source),
            "ProjectsController",
            RedactionAuthorizationState.Allowed);

    public static RedactionProfile ProfileFor(object value) => value switch
    {
        TaskFileAssociationResponse or TaskFileAssociationPage => RedactionProfile.FileMetadata,
        _ => RedactionProfile.UiDetail
    };

    private static bool IsSuccess(int? statusCode)
    {
        var status = statusCode ?? StatusCodes.Status200OK;
        return status is >= StatusCodes.Status200OK and < StatusCodes.Status300MultipleChoices;
    }
}
