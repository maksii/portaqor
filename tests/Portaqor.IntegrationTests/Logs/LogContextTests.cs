using System.Text.RegularExpressions;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Logs;

/// <summary>Every line of the log says for which environment, site and originator it was written, or is about no portal.</summary>
public sealed partial class LogContextTests
{
    [Fact]
    public void Every_line_has_its_three_values_or_says_where_they_come_from()
    {
        var problems = new List<string>();
        foreach (var (name, _, parameters) in LogContexts.Lines)
        {
            var has = LogContexts.Names.Where(value => parameters.Contains(value, StringComparer.OrdinalIgnoreCase)).ToList();
            var lists = new[] { LogContexts.OfACall, LogContexts.OfAnEnvironment, LogContexts.OfTheInstance }.Count(list => list.Contains(name));
            if (has.Count == 3 ? lists != 0 : lists != 1)
                problems.Add($"{name}: has {has.Count} of the three values and is named {lists} times");
            if (LogContexts.OfAnEnvironment.Contains(name) && !has.Contains("Environment")) problems.Add($"{name}: names no environment");
        }

        var known = LogContexts.Lines.Select(line => line.Name).ToHashSet();
        problems.AddRange(LogContexts.OfACall.Concat(LogContexts.OfAnEnvironment).Concat(LogContexts.OfTheInstance).Where(name => !known.Contains(name)).Select(name => $"{name}: does not exist"));
        Assert.Empty(problems);
    }

    /// <summary>A line that is written directly would pass the test above unseen.</summary>
    [Fact]
    public void Lines_are_written_through_logger_messages()
    {
        var direct = Directory.EnumerateFiles(Path.Combine(Repository.Root, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(file => !file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal) && Path.GetFileName(file) != "RedactedLogger.cs")
            .Where(file => DirectLine().IsMatch(File.ReadAllText(file)));
        Assert.Empty(direct);
    }

    /// <summary>
    /// Metrics and spans carry environment and site as tags where they are known, and never the contact. A new measurement without them fails here,
    /// unless it is about the instance and is named below.
    /// </summary>
    [Fact]
    public void Measurements_and_spans_name_their_environment()
    {
        // Entries that were lost and connections that were refused: nobody has said yet what portal they are of.
        // A gauge without tags is one of the whole instance or database, and those are listed at the end.
        string[] ofTheInstance = ["ConnectionBound.cs: Refused", "DatabaseMetrics.cs: _gauge", "JournalQueue.cs: Dropped"];
        var sources = Sources().Select(file => (Name: Path.GetFileName(file), Text: File.ReadAllText(file))).ToList();
        var instruments = sources.SelectMany(source => Instrument().Matches(source.Text)).Select(match => match.Groups["name"].Value).ToHashSet();
        var measured = new Regex($@"(\b\w*Metrics\.|(?<![.\w]))(?<name>{string.Join('|', instruments)})\??\.(Add|Record)\([^;]*;");
        var bare = from source in sources
                   from Match match in measured.Matches(source.Text)
                   let name = $"{source.Name}: {match.Groups["name"].Value}"
                   where !ofTheInstance.Contains(name) && !Tagged().IsMatch(match.Value)
                   select name;
        Assert.Empty(bare);
        // The span of an attempt gets them when the attempt ends, from RequestJournal.
        Assert.Empty(sources.Where(source => source.Name != "JobAttempt.cs" && source.Text.Contains("Source.StartActivity(", StringComparison.Ordinal)
            && !source.Text.Contains("SetTag(\"portaqor.environment\"", StringComparison.Ordinal)).Select(source => source.Name));
        // Temporary files, instances, events and the database are one for all portals.
        Assert.Equal(
            ["EventsWaiting", "FileBytes", "Instances", "OldestTransaction", "Size"],
            sources.SelectMany(source => OfTheDatabase().Matches(source.Text)).Select(match => match.Groups["name"].Value).Order(StringComparer.Ordinal));
    }

    private static IEnumerable<string> Sources() => Directory.EnumerateFiles(Path.Combine(Repository.Root, "src"), "*.cs", SearchOption.AllDirectories)
        .Where(file => !file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal));

    [GeneratedRegex(@"\b(Counter|UpDownCounter|Histogram|Gauge)<\w+>\??\s+(?<name>\w+)")]
    private static partial Regex Instrument();

    [GeneratedRegex(@"(?<name>\w+)\.Set\(reader\.")]
    private static partial Regex OfTheDatabase();

    [GeneratedRegex(@"environment|TagsOf\(|\btags\b")]
    private static partial Regex Tagged();

    [GeneratedRegex(@"\.Log(Trace|Debug|Information|Warning|Error|Critical)?\(")]
    private static partial Regex DirectLine();
}
