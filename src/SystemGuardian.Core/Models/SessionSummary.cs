namespace SystemGuardian.Core.Models;

public sealed class SessionSummary
{
    public long Id { get; set; }
    public string AppName { get; set; } = "";
    public DateTime StartTime { get; set; }
    public DateTime EndTime { get; set; }
    public double? AvgCpuTemp { get; set; }
    public double? MaxCpuTemp { get; set; }
    public double? AvgGpuTemp { get; set; }
    public double? MaxGpuTemp { get; set; }
    public double PeakRamPercent { get; set; }

    /// <summary>JSON array of <see cref="ResourceHog"/>.</summary>
    public string TopResourceHogsJson { get; set; } = "[]";

    public TimeSpan Duration => EndTime - StartTime;
}

/// <summary>Aggregated per-process statistics for a session.</summary>
public sealed record ResourceHog(string Name, double AvgCpuPercent, double MaxCpuPercent, double MaxMemoryMb);
