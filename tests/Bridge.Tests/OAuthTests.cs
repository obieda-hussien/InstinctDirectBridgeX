using System.Security.Cryptography;
using System.Text;
using Bridge.Core.Configuration;
using Bridge.Core.Data;
using Bridge.Core.Security;
using Xunit;

namespace Bridge.Tests;

public sealed class OAuthTests : IDisposable
{
    private readonly string _directory;
    private readonly BridgeDatabase _db;
    private readonly OAuthService _oauth;

    public OAuthTests()
    {
        _directory = Path.Combine(Path.GetTempPath(), "bridge-oauth-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_directory);
        _db = new BridgeDatabase(BridgePaths.DatabasePath(_directory));
        _db.Migrate();
        _oauth = new OAuthService(_db, new SecurityOptions { AccessTokenLifetimeSeconds = 3600, PairingWindowSeconds = 300 });
    }

    private static string NewVerifier() => OAuthService.Base64Url(RandomNumberGenerator.GetBytes(48));

    private static string Challenge(string verifier)
        => OAuthService.Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));

    private OAuthClient Register() => _oauth.RegisterClient("test client", new[] { "http://127.0.0.1:9999/callback" });

    [Fact]
    public void ClientRegistrationRejectsNonLoopbackHttpRedirect()
    {
        Assert.Throws<InvalidOperationException>(() => _oauth.RegisterClient("bad", new[] { "http://example.com/cb" }));
    }

    [Fact]
    public void ClientRegistrationAcceptsLoopbackHttpAndHttps()
    {
        var client = _oauth.RegisterClient("mixed", new[] { "http://127.0.0.1:8080/cb", "https://example.com/cb" });
        Assert.Equal(2, client.RedirectUris.Length);
        Assert.StartsWith("bridge-", client.ClientId);
    }

    [Fact]
    public void FullAuthorizationCodeFlowWithPkce()
    {
        var client = Register();
        var verifier = NewVerifier();
        var redirect = "http://127.0.0.1:9999/callback";

        var (code, error) = _oauth.CreateAuthorizationCode(client.ClientId, redirect, Challenge(verifier), "S256", "bridge");
        Assert.Null(error);
        Assert.NotNull(code);

        var tokens = _oauth.ExchangeCode(code!, client.ClientId, redirect, verifier, out var exchangeError);
        Assert.Null(exchangeError);
        Assert.NotNull(tokens);
        Assert.Equal(3600, tokens!.ExpiresIn);

        var validation = _oauth.ValidateAccessToken(tokens.AccessToken);
        Assert.True(validation.Valid);
        Assert.Equal(client.ClientId, validation.ClientId);
    }

    [Fact]
    public void WrongVerifierIsRejected()
    {
        var client = Register();
        var redirect = "http://127.0.0.1:9999/callback";
        var (code, _) = _oauth.CreateAuthorizationCode(client.ClientId, redirect, Challenge(NewVerifier()), "S256", "bridge");

        var tokens = _oauth.ExchangeCode(code!, client.ClientId, redirect, NewVerifier(), out var error);
        Assert.Null(tokens);
        Assert.Equal("invalid_code_verifier", error);
    }

    [Fact]
    public void AuthorizationCodeCannotBeReplayed()
    {
        var client = Register();
        var verifier = NewVerifier();
        var redirect = "http://127.0.0.1:9999/callback";
        var (code, _) = _oauth.CreateAuthorizationCode(client.ClientId, redirect, Challenge(verifier), "S256", "bridge");

        Assert.NotNull(_oauth.ExchangeCode(code!, client.ClientId, redirect, verifier, out _));
        Assert.Null(_oauth.ExchangeCode(code!, client.ClientId, redirect, verifier, out var error));
        Assert.Equal("code_already_used", error);
    }

    [Fact]
    public void RedirectUriMustMatchTheRegisteredValue()
    {
        var client = Register();
        var verifier = NewVerifier();
        var (code, _) = _oauth.CreateAuthorizationCode(client.ClientId, "http://127.0.0.1:9999/callback", Challenge(verifier), "S256", "bridge");

        var tokens = _oauth.ExchangeCode(code!, client.ClientId, "http://127.0.0.1:9999/other", verifier, out var error);
        Assert.Null(tokens);
        Assert.Equal("redirect_uri_mismatch", error);
    }

    [Fact]
    public void PlainCodeChallengeMethodIsRefused()
    {
        var client = Register();
        var (code, error) = _oauth.CreateAuthorizationCode(client.ClientId, "http://127.0.0.1:9999/callback", "abc", "plain", "bridge");
        Assert.Null(code);
        Assert.Equal("unsupported_code_challenge_method", error);
    }

    [Fact]
    public void RefreshRotatesAndInvalidatesTheOldToken()
    {
        var client = Register();
        var verifier = NewVerifier();
        var redirect = "http://127.0.0.1:9999/callback";
        var (code, _) = _oauth.CreateAuthorizationCode(client.ClientId, redirect, Challenge(verifier), "S256", "bridge");
        var first = _oauth.ExchangeCode(code!, client.ClientId, redirect, verifier, out _)!;

        var second = _oauth.Refresh(first.RefreshToken, client.ClientId, out var error);
        Assert.Null(error);
        Assert.NotNull(second);
        Assert.NotEqual(first.AccessToken, second!.AccessToken);

        Assert.Null(_oauth.Refresh(first.RefreshToken, client.ClientId, out var reuseError));
        Assert.Equal("token_revoked", reuseError);

        // Presenting a rotated refresh token again kills the whole family, not just the replayed copy:
        // that is the theft detection, and it is why the token the second refresh returned also stops
        // working. A real client that loses its family pairs again; a thief gets nothing.
        Assert.False(_oauth.ValidateAccessToken(second.AccessToken).Valid);
        Assert.Null(_oauth.Refresh(second.RefreshToken, client.ClientId, out var familyError));
        Assert.Equal("token_revoked", familyError);
    }

    [Fact]
    public void TokenResultNamesTheClientItWasIssuedTo()
    {
        var client = Register();
        var verifier = NewVerifier();
        var redirect = "http://127.0.0.1:9999/callback";
        var (code, _) = _oauth.CreateAuthorizationCode(client.ClientId, redirect, Challenge(verifier), "S256", "bridge");
        var tokens = _oauth.ExchangeCode(code!, client.ClientId, redirect, verifier, out _)!;

        // /pair hands a client a token and nothing else, so the client id has to travel with it or the
        // client cannot refresh: /oauth/token requires client_id.
        Assert.Equal(client.ClientId, tokens.ClientId);
        Assert.Equal(client.ClientId, _oauth.Refresh(tokens.RefreshToken, client.ClientId, out _)!.ClientId);
    }

    [Fact]
    public void RevocationStopsTheTokenWorking()
    {
        var client = Register();
        var verifier = NewVerifier();
        var redirect = "http://127.0.0.1:9999/callback";
        var (code, _) = _oauth.CreateAuthorizationCode(client.ClientId, redirect, Challenge(verifier), "S256", "bridge");
        var tokens = _oauth.ExchangeCode(code!, client.ClientId, redirect, verifier, out _)!;

        _oauth.Revoke(tokens.AccessToken);

        var validation = _oauth.ValidateAccessToken(tokens.AccessToken);
        Assert.False(validation.Valid);
        Assert.Equal("token_revoked", validation.Reason);
    }

    [Fact]
    public void UnknownAndMissingTokensAreRejected()
    {
        Assert.False(_oauth.ValidateAccessToken(null).Valid);
        Assert.Equal("missing_token", _oauth.ValidateAccessToken(null).Reason);
        Assert.False(_oauth.ValidateAccessToken("not-a-token").Valid);
        Assert.Equal("unknown_token", _oauth.ValidateAccessToken("not-a-token").Reason);
    }

    [Fact]
    public void PairingCodeWorksOnceAndOnlyOnce()
    {
        var (code, expires) = _oauth.CreatePairing("cli");
        Assert.True(expires > DateTimeOffset.UtcNow);

        var tokens = _oauth.RedeemPairing(code, "cli", out var error);
        Assert.Null(error);
        Assert.NotNull(tokens);
        Assert.True(_oauth.ValidateAccessToken(tokens!.AccessToken).Valid);

        Assert.Null(_oauth.RedeemPairing(code, "cli", out var reuseError));
        Assert.Equal("pairing_code_already_used", reuseError);
    }

    [Fact]
    public void ExpiredPairingCodeIsRejected()
    {
        var shortLived = new OAuthService(_db, new SecurityOptions { PairingWindowSeconds = 1 });
        var (code, _) = shortLived.CreatePairing("cli");
        Thread.Sleep(1200);

        Assert.Null(shortLived.RedeemPairing(code, "cli", out var error));
        Assert.Equal("pairing_code_expired", error);
    }

    [Fact]
    public void PkceVerifierLengthIsEnforced()
    {
        Assert.False(OAuthService.VerifyPkce("short", Challenge("short")));
        var verifier = NewVerifier();
        Assert.True(OAuthService.VerifyPkce(verifier, Challenge(verifier)));
        Assert.False(OAuthService.VerifyPkce(verifier, Challenge(NewVerifier())));
    }

    public void Dispose()
    {
        _db.Dispose();
        try { Directory.Delete(_directory, true); } catch { }
    }
}
