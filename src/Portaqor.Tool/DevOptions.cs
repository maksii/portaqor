using System.Globalization;

namespace Portaqor.Tool;

/// <summary>Something that the developer can put right. The message says how.</summary>
public sealed class DevException(string message) : Exception(message);

/// <param name="Name">The name of the site or environment in the settings. Null: the short form with only one.</param>
/// <param name="Url">Its address in the simulator.</param>
internal sealed record Simulated(string? Name, Uri Url);

/// <summary>What <c>dotnet portaqor dev</c> was asked to do.</summary>
internal sealed record DevOptions
{
    public const string Help = """
        Runs a Portaqor application with a temporary PostgreSQL against a simulated portal and Dataverse.

        dotnet portaqor dev [options] [-- command of the simulator]

          --project <path>            Project file or folder of the application. Default: this folder.
          --portal [<name>=]<url>     Address of a simulated portal. Default: MIRAGE_PORTAL_ORIGIN. Repeat it with the names of your sites.
          --dataverse [<name>=]<url>  Address of a simulated Dataverse. Default: MIRAGE_DATAVERSE_ORIGIN. Repeat it with the names of your environments.
          --set <key>=<value>         A setting of the application, for example Portaqor:Site:ClientId=pages.
          --port <number>             Port of the application. Default: PORT, or 8100.
          --postgres <source>         A folder with the programs of PostgreSQL, or a Docker image. Default: installed programs, then Docker.
          --configuration <name>      Default: Debug.
          --startup-timeout <seconds> Time to wait for each portal key and for application readiness. Default: 120.
          --simulator-grace <seconds> Stop after this many seconds without the first portal. Default: 3. Use 0 to skip this check.
          --verify-portal-tls         Require HTTPS portals and verify their certificates.

        A name without an address, such as --portal customers, takes the default address. The command after -- starts the simulator, and ends with the application.
        Everything ends when the simulator, the application or this program ends.
        """;

    public required string Project { get; init; }

    public required IReadOnlyList<Simulated> Portals { get; init; }

    public required IReadOnlyList<Simulated> Dataverses { get; init; }

    public required IReadOnlyDictionary<string, string> Settings { get; init; }

    public required int Port { get; init; }

    public string? Postgres { get; init; }

    public string Configuration { get; init; } = "Debug";

    public required TimeSpan StartupTimeout { get; init; }
    public required int SimulatorGrace { get; init; }
    public bool VerifyPortalTls { get; init; }

    /// <summary>Program and arguments. Empty: the simulator runs already.</summary>
    public required IReadOnlyList<string> Simulator { get; init; }

    public static DevOptions Parse(string[] args, Func<string, string?> variable)
    {
        var (portals, dataverses, settings) = (new List<string>(), new List<string>(), new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
        string? project = null, port = null, postgres = null, configuration = null;
        var (timeout, grace, verify) = (120, 3, false);
        string[] simulator = [];
        var i = 0;
        while (i < args.Length)
        {
            var name = args[i++];
            if (name == "--")
            {
                simulator = args[i..];
                if (simulator.Length == 0) throw new DevException("Name the command of the simulator after --.");
                break;
            }

            if (name == "--verify-portal-tls")
            {
                verify = true;
                continue;
            }
            var value = Value(name, args, i);
            i++;
            switch (name)
            {
                case "--project": project = value; break;
                case "--portal": portals.Add(value); break;
                case "--dataverse": dataverses.Add(value); break;
                case "--port": port = value; break;
                case "--postgres": postgres = value; break;
                case "--configuration": configuration = value; break;
                case "--startup-timeout": timeout = Seconds(name, value, 1); break;
                case "--simulator-grace": grace = Seconds(name, value, 0); break;
                default: AddSetting(settings, value); break;
            }
        }

        var number = PortNumber(port ?? variable("PORT"));
        var options = new DevOptions
        {
            Project = FindProject(project ?? "."),
            Portals = Read("--portal", portals, Known(variable("MIRAGE_PORTAL_ORIGIN"))),
            Dataverses = Read("--dataverse", dataverses, Known(variable("MIRAGE_DATAVERSE_ORIGIN"))),
            Settings = settings,
            Port = number,
            Postgres = postgres,
            Configuration = configuration ?? "Debug",
            StartupTimeout = TimeSpan.FromSeconds(timeout),
            SimulatorGrace = grace,
            VerifyPortalTls = verify,
            Simulator = simulator,
        };
        if (verify && options.Portals.Any(portal => portal.Url.Scheme != "https")) throw new DevException("--verify-portal-tls needs HTTPS for every portal.");
        return options;
    }

    private static string Value(string name, string[] args, int i)
    {
        if (name is not ("--project" or "--portal" or "--dataverse" or "--set" or "--port" or "--postgres" or "--configuration" or "--startup-timeout" or "--simulator-grace"))
            throw new DevException($"'{name}' is no option. See dotnet portaqor dev --help.");
        if (i == args.Length || args[i].StartsWith("--", StringComparison.Ordinal)) throw new DevException($"{name} needs a value.");
        return args[i];
    }

    private static void AddSetting(Dictionary<string, string> settings, string value)
    {
        if (value.Split('=', 2) is not [{ Length: > 0 } key, var text]) throw new DevException("--set needs <key>=<value>.");
        settings[key] = text;
    }

    private static int PortNumber(string? port)
    {
        if (port is null) return 8100;
        if (!int.TryParse(port, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number is 0 or > 65535)
            throw new DevException($"'{port}' is no port.");
        return number;
    }

    private static int Seconds(string name, string value, int minimum) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) && seconds >= minimum && seconds <= uint.MaxValue / 1000
            ? seconds : throw new DevException($"{name} needs a whole number of seconds from {minimum} to {uint.MaxValue / 1000}.");

    /// <summary>The simulator leaves an address empty that it does not serve.</summary>
    private static string? Known(string? address) => string.IsNullOrEmpty(address) ? null : address;

    private static List<Simulated> Read(string option, List<string> values, string? known)
    {
        if (values.Count == 0) values = known is null ? throw new DevException($"Name the address of the simulator with {option}.") : [known];
        var found = values.ConvertAll(value =>
        {
            var (name, address) = NamedAddress(option, value, known);
            if (!Uri.TryCreate(address, UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https") || url.AbsolutePath != "/" ||
                url.UserInfo.Length != 0 || url.Query.Length != 0 || url.Fragment.Length != 0)
                throw new DevException($"{option}: Use only an origin, for example http://127.0.0.1:8101.");
            // The key of the portal and the token of the application go there. This program is for the computer of a developer.
            return url.IsLoopback ? new Simulated(name, url) : throw new DevException($"{option}: {url.Host} is another computer. Use the simulator of this one.");
        });
        if (found.Count > 1 && found.Exists(entry => entry.Name is null)) throw new DevException($"With more than one {option}, each needs its name: {option} <name>=<url>.");
        return found.DistinctBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase).Count() == found.Count ? found : throw new DevException($"{option} names one twice.");
    }

    private static (string? Name, string Address) NamedAddress(string option, string value, string? known)
    {
        // An address can contain an equals sign, but a name comes before the first colon.
        var end = value.IndexOf('=', StringComparison.Ordinal);
        if (end > 0 && !value.AsSpan(0, end).Contains(':')) return (value[..end], value[(end + 1)..]);
        if (value.Contains("://", StringComparison.Ordinal)) return (null, value);
        return (value, known ?? throw new DevException($"{option} {value} has no address. Write {option} {value}=http://127.0.0.1:8101, for example."));
    }

    private static string FindProject(string path)
    {
        path = Path.GetFullPath(path);
        if (File.Exists(path)) return path;
        if (!Directory.Exists(path)) throw new DevException($"There is no project at {path}.");
        return Directory.GetFiles(path, "*.*proj") is [var only] ? only : throw new DevException($"The folder {path} has no project, or more than one. Name the file with --project.");
    }

    /// <summary>What the application gets as environment variables. They win over its files.</summary>
    /// <param name="connection">Of the temporary PostgreSQL.</param>
    /// <param name="keys">The files with the public keys, in the order of <see cref="Portals"/>.</param>
    /// <param name="variable">The variables of this program, which the application inherits.</param>
    public Dictionary<string, string> Variables(string connection, IReadOnlyList<string> keys, Func<string, string?> variable)
    {
        var settings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["ConnectionStrings:Portaqor"] = connection,
            ["Portaqor:Proxy:None"] = "true",
        };
        foreach (var dataverse in Dataverses) settings[dataverse.Name is { } name ? $"Portaqor:Environments:{name}:Url" : "Portaqor:Dataverse:Url"] = Origin(dataverse.Url);
        foreach (var (portal, key) in Portals.Zip(keys))
        {
            var path = portal.Name is { } name ? $"Portaqor:Sites:{name}" : "Portaqor:Site";
            settings[$"{path}:Issuer"] = portal.Url.Authority;
            settings[$"{path}:Origin"] = Origin(portal.Url);
            settings[$"{path}:PublicKeys:0"] = key;
        }

        foreach (var (key, value) in Settings) settings[key] = value;
        // Two underscores mean a colon, on every system.
        var variables = settings.ToDictionary(setting => setting.Key.Replace(":", "__", StringComparison.Ordinal), setting => setting.Value, StringComparer.OrdinalIgnoreCase);
        variables["ASPNETCORE_URLS"] = string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{Port}");
        if (variable("DOTNET_ENVIRONMENT") is null && variable("ASPNETCORE_ENVIRONMENT") is null) variables["DOTNET_ENVIRONMENT"] = "Development";
        // The simulator also gives the tokens of a managed identity, at the address of its Dataverse.
        if (variable("AZURE_POD_IDENTITY_AUTHORITY_HOST") is null && variable("IDENTITY_ENDPOINT") is null) variables["AZURE_POD_IDENTITY_AUTHORITY_HOST"] = Origin(Dataverses[0].Url);
        return variables;
    }

    private static string Origin(Uri url) => url.GetLeftPart(UriPartial.Authority);
}
