using Microsoft.Data.Sqlite;
using SystemGuardian.Core.Models;

namespace SystemGuardian.Core.Services;

/// <summary>Plain SQLite storage for profiles and session summaries.</summary>
public sealed class Database
{
    private readonly string _connectionString;

    public Database(string? path = null)
    {
        path ??= Path.Combine(AppPaths.DataDirectory, "guardian.db");
        _connectionString = new SqliteConnectionStringBuilder { DataSource = path }.ToString();
        EnsureSchema();
    }

    private SqliteConnection Open()
    {
        var c = new SqliteConnection(_connectionString);
        c.Open();
        return c;
    }

    private void EnsureSchema()
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS Profiles (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                ProfileName TEXT NOT NULL,
                TargetExecutableName TEXT NOT NULL,
                BlacklistedProcesses TEXT NOT NULL DEFAULT '',
                WhitelistedProcesses TEXT NOT NULL DEFAULT '',
                LowerBackgroundPriority INTEGER NOT NULL DEFAULT 1,
                ClearStandbyCache INTEGER NOT NULL DEFAULT 0
            );
            CREATE TABLE IF NOT EXISTS Sessions (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                AppName TEXT NOT NULL,
                StartTime TEXT NOT NULL,
                EndTime TEXT NOT NULL,
                AvgCpuTemp REAL, MaxCpuTemp REAL,
                AvgGpuTemp REAL, MaxGpuTemp REAL,
                PeakRamPercent REAL NOT NULL,
                TopResourceHogsJson TEXT NOT NULL
            );
            """;
        cmd.ExecuteNonQuery();

        // Migration for databases created before the whitelist existed.
        cmd.CommandText = "SELECT COUNT(*) FROM pragma_table_info('Profiles') WHERE name = 'WhitelistedProcesses'";
        if ((long)cmd.ExecuteScalar()! == 0)
        {
            cmd.CommandText = "ALTER TABLE Profiles ADD COLUMN WhitelistedProcesses TEXT NOT NULL DEFAULT ''";
            cmd.ExecuteNonQuery();
        }
    }

    private static List<string> SplitList(string value) =>
        value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

    // ---------- Profiles ----------

    public List<AppProfile> GetProfiles()
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT Id, ProfileName, TargetExecutableName, BlacklistedProcesses, LowerBackgroundPriority, ClearStandbyCache, WhitelistedProcesses FROM Profiles ORDER BY ProfileName";
        using var r = cmd.ExecuteReader();
        var list = new List<AppProfile>();
        while (r.Read())
        {
            list.Add(new AppProfile
            {
                Id = r.GetInt64(0),
                ProfileName = r.GetString(1),
                TargetExecutableName = r.GetString(2),
                BlacklistedProcesses = SplitList(r.GetString(3)),
                WhitelistedProcesses = SplitList(r.GetString(6)),
                LowerBackgroundPriority = r.GetBoolean(4),
                ClearStandbyCache = r.GetBoolean(5),
            });
        }
        return list;
    }

    public void SaveProfile(AppProfile p)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = p.Id == 0
            ? """
              INSERT INTO Profiles (ProfileName, TargetExecutableName, BlacklistedProcesses, WhitelistedProcesses, LowerBackgroundPriority, ClearStandbyCache)
              VALUES ($name, $exe, $bl, $wl, $low, $clr) RETURNING Id;
              """
            : """
              UPDATE Profiles SET ProfileName=$name, TargetExecutableName=$exe, BlacklistedProcesses=$bl, WhitelistedProcesses=$wl,
                     LowerBackgroundPriority=$low, ClearStandbyCache=$clr
              WHERE Id=$id RETURNING Id;
              """;
        cmd.Parameters.AddWithValue("$id", p.Id);
        cmd.Parameters.AddWithValue("$name", p.ProfileName);
        cmd.Parameters.AddWithValue("$exe", p.TargetExecutableName);
        cmd.Parameters.AddWithValue("$bl", string.Join(",", p.BlacklistedProcesses));
        cmd.Parameters.AddWithValue("$wl", string.Join(",", p.WhitelistedProcesses));
        cmd.Parameters.AddWithValue("$low", p.LowerBackgroundPriority);
        cmd.Parameters.AddWithValue("$clr", p.ClearStandbyCache);
        p.Id = cmd.ExecuteScalar() is long id ? id : p.Id;
    }

    public void DeleteProfile(long id)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "DELETE FROM Profiles WHERE Id=$id";
        cmd.Parameters.AddWithValue("$id", id);
        cmd.ExecuteNonQuery();
    }

    // ---------- Sessions ----------

    public void SaveSession(SessionSummary s)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            INSERT INTO Sessions (AppName, StartTime, EndTime, AvgCpuTemp, MaxCpuTemp, AvgGpuTemp, MaxGpuTemp, PeakRamPercent, TopResourceHogsJson)
            VALUES ($app, $start, $end, $acpu, $mcpu, $agpu, $mgpu, $ram, $hogs) RETURNING Id;
            """;
        cmd.Parameters.AddWithValue("$app", s.AppName);
        cmd.Parameters.AddWithValue("$start", s.StartTime.ToString("O"));
        cmd.Parameters.AddWithValue("$end", s.EndTime.ToString("O"));
        cmd.Parameters.AddWithValue("$acpu", (object?)s.AvgCpuTemp ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$mcpu", (object?)s.MaxCpuTemp ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$agpu", (object?)s.AvgGpuTemp ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$mgpu", (object?)s.MaxGpuTemp ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$ram", s.PeakRamPercent);
        cmd.Parameters.AddWithValue("$hogs", s.TopResourceHogsJson);
        s.Id = (long)cmd.ExecuteScalar()!;
    }

    public List<SessionSummary> GetSessions(int limit = 100)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT Id, AppName, StartTime, EndTime, AvgCpuTemp, MaxCpuTemp, AvgGpuTemp, MaxGpuTemp, PeakRamPercent, TopResourceHogsJson FROM Sessions ORDER BY Id DESC LIMIT $limit";
        cmd.Parameters.AddWithValue("$limit", limit);
        using var r = cmd.ExecuteReader();
        var list = new List<SessionSummary>();
        while (r.Read())
        {
            list.Add(new SessionSummary
            {
                Id = r.GetInt64(0),
                AppName = r.GetString(1),
                StartTime = DateTime.Parse(r.GetString(2), null, System.Globalization.DateTimeStyles.RoundtripKind),
                EndTime = DateTime.Parse(r.GetString(3), null, System.Globalization.DateTimeStyles.RoundtripKind),
                AvgCpuTemp = r.IsDBNull(4) ? null : r.GetDouble(4),
                MaxCpuTemp = r.IsDBNull(5) ? null : r.GetDouble(5),
                AvgGpuTemp = r.IsDBNull(6) ? null : r.GetDouble(6),
                MaxGpuTemp = r.IsDBNull(7) ? null : r.GetDouble(7),
                PeakRamPercent = r.GetDouble(8),
                TopResourceHogsJson = r.GetString(9),
            });
        }
        return list;
    }
}
