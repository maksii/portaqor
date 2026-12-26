using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Portaqor.Performance.Lab;

/// <summary>What this machine is, and how busy it is.</summary>
internal static partial class Machines
{
    public static async Task<Machine> DescribeAsync(CancellationToken cancellationToken)
    {
        if (Containers.AzureApps is not null)
            return new Machine(Cpu(), Environment.ProcessorCount, Gigabytes(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes), RuntimeInformation.OSDescription,
                "Azure Container Apps", 2, 4);
        var info = (await Command.DockerAsync(cancellationToken, "info", "--format", "{{.ServerVersion}}|{{.NCPU}}|{{.MemTotal}}")).Trim().Split('|');
        return new Machine(Cpu(), Environment.ProcessorCount, Gigabytes(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes), RuntimeInformation.OSDescription,
            info[0], int.Parse(info[1], CultureInfo.InvariantCulture), Gigabytes(long.Parse(info[2], CultureInfo.InvariantCulture)));

        static int Gigabytes(long bytes) => (int)Math.Round(bytes / (double)(1L << 30));
    }

    private static string Cpu()
    {
        if (OperatingSystem.IsWindows())
            return Microsoft.Win32.Registry.GetValue(@"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\CentralProcessor\0", "ProcessorNameString", null)?.ToString()?.Trim()
                ?? RuntimeInformation.ProcessArchitecture.ToString();
        var line = File.Exists("/proc/cpuinfo") ? File.ReadLines("/proc/cpuinfo").FirstOrDefault(text => text.StartsWith("model name", StringComparison.Ordinal)) : null;
        return line?.Split(':', 2)[1].Trim() ?? RuntimeInformation.ProcessArchitecture.ToString();
    }

    /// <summary>Busy and total processor time of the whole machine, containers included, in any unit.</summary>
    internal static (double Busy, double Total) Times()
    {
        if (OperatingSystem.IsWindows())
        {
            if (!GetSystemTimes(out var idle, out var kernel, out var user)) throw new InvalidOperationException("Windows gave no processor times.");
            // The kernel time contains the idle time.
            return (kernel + user - idle, kernel + user);
        }

        if (OperatingSystem.IsMacOS())
        {
            const int HostCpuLoadInfo = 3;
            uint count = 4;
            if (HostStatistics(MacHost.Value, HostCpuLoadInfo, out var ticks, ref count) != 0 || count != 4)
                throw new InvalidOperationException("macOS gave no processor times.");
            var busy = (double)ticks.User + ticks.System + ticks.Nice;
            return (busy, busy + ticks.Idle);
        }

        var values = File.ReadLines("/proc/stat").First().Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1)
            .Take(8).Select(text => double.Parse(text, CultureInfo.InvariantCulture)).ToArray();
        var total = values.Sum();
        return (total - values[3] - values[4], total);
    }

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetSystemTimes(out long idle, out long kernel, out long user);

    // Reuse the Mach host port for the lifetime of the sampler process.
    private static readonly Lazy<uint> MacHost = new(MachHostSelf);

    [LibraryImport("/usr/lib/libSystem.B.dylib", EntryPoint = "mach_host_self")]
    private static partial uint MachHostSelf();

    [LibraryImport("/usr/lib/libSystem.B.dylib", EntryPoint = "host_statistics")]
    private static partial int HostStatistics(uint host, int flavor, out CpuTicks ticks, ref uint count);

    [StructLayout(LayoutKind.Sequential)]
    private struct CpuTicks
    {
        public uint User;
        public uint System;
        public uint Idle;
        public uint Nice;
    }

    /// <summary>
    /// Looks at the machine and at all containers, one sample after the other, until it is disposed. The containers of the lab are those whose name
    /// starts with <paramref name="prefix"/>.
    /// </summary>
    public sealed class Sampler : IAsyncDisposable
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly List<(double Outside, double Lab)> _samples = [];
        private readonly ConcurrentDictionary<string, List<(double Cpu, double Memory)>> _containers = new(StringComparer.Ordinal);
        private readonly string _prefix;
        private readonly Task _loop;
        private int _others;

        public Sampler(string prefix)
        {
            _prefix = prefix;
            _loop = LoopAsync();
        }

        public async Task<MachineLoad> StopAsync()
        {
            await _stop.CancelAsync();
            await _loop;
            var cores = Environment.ProcessorCount;
            var outside = _samples.Count == 0 ? 0 : _samples.Average(sample => sample.Outside);
            var lab = _samples.Count == 0 ? 0 : _samples.Average(sample => sample.Lab);
            return new MachineLoad(Math.Round(outside, 2), Math.Round(_samples.Count == 0 ? 0 : _samples.Max(sample => sample.Outside), 2), _others,
                MachineLoad.IsDisturbed(outside, lab, cores), _samples.Count,
                _containers.OrderBy(entry => entry.Key, StringComparer.Ordinal).ToDictionary(
                    entry => entry.Key[_prefix.Length..],
                    entry => new ContainerUse(Math.Round(entry.Value.Average(v => v.Cpu), 2), Math.Round(entry.Value.Max(v => v.Cpu), 2), Math.Round(entry.Value.Max(v => v.Memory), 1)),
                    StringComparer.Ordinal));
        }

        private async Task LoopAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                var (busy, total) = Times();
                string text;
                try
                {
                    text = await Command.DockerAsync(_stop.Token, "stats", "--no-stream", "--format", "{{json .}}");
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                var (busyAfter, totalAfter) = Times();
                if (totalAfter <= total) continue;
                double lab = 0;
                var others = 0;
                foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                {
                    using var entry = JsonDocument.Parse(line);
                    var name = entry.RootElement.GetProperty("Name").GetString()!;
                    if (!name.StartsWith(_prefix, StringComparison.Ordinal))
                    {
                        others++;
                        continue;
                    }

                    var cpu = Number(entry.RootElement.GetProperty("CPUPerc").GetString()!.TrimEnd('%')) / 100;
                    lab += cpu;
                    _containers.GetOrAdd(name, _ => []).Add((cpu, Megabytes(entry.RootElement.GetProperty("MemUsage").GetString()!.Split('/')[0].Trim())));
                }

                _others = Math.Max(_others, others);
                var machine = (busyAfter - busy) / (totalAfter - total) * Environment.ProcessorCount;
                _samples.Add((Math.Max(0, machine - lab), lab));
            }
        }

        private static double Number(string text) => double.TryParse(text, CultureInfo.InvariantCulture, out var value) ? value : 0;

        internal static double Megabytes(string text)
        {
            foreach (var (unit, factor) in new[] { ("GiB", 1024d), ("MiB", 1d), ("KiB", 1d / 1024), ("B", 1d / (1 << 20)) })
                if (text.EndsWith(unit, StringComparison.Ordinal)) return Number(text[..^unit.Length]) * factor;
            return 0;
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            await _loop;
            _stop.Dispose();
        }
    }
}
