using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Portaqor.Definitions;
using Portaqor.Echo;
using Portaqor.Scry;

namespace Portaqor.Tests.Echo;

/// <summary>What the event of a job tells a page about its progress data.</summary>
public sealed class FrameTests
{
    [Theory]
    // As PostgreSQL writes it, with spaces and the members in its own order.
    [InlineData("""{"data": {"row": 1, "text": "a: b, c \" d\\"}, "step": null, "state": "running", "percent": 5, "dataOmitted": false}""", ""","data":{"row":1,"text":"a: b, c \" d\\"}""")]
    [InlineData("""{"data": {"data": null, "dataOmitted": true}, "state": "running", "percent": 5, "dataOmitted": false}""", ""","data":{"data":null,"dataOmitted":true}""")]
    [InlineData("""{"data": 0, "state": "running", "percent": 5, "dataOmitted": false}""", ""","data":0""")]
    [InlineData("""{"data": null, "state": "running", "percent": 5, "dataOmitted": null}""", "")]
    [InlineData("""{"data": null, "state": "running", "percent": 5, "dataOmitted": true}""", ""","dataOmitted":true""")]
    // Of an instance before this version.
    [InlineData("""{"state": "running", "percent": 5}""", "")]
    public void The_event_has_the_data_or_a_mark_or_neither(string payload, string expected) =>
        Assert.Equal($$"""{"id":"j1","state":"running","version":3,"percent":5{{expected}}}""", Written(payload));

    [Theory]
    [InlineData("a", 1024, true)]
    [InlineData("a", 1025, false)]
    // Bytes count, not letters, and none is written as an escape.
    [InlineData("é", 1024, true)]
    [InlineData("é", 1026, false)]
    [InlineData("\U0001F4C4", 1024, true)]
    [InlineData("\U0001F4C4", 1028, false)]
    public void Up_to_one_kilobyte_of_JSON_is_sent(string letter, int bytes, bool isSent)
    {
        // {"t":"…","n":[1,1]} without spaces, filled to the exact size.
        var rest = bytes - Encoding.UTF8.GetByteCount("""{"t":"","n":[1,1]}""");
        var size = Encoding.UTF8.GetByteCount(letter);
        var text = new string('a', rest % size) + string.Concat(Enumerable.Repeat(letter, rest / size));

        var written = Written($$$"""{"data": {"t": "{{{text}}}", "n": [1, 1]}, "state": "running", "dataOmitted": false}""");

        var data = $$"""{"t":"{{text}}","n":[1,1]}""";
        Assert.Equal(bytes, Encoding.UTF8.GetByteCount(data));
        Assert.EndsWith(isSent ? $"\"version\":3,\"data\":{data}}}" : "\"version\":3,\"dataOmitted\":true}", written, StringComparison.Ordinal);
    }

    [Fact]
    public void An_escape_at_the_progress_limit_omits_the_data_and_keeps_the_job_event()
    {
        var data = new string('a', 1022) + "\\\"";
        var payload = $$"""{"data": "{{data}}", "state": "running"}""";
        Assert.Equal("""{"id":"j1","state":"running","version":3,"dataOmitted":true}""", Written(payload));
    }

    [Fact]
    public void Data_as_deep_as_an_application_can_write_it_does_not_lose_the_event()
    {
        var depth = PortaqorJson.Plain.MaxDepth;
        var data = new string('[', depth) + new string(']', depth);

        Assert.EndsWith($"\"data\":{data}}}", Written($$"""{"data": {{data}}, "state": "running"}"""), StringComparison.Ordinal);
    }

    private static string Written(string payload)
    {
        var stored = new StoredEvent(default, "main/customers/job/j1", EventKinds.Job, "j1", 3, Encoding.UTF8.GetBytes(payload));
        var frame = Frame.Of(stored, "m", NullLogger.Instance, new Redactor(TestModel.Create().Require().Settings));
        Assert.NotNull(frame);
        var text = Encoding.UTF8.GetString(frame.Data);
        using var _ = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 100 });
        return text;
    }
}
