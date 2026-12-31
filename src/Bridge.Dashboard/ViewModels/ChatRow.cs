namespace Bridge.Dashboard.ViewModels;

/// <summary>One message in the window: who, when, and what they said.</summary>
public sealed class ChatRow
{
    public ChatRow(Services.ChatMessageDto message, Func<string, Task> open)
    {
        Id = message.Id;
        Author = string.IsNullOrWhiteSpace(message.Author) ? "unknown" : message.Author;
        Text = message.Text ?? "";
        When = DateTimeOffset.TryParse(message.At, out var at) ? at.ToLocalTime().ToString("HH:mm") : "";
        Thread = message.Thread ?? Bridge.Core.Data.ChatStore.DefaultThread;
        Attachments = (message.Attachments ?? Array.Empty<Services.ChatAttachmentDto>())
            .Select(a => new ChatAttachmentRow(a, open)).ToList();
    }

    public string Id { get; }
    public string Author { get; }
    public string When { get; }
    public string Thread { get; }

    /// <summary>The files that came with this message, in the order they were attached.</summary>
    public IReadOnlyList<ChatAttachmentRow> Attachments { get; }

    public bool HasAttachments => Attachments.Count > 0;
    public string Text { get; }

    /// <summary>The owner's own words read differently from the agent's, so the window can tell them apart
    /// without a colour that means nothing to a person who has not been told what it means.</summary>
    public bool FromOwner => string.Equals(Author, "owner", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// One conversation in the window's list: what it is called, how much is in it, and when it last moved.
///
/// The name is the thread id, tidied for reading. A thread with no name is the main one, which is where anything
/// that did not choose a room ends up - so it is called "Main" rather than showing an empty line.
/// </summary>
public sealed class ChatThreadRow
{
    public ChatThreadRow(Services.ChatThreadDto thread)
    {
        Thread = string.IsNullOrWhiteSpace(thread.Thread) ? Bridge.Core.Data.ChatStore.DefaultThread : thread.Thread;
        Messages = thread.Messages;
        When = DateTimeOffset.TryParse(thread.At, out var at) ? at.ToLocalTime().ToString("MMM d, HH:mm") : "";
    }

    /// <summary>The main thread before anything has been posted into it: a room that exists and is empty.</summary>
    public ChatThreadRow(string thread)
    {
        Thread = thread;
        Messages = 0;
        When = "";
    }

    /// <summary>The id the bridge knows the thread by, which is what a post is addressed to.</summary>
    public string Thread { get; }

    /// <summary>The files that came with this message, in the order they were attached.</summary>
    public IReadOnlyList<ChatAttachmentRow> Attachments { get; }

    public bool HasAttachments => Attachments.Count > 0;

    /// <summary>The same name, with a capital letter, for a person to read.</summary>
    public string Name => Thread.Length == 0 ? "Main" : char.ToUpperInvariant(Thread[0]) + Thread[1..];

    public int Messages { get; }

    public string Summary => Messages == 0 ? "nothing yet" : Messages == 1 ? "1 message" : Messages + " messages";

    public string When { get; }
}

/// <summary>One file under a message: what it is called, how big it is, and a way to open it.</summary>
public sealed class ChatAttachmentRow
{
    public ChatAttachmentRow(Services.ChatAttachmentDto attachment, Func<string, Task> open)
    {
        Id = attachment.Id;
        Name = string.IsNullOrWhiteSpace(attachment.Name) ? "attachment" : attachment.Name;
        Size = attachment.Size < 1024 ? attachment.Size + " B"
            : attachment.Size < 1024 * 1024 ? (attachment.Size / 1024.0).ToString("0.#") + " KB"
            : (attachment.Size / (1024.0 * 1024)).ToString("0.#") + " MB";
        OpenCommand = new RelayCommand(() => _ = open(Id));
    }

    public string Id { get; }
    public string Name { get; }
    public string Size { get; }
    public string Label => Name + " (" + Size + ")";
    public RelayCommand OpenCommand { get; }
}
