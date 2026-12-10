using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Telegram.Bot;
using Telegram.Bot.Polling;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;
using Telegram.Bot.Types.ReplyMarkups;
using SystemGuardian.Core.Models;

namespace SystemGuardian.Core.Services;

/// <summary>
/// Interactive Telegram bot: status, top processes, profiles, sessions, AI analysis, memory cleanup and AI chat.
/// Uses the same bot token as the alerts. Answers ONLY the owner chat (Chat ID from the settings);
/// anyone else just gets their own chat id, so the owner can find it during setup.
/// </summary>
public sealed class TelegramBotService : IDisposable
{
    private const int TelegramMaxLength = 4000; // API limit is 4096

    private readonly SettingsService _settings;
    private readonly HardwareMonitorService _hardware;
    private readonly ProcessOptimizerService _optimizer;
    private readonly Database _db;
    private readonly AiAnalystService _ai;
    private readonly StressTestService _stress;

    private readonly object _sync = new();
    private CancellationTokenSource? _cts;
    private TelegramBotClient? _bot;
    private string? _runningToken;

    // The bot has its own AI conversation, separate from the in-app chat.
    private readonly List<ChatMessage> _aiHistory = [];
    private readonly SemaphoreSlim _aiGate = new(1, 1);
    private IReadOnlyList<ProcessInfoItem> _lastProcesses = [];

    public event Action<string>? Log;

    public bool IsRunning => _bot != null;

    public TelegramBotService(SettingsService settings, HardwareMonitorService hardware,
        ProcessOptimizerService optimizer, Database db, AiAnalystService ai, StressTestService stress)
    {
        _stress = stress;
        _settings = settings;
        _hardware = hardware;
        _optimizer = optimizer;
        _db = db;
        _ai = ai;

        _optimizer.ProcessesSampled += p => _lastProcesses = p;
        _settings.Changed += _ => Restart();
    }

    // ================================================================ Lifecycle

    /// <summary>Starts or stops polling according to the current settings. Safe to call repeatedly.</summary>
    public void Restart()
    {
        var s = _settings.Current;
        var shouldRun = s.TelegramBotEnabled && !string.IsNullOrWhiteSpace(s.TelegramBotToken);

        lock (_sync)
        {
            if (shouldRun && _bot != null && _runningToken == s.TelegramBotToken) return;
            StopLocked();
            if (!shouldRun) return;

            _cts = new CancellationTokenSource();
            _runningToken = s.TelegramBotToken;
            var bot = new TelegramBotClient(s.TelegramBotToken.Trim(), cancellationToken: _cts.Token);
            bot.OnError += OnError;
            bot.OnMessage += OnMessage; // subscribing starts long polling
            _bot = bot;
        }

        _ = RegisterCommandsAsync();
        Log?.Invoke("Telegram-бот запущен");
    }

    /// <summary>
    /// Asks Telegram who the bot is (validates the token) and reports whether polling is running.
    /// Returns a human readable status for the settings page.
    /// </summary>
    public async Task<string> CheckAsync(CancellationToken ct = default)
    {
        var s = _settings.Current;
        if (string.IsNullOrWhiteSpace(s.TelegramBotToken))
            return "Вставьте токен бота от @BotFather";
        if (!s.TelegramBotEnabled)
            return "Включите переключатель «Telegram-бот» и нажмите кнопку ещё раз";

        var me = await new TelegramBotClient(s.TelegramBotToken.Trim()).GetMe(ct);
        Restart();
        var name = me.Username is { Length: > 0 } u ? "@" + u : me.FirstName;
        return string.IsNullOrWhiteSpace(s.TelegramChatId)
            ? $"✅ Бот {name} запущен. Напишите ему /start в Telegram — он пришлёт ваш Chat ID, впишите его сюда и сохраните."
            : $"✅ Бот {name} запущен и отвечает чату {s.TelegramChatId.Trim()}. Напишите ему /start.";
    }

    private void StopLocked()
    {
        if (_bot == null) return;
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
        _bot = null;
        _runningToken = null;
        Log?.Invoke("Telegram-бот остановлен");
    }

    public void Dispose()
    {
        lock (_sync) StopLocked();
    }

    private async Task RegisterCommandsAsync()
    {
        var bot = _bot;
        if (bot == null) return;
        try
        {
            await bot.SetMyCommands(
            [
                new BotCommand { Command = "status", Description = "Температуры, загрузка, RAM" },
                new BotCommand { Command = "top", Description = "Топ процессов" },
                new BotCommand { Command = "profiles", Description = "Авто-профили" },
                new BotCommand { Command = "sessions", Description = "Последние сессии" },
                new BotCommand { Command = "analyze", Description = "Разбор последней сессии ИИ" },
                new BotCommand { Command = "trim", Description = "Очистить память фоновых процессов" },
                new BotCommand { Command = "stress", Description = "Стресс-тест алертов (60 с)" },
                new BotCommand { Command = "stop", Description = "Остановить стресс-тест" },
                new BotCommand { Command = "ask", Description = "Вопрос ИИ-диагносту" },
                new BotCommand { Command = "reset", Description = "Сбросить диалог с ИИ" },
                new BotCommand { Command = "help", Description = "Справка" },
            ]);
        }
        catch (Exception ex)
        {
            Log?.Invoke($"Telegram-бот: не удалось зарегистрировать команды — {ex.Message}");
        }
    }

    private Task OnError(Exception ex, HandleErrorSource source)
    {
        Log?.Invoke($"Telegram-бот: {AiErrors.Describe(ex)}");
        return Task.CompletedTask;
    }

    // ================================================================ Routing

    private static readonly ReplyKeyboardMarkup MainKeyboard = new(new[]
    {
        new KeyboardButton[] { "📊 Статус", "🔥 Топ процессов" },
        new KeyboardButton[] { "🧠 Разбор сессии", "🧹 Очистить память" },
        new KeyboardButton[] { "🎮 Профили", "🗂 Сессии" },
        new KeyboardButton[] { "🧪 Стресс-тест", "⏹ Стоп" },
    })
    { ResizeKeyboard = true, InputFieldPlaceholder = "Спросите ИИ о вашем ПК…" };

    private async Task OnMessage(Message msg, UpdateType type)
    {
        var bot = _bot;
        if (bot == null || msg.Text is not { } text) return;

        if (!IsOwner(msg.Chat.Id))
        {
            await bot.SendMessage(msg.Chat,
                $"⛔ Этот бот управляет чужим ПК.\nВаш Chat ID: {msg.Chat.Id}\n" +
                "Если это ваш SystemGuardian — впишите этот номер в «Настройки и трей» → Chat ID.");
            Log?.Invoke($"Telegram-бот: отклонён запрос из чата {msg.Chat.Id}");
            return;
        }

        try
        {
            var (command, arg) = ParseCommand(text);
            switch (command)
            {
                case "start":
                case "help":
                    await Reply(bot, msg, HelpText(), keyboard: true);
                    break;
                case "status": await Reply(bot, msg, StatusText()); break;
                case "top": await Reply(bot, msg, TopText()); break;
                case "profiles": await Reply(bot, msg, ProfilesText()); break;
                case "sessions": await Reply(bot, msg, SessionsText()); break;
                case "trim": await TrimAsync(bot, msg); break;
                case "stress": _ = StressAsync(bot, msg, arg); break; // long-running: don't block other commands
                case "stop":
                    if (_stress.IsRunning) { _stress.Stop(); await Reply(bot, msg, "⏹ Останавливаю стресс-тест…"); }
                    else await Reply(bot, msg, "Стресс-тест не запущен");
                    break;
                case "analyze": await AnalyzeAsync(bot, msg, arg); break;
                case "reset":
                    _aiHistory.Clear();
                    await Reply(bot, msg, "🧹 Диалог с ИИ сброшен");
                    break;
                case "ask":
                    if (string.IsNullOrWhiteSpace(arg)) await Reply(bot, msg, "Напишите вопрос после /ask или просто отправьте его сообщением");
                    else await AskAsync(bot, msg, arg);
                    break;
                default:
                    await AskAsync(bot, msg, text); // any free text goes to the AI
                    break;
            }
        }
        catch (Exception ex)
        {
            await Reply(bot, msg, "⚠️ " + AiErrors.Describe(ex));
        }
    }

    private bool IsOwner(long chatId) =>
        long.TryParse(_settings.Current.TelegramChatId.Trim(), out var owner) && owner == chatId;

    /// <summary>Maps "/cmd@bot arg" and keyboard buttons to (command, argument). Free text → ("", text).</summary>
    internal static (string command, string arg) ParseCommand(string text)
    {
        text = text.Trim();
        switch (text)
        {
            case "📊 Статус": return ("status", "");
            case "🔥 Топ процессов": return ("top", "");
            case "🧠 Разбор сессии": return ("analyze", "");
            case "🧹 Очистить память": return ("trim", "");
            case "🎮 Профили": return ("profiles", "");
            case "🗂 Сессии": return ("sessions", "");
            case "🧪 Стресс-тест": return ("stress", "");
            case "⏹ Стоп": return ("stop", "");
        }
        if (!text.StartsWith('/')) return ("", text);

        var space = text.IndexOf(' ');
        var cmd = space < 0 ? text[1..] : text[1..space];
        var at = cmd.IndexOf('@');
        if (at >= 0) cmd = cmd[..at];
        return (cmd.ToLowerInvariant(), space < 0 ? "" : text[(space + 1)..].Trim());
    }

    private static async Task Reply(TelegramBotClient bot, Message msg, string text, bool keyboard = false)
    {
        // Plain text (no parse mode) so process names with _ or * never break formatting.
        var chunks = Split(text);
        for (var i = 0; i < chunks.Count; i++)
            await bot.SendMessage(msg.Chat, chunks[i], replyMarkup: keyboard && i == chunks.Count - 1 ? MainKeyboard : null);
    }

    internal static List<string> Split(string text)
    {
        var result = new List<string>();
        while (text.Length > TelegramMaxLength)
        {
            var cut = text.LastIndexOf('\n', TelegramMaxLength);
            if (cut < TelegramMaxLength / 2) cut = TelegramMaxLength;
            result.Add(text[..cut]);
            text = text[cut..].TrimStart('\n');
        }
        result.Add(text.Length == 0 ? "(пусто)" : text);
        return result;
    }

    // ================================================================ Commands

    private static string HelpText() =>
        "🛡 SystemGuardian — мониторинг вашего ПК\n\n" +
        "/status — температуры, загрузка CPU/GPU, RAM\n" +
        "/top — самые прожорливые процессы\n" +
        "/profiles — авто-профили\n" +
        "/sessions — последние игровые сессии\n" +
        "/analyze [N] — разбор сессии ИИ (N — номер из /sessions, по умолчанию последняя)\n" +
        "/trim — очистить рабочий набор памяти фоновых процессов\n" +
        "/stress [сек] — стресс-тест CPU для проверки алертов (порог = текущая t° + 5 °C), /stop — остановить\n" +
        "/reset — начать диалог с ИИ заново\n\n" +
        "Любое другое сообщение — вопрос ИИ-диагносту. Он сам смотрит метрики, процессы и прошлые сессии.";

    internal string StatusText()
    {
        var m = _hardware.Latest;
        if (m == null) return "Метрики ещё собираются, попробуйте через пару секунд";
        var profile = _optimizer.ActiveProfile;
        var s = _settings.Current;
        return
            $"📊 Состояние ПК ({m.Timestamp:HH:mm:ss})\n\n" +
            $"CPU: {Fmt(m.CpuLoadPercent, "%")} · {Temp(m.CpuTempCelsius, s.CpuTempThreshold)}{(m.IsCpuTempApproximate ? " (ACPI, приблизительно)" : "")}\n" +
            $"GPU: {Fmt(m.GpuLoadPercent, "%")} · {Temp(m.GpuTempCelsius, s.GpuTempThreshold)}\n" +
            $"RAM: {m.RamUsedGb:F1} / {m.RamTotalGb:F1} GB ({m.RamUsedPercent:F0}%)\n\n" +
            (profile == null ? "🎮 Активного профиля нет" : $"🎮 Активен профиль «{profile.ProfileName}» ({profile.TargetExecutableName})");
    }

    private static string Temp(float? t, double threshold) =>
        t is float v ? $"{v:F0}°C{(v >= threshold ? " 🔥" : "")}" : "темп. н/д";

    private static string Fmt(float? v, string unit) => v is float f ? $"{f:F0}{unit}" : "н/д";

    internal string TopText()
    {
        var snapshot = _lastProcesses;
        if (snapshot.Count == 0) return "Список процессов ещё собирается";
        var sb = new StringBuilder("🔥 Топ по CPU\n");
        foreach (var p in snapshot.OrderByDescending(p => p.CpuPercent).Take(8))
            sb.AppendLine($"• {p.Name} — {p.CpuPercent:F1}% CPU, {p.MemoryMb:F0} MB");
        sb.AppendLine().AppendLine("💾 Топ по памяти");
        foreach (var g in snapshot.GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
                     .Select(g => (name: g.Key, mem: g.Sum(p => p.MemoryMb), count: g.Count()))
                     .OrderByDescending(x => x.mem).Take(8))
            sb.AppendLine($"• {g.name}{(g.count > 1 ? $" ×{g.count}" : "")} — {g.mem:F0} MB");
        return sb.ToString().TrimEnd();
    }

    internal string ProfilesText()
    {
        var profiles = _db.GetProfiles();
        if (profiles.Count == 0) return "Профилей пока нет — создайте их во вкладке «Авто-профили» в приложении";
        var active = _optimizer.ActiveProfile?.Id;
        var sb = new StringBuilder("🎮 Авто-профили\n\n");
        foreach (var p in profiles)
        {
            sb.AppendLine($"{(p.Id == active ? "🟢" : "⚪")} {p.ProfileName} — {p.TargetExecutableName}");
            if (p.BlacklistedProcesses.Count > 0) sb.AppendLine($"   замедлять: {string.Join(", ", p.BlacklistedProcesses)}");
            if (p.WhitelistedProcesses.Count > 0) sb.AppendLine($"   не трогать: {string.Join(", ", p.WhitelistedProcesses)}");
        }
        return sb.ToString().TrimEnd();
    }

    internal string SessionsText()
    {
        var sessions = _db.GetSessions(10);
        if (sessions.Count == 0) return "Сессий пока нет. Они записываются, когда запускается приложение из авто-профиля.";
        var sb = new StringBuilder("🗂 Последние сессии\n\n");
        for (var i = 0; i < sessions.Count; i++)
        {
            var s = sessions[i];
            sb.AppendLine($"{i + 1}. {s.AppName} — {s.StartTime:dd.MM HH:mm}, {s.Duration:hh\\:mm}");
            sb.AppendLine($"   CPU макс {T(s.MaxCpuTemp)}, GPU макс {T(s.MaxGpuTemp)}, RAM пик {s.PeakRamPercent:F0}%");
        }
        sb.AppendLine().Append("Разбор: /analyze 1");
        return sb.ToString();
    }

    private static string T(double? t) => t is double v ? $"{v:F0}°C" : "н/д";

    private async Task TrimAsync(TelegramBotClient bot, Message msg)
    {
        await bot.SendChatAction(msg.Chat, ChatAction.Typing);
        var (count, freedMb) = await Task.Run(_optimizer.TrimBackgroundMemory);
        await Reply(bot, msg, $"🧹 Готово: {count} процесс(ов), освобождено ~{freedMb:F0} MB рабочего набора");
    }

    private async Task StressAsync(TelegramBotClient bot, Message msg, string arg)
    {
        try
        {
            if (_stress.IsRunning)
            {
                await Reply(bot, msg, "Стресс-тест уже идёт. /stop — остановить");
                return;
            }
            if (_stress.Precheck() is { } problem)
            {
                await Reply(bot, msg, "❌ " + problem);
                return;
            }
            var seconds = int.TryParse(arg, out var n) ? Math.Clamp(n, 10, 600) : 60;
            var t = _hardware.Latest?.CpuTempCelsius ?? 0;
            await Reply(bot, msg,
                $"🧪 Стресс-тест на {seconds} с: нагружаю все ядра CPU. " +
                $"Сейчас CPU {t:F0}°C, тестовый порог {Math.Round(t + StressTestService.TestThresholdDelta):F0}°C, " +
                $"защитная остановка на {StressTestService.SafetyLimitCelsius:F0}°C. Ждите алерт. /stop — остановить");
            var result = await _stress.RunAsync(TimeSpan.FromSeconds(seconds), useTestThreshold: true);
            await Reply(bot, msg, result);
            Log?.Invoke("Стресс-тест (из Telegram): " + result);
        }
        catch (Exception ex)
        {
            await Reply(bot, msg, "⚠️ " + AiErrors.Describe(ex));
        }
    }

    private async Task AnalyzeAsync(TelegramBotClient bot, Message msg, string arg)
    {
        var sessions = _db.GetSessions(10);
        if (sessions.Count == 0)
        {
            await Reply(bot, msg, "Сессий для разбора пока нет");
            return;
        }
        var index = int.TryParse(arg, out var n) ? n - 1 : 0;
        if (index < 0 || index >= sessions.Count)
        {
            await Reply(bot, msg, $"Нет сессии №{arg}. Посмотрите номера в /sessions");
            return;
        }

        var session = sessions[index];
        await Reply(bot, msg, $"🧠 Разбираю сессию {session.AppName} от {session.StartTime:dd.MM HH:mm}…");
        using var typing = KeepTyping(bot, msg.Chat.Id);
        var analysis = await _ai.AnalyzeSessionAsync(session);
        await Reply(bot, msg, analysis.ToString());
    }

    private async Task AskAsync(TelegramBotClient bot, Message msg, string question)
    {
        if (!await _aiGate.WaitAsync(0))
        {
            await Reply(bot, msg, "⏳ ИИ ещё отвечает на предыдущий вопрос");
            return;
        }
        try
        {
            using var typing = KeepTyping(bot, msg.Chat.Id);
            var sw = Stopwatch.StartNew();
            var answer = new StringBuilder();
            var tools = new List<string>();
            await foreach (var chunk in _ai.ChatWithToolsAsync(_aiHistory, question))
            {
                if (chunk.StartsWith("🔧 ")) tools.Add(chunk[2..].Trim());
                else answer.Append(chunk);
            }

            var footer = tools.Count > 0 ? $"\n\n🔧 {string.Join(", ", tools.Distinct())} · {sw.Elapsed.TotalSeconds:F0} с" : "";
            await Reply(bot, msg, answer.ToString().Trim() + footer);
        }
        finally
        {
            _aiGate.Release();
        }
    }

    /// <summary>Telegram shows "typing…" for ~5 s per call: repeat it while a long AI request runs.</summary>
    private static IDisposable KeepTyping(TelegramBotClient bot, long chatId)
    {
        var cts = new CancellationTokenSource();
        _ = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                try { await bot.SendChatAction(chatId, ChatAction.Typing, cancellationToken: cts.Token); } catch { }
                try { await Task.Delay(4500, cts.Token); } catch { }
            }
        });
        return new CancelOnDispose(cts);
    }

    private sealed class CancelOnDispose(CancellationTokenSource cts) : IDisposable
    {
        public void Dispose()
        {
            cts.Cancel();
            cts.Dispose();
        }
    }
}
