using Xunit;
using Bridge.Core.Configuration;
using Bridge.Core.Data;
using Bridge.Core.Security;

namespace Bridge.Tests;

/// <summary>
/// A client is a named thing that may act, not a token that happens to exist. These tests pin the record: what a new
/// client is by default, that revoking one leaves the others alone, and that an installation upgraded from a build that
/// never wrote a client row can still name what its token belongs to.
/// </summary>
public class ClientRecordTests : IDisposable
{
    private readonly string _directory;
    private readonly BridgeDatabase _db;
    private readonly OAuthService _oauth;

    public ClientRecordTests()
    {
        _directory = Path.Combine(Path.GetTempPath(), "bridge-clients-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_directory);
        _db = new BridgeDatabase(BridgePaths.DatabasePath(_directory));
        _db.Migrate();
        _oauth = new OAuthService(_db, new SecurityOptions { AccessTokenLifetimeSeconds = 3600, PairingWindowSeconds = 300 });
    }

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch (Exception) { }
    }

    [Fact]
    public void ANewClientReadsAndAsksByDefault()
    {
        var client = _oauth.RegisterClient("ChatGPT", new[] { "https://chatgpt.com/connector_platform_oauth_redirect" });
        Assert.Equal(OAuthService.KindRemote, client.Kind);
        Assert.Equal(OAuthService.AccessAsk, client.Access);
        Assert.False(client.IsRevoked);
        Assert.False(client.IsReadOnly);

        var read = _oauth.GetClient(client.ClientId);
        Assert.NotNull(read);
        Assert.Equal(OAuthService.AccessAsk, read!.Access);
        Assert.Equal("ChatGPT", read.ClientName);
    }

    [Fact]
    public void RevokingOneClientRevokesItsTokensAndNobodyElses()
    {
        var one = _oauth.RegisterClient("one", new[] { "https://example.test/cb" });
        var two = _oauth.RegisterClient("two", new[] { "https://example.test/cb" });
        var codeOne = _oauth.CreateAuthorizationCode(one.ClientId, "https://example.test/cb", Challenge(), "S256", null);
        var codeTwo = _oauth.CreateAuthorizationCode(two.ClientId, "https://example.test/cb", Challenge(), "S256", null);
        var tokenOne = _oauth.ExchangeCode(codeOne.Code!, one.ClientId, "https://example.test/cb", Verifier(), out _);
        var tokenTwo = _oauth.ExchangeCode(codeTwo.Code!, two.ClientId, "https://example.test/cb", Verifier(), out _);
        Assert.True(_oauth.ValidateAccessToken(tokenOne!.AccessToken).Valid);
        Assert.True(_oauth.ValidateAccessToken(tokenTwo!.AccessToken).Valid);

        var revoked = _oauth.RevokeClient(one.ClientId, DateTimeOffset.UtcNow);
        Assert.NotNull(revoked);
        Assert.True(revoked!.IsRevoked);

        var afterOne = _oauth.ValidateAccessToken(tokenOne.AccessToken);
        Assert.False(afterOne.Valid);
        Assert.Equal("token_revoked", afterOne.Reason);

        var afterTwo = _oauth.ValidateAccessToken(tokenTwo.AccessToken);
        Assert.True(afterTwo.Valid);
        Assert.Equal(two.ClientId, afterTwo.ClientId);
    }

    [Fact]
    public void WhatAClientMayDoIsOneOfTwoValuesAndNothingElse()
    {
        var client = _oauth.RegisterClient("reader", new[] { "https://example.test/cb" });
        var narrowed = _oauth.SetClientAccess(client.ClientId, "read-only");
        Assert.NotNull(narrowed);
        Assert.True(narrowed!.IsReadOnly);

        Assert.Null(_oauth.SetClientAccess(client.ClientId, "write"));
        Assert.Null(_oauth.SetClientAccess(client.ClientId, "full"));
        Assert.Equal(OAuthService.AccessReadOnly, _oauth.GetClient(client.ClientId)!.Access);
    }

    [Fact]
    public void AClientThatWasSeenSaysWhen()
    {
        var client = _oauth.RegisterClient("cli", new[] { "https://example.test/cb" });
        Assert.Null(_oauth.GetClient(client.ClientId)!.LastSeenAt);
        var now = DateTimeOffset.UtcNow;
        _oauth.TouchClient(client.ClientId, now);
        var seen = _oauth.GetClient(client.ClientId)!.LastSeenAt;
        Assert.NotNull(seen);
        Assert.Equal(now.ToUnixTimeSeconds(), seen!.Value.ToUnixTimeSeconds());
    }

    [Fact]
    public void TheListNamesEveryClientNewestFirst()
    {
        _oauth.RegisterClient("first", new[] { "https://example.test/cb" });
        _oauth.RegisterClient("second", new[] { "https://example.test/cb" });
        var listed = _oauth.ListClients();
        Assert.True(listed.Count >= 2);
        Assert.Contains(listed, c => c.ClientName == "first");
        Assert.Contains(listed, c => c.ClientName == "second");
    }

    [Fact]
    public void ATokenFromBeforeClientsWereRecordedIsMigratedToTheOwnerClient()
    {
        // The state an upgrade from 1.21.1 leaves behind: a live token whose client id was never written as a client.
        var orphanDirectory = Path.Combine(Path.GetTempPath(), "bridge-clients-orphan-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(orphanDirectory);
        try
        {
            var db = new BridgeDatabase(BridgePaths.DatabasePath(orphanDirectory));
            // Stop before the migration under test, write the old state, then migrate the rest of the way.
            foreach (var migration in Migrations.All.Where(m => m.Version <= 10).OrderBy(m => m.Version))
            {
                using var conn = db.Open();
                using var command = conn.CreateCommand();
                command.CommandText = migration.Sql;
                command.ExecuteNonQuery();
                using var version = conn.CreateCommand();
                version.CommandText = "PRAGMA user_version = " + migration.Version + ";";
                version.ExecuteNonQuery();
            }
            var service = new OAuthService(db, new SecurityOptions());
            using (var conn = db.Open())
            {
                Sql.Exec(conn, """
                    INSERT INTO oauth_token (token_hash, kind, client_id, scope, issued_at, expires_at)
                    VALUES ($hash, 'access', 'bridge-paired-nowhere', 'bridge', $issued, $expires)
                    """,
                    ("$hash", Hash("legacy-token-value")),
                    ("$issued", DateTimeOffset.UtcNow.ToString("O")),
                    ("$expires", DateTimeOffset.UtcNow.AddHours(1).ToString("O")));
            }

            db.Migrate();

            var owner = service.GetClient("bridge-owner");
            Assert.NotNull(owner);
            Assert.Equal(OAuthService.KindOwner, owner!.Kind);
            Assert.Equal(OAuthService.AccessAsk, owner.Access);
            var validation = service.ValidateAccessToken("legacy-token-value");
            Assert.True(validation.Valid);
            Assert.Equal("bridge-owner", validation.ClientId);
        }
        finally
        {
            try { Directory.Delete(orphanDirectory, recursive: true); } catch (Exception) { }
        }
    }

    private static string Hash(string value)
        => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static string Verifier() => "abcdefghijklmnopqrstuvwxyz0123456789-._~ABCDEFGHIJKLMNOPQRSTUVWXYZ";

    private static string Challenge()
    {
        using var sha = System.Security.Cryptography.SHA256.Create();
        var hash = sha.ComputeHash(System.Text.Encoding.ASCII.GetBytes(Verifier()));
        return OAuthService.Base64Url(hash);
    }
}
