using Portaqor.Echo;

namespace Portaqor.Tests.Echo;

public sealed class EventPositionTests
{
    private const string Mark = "0a1b2c3d";

    [Fact]
    public void Only_a_text_that_Portaqor_wrote_for_this_history_is_read()
    {
        foreach (var position in new[] { new EventPosition(0, 0), new EventPosition(8_000_000_123, 42), new EventPosition(ulong.MaxValue, long.MaxValue) })
        {
            Assert.True(EventPosition.TryRead(position.ToText(Mark), Mark, out var read));
            Assert.Equal(position, read);
        }

        string?[] wrong =
        [
            null, "", ".", "..", Mark, $"{Mark}.1", $"{Mark}.1.2.3", $"{Mark}.-1.2", $"{Mark}.1.-2", $"{Mark}.+1.2", $"{Mark}. 1.2", $"{Mark}.1.2 ", $"{Mark}.1,0.2", $"{Mark}.0x1.2",
            $"{Mark}.18446744073709551616.0", $"{Mark}.1.9223372036854775808", "0A1B2C3D.1.2", "ffffffff.1.2", $"{Mark}.{new string('0', 60)}1.2", $"{Mark}.١.2",
        ];
        Assert.All(wrong, text => Assert.False(EventPosition.TryRead(text, Mark, out _), text));
    }

    [Fact]
    public void The_transaction_counts_before_the_number()
    {
        EventPosition[] ordered = [new(1, 9), new(2, 1), new(2, 2), new(10, 0)];

        Assert.Equal(ordered, ordered.Reverse().Order());
        Assert.True(ordered[0] < ordered[1] && ordered[2] > ordered[1] && ordered[1] <= new EventPosition(2, 1) && ordered[1] >= new EventPosition(2, 1));
    }
}
