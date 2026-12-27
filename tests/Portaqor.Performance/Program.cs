using System.Globalization;
using Portaqor.Performance;
using Portaqor.Performance.Lab;
using Portaqor.Performance.Roles;

// The runner on this machine, and the roles that run in the containers of the lab. See README.md.
if (Sampler.On && args.Length > 0) Sampler.Start(args[0]);
return args switch
{
    ["host", .. var rest] => await HostRole.RunAsync(rest),
    ["dataverse"] => await DataverseRole.RunAsync(),
    ["slow"] => await SlowServiceRole.RunAsync(),
    ["bare"] => await BareRole.RunAsync(),
    ["streams", .. var rest] => await StreamsRole.RunAsync(rest),
    ["ledger", .. var rest] => await Portaqor.Performance.Endurance.LedgerRole.RunAsync(rest),
    ["loader", .. var rest] => await LoaderRole.RunAsync(rest),
    _ => await Runner.RunAsync(args),
};

namespace Portaqor.Performance
{
    /// <summary>The commands of the lab. Exit code 0: passed; 1: a value got worse or a promise is missed; 2: it could not run; 3: not comparable.</summary>
    internal static class Runner
    {
        private const string Usage = """
            list                              the scenarios and their settings
            run <scenario|all> [name=value]   runs, stores the result in artifacts/performance and compares it with the accepted one
            final [rehearsal=true] [only=a,b] the runs that count one after the other, and one report of all of them
            compare <result.json> [accepted.json]
            accept <result.json>              makes it the accepted result of its scenario
            Options of run and compare: margin=0.2. Of run: any setting, env.NAME=value for the instances, slow=ms, name=prefix of the containers.
            """;

        public static async Task<int> RunAsync(string[] args)
        {
            // The job on Azure: several runs, each as the command "run" takes them, separated by ";".
            if (args is ["azure"])
            {
                var worst = 0;
                foreach (var one in (Environment.GetEnvironmentVariable("PERF_RUNS") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    // One run that breaks must not take the others with it.
                    try
                    {
                        worst = Math.Max(worst, await RunAsync(["run", .. one.Split(' ', StringSplitOptions.RemoveEmptyEntries)]));
                    }
                    catch (Exception exception)
                    {
                        await Console.Error.WriteLineAsync($"{one} did not run: {exception}");
                        worst = 2;
                    }
                }
                return worst;
            }

            var words = args.Where(argument => !argument.Contains('=', StringComparison.Ordinal)).ToList();
            var options = args.Where(argument => argument.Contains('=', StringComparison.Ordinal)).Select(argument => argument.Split('=', 2))
                .ToDictionary(part => part[0], part => part[1], StringComparer.Ordinal);
            var root = Root();
            try
            {
                var margin = options.Remove("margin", out var text) ? double.Parse(text, CultureInfo.InvariantCulture) : Judgement.DefaultMargin;
                switch (words)
                {
                    case ["list"]:
                        foreach (var scenario in Scenarios.All)
                            Console.WriteLine($"{scenario.Name,-12} {scenario.Summary}\n             {string.Join(' ', Settings.Create(scenario.Settings, options).All.Select(e => $"{e.Key}={e.Value}"))}");
                        return 0;
                    case ["run", var which]:
                        return await RunScenariosAsync(root, which, options, margin);
                    case ["final"]:
                        return await FinalAsync(root, options, margin);
                    case ["compare", var file]:
                        var current = Result.Read(file);
                        return Judge(current, AcceptedFile(root, current), margin);
                    case ["compare", var file, var other]:
                        return Judge(Result.Read(file), other, margin);
                    case ["accept", var file]:
                        return Accept(root, Result.Read(file));
                    default:
                        Console.Error.WriteLine(Usage);
                        return 2;
                }
            }
            catch (Exception exception) when (exception is ArgumentException or FormatException or IOException or InvalidDataException or System.Text.Json.JsonException)
            {
                await Console.Error.WriteLineAsync(exception.Message);
                return 2;
            }
        }

        private static async Task<int> RunScenariosAsync(string root, string which, Dictionary<string, string> options, double margin)
        {
#if DEBUG
            await Console.Error.WriteLineAsync("Build the lab in Release: dotnet run -c Release --project tests/Portaqor.Performance -- ...");
            return 2;
#else
            var name = options.Remove("name", out var given) ? given : Environment.GetEnvironmentVariable("PORTAQOR_TESTS_NAME") ?? "lab";
            var scenarios = which == "all" ? Scenarios.All : [.. Scenarios.All.Where(scenario => scenario.Name == which)];
            if (scenarios.Count == 0) throw new ArgumentException($"There is no scenario '{which}'. There are: {string.Join(", ", Scenarios.All.Select(s => s.Name))} and all.");
            // All settings are checked before the first run, so that a typing error does not show after an hour.
            var settings = scenarios.Select(scenario => Settings.Create(scenario.Settings, options)).ToList();

            using var stop = StopOnCtrlC();
            var codes = new List<(string Scenario, int Code)>();
            foreach (var (scenario, own) in scenarios.Zip(settings))
            {
                if (stop.IsCancellationRequested) break;
                try
                {
                    var result = await RunScenarioAsync(root, scenario, own, name, stop.Token);
                    codes.Add((scenario.Name, Judge(result, AcceptedFile(root, scenario.Name), margin)));
                }
                catch (Exception exception) when (which == "all" || exception is not OperationCanceledException)
                {
                    await Console.Error.WriteLineAsync($"{scenario.Name} did not run: {exception}");
                    codes.Add((scenario.Name, 2));
                }
            }

            if (scenarios.Count > 1)
                foreach (var (scenario, code) in codes)
                    Console.WriteLine($"{scenario,-12} {(code switch { 0 => "PASS", 1 => "FAIL", 3 => "NOT COMPARABLE", _ => "DID NOT RUN" })}");
            return codes.Count < scenarios.Count || codes.Any(entry => entry.Code == 2) ? 2
                : codes.Any(entry => entry.Code == 1) ? 1 : codes.Max(entry => entry.Code);
#endif
        }

        private static async Task<int> FinalAsync(string root, Dictionary<string, string> options, double margin)
        {
#if DEBUG
            await Console.Error.WriteLineAsync("Build the lab in Release: dotnet run -c Release --project tests/Portaqor.Performance -- ...");
            return 2;
#else
            using var stop = StopOnCtrlC();
            return await Final.RunAsync(root, options, margin, stop.Token);
#endif
        }

        private static CancellationTokenSource StopOnCtrlC()
        {
            var stop = new CancellationTokenSource();
            Console.CancelKeyPress += (_, pressed) =>
            {
                pressed.Cancel = true;
                stop.Cancel();
            };
            return stop;
        }

        public static async Task<Result> RunScenarioAsync(string root, Scenario scenario, Settings settings, string name, CancellationToken cancellationToken)
        {
            var started = DateTimeOffset.UtcNow;
            var run = started.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            var folder = Directory.CreateDirectory(Path.Combine(root, "artifacts", "performance", $"{run}-{scenario.Name}")).FullName;
            var azure = Containers.AzureApps is not null;
            var commit = azure ? Environment.GetEnvironmentVariable("PERF_COMMIT") ?? "unknown"
                : (await Command.RunAsync("git", ["-C", root, "rev-parse", "--short=12", "HEAD"], cancellationToken)).Trim();
            var dirty = !azure && (await Command.RunAsync("git", ["-C", root, "status", "--porcelain"], cancellationToken)).Trim().Length > 0;
            var machine = await Machines.DescribeAsync(cancellationToken);
            Console.WriteLine($"-- {scenario.Name}: {scenario.Summary} ({folder})");

            var report = new Report();
            var versions = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["portaqor"] = typeof(PortaqorBuilder).Assembly.GetName().Version!.ToString(),
                ["k6"] = (azure ? await Command.RunAsync("k6", ["version"], cancellationToken)
                    : await Command.DockerAsync(cancellationToken, "run", "--rm", "--name", $"pq-{name}-perf-version", "grafana/k6", "version")).Split(' ')[1],
            };
            foreach (var image in azure ? [] : new[] { "mcr.microsoft.com/dotnet/aspnet:11.0", settings["postgres"], "grafana/k6" })
                versions[image] = (await Command.DockerAsync(cancellationToken, "image", "inspect", "--format", "{{.Id}}", image)).Trim();

            Flush? flush;
            await using (var containers = await Containers.StartAsync(settings, name, run, folder, cancellationToken))
            {
                await scenario.Run(containers, settings, report);
                foreach (var (key, value) in containers.Versions) versions[key] = value;
                flush = containers.Flush;
            }

            var result = new Result
            {
                Scenario = scenario.Name, Time = started, Commit = commit, Lab = azure ? "azure" : null, Dirty = dirty, Machine = machine, Versions = versions, Settings = settings.All,
                SlowOnPurpose = settings.Slow, Load = report.Load, Flush = flush, Metrics = report.Metrics,
                LoadByPhase = !azure && report.LoadByPhase.Count > 0 ? report.LoadByPhase : null,
            };
            var file = Path.Combine(root, "artifacts", "performance", $"{run}-{scenario.Name}.json");
            result.Write(file);
            Print(result);
            Console.WriteLine($"Result: {file}");
            // On Azure the file goes away with the job: one line of the log holds it.
            if (azure) Console.WriteLine("RESULT " + System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(file, cancellationToken))!.ToJsonString());
            return result;
        }

        private static void Print(Result result)
        {
            foreach (var metric in result.Metrics)
            {
                var promise = metric.Target is { } target ? $"   promise {target.ToString("0.###", CultureInfo.InvariantCulture)}{(metric.MissesTarget ? " MISSED" : "")}" : "";
                Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"  {metric.Name,-24} {metric.Value,12:0.###} {metric.Unit}{promise}"));
            }
            if (result.Load is { } load)
                Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"  others on the machine: {load.OutsideCoresMean} cores on average, {load.OutsideCoresMax} at most, {load.OtherContainers} containers{(load.Disturbed ? ": DISTURBED" : "")}"));
            if (result.Flush is { } flush)
                Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"  flush of PostgreSQL: {flush.FdatasyncMs} ms alone, {flush.WalFsyncDuringRunMs} ms in the run ({flush.WalFsyncsDuringRun} flushes)"));
            if (result.SlowOnPurpose is { } slow) Console.WriteLine($"  made slower on purpose: {slow} ms in every operation");
        }

        private static int Judge(Result current, string acceptedFile, double margin)
        {
            var accepted = File.Exists(acceptedFile) ? Result.Read(acceptedFile) : null;
            var (verdict, findings) = Judgement.Judge(current, accepted, margin);
            foreach (var finding in findings) Console.WriteLine($"  {finding}");
            Console.WriteLine(accepted is null
                ? $"{verdict}: promises only, there is no accepted result ({acceptedFile})."
                : string.Create(CultureInfo.InvariantCulture, $"{verdict}: against {accepted.Commit} of {accepted.Time:yyyy-MM-dd HH:mm}Z with a margin of {margin:P0}."));
            if (current.Load?.Disturbed == true) Console.WriteLine("The run was disturbed by other work on the machine; repeat it on a quiet one.");
            return (int)verdict;
        }

        private static int Accept(string root, Result result)
        {
            // On Azure each part of the lab has its own cores and no machine is sampled.
            var reason = result.SlowOnPurpose is not null ? "it was made slower on purpose"
                : result.Lab != "azure" && result.Load is not { Disturbed: false } ? "other work disturbed it"
                : result.Lab == "azure" && result.Commit == "unknown" ? "its commit is not known"
                : result.Dirty ? "it was built from changes that are not committed"
                : null;
            if (reason is not null)
            {
                Console.Error.WriteLine($"Not accepted: {reason}.");
                return 2;
            }

            var file = AcceptedFile(root, result);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            result.Write(file);
            Console.WriteLine($"Accepted: {file}. Commit it.");
            return 0;
        }

        public static string AcceptedFile(string root, string scenario) => Path.Combine(root, "tests", "Portaqor.Performance", "accepted", $"{scenario}.json");

        private static string AcceptedFile(string root, Result result) => result.Lab == "azure"
            ? Path.Combine(root, "tests", "Portaqor.Performance", "azure", "accepted", $"{result.Scenario}.json")
            : AcceptedFile(root, result.Scenario);

        private static string Root()
        {
            for (var folder = new DirectoryInfo(Environment.CurrentDirectory); folder is not null; folder = folder.Parent)
                if (File.Exists(Path.Combine(folder.FullName, "Portaqor.slnx"))) return folder.FullName;
            for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
                if (File.Exists(Path.Combine(folder.FullName, "Portaqor.slnx"))) return folder.FullName;
            throw new InvalidOperationException("Run the lab from the folder of the repository.");
        }
    }
}
