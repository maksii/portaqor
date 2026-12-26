using System.Diagnostics;
using System.Globalization;
using Portaqor.Performance.Lab;

namespace Portaqor.Performance.Endurance;

/// <summary>
/// Every minute: memory, handles and threads of each instance, connections, and the size of the database, its tables and indexes. What cannot be asked
/// because it is broken at that moment is a gap.
/// </summary>
internal sealed class Sampling(Containers containers, Settings settings, Chaos chaos)
{
    private const string Tables = """
        SELECT coalesce(p.relname, c.relname), sum(pg_table_size(c.oid)) / 1048576.0, sum(pg_indexes_size(c.oid)) / 1048576.0,
               coalesce(sum(s.n_live_tup), 0), coalesce(sum(s.n_dead_tup), 0)
          FROM pg_class c
          JOIN pg_namespace n ON n.oid = c.relnamespace AND n.nspname = 'portaqor'
          LEFT JOIN pg_inherits i ON i.inhrelid = c.oid
          LEFT JOIN pg_class p ON p.oid = i.inhparent
          LEFT JOIN pg_stat_user_tables s ON s.relid = c.oid
         WHERE c.relkind = 'r'
         GROUP BY 1 ORDER BY 1
        """;

    private const string Server = """
        SELECT (SELECT count(*) FROM pg_stat_activity WHERE datname = 'portaqor' AND usename = 'portaqor_service'),
               pg_database_size('portaqor') / 1048576.0
        """;

    /// <summary>Series by name, such as <c>memory.host-1</c> (MB), with the time of each sample in seconds since the load began.</summary>
    public SortedDictionary<string, List<(double Seconds, double Value, int Life)>> Series { get; } = new(StringComparer.Ordinal);

    public int Gaps { get; private set; }

    public async Task RunAsync(Stopwatch clock, CancellationToken stop)
    {
        try
        {
            while (!stop.IsCancellationRequested)
            {
                var next = clock.Elapsed + settings.Time("sample");
                await OnceAsync(clock);
                if (next > clock.Elapsed) await Task.Delay(next - clock.Elapsed, stop);
            }
        }
        catch (OperationCanceledException)
        {
            // The run ends.
        }
    }

    private async Task OnceAsync(Stopwatch clock)
    {
        for (var i = 1; i <= settings.Number("instances"); i++)
        {
            var alias = $"host-{i}";
            var life = chaos.Life(alias);
            try
            {
                var lines = (await containers.ExecAsync(alias, "sh", "-c", "grep -E '^(VmRSS|Threads):' /proc/1/status; ls /proc/1/fd | wc -l"))
                    .Split('\n', StringSplitOptions.RemoveEmptyEntries);
                var seconds = clock.Elapsed.TotalSeconds;
                foreach (var line in lines)
                {
                    var words = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
                    if (words is ["VmRSS:", var kilobytes, ..]) Add($"memory.{alias}", seconds, Number(kilobytes) / 1024, life);
                    else if (words is ["Threads:", var threads]) Add($"threads.{alias}", seconds, Number(threads), life);
                    else if (words is [var handles]) Add($"handles.{alias}", seconds, Number(handles), life);
                }
            }
            catch (InvalidOperationException)
            {
                Gaps++;
            }
        }

        try
        {
            var server = (await containers.SqlAsync(Server)).Split('|');
            var tables = await containers.SqlAsync(Tables);
            var seconds = clock.Elapsed.TotalSeconds;
            Add("connections", seconds, Number(server[0]), 0);
            Add("database", seconds, Number(server[1]), 0);
            foreach (var line in tables.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var fields = line.Trim().Split('|');
                Add($"table.{fields[0]}", seconds, Number(fields[1]) + Number(fields[2]), 0);
                Add($"index.{fields[0]}", seconds, Number(fields[2]), 0);
                Add($"live.{fields[0]}", seconds, Number(fields[3]), 0);
                Add($"dead.{fields[0]}", seconds, Number(fields[4]), 0);
            }
        }
        catch (InvalidOperationException)
        {
            Gaps++;
        }
    }

    private static double Number(string text) => double.Parse(text, CultureInfo.InvariantCulture);

    private void Add(string series, double seconds, double value, int life)
    {
        if (!Series.TryGetValue(series, out var list)) Series[series] = list = [];
        list.Add((Math.Round(seconds, 1), Math.Round(value, 3), life));
    }

    /// <summary>
    /// The values that must not grow, each judged over the last part of the load: memory, handles and threads of each instance (of its current
    /// process), connections, and the size of the database and of each table with its indexes.
    /// </summary>
    public IEnumerable<(string Name, string Unit, Trend Trend)> Trends(double from, double to)
    {
        foreach (var (name, samples) in Series)
        {
            var (unit, floor, share) = name.Split('.')[0] switch
            {
                "memory" => ("MB", 32d, 0.05),
                "handles" => ("handles", 32d, 0.1),
                "threads" => ("threads", 8d, 0.1),
                "connections" => ("connections", 5d, 0.1),
                "database" => ("MB", 16d, 0.05),
                "table" => ("MB", 8d, 0.1),
                _ => ("", 0d, 0d),
            };
            if (unit.Length == 0) continue;
            var last = samples.Count == 0 ? 0 : samples.Max(sample => sample.Life);
            var current = samples.Where(sample => sample.Life == last).Select(sample => (sample.Seconds, sample.Value)).ToList();
            // A process that was started again in the window is judged when its life covers at least half of it.
            if (current.Count == 0 || current[0].Seconds > from + ((to - from) / 2) && last > 0) continue;
            if (Trend.Of(current, from, to, floor, share) is { } trend) yield return (name, unit, trend);
        }
    }
}
