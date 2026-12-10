namespace SystemGuardian.Core.Models;

/// <summary>Wire protocol used to talk to a provider.</summary>
public enum AiProtocol
{
    Ollama,
    OpenAiCompatible,
    Anthropic,
}

/// <summary>
/// Static description of a supported AI provider: defaults, protocol and capabilities.
/// Default model names are only suggestions — the "Загрузить модели" button fetches the real list from the provider.
/// </summary>
public sealed record AiProviderInfo(
    AiProvider Id,
    string DisplayName,
    AiProtocol Protocol,
    string DefaultEndpoint,
    string DefaultModel,
    string[] SuggestedModels,
    bool RequiresApiKey,
    bool IsLocal,
    // Native JSON-schema response format. When false, the schema is put into the prompt instead.
    bool SupportsJsonSchema,
    string? ApiKeyUrl);

public static class AiProviders
{
    public static IReadOnlyList<AiProviderInfo> All { get; } =
    [
        new(AiProvider.Ollama, "Ollama (локально)", AiProtocol.Ollama,
            "http://localhost:11434", "llama3.1:8b", ["llama3.1:8b", "qwen2.5:7b", "mistral-nemo"],
            RequiresApiKey: false, IsLocal: true, SupportsJsonSchema: true, ApiKeyUrl: null),

        new(AiProvider.OpenAI, "OpenAI", AiProtocol.OpenAiCompatible,
            "https://api.openai.com/v1", "gpt-5-mini", ["gpt-5-mini", "gpt-5", "gpt-4.1-mini"],
            RequiresApiKey: true, IsLocal: false, SupportsJsonSchema: true, ApiKeyUrl: "https://platform.openai.com/api-keys"),

        new(AiProvider.Anthropic, "Anthropic Claude", AiProtocol.Anthropic,
            "https://api.anthropic.com", "claude-sonnet-5-5", ["claude-sonnet-5-5", "claude-haiku-5-5", "claude-opus-5-5"],
            RequiresApiKey: true, IsLocal: false, SupportsJsonSchema: false, ApiKeyUrl: "https://console.anthropic.com/settings/keys"),

        new(AiProvider.Gemini, "Google Gemini", AiProtocol.OpenAiCompatible,
            "https://generativelanguage.googleapis.com/v1beta/openai", "gemini-2.5-flash", ["gemini-2.5-flash", "gemini-2.5-pro"],
            RequiresApiKey: true, IsLocal: false, SupportsJsonSchema: true, ApiKeyUrl: "https://aistudio.google.com/apikey"),

        new(AiProvider.OpenRouter, "OpenRouter", AiProtocol.OpenAiCompatible,
            "https://openrouter.ai/api/v1", "openai/gpt-5-mini", ["openai/gpt-5-mini", "google/gemini-2.5-flash", "deepseek/deepseek-chat"],
            RequiresApiKey: true, IsLocal: false, SupportsJsonSchema: false, ApiKeyUrl: "https://openrouter.ai/keys"),

        new(AiProvider.Groq, "Groq", AiProtocol.OpenAiCompatible,
            "https://api.groq.com/openai/v1", "llama-3.3-70b-versatile", ["llama-3.3-70b-versatile", "llama-3.1-8b-instant"],
            RequiresApiKey: true, IsLocal: false, SupportsJsonSchema: false, ApiKeyUrl: "https://console.groq.com/keys"),

        new(AiProvider.DeepSeek, "DeepSeek", AiProtocol.OpenAiCompatible,
            "https://api.deepseek.com/v1", "deepseek-chat", ["deepseek-chat", "deepseek-reasoner"],
            RequiresApiKey: true, IsLocal: false, SupportsJsonSchema: false, ApiKeyUrl: "https://platform.deepseek.com/api_keys"),

        new(AiProvider.Mistral, "Mistral AI", AiProtocol.OpenAiCompatible,
            "https://api.mistral.ai/v1", "mistral-small-latest", ["mistral-small-latest", "mistral-large-latest"],
            RequiresApiKey: true, IsLocal: false, SupportsJsonSchema: false, ApiKeyUrl: "https://console.mistral.ai/api-keys"),

        new(AiProvider.Alem, "Alem AI (alem.ai)", AiProtocol.OpenAiCompatible,
            "https://llm.alem.ai/v1", "qwen3-8", ["qwen3-8"],
            RequiresApiKey: true, IsLocal: false, SupportsJsonSchema: true, ApiKeyUrl: "https://plus.alem.ai"),

        new(AiProvider.OpenAiCompatible, "Другой OpenAI-совместимый (LM Studio, vLLM…)", AiProtocol.OpenAiCompatible,
            "http://localhost:1234/v1", "", [],
            RequiresApiKey: false, IsLocal: false, SupportsJsonSchema: false, ApiKeyUrl: null),
    ];

    public static AiProviderInfo Get(AiProvider id) => All.First(p => p.Id == id);
}
