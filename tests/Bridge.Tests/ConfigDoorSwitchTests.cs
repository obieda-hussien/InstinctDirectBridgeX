using Bridge.Core.Configuration;
using Xunit;

namespace Bridge.Tests;

/// <summary>
/// A switch nobody can reach from the outside is not a switch. The owner's "one line in the config" has to mean
/// the file he already has, and an environment variable for a machine that has no file, and it has to be off
/// when neither says anything.
/// </summary>
public class ConfigDoorSwitchTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "doorswitch-" + Guid.NewGuid().ToString("N"));

    public ConfigDoorSwitchTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch { /* nothing else uses it */ }
    }

    [Fact]
    public void The_door_is_shut_when_the_config_says_nothing()
    {
        Assert.False(BridgeConfigLoader.Load(_directory).Security.PublishOpenAiDoor);
    }

    [Fact]
    public void The_config_file_opens_it_with_one_line()
    {
        File.WriteAllText(Path.Combine(_directory, "bridge.config.json"),
            "{ \"Security\": { \"PublishOpenAiDoor\": true } }");

        Assert.True(BridgeConfigLoader.Load(_directory).Security.PublishOpenAiDoor);
    }

    [Fact]
    public void The_environment_opens_it_too()
    {
        Assert.True(BridgeConfigLoader.Load(_directory,
            new Dictionary<string, string?> { ["Security:PublishOpenAiDoor"] = "true" }).Security.PublishOpenAiDoor);
    }
}
