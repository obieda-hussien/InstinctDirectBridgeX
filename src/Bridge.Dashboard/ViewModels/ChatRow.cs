namespace Bridge.Dashboard.ViewModels;

/// <summary>One message in the window: who, when, and what they said.</summary>
public sealed class ChatRow
{
    public ChatRow(Services.ChatMessageDto message)
    {
        Id = message.Id;
        Author = string.IsNullOrWhiteSpace(message.Author) ? "unknown" : message.Author;
        Text = message.Text ?? "";
        When = DateTimeOffset.TryParse(message.At, out var at) ? at.ToLocalTime().ToString("HH:mm") : "";
    }

    public string Id { get; }
    public string Author { get; }
    public string When { get; }
    public string Text { get; }

    /// <summary>The owner's own words read differently from the agent's, so the window can tell them apart
    /// without a colour that means nothing to a person who has not been told what it means.</summary>
    public bool FromOwner => string.Equals(Author, "owner", StringComparison.OrdinalIgnoreCase);
}
