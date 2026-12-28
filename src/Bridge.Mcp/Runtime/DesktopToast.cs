using System.Diagnostics;
using System.Text;

namespace Bridge.Mcp.Runtime;

/// <summary>
/// A real Windows toast, so an instruction typed on the phone is visible on the machine it is waiting for.
///
/// The owner may be sitting at the laptop with the page closed. A queue that only fills up silently means the
/// first person to notice is the one who thinks to poll it, and that is how a "hello" sat for two days.
///
/// Two rules shape this. The text is never interpolated into a command: the script is a fixed file and the
/// text arrives in a file of its own, so a message containing a quote, a backtick or a newline cannot become
/// part of the script. And a toast that cannot be shown is reported, not swallowed: it is a convenience, and a
/// convenience that fails silently is how someone concludes notifications are on when they are not.
/// </summary>
public static class DesktopToast
{
    /// <summary>
    /// The identity an unpackaged program shows a toast under. Windows only shows toasts for a registered
    /// application id, and this one belongs to PowerShell, which is what actually raises the toast - so the
    /// banner says PowerShell, and the title inside it says what it is about.
    /// </summary>
    private const string AppId = "{1AC14E77-02E7-4E5D-B744-2EB1AE5198B7}\\WindowsPowerShell\\v1.0\\powershell.exe";

    /// <summary>Where the fixed script lives, under the data directory so it can be read and audited.</summary>
    public static string ScriptPath(string dataDirectory) => Path.Combine(dataDirectory, "toast.ps1");

    /// <summary>
    /// Shows a toast and says whether it was raised. Never throws: a notification is not a reason for the
    /// instruction that triggered it to fail.
    /// </summary>
    public static bool Show(string dataDirectory, string title, string body, out string note)
    {
        note = "";
        if (!OperatingSystem.IsWindows())
        {
            note = "not Windows";
            return false;
        }

        string textFile = Path.Combine(dataDirectory, "toast-text.txt");
        try
        {
            Directory.CreateDirectory(dataDirectory);
            File.WriteAllText(textFile, body ?? "", Encoding.UTF8);
            File.WriteAllText(ScriptPath(dataDirectory), Script, new UTF8Encoding(false));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            note = "could not write the toast files: " + error.GetType().Name;
            return false;
        }

        try
        {
            var start = new ProcessStartInfo("powershell.exe")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            foreach (var argument in new[]
                     {
                         "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass",
                         "-File", ScriptPath(dataDirectory), textFile, title ?? "", AppId
                     })
            {
                start.ArgumentList.Add(argument);
            }

            using var process = Process.Start(start);
            if (process is null)
            {
                note = "the shell did not start";
                return false;
            }
            // Two seconds is enough for the toast to be queued; a hung shell must not hold the request.
            if (!process.WaitForExit(4000))
            {
                try { process.Kill(entireProcessTree: true); } catch { /* it is a toast */ }
                note = "the shell did not answer in time";
                return false;
            }
            if (process.ExitCode != 0)
            {
                var error = process.StandardError.ReadToEnd();
                note = "exit " + process.ExitCode + " " + OneLine(error);
                return false;
            }
            note = "shown";
            return true;
        }
        catch (Exception error)
        {
            note = error.GetType().Name;
            return false;
        }
    }

    private static string OneLine(string text)
    {
        var trimmed = (text ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
        return trimmed.Length <= 160 ? trimmed : trimmed[..160];
    }

    /// <summary>
    /// The whole script. It takes three arguments - the text file, the title, the application id - and it
    /// reads the message out of the file, so nothing the owner typed is ever part of a command line.
    /// </summary>
    public const string Script = """
        param([string]$TextPath, [string]$Title, [string]$AppId)
        $ErrorActionPreference = 'Stop'
        try {
          [Windows.UI.Notifications.ToastNotificationManager, Windows.UI.Notifications, ContentType = WindowsRuntime] | Out-Null
          [Windows.Data.Xml.Dom.XmlDocument, Windows.Data.Xml.Dom.XmlDocument, ContentType = WindowsRuntime] | Out-Null
          $text = Get-Content -LiteralPath $TextPath -Raw -Encoding UTF8
          if ([string]::IsNullOrWhiteSpace($text)) { $text = '(empty)' }
          $template = [Windows.UI.Notifications.ToastNotificationManager]::GetTemplateContent(
            [Windows.UI.Notifications.ToastTemplateType]::ToastText02)
          $nodes = $template.GetElementsByTagName('text')
          [void]$nodes.Item(0).AppendChild($template.CreateTextNode($Title))
          [void]$nodes.Item(1).AppendChild($template.CreateTextNode($text))
          $toast = New-Object Windows.UI.Notifications.ToastNotification $template
          [Windows.UI.Notifications.ToastNotificationManager]::CreateToastNotifier($AppId).Show($toast)
          exit 0
        } catch {
          Write-Error $_.Exception.Message
          exit 1
        }
        """;
}
