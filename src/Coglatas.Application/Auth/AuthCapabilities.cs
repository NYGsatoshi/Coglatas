using Coglatas.Domain.Enums;

namespace Coglatas.Application.Auth;

public static class AuthCapabilities
{
    public static IReadOnlyList<string> ForRole(SystemRole role)
    {
        var capabilities = new List<string>
        {
            "workspace:view",
            "announcements:view",
            "projects:view",
            "files:view",
            "account:view"
        };

        if (role is SystemRole.Admin or SystemRole.PlatformAdmin or SystemRole.SystemAdmin)
        {
            capabilities.Add("audit:view");
        }

        if (role is SystemRole.PlatformAdmin or SystemRole.SystemAdmin)
        {
            capabilities.Add("admin:access");
            capabilities.Add("invite:read");
            capabilities.Add("invite:create");
        }

        return capabilities;
    }
}
