using Bridge.Engines;
using Xunit;

namespace Bridge.Tests;

public sealed class KeyChordTests
{
    [Theory]
    [InlineData("ctrl+c", KeyModifiers.Control, "c", 0x43)]
    [InlineData("CTRL+SHIFT+T", KeyModifiers.Control | KeyModifiers.Shift, "T", 0x54)]
    [InlineData("alt+f4", KeyModifiers.Alt, "f4", 0x73)]
    [InlineData("win+d", KeyModifiers.Windows, "d", 0x44)]
    [InlineData("enter", KeyModifiers.None, "enter", 0x0D)]
    [InlineData("ctrl+alt+delete", KeyModifiers.Control | KeyModifiers.Alt, "delete", 0x2E)]
    public void ParsesModifiersAndKeys(string chord, KeyModifiers expectedModifiers, string expectedKey, int expectedVirtualKey)
    {
        var parsed = KeyChordParser.Parse(chord);

        Assert.Equal(expectedModifiers, parsed.Modifiers);
        Assert.Equal(expectedKey, parsed.Key, ignoreCase: true);
        Assert.Equal(expectedVirtualKey, parsed.VirtualKey);
    }

    [Fact]
    public void MapsPunctuationAndFunctionKeys()
    {
        Assert.Equal(0xBD, KeyChordParser.ResolveVirtualKey("-"));
        Assert.Equal(0x2E, KeyChordParser.ResolveVirtualKey("Delete"));
        Assert.Equal(0x23, KeyChordParser.ResolveVirtualKey("end"));
        Assert.Equal(0x70, KeyChordParser.ResolveVirtualKey("F1"));
        Assert.Equal(0x7B, KeyChordParser.ResolveVirtualKey("F12"));
    }

    [Fact]
    public void RejectsChordsWithoutAKey()
    {
        var error = Assert.Throws<BridgeToolException>(() => KeyChordParser.Parse("ctrl+shift"));
        Assert.Equal("desktop.missing_key", error.Code);
    }

    [Fact]
    public void RejectsTwoNonModifierKeys()
    {
        var error = Assert.Throws<BridgeToolException>(() => KeyChordParser.Parse("ctrl+a+b"));
        Assert.Equal("desktop.multiple_keys", error.Code);
    }

    [Fact]
    public void RejectsUnknownKeyNames()
    {
        var error = Assert.Throws<BridgeToolException>(() => KeyChordParser.Parse("ctrl+banana"));
        Assert.Equal("desktop.unknown_key", error.Code);
    }

    [Fact]
    public void RejectsEmptyChord()
    {
        var error = Assert.Throws<BridgeToolException>(() => KeyChordParser.Parse("  "));
        Assert.Equal("desktop.empty_chord", error.Code);
    }
}
