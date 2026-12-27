using System.Text;
using Portaqor.Definitions;
using Portaqor.Echo;

namespace Portaqor.Tests.Echo;

public sealed class LiveAudienceTests
{
    [Fact]
    public void The_server_envelope_preserves_the_full_message_depth()
    {
        var depth = PortaqorJson.Plain.MaxDepth;
        var message = new string('[', depth) + "0" + new string(']', depth);
        var payload = AudienceMessage.Write(new LiveAudience(["A"]), Encoding.UTF8.GetBytes(message));
        var read = AudienceMessage.Read("main/customers/audience", payload);
        Assert.NotNull(read);
        Assert.Equal(message, read.Data.GetRawText());
    }

    [Fact]
    public void Recipients_are_required_valid_bounded_and_distinct()
    {
        Assert.Throws<ArgumentException>(() => new LiveAudience());
        Assert.Throws<ArgumentException>(() => new LiveAudience([" "]));
        Assert.Throws<ArgumentException>(() => new LiveAudience(["one\0two"]));
        Assert.Throws<ArgumentException>(() => new LiveAudience(contacts: [Guid.Empty]));
        Assert.Throws<ArgumentOutOfRangeException>(() => new LiveAudience([.. Enumerable.Repeat("A", 65)]));
        var id = Guid.CreateVersion7();
        Assert.Throws<ArgumentOutOfRangeException>(() => new LiveAudience(contacts: [.. Enumerable.Repeat(id, 257)]));
        var audience = new LiveAudience(["A", "B", "A", "a"], [id, id]);
        Assert.Equal(["A", "B", "a"], audience.Roles);
        Assert.Equal([id], audience.Contacts);
    }
}
