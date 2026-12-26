using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Text;
using Xunit;

namespace Portaqor.TestKit.Tests;

/// <summary>The search itself must find what it looks for, or its silence means nothing.</summary>
public sealed class LeakTests
{
    private const string Mark = "marked-secret-7f3a9c";

    [Theory]
    [InlineData("plain")]
    [InlineData("url")]
    [InlineData("base64")]
    [InlineData("hex")]
    public void A_mark_is_found_in_every_form(string form)
    {
        var bytes = Encoding.UTF8.GetBytes(Mark);
        var written = form switch
        {
            "url" => Uri.EscapeDataString(Mark),
            "base64" => Convert.ToBase64String(bytes),
            "hex" => Convert.ToHexString(bytes),
            _ => Mark,
        };

        Assert.Equal([Mark], Leaks.In($"before {written} after", [Mark]));
        var failure = Assert.ThrowsAny<Exception>(() => Leaks.AssertNone("log", written, [Mark]));
        Assert.Contains("The log contains", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Tokens_are_found_without_being_named()
    {
        var token = string.Join('.', Convert.ToBase64String("{\"alg\":\"RS256\"}"u8), Convert.ToBase64String("{\"sub\":\"invented\"}"u8), "c2lnbmF0dXJl");

        Assert.Equal(["a token"], Leaks.In($"Authorization: Bearer {token}", []));
        Assert.Equal(["a token"], Leaks.In($"token fake.{Guid.Empty:N} was refused", []));
        Assert.Empty(Leaks.In("An ordinary line with eyJ and fake.name and a short mark ada.", ["ada"]));
    }

    [Fact]
    public void Spans_and_measurements_are_written_down_to_be_searched()
    {
        using var recorder = new TelemetryRecorder();
        using var source = new ActivitySource("Another");
        using var meter = new Meter("Portaqor.Test");
        var counter = meter.CreateCounter<long>("calls");

        using (var span = source.StartActivity("work"))
        {
            span!.SetTag("note", "in a tag");
            span.AddEvent(new ActivityEvent("happened", tags: new ActivityTagsCollection { ["detail"] = "in an event" }));
        }

        counter.Add(1, new KeyValuePair<string, object?>("label", "in a label"));

        var written = recorder.ToString();
        Assert.All(["note=in a tag", "detail=in an event", "label=in a label"], text => Assert.Contains(text, written, StringComparison.Ordinal));
    }
}
