using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Coglatas.Application.Auth;

namespace Coglatas.Web.Configuration;

/// <summary>
/// Throttles repeated failed password attempts per (request source, target
/// account) pair. The lockout is deliberately scoped to the source so that an
/// unauthenticated party cannot lock a legitimate user out of their own account
/// from a different network location. State is held in process memory and is
/// bounded; it complements, and does not replace, the per-source login rate
/// limiter.
/// </summary>
public sealed class LoginSourceThrottle
{
    private const int MaxTrackedKeys = 20_000;

    private readonly AuthSecurityOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    public LoginSourceThrottle(AuthSecurityOptions options)
        : this(options, TimeProvider.System)
    {
    }

    internal LoginSourceThrottle(AuthSecurityOptions options, TimeProvider timeProvider)
    {
        _options = options;
        _timeProvider = timeProvider;
    }

    public bool IsBlocked(string source, string? email)
    {
        if (!_options.LoginLockoutEnabled || !TryCreateKey(source, email, out var key))
        {
            return false;
        }

        if (!_entries.TryGetValue(key, out var entry))
        {
            return false;
        }

        var now = _timeProvider.GetUtcNow();
        lock (entry)
        {
            if (entry.ExpiresAt <= now)
            {
                _entries.TryRemove(new KeyValuePair<string, Entry>(key, entry));
                return false;
            }

            return entry.BlockedUntil is { } blockedUntil && blockedUntil > now;
        }
    }

    public void RecordFailure(string source, string? email)
    {
        if (!_options.LoginLockoutEnabled || !TryCreateKey(source, email, out var key))
        {
            return;
        }

        var now = _timeProvider.GetUtcNow();
        var maxAttempts = Math.Max(1, _options.MaxFailedLoginAttempts);
        var duration = TimeSpan.FromMinutes(Math.Max(1, _options.LoginLockoutDurationMinutes));

        if (_entries.Count >= MaxTrackedKeys)
        {
            PurgeExpired(now);
            if (_entries.Count >= MaxTrackedKeys && !_entries.ContainsKey(key))
            {
                // Fail open on table exhaustion; the per-source rate limiter still applies.
                return;
            }
        }

        while (true)
        {
            var entry = _entries.GetOrAdd(key, _ => new Entry(now + duration));
            lock (entry)
            {
                if (!_entries.TryGetValue(key, out var current) || !ReferenceEquals(current, entry))
                {
                    continue;
                }

                if (entry.ExpiresAt <= now)
                {
                    entry.Failures = 0;
                    entry.BlockedUntil = null;
                    entry.ExpiresAt = now + duration;
                }

                entry.Failures++;
                if (entry.Failures >= maxAttempts)
                {
                    entry.BlockedUntil = now + duration;
                    entry.ExpiresAt = now + duration;
                }

                return;
            }
        }
    }

    public void Reset(string source, string? email)
    {
        if (TryCreateKey(source, email, out var key))
        {
            _entries.TryRemove(key, out _);
        }
    }

    private void PurgeExpired(DateTimeOffset now)
    {
        foreach (var pair in _entries)
        {
            if (pair.Value.ExpiresAt <= now)
            {
                _entries.TryRemove(pair);
            }
        }
    }

    private static bool TryCreateKey(string source, string? email, out string key)
    {
        key = string.Empty;
        if (string.IsNullOrWhiteSpace(email))
        {
            return false;
        }

        var material = $"{source}\n{email.Trim().ToUpperInvariant()}";
        key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(material)));
        return true;
    }

    private sealed class Entry(DateTimeOffset expiresAt)
    {
        public int Failures { get; set; }

        public DateTimeOffset? BlockedUntil { get; set; }

        public DateTimeOffset ExpiresAt { get; set; } = expiresAt;
    }
}
