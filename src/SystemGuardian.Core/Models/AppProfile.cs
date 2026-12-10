using System.ComponentModel;

namespace SystemGuardian.Core.Models;

[Description("Optimization profile that activates when the target executable is running.")]
public sealed class AppProfile
{
    public long Id { get; set; }

    [Description("Human readable profile name, e.g. 'Cyberpunk 2077 - gaming'.")]
    public string ProfileName { get; set; } = "";

    [Description("Executable file name of the target application, e.g. 'game.exe'.")]
    public string TargetExecutableName { get; set; } = "";

    [Description("Executable names of background apps whose priority should be lowered while the target runs, e.g. 'chrome.exe'. Never system processes.")]
    public List<string> BlacklistedProcesses { get; set; } = [];

    [Description("Executable names the user wants to keep untouched while the target runs (voice chat, streaming, recording), e.g. 'discord.exe', 'obs64.exe'.")]
    public List<string> WhitelistedProcesses { get; set; } = [];

    [Description("Also lower priority of other heavy non-system background processes (high CPU or RAM).")]
    public bool LowerBackgroundPriority { get; set; } = true;

    [Description("Trim working sets of background processes when the target starts to free RAM.")]
    public bool ClearStandbyCache { get; set; }

    public override string ToString() => $"{ProfileName} ({TargetExecutableName})";
}
