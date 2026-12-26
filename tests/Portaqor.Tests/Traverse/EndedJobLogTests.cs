using Microsoft.Extensions.Logging;
using Portaqor.TestKit;
using Portaqor.Traverse;

namespace Portaqor.Tests.Traverse;

/// <summary>A job that ends between two attempts has no call whose scope would say these.</summary>
public sealed class EndedJobLogTests
{
    [Fact]
    public void The_line_names_environment_site_and_originator()
    {
        var contact = Guid.NewGuid();
        var line = new Line();

        new EndedJobLog(line).Write([new EndedJob(Guid.NewGuid(), "cancelled", "main", "customers", "import", new(OriginatorKind.Contact, contact), null, "ABCD-EFGH")]);

        Assert.All(["Environment main", "site customers", $"contact:{contact:D}"], part => Assert.Contains(part, line.Text, StringComparison.Ordinal));
    }

    private sealed class Line : ILogger<EndedJobLog>
    {
        public string Text { get; private set; } = "";

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => Text = formatter(state, exception);
    }
}
