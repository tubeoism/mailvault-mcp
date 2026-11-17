using Anthropic.Models.Beta.Messages;

namespace PstDistill.Core.Analysis;

/// <summary>
/// Claude-specific request defaults applied through <c>ChatOptions.RawRepresentationFactory</c>:
/// server-side refusal fallback ("default" routing) so a safety-classifier decline is retried on the
/// server-defined substitute model instead of failing the thread.
/// </summary>
internal static class ClaudeRequestDefaults
{
    public const string FallbackBeta = "server-side-fallback-2026-07-01";

    public static MessageCreateParams Create(AiProviderSettings s) => new()
    {
        Model = s.Model,
        MaxTokens = s.MaxOutputTokens,
        Messages = [],
        Betas = [FallbackBeta],
        Fallbacks = new Default(),
    };
}
