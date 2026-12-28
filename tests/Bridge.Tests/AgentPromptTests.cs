using Bridge.Core;
using Xunit;

namespace Bridge.Tests;

/// <summary>
/// The paste-ready prompt, asserted as text so it cannot drift away from the document it points at.
/// The dashboard button that copies it is WPF and cannot be driven here; what can be checked without a
/// desktop is that the words are the right words.
/// </summary>
public class AgentPromptTests
{
    [Fact]
    public void ThePromptCarriesTheOriginTheDocumentAndTheCode()
    {
        var prompt = AgentPrompt.Compose("https://bridge-example.ngrok-free.dev", "725dcf96098cd108ec");

        Assert.Contains("https://bridge-example.ngrok-free.dev/install.md", prompt);
        Assert.Contains("725dcf96098cd108ec", prompt);
        Assert.Contains("Instinct Direct Bridge X", prompt);
    }

    [Fact]
    public void ThePromptTellsTheAgentNotToPrintSecrets()
    {
        var prompt = AgentPrompt.Compose("https://example.test", "abc123");
        Assert.Contains("Do not print the code or any token", prompt);
    }

    [Fact]
    public void ATrailingSlashDoesNotProduceADoubleSlash()
    {
        var prompt = AgentPrompt.Compose("https://example.test/", "abc123");
        Assert.Contains("https://example.test/install.md", prompt);
        Assert.DoesNotContain("example.test//install.md", prompt);
    }

    [Fact]
    public void ThePromptSaysHowOftenToCheckTheQueueWhenThereIsNoPush()
    {
        // The owner's instruction, in the block he pastes: an agent without an always-on connection has to
        // be told to look, and told how often. Five minutes, and only when there is no push.
        var prompt = AgentPrompt.Compose("https://example.test", "abc123");
        Assert.Contains("commands.list every 5 minutes", prompt);
        Assert.Contains("no always-on connection", prompt);
        Assert.Contains("no polling is needed", prompt);
        Assert.DoesNotContain("2 minutes", prompt);
        Assert.DoesNotContain("two minutes", prompt);
    }

    [Fact]
    public void ThePromptAsksForProofRatherThanConfigurationAlone()
    {
        var prompt = AgentPrompt.Compose("https://example.test", "abc123");
        Assert.Contains("prove it by calling one tool", prompt);
    }
}
