using System.Net;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Portaqor.Calls;
using Portaqor.Hosting;
using Portaqor.Rift;
using Portaqor.Scry;

namespace Portaqor.Tests.Rift;

/// <summary>One registered service, <c>erp</c>, with everything that its clients need, without a host or a database.</summary>
internal sealed class OutboundHost : IDisposable
{
    public const string Key = "Portaqor:Services:erp:";

    private readonly IConfigurationRoot _configuration;
    private readonly PortaqorModel _model;
    private readonly CallFactory _calls;
    private readonly ServiceProvider _services;

    public OutboundHost(
        Uri url, ServiceSignIn? signIn = null, TimeProvider? time = null, Func<string, CancellationToken, Task<IPAddress[]>>? resolve = null,
        Action<IServiceCollection>? add = null, Action<PortaqorBuilder>? register = null, params (string Key, string? Value)[] settings)
    {
        Time = time ?? TimeProvider.System;
        var all = TestModel.Short();
        all[Key + "Url"] = url.AbsoluteUri;
        all[Key + "AllowedNetworks:0"] = "127.0.0.0/8";
        foreach (var (key, value) in settings) all[Key + key] = value;
        _configuration = new ConfigurationBuilder().AddInMemoryCollection(all.Where(entry => entry.Value is not null)).Build();
        var builder = new PortaqorBuilder(new ServiceCollection());
        builder.DataverseToken((_, _) => Task.FromResult(new DataverseToken("token", DateTimeOffset.MaxValue))).Service("erp", signIn ?? ServiceSignIn.None());
        register?.Invoke(builder);
        _model = new PortaqorModel(_configuration, builder, new ServiceCollection().BuildServiceProvider()).Require();
        Factory = new OutboundFactory(
            _model.Registrations, resolve is null ? new OutboundTransport() : new OutboundTransport(resolve), new ClientCertificates(new TestEnvironment(), Notices, Time), _configuration, null!,
            new PlainRedactor(), Time, Log.For<OutboundFactory>());
        _calls = new CallFactory(null!, null!, Factory, null!, null!, null!, null!, Time, NullLoggerFactory.Instance);
        var services = new ServiceCollection();
        add?.Invoke(services);
        _services = services.BuildServiceProvider();
    }

    public TimeProvider Time { get; }

    public Notices Notices { get; } = new(NullLogger<Notices>.Instance);

    public LogList Log { get; } = new();

    public OutboundFactory Factory { get; }

    public Configuration.SiteRuntime Site => _model.Sites.Sites[0];

    public CallState Call(bool readOnly = false) => _calls.Create(new CallStart
    {
        Kind = CallKind.Operation, Name = "operation test", Site = Site, Originator = new Originator(OriginatorKind.Contact, Guid.NewGuid()), Reference = "r-1", Services = _services,
        ReadOnly = readOnly,
    });

    /// <summary>Changes a setting while the service runs, as a changed file does.</summary>
    /// <remarks><c>path</c>: The whole one.</remarks>
    public void Change(string path, string value)
    {
        _configuration[path] = value;
        _configuration.Reload();
    }

    public HttpClient Client(CallState? call = null) => Factory.CreateClient(call ?? Call(), "erp");

    public void Dispose()
    {
        Factory.Dispose();
        _services.Dispose();
    }
}

internal sealed class PlainRedactor : IRedactor
{
    public string Redact(string text) => text;

    public string Describe(Exception exception) => exception.Message;
}

/// <summary>The content root is the folder of the tests.</summary>
internal sealed class TestEnvironment : IHostEnvironment
{
    public string ApplicationName { get; set; } = "test";

    public string EnvironmentName { get; set; } = "Production";

    public string ContentRootPath { get; set; } = AppContext.BaseDirectory;

    public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
}

/// <summary>Everything that was logged, as text.</summary>
internal sealed class LogList
{
    private readonly List<string> _lines = [];

    public IReadOnlyList<string> Lines
    {
        get
        {
            lock (_lines) return [.. _lines];
        }
    }

    public ILogger<T> For<T>() => new Writer<T>(this);

    private sealed class Writer<T>(LogList list) : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (list._lines) list._lines.Add($"{logLevel}: {formatter(state, exception)} {exception}".TrimEnd());
        }
    }
}
