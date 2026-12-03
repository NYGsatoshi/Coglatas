using Coglatas.Application.Auth;
using Coglatas.Web.Configuration;

namespace Coglatas.Tests.Auth;

public sealed class LoginSourceThrottleTests
{
    private static LoginSourceThrottle Create() => new(new AuthSecurityOptions
    {
        LoginLockoutEnabled = true,
        MaxFailedLoginAttempts = 3,
        LoginLockoutDurationMinutes = 15
    });

    [Fact]
    public void RepeatedFailuresBlockOnlyTheOffendingSource()
    {
        var throttle = Create();
        for (var attempt = 0; attempt < 3; attempt++)
        {
            throttle.RecordFailure("ip:203.0.113.10", "student@example.com");
        }

        Assert.True(throttle.IsBlocked("ip:203.0.113.10", "STUDENT@example.com "));
        Assert.False(throttle.IsBlocked("ip:198.51.100.20", "student@example.com"));
        Assert.False(throttle.IsBlocked("ip:203.0.113.10", "other@example.com"));
    }

    [Fact]
    public void FailuresBelowThresholdDoNotBlockAndSuccessResetsState()
    {
        var throttle = Create();
        throttle.RecordFailure("ip:203.0.113.10", "student@example.com");
        throttle.RecordFailure("ip:203.0.113.10", "student@example.com");
        Assert.False(throttle.IsBlocked("ip:203.0.113.10", "student@example.com"));

        throttle.Reset("ip:203.0.113.10", "student@example.com");
        throttle.RecordFailure("ip:203.0.113.10", "student@example.com");
        Assert.False(throttle.IsBlocked("ip:203.0.113.10", "student@example.com"));
    }
}
