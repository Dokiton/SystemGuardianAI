using System.Diagnostics;
using SystemGuardian.Core.Models;

namespace SystemGuardian.Core.Services;

/// <summary>
/// Takes process snapshots and computes CPU % from the delta of TotalProcessorTime
/// between two consecutive calls. Not thread-safe: call it from one loop only.
/// </summary>
public sealed class ProcessSampler
{
    private readonly Dictionary<int, (TimeSpan cpu, DateTime at)> _previous = new();

    public List<ProcessInfoItem> Sample()
    {
        var now = DateTime.UtcNow;
        var result = new List<ProcessInfoItem>();
        var seen = new HashSet<int>();

        foreach (var p in Process.GetProcesses())
        {
            using (p)
            {
                if (p.Id is 0 or 4) continue; // Idle and System

                double cpuPercent = 0;
                ProcessPriorityClass? priority = null;
                double memoryMb;
                try
                {
                    memoryMb = p.WorkingSet64 / 1024d / 1024d;
                }
                catch { continue; }

                try
                {
                    var cpu = p.TotalProcessorTime;
                    if (_previous.TryGetValue(p.Id, out var prev))
                    {
                        var wall = (now - prev.at).TotalMilliseconds;
                        if (wall > 0)
                            cpuPercent = (cpu - prev.cpu).TotalMilliseconds / wall / Environment.ProcessorCount * 100;
                    }
                    _previous[p.Id] = (cpu, now);
                    priority = p.PriorityClass;
                }
                catch
                {
                    // Access denied for protected processes: keep memory info only.
                }

                seen.Add(p.Id);
                result.Add(new ProcessInfoItem
                {
                    Pid = p.Id,
                    Name = p.ProcessName,
                    CpuPercent = Math.Round(Math.Clamp(cpuPercent, 0, 100), 1),
                    MemoryMb = Math.Round(memoryMb, 1),
                    Priority = priority,
                });
            }
        }

        foreach (var pid in _previous.Keys.Where(k => !seen.Contains(k)).ToList())
            _previous.Remove(pid);

        return result;
    }
}
