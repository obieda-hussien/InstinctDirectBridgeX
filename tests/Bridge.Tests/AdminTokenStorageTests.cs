using Bridge.Mcp;
using Bridge.Core.Security;
using Xunit;

namespace Bridge.Tests;

/// <summary>
/// The admin token is a full credential for the local API. It used to sit in a plain hex file that anything
/// running as this user could read and use. These tests pin what replaced it, and - more important - that the
/// replacement does not look like a logout to a dashboard that already holds the old value.
/// </summary>
public class AdminTokenStorageTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "admintoken-" + Guid.NewGuid().ToString("N"));

    public AdminTokenStorageTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch { /* nothing else uses it */ }
    }

    private string TokenPath => Path.Combine(_directory, "dashboard.token");

    [Fact]
    public void On_windows_the_token_is_not_readable_in_the_file()
    {
        var token = BridgeHost.EnsureAdminToken(_directory);
        Assert.Equal(64, token.Length);
        if (!OperatingSystem.IsWindows())
        {
            // Pinned on purpose: off Windows this is still a 0600 file, because the local tooling reads it
            // with cat. The vault decision was about Windows, and this test says so rather than pretending.
            Assert.Equal(token, File.ReadAllText(TokenPath).Trim());
            return;
        }
        var bytes = File.ReadAllBytes(TokenPath);
        // Whatever is on disk, it is not the token: not as text, not as bytes.
        Assert.DoesNotContain(System.Text.Encoding.UTF8.GetString(bytes), token);
        Assert.DoesNotContain(token, Convert.ToHexString(bytes));
        Assert.Equal(token, SecretStore.Read(TokenPath));
    }

    [Fact]
    public void A_second_start_keeps_the_same_token()
    {
        var first = BridgeHost.EnsureAdminToken(_directory);
        var second = BridgeHost.EnsureAdminToken(_directory);
        Assert.Equal(first, second);
    }

    [Fact]
    public void A_plain_token_from_an_older_build_is_adopted_and_rewritten_protected()
    {
        var legacy = new string('a', 64);
        File.WriteAllText(TokenPath, legacy);

        var token = BridgeHost.EnsureAdminToken(_directory);

        // Adopted, not rotated: the dashboard that already holds this token keeps working.
        Assert.Equal(legacy, token);
        Assert.Equal(legacy, BridgeHost.EnsureAdminToken(_directory));
        if (!OperatingSystem.IsWindows()) return;
        // On Windows the file no longer holds it in the clear.
        Assert.DoesNotContain(legacy, File.ReadAllText(TokenPath));
        Assert.Equal(legacy, SecretStore.Read(TokenPath));
    }

    [Fact]
    public void A_file_that_is_not_a_token_is_replaced_instead_of_trusted()
    {
        File.WriteAllText(TokenPath, "not a token");
        var token = BridgeHost.EnsureAdminToken(_directory);
        Assert.Equal(64, token.Length);
        Assert.NotEqual("not a token", token);
        if (OperatingSystem.IsWindows()) Assert.Equal(token, SecretStore.Read(TokenPath));
    }

    [Fact]
    public void Only_hex_counts_as_a_token_from_an_older_build()
    {
        File.WriteAllText(TokenPath, new string('z', 64));
        Assert.Null(BridgeHost.ReadPlainToken(TokenPath));

        File.WriteAllText(TokenPath, new string('a', 64));
        Assert.Equal(new string('a', 64), BridgeHost.ReadPlainToken(TokenPath));

        File.WriteAllText(TokenPath, new string('a', 63));
        Assert.Null(BridgeHost.ReadPlainToken(TokenPath));
    }
}
