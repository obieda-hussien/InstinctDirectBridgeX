using Bridge.Mcp.Omni;
using Xunit;

namespace Bridge.Tests;

/// <summary>
/// Which store keeps the identity. Decision 1: DPAPI on Windows, the SDK's encrypted store elsewhere, never
/// both - and "ephemeral" is a real answer rather than a failure, because a lock with the key taped to it is
/// worse than saying the key is not being kept.
/// </summary>
public class IdentityStoreChoiceTests
{
    [Fact]
    public void Windows_uses_dpapi_and_ignores_a_passphrase()
    {
        Assert.Equal("dpapi", OmniIdentityVault.StoreKindFor(dpapiAvailable: true, passphrase: null));
        Assert.Equal("dpapi", OmniIdentityVault.StoreKindFor(dpapiAvailable: true, passphrase: "hunter2"));
    }

    [Fact]
    public void Without_dpapi_a_passphrase_gives_the_sdk_encrypted_store()
    {
        Assert.Equal("sdk-encrypted", OmniIdentityVault.StoreKindFor(dpapiAvailable: false, passphrase: "a real passphrase"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Without_dpapi_and_without_a_passphrase_the_key_is_not_kept(string? passphrase)
    {
        Assert.Equal("ephemeral", OmniIdentityVault.StoreKindFor(dpapiAvailable: false, passphrase: passphrase));
    }

    [Fact]
    public void The_store_in_use_is_always_one_of_the_three()
    {
        Assert.Contains(OmniIdentityVault.StoreKind, new[] { "dpapi", "sdk-encrypted", "ephemeral" });
    }
}
