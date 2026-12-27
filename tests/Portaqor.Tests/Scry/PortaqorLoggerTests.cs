using System.Collections.Concurrent;
using System.Reflection;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Portaqor.Calls;
using Portaqor.Scry;
using Portaqor.TestKit;

#pragma warning disable CA1848 // A call site that does nothing for speed or safety is what is tested.

namespace Portaqor.Tests.Scry;

/// <summary>What Portaqor's own loggers hand to the loggers of the host, whatever the call site passed in.</summary>
public sealed class PortaqorLoggerTests
{
    private const string Token = "Bearer abcdefghijkl0123456789";

    [Theory]
    [InlineData("Idempotency-Key")]
    [InlineData("Portaqor-Job-Key")]
    [InlineData("X-Portaqor-Key")]
    [InlineData("__Host-portaqor-staff")]
    public void Secrets_that_open_public_jobs_hooks_or_staff_pages_do_not_reach_log_providers(string credential)
    {
        var lines = new ConcurrentQueue<string>();
        var logger = new RedactedLogger(new Capture(lines), new Redactor(TestModel.Create().Require().Settings));
        using (logger.BeginScope(new Dictionary<string, object?> { [credential] = "private-scope" }))
            logger.LogWarning(new InvalidOperationException($"{credential}=private-value"), "Cannot access {Name}", "test");
        logger.LogWarning("Portaqor-Job-Key: {Value}", "private-template");

        Assert.Equal(3, lines.Count);
        Assert.All(lines, line => Assert.DoesNotContain("private-", line, StringComparison.Ordinal));
    }

    [Fact]
    public void Structured_fields_scopes_and_exception_messages_cannot_bypass_redaction()
    {
        var lines = new ConcurrentQueue<string>();
        var logger = new RedactedLogger(new Capture(lines), new Redactor(TestModel.Create().Require().Settings));
        using (logger.BeginScope("Calling with {ClientSecret}", "private-scope"))
        {
            logger.LogWarning("Cannot use {Password}", "private-password");
            logger.LogWarning("Authorization: Bearer {Value}", "private-token");
            var failure = new PostgresException("duplicate key (private-data)", "ERROR", "ERROR", "23505", tableName: "job");
            logger.LogWarning(failure, "Insert failed");
            logger.LogWarning(new AggregateException(failure), "Several inserts failed");
            logger.LogWarning("Insert failed with {Error}", failure);
            logger.Log(LogLevel.Warning, default, "", failure, (_, error) => error!.Message);
            logger.Log(LogLevel.Warning, default, new Dictionary<string, string> { ["Password"] = "private-text" }, null, (values, _) => values["Password"]);
            using (logger.BeginScope(new Dictionary<string, object?> { ["X-Api-Key"] = "private-key" })) { }
        }

        Assert.Equal(9, lines.Count);
        Assert.All(lines, line => Assert.DoesNotContain("private-", line, StringComparison.Ordinal));
        Assert.Contains(lines, line => line.Contains("23505 job", StringComparison.Ordinal));
    }

    [Fact]
    public async Task No_logger_of_portaqor_passes_a_secret_or_a_line_break_to_the_host()
    {
        var lines = new ConcurrentQueue<string>();
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(TestModel.Short());
        builder.Services.AddSingleton<ILoggerProvider>(new Capture(lines));
        builder.AddPortaqor(p =>
        {
            p.DataverseToken((_, _) => throw new InvalidOperationException());
            Portaqor.Admin.AdminExtensions.AddAdmin(p);
        });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Portaqor:Admin:PublicUrl"] = "https://staff.example.com", ["Portaqor:Admin:TenantId"] = "10000000-0000-0000-0000-000000000002",
            ["Portaqor:Admin:ClientId"] = "staff", ["Portaqor:Admin:ClientSecret"] = "not-a-real-secret",
            ["Portaqor:Admin:AdminRoleId"] = "10000000-0000-0000-0000-000000000003", ["Portaqor:Admin:ViewerRoleId"] = "10000000-0000-0000-0000-000000000004",
        });
        await using var app = builder.Build();

        var types = (from assembly in new[] { typeof(IRedactor).Assembly, typeof(Portaqor.Admin.AdminExtensions).Assembly }
                     from type in assembly.GetTypes()
                     from constructor in type.GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                     from parameter in constructor.GetParameters()
                     where parameter.ParameterType.IsGenericType && parameter.ParameterType.GetGenericTypeDefinition() == typeof(ILogger<>)
                     select parameter.ParameterType).Distinct().ToList();
        Assert.True(types.Count > 20, $"{types.Count} loggers");

        var loggers = types.Select(type => (Name: $"{type}", Logger: (ILogger)app.Services.GetRequiredService(type)))
            .Append(("handler", app.Services.GetRequiredService<CallFactory>().HandlerLogger));

        foreach (var (name, logger) in loggers)
        {
            lines.Clear();
            using (logger.BeginScope("Calling with {Auth}", Token))
                logger.LogWarning(new InvalidOperationException($"Cannot show {Token}\rforged"), "Sent {Value}", $"x\r{Token}");

            var all = string.Join('\u0001', lines);
            Assert.True(lines.Count >= 2 && !all.Contains("abcdefghijkl", StringComparison.Ordinal), $"{name}: {all}");
            Assert.All(lines, line => Assert.DoesNotContain("\rforged", line, StringComparison.Ordinal));
            Assert.All(lines, line => Assert.DoesNotContain("x\r", line, StringComparison.Ordinal));
        }
    }

    private sealed class Capture(ConcurrentQueue<string> lines) : ILoggerProvider, ILogger
    {
        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull
        {
            lines.Enqueue($"{state} {Values(state)}");
            return null;
        }

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            lines.Enqueue($"{formatter(state, exception)} {Values(state)} {exception?.Message} {exception}");

        public void Dispose() { }

        private static string Values<TState>(TState state) =>
            state is IEnumerable<KeyValuePair<string, object?>> named ? string.Join(' ', named.Select(value => $"{value.Value}")) : "";
    }
}
