using System.Security.Claims;
using Coglatas.Application.Auth;
using Coglatas.Application.Common.Interfaces;
using Coglatas.Domain.Enums;
using Coglatas.Web.Models;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;

namespace Coglatas.Web.Security;

public sealed class DbSessionCookieAuthenticationEvents(
    IUserSessionService userSessionService,
    ICurrentTenant currentTenant,
    ILogger<DbSessionCookieAuthenticationEvents> logger) : CookieAuthenticationEvents
{
    public override async Task RedirectToLogin(RedirectContext<CookieAuthenticationOptions> context)
    {
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        if (IsApiPath(context.Request.Path))
        {
            await context.Response.WriteAsJsonAsync(ApiEnvelope.Error(
                context.HttpContext,
                StatusCodes.Status401Unauthorized,
                "AuthenticationRequired",
                "Authentication is required."));
        }
    }

    public override async Task RedirectToAccessDenied(RedirectContext<CookieAuthenticationOptions> context)
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        if (IsApiPath(context.Request.Path))
        {
            await context.Response.WriteAsJsonAsync(ApiEnvelope.Error(
                context.HttpContext,
                StatusCodes.Status403Forbidden,
                "CapabilityDenied",
                "You are not allowed to perform this action."));
        }
    }

    public override async Task ValidatePrincipal(CookieValidatePrincipalContext context)
    {
        var userIdValue = context.Principal?.FindFirstValue(ClaimTypes.NameIdentifier);
        var sessionIdValue = context.Principal?.FindFirstValue("session_id");

        if (!Guid.TryParse(userIdValue, out var userId) ||
            !Guid.TryParse(sessionIdValue, out var sessionId))
        {
            await RejectAsync(context, "MissingSessionClaim");
            return;
        }

        var result = await userSessionService.ValidateSessionAsync(
            userId,
            sessionId,
            currentTenant.IsAvailable ? currentTenant.TenantId : null,
            RequiresActiveTenantMembership(context.HttpContext),
            context.HttpContext.RequestAborted);

        if (!result.IsValid)
        {
            await RejectAsync(context, result.FailureReason ?? "SessionInvalid");
            return;
        }

        if (context.Principal?.Identity is not ClaimsIdentity identity ||
            result.CurrentSystemRole is not { } role ||
            !MatchesCurrentRole(context.Principal, role))
        {
            await RejectAsync(context, "SessionRoleChanged");
            return;
        }

        var roleName = role.ToString();
        foreach (var claim in identity.Claims.Where(claim =>
                     claim.Type == identity.RoleClaimType || claim.Type is "system_role" or "capability").ToArray())
        {
            identity.RemoveClaim(claim);
        }

        identity.AddClaim(new Claim(identity.RoleClaimType, roleName));
        identity.AddClaim(new Claim("system_role", roleName));
        identity.AddClaims(AuthCapabilities.ForRole(role).Select(capability => new Claim("capability", capability)));
    }

    private static bool MatchesCurrentRole(ClaimsPrincipal principal, SystemRole currentRole)
    {
        var roleClaim = principal.FindFirstValue("system_role");
        // The account service reads system_role, while ASP.NET role authorization
        // reads ClaimTypes.Role. Require both to match the same persisted authority.
        return roleClaim is not null &&
               Enum.IsDefined(typeof(SystemRole), roleClaim) &&
               Enum.TryParse<SystemRole>(roleClaim, out var role) &&
               role == currentRole &&
               principal.FindAll("system_role").Select(claim => claim.Value).SequenceEqual([roleClaim]) &&
               principal.FindAll(ClaimTypes.Role).Select(claim => claim.Value).SequenceEqual([roleClaim]);
    }

    private static bool RequiresActiveTenantMembership(HttpContext context)
    {
        var path = context.Request.Path;
        if (!path.StartsWithSegments("/api") && !path.StartsWithSegments("/hubs"))
        {
            return false;
        }

        if (path.StartsWithSegments("/hubs"))
        {
            return true;
        }

        // The public code establishes the target tenant; the public survey
        // store checks membership against that tenant before any identity use.
        return !AqPublicRoutes.IsPublicSurvey(path) &&
               !path.StartsWithSegments("/api/auth") &&
               !path.StartsWithSegments("/api/security") &&
               !path.StartsWithSegments("/api/platform") &&
               !path.StartsWithSegments("/api/tenants/my") &&
               !path.StartsWithSegments("/api/tenants/switch");
    }

    private async Task RejectAsync(CookieValidatePrincipalContext context, string reason)
    {
        logger.LogWarning("Rejecting auth cookie principal: {Reason}", reason);
        context.RejectPrincipal();
        await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
    }

    private static bool IsApiPath(PathString path) => path.StartsWithSegments("/api");
}
