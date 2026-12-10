using System.ClientModel;
using System.ComponentModel;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Anthropic;
using Microsoft.Extensions.AI;
using OllamaSharp;
using OpenAI;
using SystemGuardian.Core.Models;

namespace SystemGuardian.Core.Services;

/// <summary>
/// AI diagnostics on top of Microsoft.Extensions.AI <see cref="IChatClient"/>.
/// Nothing runs in the background: the model is only called on explicit user action
/// or (optionally) once when a session ends. When a profile activates and the provider
/// is a local Ollama, the model is unloaded from VRAM (keep_alive: 0).
/// </summary>
public sealed class AiAnalystService : IDisposable
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };
    private static readonly JsonSerializerOptions CompactJson = new() { WriteIndented = false };

    private const string SystemPrompt =
        "Ты — опытный инженер по производительности Windows-ПК и игр. Отвечай по-русски, кратко и конкретно. " +
        "Опирайся только на реальные данные, не выдумывай их. Если данных недостаточно — так и скажи. " +
        "Никогда не советуй завершать или понижать приоритет системных процессов Windows " +
        "(System, csrss, wininit, winlogon, services, lsass, smss, svchost, dwm, explorer).";

    private const string ChatSystemPrompt = SystemPrompt +
        " У тебя есть инструменты для чтения состояния ПК: GetCurrentSystemMetrics, GetTopProcesses, " +
        "GetHardwareSpecs, GetRecentSessions. Вызывай их, когда вопрос касается текущего состояния, " +
        "железа или прошлых сессий, а не угадывай.";

    private const int MaxHistoryMessages = 20;

    private readonly SettingsService _settings;
    private readonly HardwareMonitorService _hardware;
    private readonly Database _db;
    private readonly IList<AITool> _tools;

    private readonly object _clientLock = new();
    private IChatClient? _client;
    private readonly List<ChatMessage> _chatHistory = [];
    private IReadOnlyList<ProcessInfoItem> _lastProcesses = [];

    public AiAnalystService(SettingsService settings, HardwareMonitorService hardware, Database db, ProcessOptimizerService optimizer)
    {
        _settings = settings;
        _hardware = hardware;
        _db = db;

        _settings.Changed += _ => ResetClient();
        optimizer.ProcessesSampled += p => _lastProcesses = p;

        _tools =
        [
            AIFunctionFactory.Create(GetCurrentSystemMetrics, nameof(GetCurrentSystemMetrics),
                "Текущие температуры и загрузка CPU и GPU, использование RAM."),
            AIFunctionFactory.Create(GetTopProcesses, nameof(GetTopProcesses),
                "Топ-N процессов прямо сейчас по потреблению CPU и RAM."),
            AIFunctionFactory.Create(GetHardwareSpecs, nameof(GetHardwareSpecs),
                "Модель CPU, GPU, объём RAM и версия Windows."),
            AIFunctionFactory.Create(GetRecentSessions, nameof(GetRecentSessions),
                "Итоги последних записанных сессий (игр/приложений): температуры, пик RAM, топ процессов."),
        ];
    }

    // ================================================================ Client

    private IChatClient Client
    {
        get
        {
            lock (_clientLock)
            {
                var current = _settings.Current;
                return _client ??= CreateClient(current.AiProvider, current.ActiveAi.Clone());
            }
        }
    }

    private AiProviderInfo ActiveProvider => AiProviders.Get(_settings.Current.AiProvider);

    /// <summary>Builds a client for any supported provider (local or cloud) with function invocation enabled.</summary>
    public static IChatClient CreateClient(AiProvider provider, AiProviderSettings s)
    {
        var info = AiProviders.Get(provider);
        if (string.IsNullOrWhiteSpace(s.Model))
            throw new InvalidOperationException($"Не указана модель для {info.DisplayName}");
        if (info.RequiresApiKey && string.IsNullOrWhiteSpace(s.ApiKey))
            throw new InvalidOperationException($"Укажите API-ключ для {info.DisplayName} в настройках");

        IChatClient inner = info.Protocol switch
        {
            AiProtocol.Ollama => new OllamaApiClient(ParseEndpoint(s, info), s.Model),

            AiProtocol.Anthropic => new AnthropicClient { ApiKey = s.ApiKey.Trim() }
                .AsIChatClient(s.Model, 4096),

            AiProtocol.OpenAiCompatible => new OpenAIClient(
                    // Local servers (LM Studio, vLLM...) often don't need a key, but the SDK requires a non-empty one.
                    new ApiKeyCredential(string.IsNullOrWhiteSpace(s.ApiKey) ? "not-needed" : s.ApiKey.Trim()),
                    new OpenAIClientOptions { Endpoint = ParseEndpoint(s, info) })
                .GetChatClient(s.Model)
                .AsIChatClient(),

            _ => throw new NotSupportedException(info.Protocol.ToString()),
        };

        // Function invocation middleware: executes tool calls requested by the model and loops back.
        return new ChatClientBuilder(inner)
            .UseFunctionInvocation(configure: f => f.MaximumIterationsPerRequest = 5)
            .Build();
    }

    private static Uri ParseEndpoint(AiProviderSettings s, AiProviderInfo info)
    {
        var url = string.IsNullOrWhiteSpace(s.Endpoint) ? info.DefaultEndpoint : s.Endpoint.Trim();
        if (!Uri.TryCreate(url.TrimEnd('/'), UriKind.Absolute, out var uri))
            throw new InvalidOperationException($"Некорректный URL: {url}");
        return uri;
    }

    private void ResetClient()
    {
        lock (_clientLock)
        {
            _client?.Dispose();
            _client = null;
        }
    }

    // ================================================================ 1. Session analysis

    public async Task<SessionAnalysis> AnalyzeSessionAsync(SessionSummary summary, CancellationToken ct = default)
    {
        var payload = new
        {
            app = summary.AppName,
            durationMinutes = Math.Round(summary.Duration.TotalMinutes, 1),
            cpuTemp = new { avg = summary.AvgCpuTemp, max = summary.MaxCpuTemp },
            gpuTemp = new { avg = summary.AvgGpuTemp, max = summary.MaxGpuTemp },
            peakRamPercent = summary.PeakRamPercent,
            topResourceHogs = JsonSerializer.Deserialize<List<ResourceHog>>(summary.TopResourceHogsJson),
            hardware = _hardware.HardwareDescription,
        };

        var messages = new List<ChatMessage>
        {
            new(ChatRole.System, SystemPrompt),
            new(ChatRole.User,
                "Разбери завершённую сессию приложения. Найди вероятные причины фризов/просадок " +
                "(троттлинг по температуре, нехватка RAM, фоновые процессы, нагрузка CPU/GPU) и дай рекомендации. " +
                "Температуры null означают, что датчик недоступен. Данные сессии (JSON):\n" +
                JsonSerializer.Serialize(payload, CompactJson)),
        };

        var response = await Client.GetResponseAsync<SessionAnalysis>(messages,
            useJsonSchemaResponseFormat: ActiveProvider.SupportsJsonSchema, cancellationToken: ct);
        if (response.TryGetResult(out var result) && result != null)
            return result;

        // Model ignored the schema: show its raw text rather than failing.
        return new SessionAnalysis { Summary = response.Text, Severity = "unknown" };
    }

    // ================================================================ 2. Profile generation (structured output)

    public async Task<AppProfile> GenerateProfileAsync(string targetExe, string systemSpecs, CancellationToken ct = default)
    {
        var running = _lastProcesses
            .Where(p => !ProcessOptimizerService.IsProtected(p.Name))
            .GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .Select(g => new { name = g.Key + ".exe", cpu = Math.Round(g.Sum(p => p.CpuPercent), 1), memMb = Math.Round(g.Sum(p => p.MemoryMb)) })
            .OrderByDescending(p => p.memMb)
            .Take(25);

        var messages = new List<ChatMessage>
        {
            new(ChatRole.System, SystemPrompt),
            new(ChatRole.User,
                $"Создай профиль оптимизации для приложения '{targetExe}'.\n" +
                $"Характеристики ПК: {systemSpecs}\n" +
                $"Сейчас запущены (без системных): {JsonSerializer.Serialize(running, CompactJson)}\n" +
                "В BlacklistedProcesses включи только тяжёлые фоновые пользовательские приложения из списка " +
                "(браузеры, лаунчеры, облачные клиенты), которые можно безопасно замедлить. " +
                "В WhitelistedProcesses — то, что нельзя замедлять во время работы цели (голосовой чат, запись/стрим). " +
                "ClearStandbyCache включай, только если оперативной памяти мало (16 ГБ и меньше)."),
        };

        var response = await Client.GetResponseAsync<AppProfile>(messages,
            useJsonSchemaResponseFormat: ActiveProvider.SupportsJsonSchema, cancellationToken: ct);
        if (!response.TryGetResult(out var profile) || profile == null)
            throw new InvalidOperationException("Модель вернула ответ не в формате профиля:\n" + response.Text);

        // Never trust the model with safety-critical fields.
        var target = ProcessOptimizerService.NormalizeName(targetExe);
        profile.Id = 0;
        profile.TargetExecutableName = targetExe;
        if (string.IsNullOrWhiteSpace(profile.ProfileName))
            profile.ProfileName = target;
        profile.WhitelistedProcesses = CleanNames(profile.WhitelistedProcesses, target);
        profile.BlacklistedProcesses = CleanNames(profile.BlacklistedProcesses, target)
            .Where(n => !profile.WhitelistedProcesses.Contains(n, StringComparer.OrdinalIgnoreCase))
            .ToList();
        return profile;
    }

    private static List<string> CleanNames(IEnumerable<string>? names, string target) =>
        (names ?? [])
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Select(n => n.Trim())
            .Where(n => !ProcessOptimizerService.IsProtected(n)
                        && !ProcessOptimizerService.NormalizeName(n).Equals(target, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    // ================================================================ 3. Chat with function calling

    /// <summary>
    /// Streams the assistant answer for the in-app chat. The model may call the local tools (metrics, processes,
    /// specs, sessions); each call is announced as a short "🔧 ..." line in the stream.
    /// </summary>
    public IAsyncEnumerable<string> ChatWithToolsAsync(string question, CancellationToken ct = default) =>
        ChatWithToolsAsync(_chatHistory, question, ct);

    /// <summary>Same as above but with a caller-owned history (the Telegram bot keeps its own conversation).</summary>
    public async IAsyncEnumerable<string> ChatWithToolsAsync(List<ChatMessage> history, string question,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        if (history.Count == 0)
            history.Add(new ChatMessage(ChatRole.System, ChatSystemPrompt));
        var historyCountBefore = history.Count;
        history.Add(new ChatMessage(ChatRole.User, question));

        var options = new ChatOptions { Tools = _tools };
        var updates = new List<ChatResponseUpdate>();
        var completed = false;
        try
        {
            await foreach (var update in Client.GetStreamingResponseAsync(history, options, ct))
            {
                updates.Add(update);
                foreach (var call in update.Contents.OfType<FunctionCallContent>())
                    yield return $"🔧 {call.Name}\n";
                if (!string.IsNullOrEmpty(update.Text))
                    yield return update.Text;
            }
            completed = true;
        }
        finally
        {
            // A failed or cancelled request must not leave an unanswered question in the history:
            // the next request would otherwise carry it (and a half-finished tool exchange) along.
            if (!completed && history.Count > historyCountBefore)
                history.RemoveRange(historyCountBefore, history.Count - historyCountBefore);
        }

        // Store the whole exchange (including tool calls/results) so follow-up questions have context.
        history.AddMessages(updates);
        TrimHistory(history);
    }

    /// <summary>Keeps the system prompt plus the latest messages, always starting at a user turn so tool call/result pairs stay intact.</summary>
    private static void TrimHistory(List<ChatMessage> history)
    {
        while (history.Count > MaxHistoryMessages + 1)
        {
            history.RemoveAt(1);
            while (history.Count > 1 && history[1].Role != ChatRole.User)
                history.RemoveAt(1);
        }
    }

    public void ClearChat() => _chatHistory.Clear();

    // ---------------------------------------------------------------- Tools (called by the model)

    private object GetCurrentSystemMetrics()
    {
        var m = _hardware.Latest;
        if (m == null) return new { error = "Метрики ещё не собраны" };
        return new
        {
            cpuLoadPercent = Round(m.CpuLoadPercent),
            cpuTempCelsius = Round(m.CpuTempCelsius),
            gpuLoadPercent = Round(m.GpuLoadPercent),
            gpuTempCelsius = Round(m.GpuTempCelsius),
            ramUsedGb = m.RamUsedGb,
            ramTotalGb = m.RamTotalGb,
            ramUsedPercent = Math.Round(m.RamUsedPercent),
            note = "null = датчик недоступен",
        };
    }

    private object GetTopProcesses([Description("Сколько процессов вернуть (1-30)")] int count = 10)
    {
        count = Math.Clamp(count, 1, 30);
        var snapshot = _lastProcesses;
        return new
        {
            byCpu = snapshot.OrderByDescending(p => p.CpuPercent).Take(count)
                .Select(p => new { p.Name, p.Pid, p.CpuPercent, memoryMb = Math.Round(p.MemoryMb), priority = p.Priority?.ToString() }),
            byMemory = snapshot.OrderByDescending(p => p.MemoryMb).Take(count)
                .Select(p => new { p.Name, p.Pid, p.CpuPercent, memoryMb = Math.Round(p.MemoryMb) }),
        };
    }

    private HardwareSpecs GetHardwareSpecs() => _hardware.Specs;

    private object GetRecentSessions([Description("Сколько последних сессий вернуть (1-10)")] int count = 5) =>
        _db.GetSessions(Math.Clamp(count, 1, 10)).Select(s => new
        {
            s.AppName,
            start = s.StartTime.ToString("g"),
            minutes = Math.Round(s.Duration.TotalMinutes),
            s.AvgCpuTemp,
            s.MaxCpuTemp,
            s.AvgGpuTemp,
            s.MaxGpuTemp,
            s.PeakRamPercent,
            topResourceHogs = JsonSerializer.Deserialize<List<ResourceHog>>(s.TopResourceHogsJson),
        }).ToList();

    private static double? Round(float? v) => v is float f ? Math.Round(f, 1) : null;

    // ================================================================ Connection helpers (settings page)

    /// <summary>Sends a tiny prompt with the given (possibly unsaved) settings. Returns a human readable result.</summary>
    public static async Task<string> TestConnectionAsync(AiProvider provider, AiProviderSettings settings, CancellationToken ct = default)
    {
        using var client = CreateClient(provider, settings);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var response = await client.GetResponseAsync("Ответь одним словом: работает?", cancellationToken: ct);
        var text = response.Text.Trim();
        if (text.Length > 80) text = text[..80] + "…";
        return $"Подключение OK ({sw.Elapsed.TotalSeconds:F1} с). Модель ответила: «{text}»";
    }

    /// <summary>Fetches available model ids from the provider (Ollama tags, OpenAI-compatible /models, Anthropic /v1/models).</summary>
    public static async Task<List<string>> ListModelsAsync(AiProvider provider, AiProviderSettings s, CancellationToken ct = default)
    {
        var info = AiProviders.Get(provider);
        if (info.RequiresApiKey && string.IsNullOrWhiteSpace(s.ApiKey))
            throw new InvalidOperationException($"Сначала укажите API-ключ для {info.DisplayName}");
        var baseUrl = ParseEndpoint(s, info).ToString().TrimEnd('/');
        using var request = new HttpRequestMessage(HttpMethod.Get, info.Protocol switch
        {
            AiProtocol.Ollama => baseUrl + "/api/tags",
            AiProtocol.Anthropic => baseUrl + "/v1/models?limit=100",
            _ => baseUrl + "/models",
        });

        if (!string.IsNullOrWhiteSpace(s.ApiKey))
        {
            if (info.Protocol == AiProtocol.Anthropic)
            {
                request.Headers.Add("x-api-key", s.ApiKey.Trim());
                request.Headers.Add("anthropic-version", "2023-06-01");
            }
            else
            {
                request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", s.ApiKey.Trim());
            }
        }

        using var response = await Http.SendAsync(request, ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
            throw new AiHttpException((int)response.StatusCode, Shorten(body));

        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        IEnumerable<string?> ids = info.Protocol == AiProtocol.Ollama
            ? root.GetProperty("models").EnumerateArray().Select(m => m.GetProperty("name").GetString())
            : root.GetProperty("data").EnumerateArray().Select(m => m.GetProperty("id").GetString());

        return ids
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => id!.StartsWith("models/") ? id[7..] : id!) // Gemini returns "models/gemini-..."
            .Distinct()
            .OrderBy(id => id)
            .ToList();
    }

    private static string Shorten(string s) => s.Length > 200 ? s[..200] + "…" : s;

    // ================================================================ VRAM release

    /// <summary>
    /// Asks Ollama to unload the model from VRAM right now (keep_alive: 0).
    /// No-op for cloud / OpenAI-compatible providers. Never throws.
    /// </summary>
    public async Task UnloadModelAsync()
    {
        var current = _settings.Current;
        if (current.AiProvider != AiProvider.Ollama) return;
        var s = current.ActiveAi;
        if (string.IsNullOrWhiteSpace(s.Model)) return;

        try
        {
            var url = new Uri(ParseEndpoint(s, ActiveProvider), "/api/generate");
            using var _ = await Http.PostAsJsonAsync(url, new { model = s.Model, keep_alive = 0 });
        }
        catch
        {
            // Ollama not running — nothing to unload.
        }
    }

    public void Dispose() => ResetClient();
}
