using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SystemGuardian.Core.Models;
using SystemGuardian.Core.Services;

namespace SystemGuardian.Desktop.ViewModels;

public partial class SettingsViewModel : ObservableObject
{
    private readonly SettingsService _settings;
    private readonly TelegramAlertService _telegram;
    private readonly AiAnalystService _ai;
    private readonly TelegramBotService _bot;

    /// <summary>Editable copy; written back only on Save.</summary>
    [ObservableProperty] private AppSettings _edit;
    [ObservableProperty] private string _status = "";
    [ObservableProperty] private string _botStatus = "";

    // ---- AI provider editor (fields of the currently selected provider)
    public IReadOnlyList<AiProviderInfo> Providers { get; } = AiProviders.All;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ProviderInfo), nameof(IsOllama), nameof(IsCloud), nameof(ShowApiKey), nameof(ApiKeyUrl), nameof(HasApiKeyUrl))]
    private AiProvider _selectedProvider;

    [ObservableProperty] private string _aiEndpoint = "";
    [ObservableProperty] private string _aiModel = "";
    [ObservableProperty] private string _aiApiKey = "";
    [ObservableProperty] private string _aiStatus = "";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(TestAiCommand), nameof(LoadModelsCommand))]
    private bool _isAiBusy;

    public ObservableCollection<string> AvailableModels { get; } = new();

    public AiProviderInfo ProviderInfo => AiProviders.Get(SelectedProvider);
    public bool IsOllama => SelectedProvider == AiProvider.Ollama;
    public bool IsCloud => !ProviderInfo.IsLocal && ProviderInfo.RequiresApiKey;
    public bool ShowApiKey => !IsOllama;
    public string? ApiKeyUrl => ProviderInfo.ApiKeyUrl;
    public bool HasApiKeyUrl => ProviderInfo.ApiKeyUrl != null;

    public SettingsViewModel(SettingsService settings, TelegramAlertService telegram, AiAnalystService ai, TelegramBotService bot)
    {
        _settings = settings;
        _telegram = telegram;
        _ai = ai;
        _bot = bot;
        _edit = settings.Current.Clone();
        _selectedProvider = _edit.AiProvider;
        LoadProviderFields(_selectedProvider);
    }

    partial void OnSelectedProviderChanged(AiProvider oldValue, AiProvider newValue)
    {
        StoreProviderFields(oldValue);
        LoadProviderFields(newValue);
        AiStatus = "";
    }

    private void LoadProviderFields(AiProvider provider)
    {
        var s = Edit.GetAi(provider);
        AiEndpoint = s.Endpoint;
        AiModel = s.Model;
        AiApiKey = s.ApiKey;

        AvailableModels.Clear();
        foreach (var m in AiProviders.Get(provider).SuggestedModels) AvailableModels.Add(m);
    }

    private void StoreProviderFields(AiProvider provider)
    {
        var s = Edit.GetAi(provider);
        s.Endpoint = AiEndpoint.Trim();
        s.Model = AiModel.Trim();
        s.ApiKey = AiApiKey.Trim();
    }

    private AiProviderSettings CurrentProviderFields() => new()
    {
        Endpoint = AiEndpoint.Trim(),
        Model = AiModel.Trim(),
        ApiKey = AiApiKey.Trim(),
    };

    [RelayCommand]
    private void ResetProviderDefaults()
    {
        var d = AiProviderSettings.Defaults(SelectedProvider);
        AiEndpoint = d.Endpoint;
        AiModel = d.Model;
    }

    // ---- Save / tests

    [RelayCommand]
    private void Save() => TrySave();

    private bool TrySave()
    {
        try
        {
            if (!Uri.TryCreate(AiEndpoint.Trim(), UriKind.Absolute, out _))
            {
                Status = $"Не сохранено: некорректный URL подключения к ИИ («{AiEndpoint}»)";
                return false;
            }
            StoreProviderFields(SelectedProvider);
            Edit.AiProvider = SelectedProvider;
            _settings.Save(Edit.Clone());
            Status = $"Настройки сохранены ({DateTime.Now:HH:mm:ss}). ИИ: {ProviderInfo.DisplayName}, модель {AiModel}";
            return true;
        }
        catch (Exception ex)
        {
            AiErrors.Describe(ex); // writes the full exception to errors.log
            Status = $"Ошибка сохранения: {ex.Message}";
            return false;
        }
    }

    [RelayCommand]
    private async Task TestTelegramAsync()
    {
        Save();
        try
        {
            await _telegram.SendAsync("✅ SystemGuardian: тестовое сообщение");
            Status = "Тестовое сообщение отправлено";
        }
        catch (Exception ex)
        {
            Status = $"Telegram: {ex.Message}";
        }
    }

    /// <summary>Saves settings, starts the bot and validates the token with Telegram (getMe).</summary>
    [RelayCommand]
    private async Task StartBotAsync()
    {
        if (!TrySave())
        {
            BotStatus = "❌ " + Status; // save errors are otherwise shown only at the bottom of the page
            return;
        }

        var saved = _settings.Current;
        var details = $"Сохранено: токен {saved.TelegramBotToken.Trim().Length} симв., бот {(saved.TelegramBotEnabled ? "включён" : "выключен")}, " +
                      $"Chat ID {(string.IsNullOrWhiteSpace(saved.TelegramChatId) ? "не задан" : saved.TelegramChatId.Trim())}";
        BotStatus = "Проверяю токен в Telegram…\n" + details;
        try
        {
            BotStatus = await _bot.CheckAsync() + "\n" + details;
        }
        catch (Exception ex)
        {
            BotStatus = "❌ " + AiErrors.Describe(ex).Replace("API-ключ", "Токен бота") + "\n" + details;
        }
    }

    private bool CanUseAi() => !IsAiBusy;

    [RelayCommand(CanExecute = nameof(CanUseAi))]
    private async Task TestAiAsync()
    {
        IsAiBusy = true;
        AiStatus = "Проверяю подключение…";
        try
        {
            AiStatus = await AiAnalystService.TestConnectionAsync(SelectedProvider, CurrentProviderFields());
        }
        catch (Exception ex)
        {
            AiStatus = $"Ошибка: {AiErrors.Describe(ex)}";
        }
        finally
        {
            IsAiBusy = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanUseAi))]
    private async Task LoadModelsAsync()
    {
        IsAiBusy = true;
        AiStatus = "Загружаю список моделей…";
        try
        {
            var models = await AiAnalystService.ListModelsAsync(SelectedProvider, CurrentProviderFields());
            var current = AiModel;
            AvailableModels.Clear();
            foreach (var m in models) AvailableModels.Add(m);
            AiModel = current; // editable combo may clear its text when the list changes
            AiStatus = models.Count > 0 ? $"Найдено моделей: {models.Count}" : "Провайдер вернул пустой список";
        }
        catch (Exception ex)
        {
            AiStatus = $"Не удалось получить список: {AiErrors.Describe(ex)}";
        }
        finally
        {
            IsAiBusy = false;
        }
    }

    [RelayCommand]
    private async Task UnloadModelAsync()
    {
        await _ai.UnloadModelAsync();
        AiStatus = _settings.Current.AiProvider == AiProvider.Ollama
            ? "Запрос на выгрузку модели из VRAM отправлен"
            : "Выгрузка нужна только для локальной Ollama (сохраните настройки, если только что переключили провайдера)";
    }
}
