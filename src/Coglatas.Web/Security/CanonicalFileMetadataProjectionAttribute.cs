using Coglatas.Application.Artifacts;
using Coglatas.Application.Files;
using Coglatas.Application.Security.Redaction;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Coglatas.Web.Security;

/// <summary>Projects successful attachment and artifact version metadata before MVC serializes it.</summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class CanonicalFileMetadataProjectionAttribute : ResultFilterAttribute
{
    public override void OnResultExecuting(ResultExecutingContext context)
    {
        if (context.Result is ObjectResult { Value: not null } result &&
            (result.StatusCode ?? StatusCodes.Status200OK) is >= 200 and < 300 &&
            result.Value is AttachmentResponse or ArtifactDetailResponse or ArtifactVersionResponse or IReadOnlyList<ArtifactVersionResponse>)
        {
            result.Value = CanonicalRedactionProjection.Apply(
                context.HttpContext,
                result.Value,
                RedactionProfile.FileMetadata,
                context.Controller.GetType().Name,
                RedactionAuthorizationState.Allowed);
        }
    }
}
