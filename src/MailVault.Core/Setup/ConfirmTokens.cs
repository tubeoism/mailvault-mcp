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

    private sealed record Entry(string Operation, string Fingerprint, DateTimeOffset Expires);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, Entry> _tokens = new(StringComparer.Ordinal);

    public string Issue(string operation, object payload, TimeSpan? lifetime = null)
    {
        var now = _time.GetUtcNow();
        foreach (var (k, e) in _tokens)
            if (e.Expires <= now) _tokens.TryRemove(k, out _);
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(6)).ToLowerInvariant();
        _tokens[token] = new Entry(operation, Fingerprint(payload), now + (lifetime ?? DefaultLifetime));
        return token;
    }

    /// <summary>Consumes the token; throws <see cref="ArgumentException"/> when it is unknown, expired, used or issued for something else.</summary>
    public void Redeem(string token, string operation, object payload)
    {
        if (string.IsNullOrWhiteSpace(token) || !_tokens.TryRemove(token.Trim().ToLowerInvariant(), out var e))
            throw new ArgumentException("confirm_token is unknown or was already used: call again without it to get a new preview.");
        if (e.Expires <= _time.GetUtcNow())
            throw new ArgumentException("confirm_token has expired: call again without it to get a new preview.");
        if (e.Operation != operation || e.Fingerprint != Fingerprint(payload))
            throw new ArgumentException("confirm_token was issued for a different request: the request must be exactly the one that was previewed.");
    }

    public static string Fingerprint(object payload) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload))));
}
