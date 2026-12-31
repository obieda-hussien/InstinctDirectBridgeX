using Bridge.Core.Data;
using Xunit;

namespace Bridge.Tests;

/// <summary>
/// The gap between pressing Send and the bridge having the message. What has to hold is that the text is never lost,
/// that a failure is visible rather than a sentence in a status line, and that a retry is the same text going out
/// again - not a second copy of something that already landed.
/// </summary>
public sealed class ChatOutboxTests
{
    private sealed class Sender
    {
        public readonly List<string> Sent = new();
        public TaskCompletionSource? Hold;
        public Exception? Throw;

        public Task Send(ChatSend item)
        {
            Sent.Add(item.Text);
            if (Throw is not null) return Task.FromException(Throw);
            return Hold?.Task ?? Task.CompletedTask;
        }
    }

    [Fact]
    public void A_message_is_on_screen_before_the_bridge_has_it()
    {
        var sender = new Sender { Hold = new TaskCompletionSource() };
        var outbox = new ChatOutbox(sender.Send);

        var item = outbox.Enqueue("check the deploy", "main");

        Assert.Single(outbox);
        Assert.Equal("check the deploy", item.Text);
        Assert.Equal(ChatSend.Sending, item.State);
        Assert.Equal("sending", item.StateLabel);
        Assert.False(item.CanRetry);
        Assert.Equal(new[] { "check the deploy" }, sender.Sent);
    }

    [Fact]
    public void A_message_the_bridge_took_leaves_the_outbox()
    {
        var sender = new Sender();
        var outbox = new ChatOutbox(sender.Send);

        var item = outbox.Enqueue("hello", "main");
        outbox.Settle(item);

        Assert.Empty(outbox);
        Assert.Equal(ChatSend.Sent, item.State);
    }

    [Fact]
    public void A_message_that_failed_stays_with_its_reason_and_can_be_retried()
    {
        var sender = new Sender { Throw = new InvalidOperationException("the bridge is not answering") };
        var outbox = new ChatOutbox(sender.Send);

        var item = outbox.Enqueue("are you there", "main");
        outbox.Fail(item, sender.Throw.Message);

        Assert.Single(outbox);
        Assert.Equal(ChatSend.Failed, item.State);
        Assert.True(item.CanRetry);
        Assert.Contains("not answering", item.StateLabel);

        // The retry is the same text again, back to sending, with the old reason gone.
        sender.Throw = null;
        item.RetryCommand.Execute(null);

        Assert.Equal(ChatSend.Sending, item.State);
        Assert.Equal("", item.Detail);
        Assert.Equal(new[] { "are you there", "are you there" }, sender.Sent);
    }

    [Fact]
    public void Two_messages_typed_quickly_stay_in_the_order_they_were_typed()
    {
        var sender = new Sender { Hold = new TaskCompletionSource() };
        var outbox = new ChatOutbox(sender.Send);

        outbox.Enqueue("first", "main");
        outbox.Enqueue("second", "deploys");

        Assert.Equal(new[] { "first", "second" }, outbox.Select(item => item.Text).ToArray());
        Assert.Equal(new[] { "first", "second" }, sender.Sent.ToArray());
        Assert.Equal("deploys", outbox[1].Thread);
    }
}
