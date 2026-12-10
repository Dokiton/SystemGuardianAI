using System.Text.Json.Serialization;

namespace SystemGuardian.Core.Models;

public enum AiProvider
{
    Ollama,
    /// <summary>Custom OpenAI-compatible endpoint (LM Studio, vLLM, a corporate proxy...).</summary>
    OpenAiCompatible,
    OpenAI,
    Anthropic,
    Gemini,
    OpenRouter,
    Groq,
    DeepSeek,
    Mistral,
    Alem,
}

/// <summary>Connection settings for one provider. Each provider keeps its own key, so switching doesn't lose them.</summary>
public sealed class AiProviderSettings
{
    public string Endpoint { get; set; } = "";
    public string Model { get; set; } = "";
    public string ApiKey { get; set; } = "";

    public AiProviderSettings Clone() => (AiProviderSettings)MemberwiseClone();

    public static AiProviderSettings Defaults(AiProvider provider)
    {
        var info = AiProviders.Get(provider);
        return new AiProviderSettings { Endpoint = info.DefaultEndpoint, Model = info.DefaultModel };
    }
}

public sealed class AppSettings
{
    // Alerts
    public bool TelegramEnabled { get; set; }
    public string TelegramBotToken { get; set; } = "";
    public string TelegramChatId { get; set; } = "";
    public double CpuTempThreshold { get; set; } = 90;
    public double GpuTempThreshold { get; set; } = 85;
    public int AlertCooldownMinutes { get; set; } = 5;
    /// <summary>Interactive bot (commands + AI chat). Answers only the owner chat (TelegramChatId).</summary>
    public bool TelegramBotEnabled { get; set; }

    // AI
    public AiProvider AiProvider { get; set; } = AiProvider.Ollama;
    public Dictionary<AiProvider, AiProviderSettings> AiProviderSettings { get; set; } = new();
    public bool AutoAnalyzeSessions { get; set; }

    // Pre-multi-provider fields, read once for migration and then dropped.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? AiEndpoint { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? AiModel { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? AiApiKey { get; set; }

    // Window
    public bool MinimizeToTray { get; set; } = true;

    /// <summary>Settings of the given provider (created from defaults on first access).</summary>
    public AiProviderSettings GetAi(AiProvider provider)
    {
        if (!AiProviderSettings.TryGetValue(provider, out var s))
            AiProviderSettings[provider] = s = Models.AiProviderSettings.Defaults(provider);
        return s;
    }

    [JsonIgnore] public AiProviderSettings ActiveAi => GetAi(AiProvider);

    public AppSettings Clone()
    {
        var copy = (AppSettings)MemberwiseClone();
        copy.AiProviderSettings = AiProviderSettings.ToDictionary(kv => kv.Key, kv => kv.Value.Clone());
        return copy;
    }
}
