using System.ComponentModel;

namespace SystemGuardian.Core.Models;

[Description("Diagnosis of a finished app session.")]
public sealed class SessionAnalysis
{
    [Description("Two or three sentence overview of how the session went.")]
    public string Summary { get; set; } = "";

    [Description("Likely causes of stutters/freezes or bottlenecks, most likely first. Empty if none.")]
    public List<string> LikelyCauses { get; set; } = [];

    [Description("Concrete, actionable recommendations for the user.")]
    public List<string> Recommendations { get; set; } = [];

    [Description("Overall severity: 'ok', 'warning' or 'critical'.")]
    public string Severity { get; set; } = "ok";

    public override string ToString()
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"Оценка: {Severity}");
        sb.AppendLine(Summary);
        if (LikelyCauses.Count > 0)
        {
            sb.AppendLine().AppendLine("Вероятные причины:");
            foreach (var c in LikelyCauses) sb.AppendLine($" • {c}");
        }
        if (Recommendations.Count > 0)
        {
            sb.AppendLine().AppendLine("Рекомендации:");
            foreach (var r in Recommendations) sb.AppendLine($" • {r}");
        }
        return sb.ToString().TrimEnd();
    }
}
