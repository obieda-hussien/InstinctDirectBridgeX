using Bridge.Engines;
using Xunit;

namespace Bridge.Tests;

/// <summary>
/// The UTF-8 shell contract, asserted on every platform. The integration half - Arabic actually
/// surviving a real shell - is in tests/shell_encoding_e2e.py, because it needs a live host.
/// </summary>
public class ShellUtf8Tests
{
    [Fact]
    public void CmdGetsTheCodePageSwitch()
    {
        var wrapped = ShellUtf8.Wrap("echo hello", ShellKind.Cmd);
        Assert.StartsWith(ShellUtf8.CmdPreamble, wrapped);
        Assert.EndsWith("echo hello", wrapped);
        Assert.Contains("chcp 65001", wrapped);
    }

    [Fact]
    public void PowerShellGetsBothEncodings()
    {
        var wrapped = ShellUtf8.Wrap("Write-Output 1", ShellKind.PowerShell);
        Assert.Contains("[Console]::OutputEncoding=[System.Text.Encoding]::UTF8", wrapped);
        Assert.Contains("$OutputEncoding=[System.Text.Encoding]::UTF8", wrapped);
        Assert.EndsWith("Write-Output 1", wrapped);
    }

    [Fact]
    public void PosixShellsAreNotPrefixedAndGetTheLocale()
    {
        Assert.Equal("printf 'x'", ShellUtf8.Wrap("printf 'x'", ShellKind.Posix));

        var environment = new Dictionary<string, string?>();
        ShellUtf8.ApplyEnvironment(environment, ShellKind.Posix);
        Assert.Equal("C.UTF-8", environment["LANG"]);
        Assert.Equal("C.UTF-8", environment["LC_ALL"]);
        Assert.Equal("utf-8", environment["PYTHONIOENCODING"]);
    }

    [Fact]
    public void CmdAndPowerShellDoNotGetThePosixLocale()
    {
        var environment = new Dictionary<string, string?>();
        ShellUtf8.ApplyEnvironment(environment, ShellKind.Cmd);
        Assert.False(environment.ContainsKey("LC_ALL"));
        Assert.False(environment.ContainsKey("LANG"));
    }

    [Theory]
    [InlineData(null, true, ShellKind.Cmd)]
    [InlineData(null, false, ShellKind.Posix)]
    [InlineData("powershell", false, ShellKind.PowerShell)]
    [InlineData("pwsh.exe", true, ShellKind.PowerShell)]
    [InlineData("bash", true, ShellKind.Posix)]
    [InlineData("weird-shell", true, ShellKind.Other)]
    public void TheShellIsRecognised(string? shell, bool windows, ShellKind expected)
        => Assert.Equal(expected, ShellUtf8.KindOf(shell, windows));

    [Fact]
    public void TheReaderIsUtf8WithoutABom()
    {
        var bytes = ShellUtf8.ReaderEncoding.GetPreamble();
        Assert.Empty(bytes);
        Assert.Equal("مرحبا", ShellUtf8.ReaderEncoding.GetString(ShellUtf8.ReaderEncoding.GetBytes("مرحبا")));
    }
}
