using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using SystemGuardian.Core.Models;
using SystemGuardian.Core.Services;

namespace SystemGuardian.Desktop.ViewModels;

public partial class ProfilesViewModel : ObservableObject
{
    private readonly Database _db;
    private readonly ProcessOptimizerService _optimizer;
    private readonly AiAnalystService _ai;
    private readonly HardwareMonitorService _hardware;
    private IReadOnlyList<ProcessInfoItem> _lastProcesses = [];

    public ObservableCollection<AppProfile> Profiles { get; } = new();

    /// <summary>Names of running non-system processes, offered as suggestions for the lists.</summary>
    public ObservableCollection<string> RunningProcessNames { get; } = new();

    [ObservableProperty] private AppProfile? _selectedProfile;

    // ---- Editor
    [ObservableProperty] private long _editId;
    [ObservableProperty] private string _editName = "";
    [ObservableProperty] private string _editExe = "";
    [ObservableProperty] private bool _editLowerBackground = true;
    [ObservableProperty] private bool _editClearCache;
    public ObservableCollection<string> EditBlacklist { get; } = new();
    public ObservableCollection<string> EditWhitelist { get; } = new();
    [ObservableProperty] private string _newBlacklistItem = "";
    [ObservableProperty] private string _newWhitelistItem = "";

    [ObservableProperty] private string _status = "";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(GenerateWithAiCommand))]
    private bool _isBusy;

    public ProfilesViewModel(Database db, ProcessOptimizerService optimizer, AiAnalystService ai, HardwareMonitorService hardware)
    {
        _db = db;
        _optimizer = optimizer;
        _ai = ai;
        _hardware = hardware;
        _optimizer.ProcessesSampled += p => _lastProcesses = p;
        Reload();
    }

    private void Reload()
    {
        Profiles.Clear();
        foreach (var p in _db.GetProfiles()) Profiles.Add(p);
    }

    partial void OnSelectedProfileChanged(AppProfile? value)
    {
        if (value != null) LoadEditor(value);
    }

    private void LoadEditor(AppProfile p)
    {
        EditId = p.Id;
        EditName = p.ProfileName;
        EditExe = p.TargetExecutableName;
        EditLowerBackground = p.LowerBackgroundPriority;
        EditClearCache = p.ClearStandbyCache;
        Fill(EditBlacklist, p.BlacklistedProcesses);
        Fill(EditWhitelist, p.WhitelistedProcesses);
    }

    private static void Fill(ObservableCollection<string> target, IEnumerable<string> items)
    {
        target.Clear();
        foreach (var i in items) target.Add(i);
    }

    [RelayCommand]
    private void New()
    {
        SelectedProfile = null;
        LoadEditor(new AppProfile());
        Status = "";
        RefreshRunningProcesses();
    }

    [RelayCommand]
    private void RefreshRunningProcesses()
    {
        var names = _lastProcesses
            .Where(p => !ProcessOptimizerService.IsProtected(p.Name))
            .GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Sum(p => p.MemoryMb))
            .Select(g => g.Key + ".exe");
        Fill(RunningProcessNames, names);
    }

    [RelayCommand]
    private void BrowseExe()
    {
        var dlg = new OpenFileDialog { Filter = "Программы (*.exe)|*.exe" };
        if (dlg.ShowDialog() != true) return;
        EditExe = Path.GetFileName(dlg.FileName);
        if (string.IsNullOrWhiteSpace(EditName))
            EditName = Path.GetFileNameWithoutExtension(dlg.FileName);
    }

    // ---- Black / white list management

    [RelayCommand]
    private void AddToBlacklist()
    {
        if (TryAdd(NewBlacklistItem, EditBlacklist, EditWhitelist)) NewBlacklistItem = "";
    }

    [RelayCommand]
    private void AddToWhitelist()
    {
        if (TryAdd(NewWhitelistItem, EditWhitelist, EditBlacklist)) NewWhitelistItem = "";
    }

    [RelayCommand]
    private void RemoveFromBlacklist(string? name)
    {
        if (name != null) EditBlacklist.Remove(name);
    }

    [RelayCommand]
    private void RemoveFromWhitelist(string? name)
    {
        if (name != null) EditWhitelist.Remove(name);
    }

    /// <summary>Adds a process name to one list and removes it from the opposite one.</summary>
    private bool TryAdd(string raw, ObservableCollection<string> list, ObservableCollection<string> opposite)
    {
        var name = raw.Trim();
        if (name.Length == 0) return false;
        if (!name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name += ".exe";

        if (ProcessOptimizerService.IsProtected(name))
        {
            Status = $"{name} — системный процесс, он и так никогда не затрагивается";
            return false;
        }
        if (Same(name, EditExe))
        {
            Status = "Целевое приложение нельзя добавлять в списки";
            return false;
        }

        foreach (var dup in opposite.Where(x => Same(x, name)).ToList()) opposite.Remove(dup);
        if (!list.Any(x => Same(x, name))) list.Add(name);
        Status = "";
        return true;
    }

    private static bool Same(string a, string b) =>
        ProcessOptimizerService.NormalizeName(a).Equals(ProcessOptimizerService.NormalizeName(b), StringComparison.OrdinalIgnoreCase);

    // ---- Save / delete

    [RelayCommand]
    private void Save()
    {
        if (string.IsNullOrWhiteSpace(EditExe))
        {
            Status = "Укажите исполняемый файл";
            return;
        }
        if (ProcessOptimizerService.IsProtected(EditExe))
        {
            Status = "Системный процесс не может быть целью профиля";
            return;
        }

        var profile = new AppProfile
        {
            Id = EditId,
            ProfileName = string.IsNullOrWhiteSpace(EditName) ? ProcessOptimizerService.NormalizeName(EditExe) : EditName.Trim(),
            TargetExecutableName = EditExe.Trim(),
            BlacklistedProcesses = EditBlacklist.Where(n => !ProcessOptimizerService.IsProtected(n)).ToList(),
            WhitelistedProcesses = EditWhitelist.ToList(),
            LowerBackgroundPriority = EditLowerBackground,
            ClearStandbyCache = EditClearCache,
        };
        _db.SaveProfile(profile);
        _optimizer.ReloadProfiles();

        Reload();
        SelectedProfile = Profiles.FirstOrDefault(p => p.Id == profile.Id);
        Status = "Профиль сохранён";
    }

    [RelayCommand]
    private void Delete()
    {
        if (EditId == 0) return;
        _db.DeleteProfile(EditId);
        _optimizer.ReloadProfiles();
        Reload();
        New();
        Status = "Профиль удалён (активная сессия, если есть, доработает до закрытия приложения)";
    }

    // ---- AI

    private bool CanGenerate() => !IsBusy;

    [RelayCommand(CanExecute = nameof(CanGenerate))]
    private async Task GenerateWithAiAsync()
    {
        if (string.IsNullOrWhiteSpace(EditExe))
        {
            Status = "Сначала укажите exe приложения";
            return;
        }

        IsBusy = true;
        Status = "ИИ генерирует профиль…";
        try
        {
            var specs = await Task.Run(() => _hardware.HardwareDescription);
            var profile = await _ai.GenerateProfileAsync(EditExe.Trim(), specs);
            profile.Id = EditId; // keep editing the same record
            LoadEditor(profile);
            Status = "Черновик профиля от ИИ готов — проверьте списки и нажмите «Сохранить»";
        }
        catch (Exception ex)
        {
            Status = $"Ошибка ИИ: {AiErrors.Describe(ex)}";
        }
        finally
        {
            IsBusy = false;
        }
    }
}
