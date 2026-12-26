using System.Text.Json;
using System.Text.Json.Serialization;

namespace Portaqor.Performance.Lab;

/// <summary>Which way a value gets worse. <see cref="None"/> is reported and never compared.</summary>
internal enum Better
{
    None,
    Lower,
    Higher,
}

/// <summary>One measured value.</summary>
/// <param name="Name">For example <c>read.p95</c>.</param>
/// <param name="Value">As measured.</param>
/// <param name="Unit">For example <c>ms</c>.</param>
/// <param name="Better">Which way is better.</param>
/// <param name="Target">The promise, such as 5 for <c>p95 at most 5 ms</c>, or null.</param>
/// <param name="Slack">Allowed on top of the margin, in the unit, so that noise around small values does not count.</param>
internal sealed record Metric(string Name, double Value, string Unit, Better Better, double? Target = null, double Slack = 0)
{
    public bool MissesTarget => Target is { } target && (Better == Better.Higher ? Value < target : Value > target);
}

internal sealed record Machine(string Cpu, int Cores, int MemoryGb, string Os, string Docker, int DockerCpus, int DockerMemoryGb);

internal sealed record ContainerUse(double CpuMean, double CpuMax, double MemoryMaxMb);

/// <summary>What else the machine did during the measurement.</summary>
/// <param name="OutsideCoresMean">Busy cores that are not the lab's containers.</param>
/// <param name="OutsideCoresMax">The highest sample of the same.</param>
/// <param name="OtherContainers">Containers of others that ran.</param>
/// <param name="Disturbed">True when others kept more than a third of the remaining cores busy.</param>
/// <param name="Samples">How often it was looked at.</param>
/// <param name="Containers">Cores and memory of each container of the lab.</param>
internal sealed record MachineLoad(
    double OutsideCoresMean, double OutsideCoresMax, int OtherContainers, bool Disturbed, int Samples, IReadOnlyDictionary<string, ContainerUse> Containers)
{
    public static bool IsDisturbed(double outside, double lab, int cores) => outside > Math.Max(0, cores - lab) / 3;
}

/// <summary>Time of one flush on the volume of PostgreSQL.</summary>
internal sealed record Flush(double? FdatasyncMs, double? WalFsyncDuringRunMs, long WalFsyncsDuringRun);

/// <summary>The result of one scenario, as it is stored.</summary>
internal sealed record Result
{
    public required string Scenario { get; init; }

    public required DateTimeOffset Time { get; init; }

    public required string Commit { get; init; }

    /// <summary>"azure" for a run of the lab on Azure. Null: on one machine.</summary>
    public string? Lab { get; init; }

    public required bool Dirty { get; init; }

    public required Machine Machine { get; init; }

    public required IReadOnlyDictionary<string, string> Versions { get; init; }

    public required IReadOnlyDictionary<string, string> Settings { get; init; }

    /// <summary>Delay added to the product on purpose, to prove that a slower product fails. Not a setting: such a run is compared.</summary>
    public string? SlowOnPurpose { get; init; }

    public MachineLoad? Load { get; init; }

    /// <summary>Local sampler results for each named measurement, before combining disturbance flags.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, MachineLoad>? LoadByPhase { get; init; }

    public Flush? Flush { get; init; }

    public required IReadOnlyList<Metric> Metrics { get; init; }

    private static readonly JsonSerializerOptions Json = new(JsonSerializerOptions.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
    };

    public static Result Read(string file) => JsonSerializer.Deserialize<Result>(File.ReadAllText(file), Json) ?? throw new InvalidDataException($"{file} is empty.");

    public void Write(string file)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(file))!);
        File.WriteAllText(file, JsonSerializer.Serialize(this, Json) + "\n");
    }
}
