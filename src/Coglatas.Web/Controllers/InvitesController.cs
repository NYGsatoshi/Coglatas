using System.ComponentModel.DataAnnotations;
using Coglatas.Application.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Coglatas.Web.Controllers;

[ApiController]
[Route("api/invites")]
public sealed class InvitesController(IAuthService authService) : ControllerBase
{
    // Preferred validation entry point: keep the bearer token out of the request URL.
    // Request bodies containing credentials must not be recorded by logging middleware.
    [HttpPost("validate")]
    [AllowAnonymous]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> ValidateByBody(
        [FromBody] ValidateInviteRequest request,
        CancellationToken cancellationToken)
    {
        var result = await authService.ValidateInviteAsync(request.Token, cancellationToken);
        return result.IsSuccess
            ? Ok(result.Value)
            : InviteProblem(result.Error, "Invite validation failed.");
    }

    // Retained for existing callers only. The query-string form exposes the bearer token in URLs;
    // new clients must use POST /api/invites/validate.
    [HttpGet("validate")]
    [AllowAnonymous]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Validate(
        [FromQuery, Required, RegularExpression("^[a-f0-9]{64}$")] string token,
        CancellationToken cancellationToken)
    {
        var result = await authService.ValidateInviteAsync(token, cancellationToken);
        return result.IsSuccess
            ? Ok(result.Value)
            : InviteProblem(result.Error, "Invite validation failed.");
    }

    // Accepting a valid invitation establishes the session, so authentication cannot be required beforehand.
    [HttpPost("accept")]
    [AllowAnonymous]
    [EnableRateLimiting("invite")]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<LoginResponse>> Accept(AcceptInviteRequest request, CancellationToken cancellationToken)
    {
        var result = await authService.AcceptInviteAsync(request, cancellationToken);
        if (!result.IsSuccess || result.Value is null)
        {
            return InviteProblem(result.Error, "Invite acceptance failed.");
        }

        await AuthenticationCookieSignIn.SignInAsync(HttpContext, result.Value);
        return Ok(result.Value);
    }

    private ObjectResult InviteProblem(string? detail, string title)
    {
        return Problem(
            title: title,
            detail: string.IsNullOrWhiteSpace(detail) ? "Invite is invalid." : detail,
            statusCode: StatusCodes.Status404NotFound);
    }
}

public sealed record ValidateInviteRequest
{
    [Required]
    [RegularExpression("^[a-f0-9]{64}$")]
    public string Token { get; init; } = string.Empty;
}
