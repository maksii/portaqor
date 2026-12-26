using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Portaqor.Configuration;
using Portaqor.Hosting;
using Portaqor.Sigil;
using Portaqor.TestKit;

namespace Portaqor.Tests.Sigil;

/// <summary>The module Sigil for two sites, <c>customers</c> and <c>partners</c>, with key files in a folder of its own.</summary>
internal sealed class PinnedKeys : IDisposable
{
    private static readonly string[] AllSites = ["customers", "partners", "shop"];

    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("pq-keys-");
    private readonly Dictionary<string, string?> _settings = TestModel.Named();

    public PinnedKeys(FakePortal? customers = null, FakePortal? partners = null)
    {
        Time.SetUtcNow(DateTimeOffset.UtcNow);
        if (customers is not null) Use("customers", customers);
        if (partners is not null) Use("partners", partners);
        foreach (var site in AllSites)
        {
            if (!_settings.ContainsKey($"Portaqor:Sites:{site}:PublicKeys:0:File")) Pin(site, 0, PublicPem.Value, "2100-01-01");
        }
    }

    public FakeTimeProvider Time { get; } = new();

    public PortaqorSettings Settings { get; private set; } = null!;

    public SiteRegistry Sites { get; private set; } = null!;

    public PortalKeys Keys { get; private set; } = null!;

    public Notices Notices { get; } = new(NullLogger<Notices>.Instance);

    public SiteRuntime Customers => Sites.Find("customers")!;

    public SiteRuntime Partners => Sites.Find("partners")!;

    /// <summary>For sites that a test does not look at.</summary>
    private static Lazy<string> PublicPem { get; } = new(() =>
    {
        using var key = new PortalKey();
        return key.PublicPem;
    });

    public PinnedKeys Pin(string site, int index, string content, string? expiresOn = null)
    {
        var file = $"{site}-{index}.pem";
        File.WriteAllText(Path.Combine(_folder.FullName, file), content);
        var path = $"Portaqor:Sites:{site}:PublicKeys:{index}";
        _settings.Remove(path);
        _settings[$"{path}:File"] = file;
        if (expiresOn is null) _settings.Remove($"{path}:ExpiresOn");
        else _settings[$"{path}:ExpiresOn"] = expiresOn;
        return this;
    }

    public PinnedKeys Set(string key, string? value)
    {
        _settings[key] = value;
        return this;
    }

    /// <summary>As at the start of the service. Returns what the check reports as an error.</summary>
    public async Task<IReadOnlyList<string>> LoadAsync()
    {
        var model = TestModel.Create(settings: new(_settings)).Require();
        (Settings, Sites) = (model.Settings, model.Sites);
        Keys = new PortalKeys(Sites, new Folder(_folder.FullName), Time);
        var report = new StartupReport();
        await new PortalKeyCheck(Keys, Sites, Notices).CheckAsync(report, TestContext.Current.CancellationToken);
        return report.Errors;
    }

    public async Task<IPortalTokenVerifier> VerifierAsync()
    {
        Assert.Empty(await LoadAsync());
        return new PortalTokenVerifier(Keys, Time);
    }

    public void Dispose() => _folder.Delete(recursive: true);

    private void Use(string site, FakePortal portal)
    {
        portal.Time = Time;
        Pin(site, 0, portal.Key.PublicPem, "2100-01-01");
        _settings[$"Portaqor:Sites:{site}:Issuer"] = portal.Issuer;
        _settings[$"Portaqor:Sites:{site}:ClientId"] = portal.ClientId;
    }

    private sealed class Folder(string path) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Production";

        public string ApplicationName { get; set; } = "Tests";

        public string ContentRootPath { get; set; } = path;

        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
