using System.Text;

namespace MailVault.Core.Agent;

/// <summary>
/// Which AI tool did the work: recorded on every analysis, insight and profile (<c>model</c> columns), on thread leases
/// and in the audit actor, so the archive shows "claude-code", "claude-desktop" or "antigravity" instead of one label.
/// The MCP server knows it from <c>--client</c> (written by <see cref="McpClientInstaller"/>) or, failing that, from the
/// name the tool sends when it connects (MCP <c>clientInfo</c>).
/// </summary>
public static class AgentChannel
{
    public const string ClaudeCode = "claude-code", ClaudeDesktop = "claude-desktop", Antigravity = "antigravity";

    /// <summary>Label used before channels were recorded; kept on old rows.</summary>
    public const string Legacy = "claude-for-teams";

    public const string Unknown = "mcp";

    public static string For(McpClientKind kind) => kind switch
    {
        McpClientKind.ClaudeCode => ClaudeCode,
        McpClientKind.ClaudeDesktop => ClaudeDesktop,
        _ => Antigravity,
    };

    /// <summary>
    /// Maps a client name (from <c>--client</c> or MCP clientInfo) to a channel: the three known tools by their usual names
    /// ("claude-code", "claude-ai" / "Claude Desktop", "antigravity…"), anything else as a short lower-case slug.
    /// </summary>
    public static string Normalize(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return Unknown;
        var n = name.Trim().ToLowerInvariant();
        if (n.Contains("claude-code") || n.Contains("claude code") || n == "claude_code") return ClaudeCode;
        if (n.Contains("claude-ai") || n.Contains("claude desktop") || n.Contains("claude-desktop") || n == "claude") return ClaudeDesktop;
        if (n.Contains("antigravity")) return Antigravity;
        var sb = new StringBuilder();
        foreach (var ch in n)
        {
            if (char.IsAsciiLetterOrDigit(ch)) sb.Append(ch);
            else if (sb.Length > 0 && sb[^1] != '-') sb.Append('-');
            if (sb.Length >= 40) break;
        }
        var slug = sb.ToString().Trim('-');
        return slug.Length == 0 ? Unknown : slug;
    }
}
