using Bridge.Mcp.Omni;
using Xunit;

namespace Bridge.Tests;

/// <summary>
/// What counts as "something new is waiting". The sweep compares two sets, and the rule is small enough to
/// pin exactly - a notifier that rings twice for one request is as wrong as one that never rings.
/// </summary>
public class PushNotifierTests
{
    [Fact]
    public void A_request_that_was_not_there_before_is_new()
    {
        var seen = new HashSet<string>(new[] { "req-1" });
        Assert.Equal(new[] { "req-2" }, PushNotifier.NewIds(seen, new[] { "req-1", "req-2" }));
    }

    [Fact]
    public void A_request_already_seen_is_not_new_again()
    {
        var seen = new HashSet<string>(new[] { "req-1", "req-2" });
        Assert.Empty(PushNotifier.NewIds(seen, new[] { "req-1", "req-2" }));
    }

    [Fact]
    public void Nothing_waiting_means_nothing_to_say()
    {
        Assert.Empty(PushNotifier.NewIds(new HashSet<string>(), Array.Empty<string>()));
    }

    [Fact]
    public void An_answered_request_that_comes_back_counts_again()
    {
        // A request answered and re-asked gets a new id, so this is only about the set not remembering
        // something that left: when it is not in the current list it is dropped from memory.
        var seen = new HashSet<string>(new[] { "req-1" });
        var current = new[] { "req-2" };
        Assert.Equal(new[] { "req-2" }, PushNotifier.NewIds(seen, current));
    }
}
