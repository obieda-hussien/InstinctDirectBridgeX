namespace Bridge.Mcp.Browser;

/// <summary>Lets the tool layer hold the channel without depending on the class that owns its lifetime.</summary>
public sealed class BrowserChannelAdapter : Bridge.Mcp.Tools.IBrowserChannel
{
    private readonly BrowserCommandChannel _channel;

    public BrowserChannelAdapter(BrowserCommandChannel channel) => _channel = channel;

    public bool IsAttached => _channel.IsAttached;

    public Task<BrowserReply> SendAsync(string action, System.Text.Json.JsonElement? arguments,
        CancellationToken cancellationToken = default) => _channel.SendAsync(action, arguments, cancellationToken);
}
