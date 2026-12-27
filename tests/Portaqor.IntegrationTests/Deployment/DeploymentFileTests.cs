using System.Diagnostics;
using System.Net;
using System.Text.Json.Nodes;
using Npgsql;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Deployment;

/// <summary>What the files of <c>deploy</c> hand to each container and to the image build, as Docker reads them. Nothing is started.</summary>
public sealed class DeploymentFileTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("pq-deploy-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public void The_portals_leave_the_ports_of_both_hosts_free_inside_the_shared_network()
    {
        Assert.Equal("91", ComposeTests.SelectPorts(null, port => port >= 9000));
    }

    [Fact]
    public void An_explicit_port_prefix_cannot_collide_with_the_hosts()
    {
        Assert.Equal("93", ComposeTests.SelectPorts("93", _ => false));
        var error = Assert.Throws<ArgumentException>(() => ComposeTests.SelectPorts("90", _ => true));
        Assert.Contains("PORTAQOR_TESTS_PORTS", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void The_search_checks_every_published_port_of_the_sample()
    {
        var checkedPorts = new HashSet<int>();
        var prefix = ComposeTests.SelectPorts(null, checkedPorts.Add);
        var services = Services("compose.yml", ("SAMPLE_PORTS", prefix));
        var published = services.SelectMany(service => service.Value!["ports"]?.AsArray().ToList() ?? [])
            .Select(port => int.Parse((string)port!["published"]!, System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(published.Order(), checkedPorts.Order());
    }

    [Theory]
    [InlineData("")]
    [InlineData("local/paqvilo:offline")]
    public void The_simulator_and_its_helpers_use_the_same_release_or_local_image(string image)
    {
        var expected = image.Length == 0 ? ComposeTests.ReleasedMirage : image;
        Check(["../samples/environment/compose.mirage.yml"], ["net", "mirage"]);
        Check(["compose.yml"], ["net", "mirage", "setup"]);
        Check(["compose.single-host.yml", "compose.single-host.mirage.yml"], ["net", "mirage", "register"]);

        void Check(string[] files, string[] names)
        {
            var services = Config(files, ("POSTGRES_PASSWORD", "a"), ("PORTAQOR_SERVICE_PASSWORD", "b"), ("SAMPLE_PAQVILO_IMAGE", image))["services"]!;
            foreach (var name in names) Assert.Equal(expected, (string?)services[name]!["image"]);
        }
    }

    /// <summary>The password of the superuser must not be readable from the settings of the host.</summary>
    [Theory]
    [InlineData("compose.single-host.yml", "host")]
    [InlineData("compose.yml", "host-a")]
    public void The_host_gets_a_password_of_its_own_and_not_that_of_the_superuser(string file, string host)
    {
        var services = Services(file, ("POSTGRES_PASSWORD", "invented-owner"), ("PORTAQOR_SERVICE_PASSWORD", "invented-service"));

        var connection = (string)services[host]!["environment"]!["ConnectionStrings__Portaqor"]!;
        Assert.Contains("Username=portaqor_service;Password=invented-service;", connection, StringComparison.Ordinal);
        Assert.DoesNotContain("invented-owner", services[host]!.ToJsonString(), StringComparison.Ordinal);
        Assert.Equal("invented-service", (string)services["postgres"]!["environment"]!["PORTAQOR_SERVICE_PASSWORD"]!);
    }

    // Docker Desktop on macOS can refuse to execute a bind-mounted init script. PostgreSQL reads SQL files directly.
    [Theory]
    [InlineData("compose.yml")]
    [InlineData("compose.single-host.yml")]
    public void The_service_role_is_created_without_executing_a_file_from_the_host(string file)
    {
        var services = Services(file, ("POSTGRES_PASSWORD", "invented-owner"), ("PORTAQOR_SERVICE_PASSWORD", "invented-service"));
        var files = services["postgres"]!["volumes"]!.AsArray();
        var script = Assert.Single(files, volume => (string?)volume!["target"] == "/docker-entrypoint-initdb.d/service-role.sql");
        Assert.True((bool)script!["read_only"]!);
        Assert.True(File.Exists((string)script["source"]!));
    }

    [Fact]
    public void One_host_has_room_for_both_pools_and_the_listener_beside_reserved_connections()
    {
        var services = Services("compose.single-host.yml", ("POSTGRES_PASSWORD", "a"), ("PORTAQOR_SERVICE_PASSWORD", "b"));
        var connection = new NpgsqlConnectionStringBuilder((string)services["host"]!["environment"]!["ConnectionStrings__Portaqor"]!);
        var command = services["postgres"]!["command"]!.AsArray().Select(value => (string)value!);
        var configured = Assert.Single(command, option => option.StartsWith("max_connections=", StringComparison.Ordinal));
        var maximum = int.Parse(configured.Split('=')[1], System.Globalization.CultureInfo.InvariantCulture);
        // PostgresDatabase caps its file pool at 20. The listener has a dedicated connection. PostgreSQL reserves three for superusers.
        Assert.True(maximum >= connection.MaxPoolSize + Math.Min(20, connection.MaxPoolSize) + 1 + 3);
    }

    [Fact]
    public void The_proxy_resolves_the_host_again_when_compose_replaces_it()
    {
        var services = Services("compose.single-host.yml", ("POSTGRES_PASSWORD", "a"), ("PORTAQOR_SERVICE_PASSWORD", "b"));
        Assert.True((bool?)services["proxy"]!["depends_on"]!["host"]!["restart"]);
    }

    [Fact]
    public void One_host_does_not_start_without_a_password_for_the_service()
    {
        var (code, output) = Run("docker", Deploy, [("POSTGRES_PASSWORD", "invented-owner"), ("PORTAQOR_SERVICE_PASSWORD", "")],
            "compose", "-f", "compose.single-host.yml", "config", "--quiet");

        Assert.NotEqual(0, code);
        Assert.Contains("PORTAQOR_SERVICE_PASSWORD", output, StringComparison.Ordinal);
    }

    /// <summary>The proxy faces the network. The folder of certificates holds the keys that sign in to Dataverse.</summary>
    [Fact]
    public void The_proxy_of_one_host_sees_only_the_certificate_of_its_address()
    {
        var services = Services("compose.single-host.yml", ("POSTGRES_PASSWORD", "a"), ("PORTAQOR_SERVICE_PASSWORD", "b"), ("PORTAQOR_CERTIFICATES", _folder));

        var mounted = services["proxy"]!["volumes"]!.AsArray().Select(volume => (Source: (string)volume!["source"]!, Target: (string)volume["target"]!)).ToList();
        var certificates = Assert.Single(mounted, volume => volume.Target == "/certificates");
        Assert.Equal(Path.Combine(_folder, "tls"), Path.GetFullPath(certificates.Source));
        Assert.DoesNotContain(mounted, volume => Path.GetFullPath(volume.Source) == Path.GetFullPath(_folder));
    }

    /// <summary>
    /// Docker passes an IPv6 connection to a network without IPv6 on as if it came from one address for all of them, and then one IPv6 client
    /// uses up the limits of all. So IPv4 alone by default, and with the second file a network and a proxy that have IPv6.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void The_proxy_of_one_host_listens_on_ipv6_only_with_ipv6_to_the_proxy(bool isIpv6)
    {
        string[] files = isIpv6 ? ["compose.single-host.yml", "compose.single-host.ipv6.yml"] : ["compose.single-host.yml"];
        var all = Config(files, ("POSTGRES_PASSWORD", "a"), ("PORTAQOR_SERVICE_PASSWORD", "b"), ("PORTAQOR_BIND_ADDRESS", ""), ("PORTAQOR_BIND_PORT", ""));
        var proxy = all["services"]!["proxy"]!;

        var addresses = proxy["ports"]!.AsArray().Select(port => (string?)port!["host_ip"]).Order(StringComparer.Ordinal);
        Assert.Equal(isIpv6 ? ["0.0.0.0", "::"] : ["0.0.0.0"], addresses);
        Assert.Equal(isIpv6, (bool?)all["networks"]!["default"]!["enable_ipv6"] is true);
        Assert.Equal(isIpv6 ? "listen [::]:443 ssl;" : "", (string?)proxy["environment"]!["PROXY_LISTEN_IPV6"]);
        // Every fixed address of the proxy lies in a subnet of the network. Compose replaces the list of subnets, it does not add to it.
        var subnets = all["networks"]!["default"]!["ipam"]!["config"]!.AsArray().Select(config => IPNetwork.Parse((string)config!["subnet"]!)).ToList();
        foreach (var key in isIpv6 ? (string[])["ipv4_address", "ipv6_address"] : ["ipv4_address"])
            Assert.Contains(subnets, subnet => subnet.Contains(IPAddress.Parse((string)proxy["networks"]!["default"]![key]!)));
        if (!isIpv6) return;
        // The host believes the proxy at its IPv6 address as well.
        var address = (string?)proxy["networks"]!["default"]!["ipv6_address"];
        Assert.NotNull(address);
        foreach (var service in (string[])["upgrade", "host"])
            Assert.Equal(address, (string?)all["services"]![service]!["environment"]!["Portaqor__Proxy__KnownProxies__1"]);
    }

    /// <summary>A port without a host address is published on IPv6 as well, which no file here has a network for.</summary>
    [Theory]
    [InlineData("compose.yml")]
    [InlineData("compose.dev.yml")]
    [InlineData("compose.single-host.yml")]
    [InlineData("compose.single-host.yml", "compose.single-host.mirage.yml")]
    public void Every_published_port_names_its_host_address(params string[] files)
    {
        var services = Config(files, ("POSTGRES_PASSWORD", "a"), ("PORTAQOR_SERVICE_PASSWORD", "b"))["services"]!.AsObject();

        var ports = services.SelectMany(service => service.Value!["ports"]?.AsArray().ToList() ?? []);
        Assert.All(ports, port => Assert.False(string.IsNullOrEmpty((string?)port!["host_ip"]), port!.ToJsonString()));
    }

    /// <summary>A developer may keep real secrets in files that Git ignores. The image build copies the source tree, so Docker must not get them.</summary>
    [Fact]
    public void The_image_build_gets_no_file_with_secrets()
    {
        string[] secrets =
        [
            "samples/Sample.Host/appsettings.local.json", "samples/Sample.Host/appsettings.Staging.local.json", "samples/Sample.Host/appsettings.Production.json",
            "samples/Sample.Host/.env", "samples/Sample.Host/.env.production", "samples/Sample.Host/keys/pages.pem", "samples/Sample.Host/certificates/tls.crt",
            "samples/Sample.Host/tls.pem", "src/Portaqor/signing.pfx", "src/Portaqor/signing.p12", "src/Portaqor/private.key",
            "src/client/.npmrc", "src/client/request.har", "src/Portaqor/build.binlog", "samples/Sample.Host/startup.log",
            "src/client/.playwright-mcp/session.json", "samples/Sample.Host/.portaqor/settings.json",
        ];
        string[] source = ["samples/Sample.Host/appsettings.json", "samples/Sample.Host/Program.cs", "src/Portaqor/Portaqor.csproj", "docs/images/mark.svg"];
        var context = Path.Combine(_folder, "context");
        foreach (var file in secrets.Concat(source).Append("docs/images/other.svg").Append("docs/index.md"))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(context, file))!);
            File.WriteAllText(Path.Combine(context, file), "invented");
        }

        // Docker takes the ignore file that has the name of the Dockerfile. This one copies the whole context out again.
        var probe = Path.Combine(_folder, "Probe");
        File.WriteAllText(probe, "FROM scratch\nCOPY . /\n");
        File.Copy(Repository.PathOf("deploy", "Dockerfile.dockerignore"), probe + ".dockerignore");
        var sent = Path.Combine(_folder, "sent");
        var (code, output) = Run("docker", context, [], "build", "-f", probe, "--output", $"type=local,dest={sent}", ".");
        Assert.True(code == 0, output);

        var arrived = Directory.GetFiles(sent, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 })
            .Select(file => Path.GetRelativePath(sent, file).Replace('\\', '/')).Order(StringComparer.Ordinal);
        Assert.Equal(source.Order(StringComparer.Ordinal), arrived);
    }

    private static string Deploy => Repository.PathOf("deploy");

    private static JsonObject Services(string file, params (string, string)[] environment) => Config([file], environment)["services"]!.AsObject();

    private static JsonNode Config(string[] files, params (string, string)[] environment)
    {
        var (code, output) = Run("docker", Deploy, environment, ["compose", .. files.SelectMany(file => (string[])["-f", file]), "config", "--format", "json", "--no-env-resolution"]);
        Assert.True(code == 0, output);
        return JsonNode.Parse(output[output.IndexOf('{', StringComparison.Ordinal)..])!;
    }

    private static (int Code, string Output) Run(string program, string folder, (string Name, string Value)[] environment, params string[] arguments)
    {
        var start = new ProcessStartInfo(program, arguments) { WorkingDirectory = folder, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var (name, value) in environment) start.Environment[name] = value;
        using var process = Process.Start(start)!;
        var errors = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        Assert.True(process.WaitForExit(TimeSpan.FromMinutes(3)), $"{program} did not end.");
        // Warnings of Docker go to the other stream and would break the JSON.
        return (process.ExitCode, process.ExitCode == 0 ? output : output + errors.Result);
    }
}
