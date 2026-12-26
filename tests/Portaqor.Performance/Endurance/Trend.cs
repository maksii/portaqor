namespace Portaqor.Performance.Endurance;

/// <summary>A value over the last part of a run.</summary>
/// <param name="PerHour">Slope of the straight line through the samples.</param>
/// <param name="Growth">The slope over the whole window.</param>
/// <param name="Certain">The growth less twice the standard error of the slope: what noise does not explain.</param>
/// <param name="Allowed">Growth that is still called stable.</param>
internal sealed record Trend(double PerHour, double Growth, double Certain, double Allowed, int Samples, double First, double Last)
{
    public const int LeastSamples = 8;

    public bool Grows => Certain > Allowed;

    /// <summary>
    /// Fits a line through the samples from <paramref name="from"/> to <paramref name="to"/> seconds. Returns null when there are too few.
    /// Allowed is the larger of <paramref name="floor"/> and <paramref name="share"/> of the mean.
    /// </summary>
    public static Trend? Of(IEnumerable<(double Seconds, double Value)> samples, double from, double to, double floor, double share = 0.05)
    {
        var points = samples.Where(point => point.Seconds >= from && point.Seconds <= to).OrderBy(point => point.Seconds).ToList();
        if (points.Count < LeastSamples) return null;
        var meanTime = points.Average(point => point.Seconds);
        var mean = points.Average(point => point.Value);
        var spread = points.Sum(point => (point.Seconds - meanTime) * (point.Seconds - meanTime));
        if (spread <= 0) return null;
        var slope = points.Sum(point => (point.Seconds - meanTime) * (point.Value - mean)) / spread;
        var residuals = points.Sum(point => Math.Pow(point.Value - mean - (slope * (point.Seconds - meanTime)), 2));
        var error = Math.Sqrt(residuals / (points.Count - 2) / spread);
        var window = to - from;
        return new Trend(slope * 3600, slope * window, (slope - (2 * error)) * window, Math.Max(floor, share * mean), points.Count, points[0].Value, points[^1].Value);
    }
}
