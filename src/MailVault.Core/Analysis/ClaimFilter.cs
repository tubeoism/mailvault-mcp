using MailVault.Core.Domain;

namespace MailVault.Core.Analysis;

/// <summary>
/// Which threads a claim (or a queue count / estimate) covers: a group, a client or project name (contains, like
/// search_threads) and/or explicit thread ids. Empty = the whole queue.
/// </summary>
public sealed record ClaimFilter(ThreadGroup? Group = null, string? Client = null, string? Project = null, IReadOnlyCollection<long>? ThreadIds = null)
{
    public bool IsEmpty => Group is null && string.IsNullOrWhiteSpace(Client) && string.IsNullOrWhiteSpace(Project) && ThreadIds is not { Count: > 0 };
}
