using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;

namespace Portaqor.Performance.Lab;

/// <summary>
/// With PERF_SAMPLE=1, one line a second about the container and this process, to find what limits a run: the cores that the container used, how
/// long the limit of the container held it back, the longest time this process stood still, the pauses of its collector and the work that waits
/// for a thread. The metrics of Azure have one value a minute, which hides all of this.
/// </summary>
internal static class Sampler
{
    public static bool On => Environment.GetEnvironmentVariable("PERF_SAMPLE") == "1";

    private static readonly ConcurrentDictionary<string, ConcurrentQueue<double>> Times = new(StringComparer.Ordinal);

    /// <summary>A time in milliseconds under a name; the line of each second has the count, median, 95th percentile and most of each.</summary>
    public static void Add(string name, double milliseconds)
    {
        if (On) Times.GetOrAdd(name, _ => new()).Enqueue(milliseconds);
    }

    public static void Start(string role) => new Thread(() => Run(role)) { IsBackground = true, Priority = ThreadPriority.AboveNormal }.Start();

    private static void Run(string role)
    {
        var clock = Stopwatch.StartNew();
        var (at, cpu, held, pause) = (TimeSpan.Zero, Cpu(), Held(), GC.GetTotalPauseDuration());
        double stall = 0;
        Console.WriteLine($"SAMPLE {role} {Environment.MachineName} processors={Environment.ProcessorCount} limit={Read("cpu.max") ?? Read("cpu/cpu.cfs_quota_us")}");
        while (true)
        {
            var before = clock.Elapsed;
            Thread.Sleep(50);
            stall = Math.Max(stall, (clock.Elapsed - before).TotalMilliseconds - 50);
            var now = clock.Elapsed;
            if (now - at < TimeSpan.FromSeconds(1)) continue;

            var (cpuNow, heldNow, pauseNow) = (Cpu(), Held(), GC.GetTotalPauseDuration());
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"SAMPLE {role} {Environment.MachineName} {DateTime.UtcNow:HH:mm:ss} cores={(cpuNow - cpu) / (now - at).TotalSeconds:0.00} held={(heldNow - held) * 1000:0} stall={stall:0} gc={(pauseNow - pause).TotalMilliseconds:0} queue={ThreadPool.PendingWorkItemCount} threads={ThreadPool.ThreadCount}"));
            foreach (var (name, queue) in Times)
            {
                var values = new List<double>();
                while (queue.TryDequeue(out var value)) values.Add(value);
                if (values.Count == 0) continue;
                values.Sort();
                Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"SAMPLE {role} {Environment.MachineName} {DateTime.UtcNow:HH:mm:ss} time={name} n={values.Count} p50={values[values.Count / 2]:0.0} p95={values[(int)(values.Count * 0.95)]:0.0} max={values[^1]:0.0}"));
            }

            (at, cpu, held, pause, stall) = (now, cpuNow, heldNow, pauseNow, 0);
        }
    }

    private static string? Read(string file) => File.Exists($"/sys/fs/cgroup/{file}") ? File.ReadAllText($"/sys/fs/cgroup/{file}").Trim() : null;

    private static long? Value(string file, string name) =>
        Read(file)?.Split('\n').Select(line => line.Split(' ')).FirstOrDefault(part => part[0] == name) is [_, var value] ? long.Parse(value, CultureInfo.InvariantCulture) : null;

    /// <summary>Processor seconds of the container: of its cgroup, else of the processes that it shows.</summary>
    private static double Cpu()
    {
        if (Value("cpu.stat", "usage_usec") is { } micro) return micro / 1e6;
        if ((Read("cpuacct/cpuacct.usage") ?? Read("cpu,cpuacct/cpuacct.usage")) is { } nano) return long.Parse(nano, CultureInfo.InvariantCulture) / 1e9;
        double total = 0;
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                try
                {
                    total += process.TotalProcessorTime.TotalSeconds;
                }
                catch (InvalidOperationException)
                {
                    // It has ended.
                }
            }
        }

        return total;
    }

    /// <summary>Seconds that the limit on processor time held the container back.</summary>
    private static double Held() =>
        Value("cpu.stat", "throttled_usec") / 1e6 ?? (Value("cpu/cpu.stat", "throttled_time") ?? Value("cpu,cpuacct/cpu.stat", "throttled_time")) / 1e9 ?? 0;
}
