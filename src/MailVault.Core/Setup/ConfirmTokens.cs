using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MailVault.Core.Setup;

/// <summary>
/// Two-phase writes for agents: the first call of a bulk or risky write only previews it and receives a token bound to
/// that exact operation and payload; the write runs only when the same request comes back with the token
/// (after the user approved the preview). Tokens are single-use and expire.
/// </summary>
public sealed class ConfirmTokens(TimeProvider? time = null)
{
    public static readonly TimeSpan DefaultLifetime = TimeSpan.FromMinutes(15);

    /// <summary>Previews kept waiting; the oldest goes first (a purge preview keeps its list of emails in memory).</summary>
    internal const int MaxPending = 256;

    private sealed record Entry(string Operation, string Fingerprint, DateTimeOffset Expires, object? State, long Order);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, Entry> _tokens = new(StringComparer.Ordinal);
    private long _order;

    /// <param name="state">Kept with the token and handed back by <see cref="Redeem"/>: what exactly was previewed (e.g. the
    /// email ids a purge showed), so the confirmed write acts on that and not on whatever matches by then.</param>
    public string Issue(string operation, object payload, TimeSpan? lifetime = null, object? state = null)
    {
        var now = _time.GetUtcNow();
        foreach (var (k, e) in _tokens)
            if (e.Expires <= now) _tokens.TryRemove(k, out _);
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        _tokens[token] = new Entry(operation, Fingerprint(payload), now + (lifetime ?? DefaultLifetime), state, Interlocked.Increment(ref _order));
        foreach (var (k, _) in _tokens.OrderByDescending(t => t.Value.Order).Skip(MaxPending)) _tokens.TryRemove(k, out _);
        return token;
    }

    /// <summary>Consumes the token; throws <see cref="ArgumentException"/> when it is unknown, expired, used or issued for something else.</summary>
    public object? Redeem(string token, string operation, object payload)
    {
        if (string.IsNullOrWhiteSpace(token) || !_tokens.TryRemove(token.Trim().ToLowerInvariant(), out var e))
            throw new ArgumentException("confirmToken is unknown or was already used: call again without it to get a new preview.");
        if (e.Expires <= _time.GetUtcNow())
            throw new ArgumentException("confirmToken has expired: call again without it to get a new preview.");
        if (e.Operation != operation || e.Fingerprint != Fingerprint(payload))
            throw new ArgumentException("confirmToken was issued for a different request: the request must be exactly the one that was previewed.");
        return e.State;
    }

    public static string Fingerprint(object payload) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload))));
}
