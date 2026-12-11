using System.Collections.Concurrent;

namespace RobotMissionMS.Api.Authorization;

/// <summary>
/// Locks a username for <see cref="LockMinutes"/> minutes after <see cref="MaxFailures"/> wrong logins inside
/// <see cref="WindowMinutes"/> minutes, so a password cannot be guessed by trying thousands of times.
/// Kept in memory only (no database change): a backend restart clears every counter. A correct login clears the counter.
/// </summary>
public sealed class LoginThrottle(TimeProvider clock)
{
    public const int MaxFailures = 5;
    public const int WindowMinutes = 15;
    public const int LockMinutes = 15;

    private sealed record Entry(int Failures, DateTimeOffset FirstFailure, DateTimeOffset? LockedUntil);

    private readonly ConcurrentDictionary<string, Entry> entries = new(StringComparer.OrdinalIgnoreCase);

    private static string Key(string? username) => username?.Trim() ?? string.Empty;

    /// <summary>Minutes left (rounded up) while the username is locked, otherwise null.</summary>
    public int? MinutesLocked(string? username)
    {
        if (Key(username).Length == 0 || !entries.TryGetValue(Key(username), out var entry) || entry.LockedUntil is not { } until) return null;
        var left = until - clock.GetUtcNow();
        if (left > TimeSpan.Zero) return (int)Math.Ceiling(left.TotalMinutes);
        entries.TryRemove(Key(username), out _);
        return null;
    }

    public void Failed(string? username)
    {
        if (Key(username).Length == 0) return;          // an empty name never logs in, nothing to protect
        var now = clock.GetUtcNow();
        entries.AddOrUpdate(Key(username),
            _ => new Entry(1, now, null),
            (_, old) =>
            {
                var fresh = now - old.FirstFailure > TimeSpan.FromMinutes(WindowMinutes) ? new Entry(0, now, null) : old;
                var failures = fresh.Failures + 1;
                return fresh with { Failures = failures, LockedUntil = failures >= MaxFailures ? now.AddMinutes(LockMinutes) : null };
            });
    }

    public void Succeeded(string? username) => entries.TryRemove(Key(username), out _);
}
