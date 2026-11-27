namespace MailVault.Core.Agent;

/// <summary>
/// Common result shape of the guided (setup / knowledge / evidence) tools: the data, what the agent should warn the user
/// about, and the recommended next steps so the agent can lead the conversation without guessing.
/// </summary>
public sealed record ToolResult(object? Data, IReadOnlyList<string>? Warnings = null, IReadOnlyList<string>? NextSteps = null,
    IReadOnlyList<string>? Citations = null);

/// <summary>Preview of a two-phase write: nothing has changed yet; repeat the same call with <see cref="ConfirmToken"/> to apply it.</summary>
public sealed record WritePreview(string Operation, object Changes, string ConfirmToken, int ExpiresInMinutes);
