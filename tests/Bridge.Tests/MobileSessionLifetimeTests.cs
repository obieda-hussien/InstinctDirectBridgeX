using Bridge.Core.Security;
using Xunit;

namespace Bridge.Tests;

/// <summary>
/// A phone session is a bearer token in a cookie. It used to live twelve hours, which is most of a day for a
/// token that only ever sits in one browser. It now lives one hour and renews itself while the page is in use:
/// a phone in a pocket stops working, and a phone in a hand never notices.
/// </summary>
public class MobileSessionLifetimeTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "mobilesession-" + Guid.NewGuid().ToString("N"));
    private readonly DateTimeOffset _now = new(2026, 12, 25, 12, 0, 0, TimeSpan.Zero);

    public MobileSessionLifetimeTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch { /* nothing else uses it */ }
    }

    [Fact]
    public void A_new_session_lives_one_hour()
    {
        var session = MobileSessionStore.Create(_directory, "a phone", 1, _now);
        Assert.Equal(_now.AddHours(1), session.ExpiresAt);
        Assert.False(session.IsExpired(_now.AddMinutes(59)));
        Assert.True(session.IsExpired(_now.AddHours(1)));
    }

    [Fact]
    public void Using_the_page_renews_the_session_before_it_dies()
    {
        var session = MobileSessionStore.Create(_directory, "a phone", 1, _now);
        // The page is used at 35 minutes: past half the lifetime, so the token rotates and the clock restarts.
        var renewed = MobileSessionStore.Rotate(_directory, session.Token, _now.AddMinutes(35));
        Assert.NotNull(renewed);
        Assert.NotEqual(session.Token, renewed!.Token);
        Assert.Equal(_now.AddMinutes(35).AddHours(1), renewed.ExpiresAt);
        // The old token is gone: a leaked one stops working the moment the real phone comes back.
        Assert.Null(MobileSessionStore.Find(_directory, session.Token, _now.AddMinutes(36)));
        Assert.NotNull(MobileSessionStore.Find(_directory, renewed.Token, _now.AddMinutes(36)));
    }

    [Fact]
    public void A_quick_second_look_does_not_rotate_again()
    {
        var session = MobileSessionStore.Create(_directory, "a phone", 1, _now);
        var first = MobileSessionStore.Rotate(_directory, session.Token, _now.AddMinutes(35))!;
        var second = MobileSessionStore.Rotate(_directory, first.Token, _now.AddMinutes(36))!;
        Assert.Equal(first.Token, second.Token);
    }

    [Fact]
    public void An_unused_session_stops_working()
    {
        var session = MobileSessionStore.Create(_directory, "a phone", 1, _now);
        Assert.Null(MobileSessionStore.Find(_directory, session.Token, _now.AddHours(2)));
        Assert.Null(MobileSessionStore.Rotate(_directory, session.Token, _now.AddHours(2)));
    }
}
