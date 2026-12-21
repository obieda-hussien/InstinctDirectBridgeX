using System.Text;

namespace Bridge.Engines;

public enum ShellKind
{
    Cmd,
    PowerShell,
    Posix,
    Other
}

/// <summary>
/// Makes a child shell speak UTF-8, in both directions.
///
/// The defect this exists for, found on the owner's machine: `shell.run` decoded the child's output as
/// UTF-8 while the child itself was emitting the OEM code page (437 on his Windows), so Arabic and
/// accented text came back as question marks - not mangled, destroyed, because 437 cannot represent
/// those characters at all. Setting the parent's StandardOutputEncoding is only half of it; the child
/// has to be told to emit UTF-8 too, which is what the preamble does.
/// </summary>
public static class ShellUtf8
{
    public const string CmdPreamble = "chcp 65001>nul & ";

    public const string PowerShellPreamble =
        "[Console]::OutputEncoding=[System.Text.Encoding]::UTF8; "
        + "$OutputEncoding=[System.Text.Encoding]::UTF8; ";

    public static ShellKind KindOf(string? shell, bool windowsDefault)
    {
        var requested = string.IsNullOrWhiteSpace(shell) ? (windowsDefault ? "cmd" : "bash") : shell!;
        return requested.Trim().ToLowerInvariant() switch
        {
            "cmd" or "cmd.exe" => ShellKind.Cmd,
            "powershell" or "powershell.exe" or "pwsh" or "pwsh.exe" => ShellKind.PowerShell,
            "sh" or "/bin/sh" or "bash" or "/bin/bash" => ShellKind.Posix,
            _ => ShellKind.Other
        };
    }

    /// <summary>The command as it must actually be run: same command, with the encoding set first.</summary>
    public static string Wrap(string command, ShellKind kind) => kind switch
    {
        ShellKind.Cmd => CmdPreamble + command,
        ShellKind.PowerShell => PowerShellPreamble + command,
        _ => command
    };

    /// <summary>Environment for the child. LC_ALL wins over everything else in a POSIX shell, which is
    /// what makes the answer the same whatever the machine's locale happens to be.</summary>
    public static void ApplyEnvironment(IDictionary<string, string?> environment, ShellKind kind)
    {
        if (kind is ShellKind.Posix or ShellKind.Other)
        {
            environment["LANG"] = "C.UTF-8";
            environment["LC_ALL"] = "C.UTF-8";
        }
        // Python is the most common thing a command runs, and it picks its own stdio encoding from the
        // locale on some versions; this removes the guesswork without changing anything else.
        environment["PYTHONIOENCODING"] = "utf-8";
    }

    public static Encoding ReaderEncoding => new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
}
