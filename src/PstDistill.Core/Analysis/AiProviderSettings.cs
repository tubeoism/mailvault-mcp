using System.ClientModel;
using Anthropic;
using Microsoft.Extensions.AI;
using OllamaSharp;
using OpenAI;

namespace PstDistill.Core.Analysis;

public enum AiProvider { Claude, OpenAICompatible, Ollama, ClaudeTeamsMcp }

public sealed class AiProviderSettings
{
    public AiProvider Provider { get; set; } = AiProvider.Claude;
    public string Model { get; set; } = DefaultModel(AiProvider.Claude);
    public string? Endpoint { get; set; }
    public string? ApiKey { get; set; }              // decrypted at runtime only; persisted via DPAPI by the desktop app
    public int Threshold { get; set; } = 3;
    public int MaxParallel { get; set; } = 3;
    public int MaxOutputTokens { get; set; } = 16_000;
    /// <summary>USD per 1M tokens, used by the cost estimator.</summary>
    public decimal InputPricePerMTok { get; set; } = 4.00m;
    public decimal OutputPricePerMTok { get; set; } = 20.00m;

    public static string DefaultModel(AiProvider p) => p switch
    {
        AiProvider.Claude => "claude-opus-5-5",
        AiProvider.OpenAICompatible => "gpt-4.1-mini",
        AiProvider.Ollama => "qwen3:14b",
        _ => "claude-for-teams (MCP)",
    };

    public static (decimal In, decimal Out) DefaultPrice(AiProvider p, string model) => (p, model) switch
    {
        (AiProvider.Claude, "claude-opus-5-5") => (4.00m, 20.00m),
        (AiProvider.Claude, "claude-sonnet-5-5") => (2.00m, 10.00m),
        (AiProvider.Claude, "claude-haiku-5-5") => (0.10m, 0.50m),
        (AiProvider.Claude, "claude-fable-5-2") => (8.00m, 40.00m),
        (AiProvider.Ollama, _) or (AiProvider.ClaudeTeamsMcp, _) => (0m, 0m),
        _ => (0m, 0m),
    };
}

public static class ChatClientFactory
{
    public static IChatClient Create(AiProviderSettings s)
    {
        switch (s.Provider)
        {
            case AiProvider.Claude:
            {
                if (string.IsNullOrWhiteSpace(s.ApiKey))
                    throw new InvalidOperationException("Chưa nhập API key Anthropic.");
                var client = new AnthropicClient { ApiKey = s.ApiKey };
                // Beta surface so the server-side refusal fallback can be requested per call.
                return client.Beta.AsIChatClient(s.Model, s.MaxOutputTokens);
            }
            case AiProvider.OpenAICompatible:
            {
                var options = new OpenAIClientOptions();
                if (!string.IsNullOrWhiteSpace(s.Endpoint)) options.Endpoint = new Uri(s.Endpoint);
                var key = string.IsNullOrWhiteSpace(s.ApiKey) ? "not-needed" : s.ApiKey;
                return new OpenAI.Chat.ChatClient(s.Model, new ApiKeyCredential(key), options).AsIChatClient();
            }
            case AiProvider.Ollama:
                return new OllamaApiClient(new Uri(string.IsNullOrWhiteSpace(s.Endpoint) ? "http://localhost:11434" : s.Endpoint), s.Model);
            default:
                throw new InvalidOperationException("Chế độ Claude for Teams (MCP) không dùng IChatClient — phân tích chạy qua PstDistill.Mcp.");
        }
    }
}
