using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;

namespace Bridge.Core.Data;

/// <summary>
/// One message on its way out: what the owner typed, and where it has got to.
///
/// The bridge is the record, so a message only exists once the bridge has taken it. Between the press and that moment
/// there is a gap, and a chat window that shows nothing in the gap is a window that swallowed what you typed. This is
/// the gap made visible: sending, or failed with the reason, and a retry that sends the same text again.
/// </summary>
public sealed class ChatSend : INotifyPropertyChanged
{
    public const string Sending = "sending";
    public const string Failed = "failed";
    public const string Sent = "sent";

    private readonly Action<ChatSend> _retry;

    internal ChatSend(string text, string thread, string? file, Action<ChatSend> retry)
    {
        Id = "local-" + Guid.NewGuid().ToString("n")[..8];
        Text = text;
        Thread = thread;
        File = file;
        _retry = retry;
        RetryCommand = new Command(() => _retry(this));
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Local only: the bridge gives the message its own id once it has it.</summary>
    public string Id { get; }

    public string Text { get; }

    public string Thread { get; }

    /// <summary>The file to send with it, or null. A retry sends the same file again.</summary>
    public string? File { get; }

    private string _state = Sending;
    public string State
    {
        get => _state;
        private set { if (_state == value) return; _state = value; Raise(); Raise(nameof(CanRetry)); Raise(nameof(StateLabel)); }
    }

    private string _detail = "";
    /// <summary>Why it did not go, in the words the bridge or the socket used. Empty while it is on its way.</summary>
    public string Detail
    {
        get => _detail;
        private set { if (_detail == value) return; _detail = value; Raise(); Raise(nameof(StateLabel)); }
    }

    public bool CanRetry => State == Failed;

    public string StateLabel => State switch
    {
        Failed => Detail.Length == 0 ? "not sent" : "not sent: " + Detail,
        Sent => "sent",
        _ => "sending"
    };

    public ICommand RetryCommand { get; }

    internal void MarkFailed(string detail)
    {
        Detail = detail;
        State = Failed;
    }

    internal void MarkSent() => State = Sent;

    /// <summary>Back to sending, for a retry: the same text, a second attempt, and the old reason cleared.</summary>
    internal void Reset()
    {
        Detail = "";
        State = Sending;
    }

    private void Raise([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    /// <summary>A command with no can-execute logic: a retry is always allowed while the row is on screen.</summary>
    private sealed class Command(Action run) : ICommand
    {
        public event EventHandler? CanExecuteChanged { add { } remove { } }
        public bool CanExecute(object? parameter) => true;
        public void Execute(object? parameter) => run();
    }
}

/// <summary>
/// The messages the window has taken but the bridge has not confirmed.
///
/// It is a list, not a queue: two messages typed quickly both appear, in the order they were typed, and each one
/// carries its own state. A row leaves the list when the bridge has the message - after that the conversation list is
/// the record, and keeping a copy here would be a second one that can disagree.
///
/// The sending itself is a delegate, so this class has no idea what an admin API is and can be tested without one.
/// </summary>
public sealed class ChatOutbox : ObservableCollection<ChatSend>
{
    private readonly Func<ChatSend, Task> _send;

    public ChatOutbox(Func<ChatSend, Task> send) => _send = send;

    /// <summary>Take the text and start sending it. The row is on screen before the first byte goes out.</summary>
    public ChatSend Enqueue(string text, string thread, string? file = null)
    {
        var item = new ChatSend(text, thread, file, retry: again => { again.Reset(); _ = _send(again); });
        Add(item);
        _ = _send(item);
        return item;
    }

    public void Settle(ChatSend item)
    {
        item.MarkSent();
        Remove(item);
    }

    public void Fail(ChatSend item, string detail) => item.MarkFailed(detail);
}
