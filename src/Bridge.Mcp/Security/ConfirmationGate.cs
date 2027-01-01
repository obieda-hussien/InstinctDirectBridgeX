using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Bridge.Core.Data;

namespace Bridge.Mcp.Security;

/// <summary>
/// A change to the machine waits for the owner, once, on the machine itself.
///
/// The elevation switch decides whether the bridge may do administrator things at all. This gate is the
/// narrower question a delete or a write asks: this exact call, right now, by this client. The first
/// attempt is refused with an id and journalled; the owner approves or declines it in the dashboard, which
/// only runs on the machine; the client retries the same call and it runs.
///
/// The approval is bound to the call, not to the tool: tool name, named target and the arguments hash all
/// have to match. An approval for deleting one file cannot be spent on deleting another, and it is spent
/// once. Nothing about the decision travels through the model, so a client cannot approve itself by
/// echoing a value it was handed.
/// </summary>
public sealed class ConfirmationGate
{
    public const string SettingKey = "confirmation.enabled";

    /// <summary>How long a request waits for the owner before it has to be asked again.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);

    private readonly BridgeDatabase _db;
    private readonly ConcurrentDictionary<string, Pending> _pending = new();

    public ConfirmationGate(BridgeDatabase db) => _db = db;

    /// <summary>
    /// Tools that change something the owner would notice if it went wrong: destruction, file writes,
    /// and settings that outlive the call. Driving the desktop (clicks, typing, launching an app) is the
    /// surface this bridge exists for and is journalled rather than confirmed.
    /// </summary>
    private static readonly string[] AlwaysConfirm =
    {
        "filesystem.write_text", "filesystem.move", "filesystem.copy", "filesystem.create_directory",
        // The same act as write_text by another name: a base64 body is still a file appearing on the machine, and
        // a gate that asks about one spelling of a write and not the other is a gate with a door in it.
        "filesystem.write_base64",
        "system.env_set", "system.env_set_machine",
        "network.port_map_add", "network.port_map_remove",
        // Not here: network.firewall, which only reads the firewall's state. A read in this list is worse than a
        // missing entry - it teaches the owner that the question is noise, and then he clicks through the ones
        // that matter. The tunnel's own start and stop are dashboard routes rather than tools; if they ever
        // become tools again, they belong in this list before they ship.
        // The browser half. A click can buy something, a typed field can send a message, and a download puts a
        // file on the machine: none of the three can be judged harmless from the tool name and its arguments,
        // because the meaning is on the page. The e2e found this - the click ran without asking
        // (run 52809570329, job 163467533823).
        // browser.close is here for the same reason: a tab can be a draft, a half-filled form or a checkout, and
        // the tab id says nothing about which.
        "browser.click", "browser.type", "browser.download", "browser.close"
    };

    /// <summary>
    /// Commands whose whole job is to destroy: a shell line that starts with one of these is a delete, and
    /// the gate asks about it. Matched at the start of a command (or right after a launcher such as cmd /c),
    /// not anywhere in the line, so `Get-Date -Format yyyy` is not a disk format.
    /// </summary>
    private static readonly string[] DestructiveCommands =
    {
        "del", "erase", "rmdir", "rd", "rm", "unlink", "shred", "sdelete", "deltree",
        "format", "wipe", "truncate", "remove-item", "clear-content", "remove", "trash", "-delete"
    };

    /// <summary>
    /// Tokens that only ever mean deletion, wherever they appear: `find . -delete`. A token with a space in it
    /// used to sit in this list ("-recurse -force") and could never match: the line is split on spaces before
    /// it is compared. It was removed rather than left as a reminder of a rule that was never enforced.
    /// </summary>
    private static readonly string[] UnambiguousDestructiveTokens = { "-delete" };

    /// <summary>
    /// Verbs whose effect this file can read: they list, print, read, build, or move a file to a place the
    /// owner named. Anything else - a variable, a call operator, a command assembled out of a string, a verb
    /// nobody wrote down here - is a line whose effect is not known, and an unknown line asks.
    ///
    /// The list is long on purpose. A rule that asks too often is a rule the owner learns to click through,
    /// which is worse than no prompt at all - so everything a person reasonably runs in a day is here, and the
    /// prompt is kept for lines that genuinely cannot be read.
    /// </summary>
    private static readonly HashSet<string> KnownVerbs = new(StringComparer.OrdinalIgnoreCase)
    {
        // listing and reading
        "dir", "ls", "cd", "pwd", "echo", "printf", "type", "cat", "more", "head", "tail", "less", "find",
        "findstr", "grep", "rg", "sed", "awk", "sort", "uniq", "wc", "cut", "tr", "tee", "jq", "xargs",
        "select-string", "where", "which", "whoami", "hostname", "ipconfig", "ping", "curl", "wget", "dig",
        "nslookup", "netstat", "ss", "df", "du", "free", "uname", "uptime", "stat", "file", "diff", "cmp",
        // building and running code
        "git", "dotnet", "python", "python3", "py", "pip", "node", "npx", "npm", "pnpm", "yarn", "deno", "bun",
        "java", "javac", "mvn", "gradle", "cargo", "rustc", "go", "gcc", "clang", "make", "cmake", "ninja",
        // the rest of the toolchain
        "winget", "choco", "scoop", "tasklist", "systeminfo", "ver", "set", "env", "export", "source", "date",
        "time", "cls", "clear", "exit", "sleep", "start-sleep", "wait-process", "stop-process", "taskkill",
        "docker", "kubectl", "ssh", "scp", "rsync", "tar", "zip", "unzip", "7z", "code", "notepad", "explorer",
        "get-help", "help", "man",
        // PowerShell verbs, spelled as a person types them
        "get-date", "get-childitem", "get-content", "get-process", "get-service", "get-command", "get-item",
        "get-location", "test-path", "measure-object", "sort-object", "select-object", "where-object",
        "foreach-object", "format-table", "format-list", "out-string", "out-file", "write-output", "write-host",
        "resolve-path", "split-path", "join-path", "copy-item", "move-item", "new-item", "mkdir", "md", "touch",
        "cp", "mv", "ren", "rename", "robocopy", "xcopy"
    };

    /// <summary>
    /// Whole words that turn text into a command this file cannot see: a decoded blob, a script run from a
    /// string. Matched as a word, never as a fragment of one.
    /// </summary>
    private static readonly HashSet<string> OpaqueWords = new(StringComparer.OrdinalIgnoreCase)
    {
        // Deliberately not "&" or "|": a pipeline and a chained command are readable, and asking about every
        // one of them would train the owner to approve without reading.
        "iex", "invoke-expression", "frombase64string", "start-job", "invoke-command"
    };

    /// <summary>
    /// Switches that carry a whole encoded command. A prefix, because PowerShell accepts abbreviations of
    /// -EncodedCommand - but only a prefix of that word, so `Get-Content -Encoding UTF8` does not ask.
    /// </summary>
    private static readonly string[] OpaqueSwitches = { "-enc", "-encodedcommand" };

    /// <summary>Words that put the real command later in the line: `cmd /c del x`, `sudo rm -rf x`.</summary>
    private static readonly string[] CommandLaunchers =
    {
        "sudo", "doas", "cmd", "powershell", "pwsh", "bash", "sh", "zsh", "call", "start", "exec", "runas",
        "/c", "/k", "-c", "-command", "-commandwithargs"
    };

    private static readonly string[] ShellTools = { "shell.run", "shell.run_elevated" };
    private static readonly string[] TaskTools = { "tasks.start" };

    public static bool NeedsConfirmation(string toolName) => NeedsConfirmation(toolName, null);

    public static bool NeedsConfirmation(string toolName, JsonElement? arguments)
    {
        if (string.IsNullOrWhiteSpace(toolName)) return false;
        if (DestructiveGate.IsDestructive(toolName)) return true;
        if (AlwaysConfirm.Contains(toolName.Trim(), StringComparer.OrdinalIgnoreCase)) return true;
        if (ShellTools.Contains(toolName.Trim(), StringComparer.OrdinalIgnoreCase)
            && DestructiveCommand(CommandLine(arguments))) return true;
        var inner = InnerCall(toolName, arguments);
        return inner is { } call && NeedsConfirmation(call.Tool, call.Arguments);
    }

    /// <summary>
    /// True when a command line destroys something, or when this file cannot read what it does.
    ///
    /// The second half is the rule that changed. The old rule passed any line that did not look like a delete,
    /// so a line that builds its command out of a string - `$c='Remove-Item'; & $c path` - deleted without a
    /// prompt, and the comment above the code claimed `echo rd` would ask when the code did not ask. Now a
    /// segment whose verb is not in <see cref="KnownVerbs"/>, or which runs something through a variable, a
    /// call operator or a decoded string, is a line whose effect is unknown, and unknown asks. A prompt on a
    /// rare command costs a tap; a silent delete costs the file.
    /// </summary>
    public static bool DestructiveCommand(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return false;
        foreach (var segment in Segments(command))
        {
            if (segment.Count == 0) continue;
            if (DestructiveCommands.Contains(segment[0])) return true;
            // `git clean -fd` removes untracked files; clean is only destructive under git.
            if (segment[0] == "git" && segment.Contains("clean")) return true;
            if (segment.Any(word => UnambiguousDestructiveTokens.Contains(word))) return true;
            // Anything this file cannot read asks. A switch that carries an encoded command, or a verb that is
            // a variable, an expression or one nobody wrote down, is a line whose effect is unknown.
            if (segment.Any(IsOpaqueWord)) return true;
            var verb = NormalizeVerb(segment.SkipWhile(word => CommandLaunchers.Contains(word)).FirstOrDefault());
            if (verb.Length > 0 && !KnownVerbs.Contains(verb) && !DestructiveCommands.Contains(verb)) return true;
            // Anything after a launcher is still the command: `cmd /c del x`, `powershell -Command Remove-Item x`.
            // The switch that follows a launcher is itself a launcher, so it is the prefix that counts, not the
            // word immediately before the verb.
            for (var i = 1; i < segment.Count; i++)
            {
                if (!DestructiveCommands.Contains(segment[i])) continue;
                if (segment.Take(i).Any(word => CommandLaunchers.Contains(word))) return true;
            }
        }
        return false;
    }

    /// <summary>
    /// What the owner is being asked about. For a shell line it is the line itself, because a command has no
    /// path argument and "deleted something" is not an answer. For a task it is the tool the task would run.
    /// </summary>
    public static string? ConfirmationTarget(string toolName, string? namedTarget, JsonElement? arguments)
    {
        if (ShellTools.Contains((toolName ?? "").Trim(), StringComparer.OrdinalIgnoreCase))
        {
            var command = CommandLine(arguments);
            if (!string.IsNullOrWhiteSpace(command)) return command.Trim();
        }

        var inner = InnerCall(toolName, arguments);
        if (inner is { } call)
        {
            var innerTarget = DestructiveGate.NamedTarget(call.Arguments);
            return call.Tool + (string.IsNullOrWhiteSpace(innerTarget) ? "" : " " + innerTarget);
        }

        return namedTarget ?? DestructiveGate.NamedTarget(arguments);
    }

    private static string? CommandLine(JsonElement? arguments)
    {
        if (arguments is null || arguments.Value.ValueKind != JsonValueKind.Object) return null;
        foreach (var property in arguments.Value.EnumerateObject())
            if (string.Equals(property.Name, "command", StringComparison.OrdinalIgnoreCase)
                && property.Value.ValueKind == JsonValueKind.String)
                return property.Value.GetString();
        return null;
    }

    /// <summary>The call a tasks.start would make, read out of its own arguments.</summary>
    private static (string Tool, JsonElement? Arguments)? InnerCall(string toolName, JsonElement? arguments)
    {
        if (!TaskTools.Contains((toolName ?? "").Trim(), StringComparer.OrdinalIgnoreCase)) return null;
        if (arguments is null || arguments.Value.ValueKind != JsonValueKind.Object) return null;

        string? innerTool = null;
        JsonElement? innerArguments = null;
        foreach (var property in arguments.Value.EnumerateObject())
        {
            if (string.Equals(property.Name, "tool", StringComparison.OrdinalIgnoreCase)
                && property.Value.ValueKind == JsonValueKind.String)
                innerTool = property.Value.GetString();
            else if (string.Equals(property.Name, "arguments_json", StringComparison.OrdinalIgnoreCase)
                     && property.Value.ValueKind == JsonValueKind.String)
            {
                try
                {
                    using var parsed = JsonDocument.Parse(property.Value.GetString()!);
                    innerArguments = parsed.RootElement.Clone();
                }
                catch { }
            }
            else if (string.Equals(property.Name, "arguments", StringComparison.OrdinalIgnoreCase)
                     && property.Value.ValueKind == JsonValueKind.Object)
                innerArguments = property.Value.Clone();
        }

        return string.IsNullOrWhiteSpace(innerTool) ? null : (innerTool!, innerArguments);
    }

    /// <summary>
    /// The verb as a person means it: `C:\\Windows\\System32\\where.exe` and `where` are the same word, and
    /// so are `curl.exe` and `curl`. Without this, every tool spelled with its extension - which on Windows is
    /// most of them - was a verb nobody had written down.
    /// </summary>
    private static string NormalizeVerb(string? word)
    {
        if (string.IsNullOrWhiteSpace(word)) return "";
        var verb = word.Trim().Trim('\'', '"', '`');
        // A quoted or braced invocation is not a verb this file can read; leave it alone so it asks.
        if (verb.StartsWith("$", StringComparison.Ordinal) || verb.StartsWith("&", StringComparison.Ordinal)
            || verb.StartsWith(".", StringComparison.Ordinal) || verb.StartsWith("(", StringComparison.Ordinal))
            return verb;
        var slash = verb.LastIndexOfAny(new[] { '/', '\\' });
        if (slash >= 0 && slash < verb.Length - 1) verb = verb[(slash + 1)..];
        foreach (var extension in new[] { ".exe", ".cmd", ".bat", ".com", ".ps1", ".sh" })
        {
            if (verb.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
            {
                verb = verb[..^extension.Length];
                break;
            }
        }
        return verb.TrimEnd(':').ToLowerInvariant();
    }

    private static bool IsOpaqueWord(string word)
    {
        if (string.IsNullOrWhiteSpace(word)) return false;
        var value = word.Trim().Trim('\'', '"', '`');
        if (OpaqueWords.Contains(value)) return true;
        // A dash switch, matched as a prefix of the word it abbreviates and nothing else: `-enc` and
        // `-encodedcommand`, never `-Encoding`.
        foreach (var prefix in OpaqueSwitches)
        {
            if (!value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            var rest = value[prefix.Length..];
            if (rest.Length == 0 || "-encodedcommand".StartsWith(prefix + rest, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>One command line split into the commands it runs, each as its own words.</summary>
    private static List<List<string>> Segments(string command)
    {
        var segments = new List<List<string>>();
        var words = new List<string>();
        var current = new StringBuilder();

        void FlushWord()
        {
            if (current.Length == 0) return;
            words.Add(current.ToString());
            current.Clear();
        }

        void FlushSegment()
        {
            FlushWord();
            if (words.Count > 0) segments.Add(words);
            words = new List<string>();
        }

        // A quoted argument is part of the word it belongs to: `python3 -c "print(1)"` is one command whose
        // verb is python3, not two commands whose second verb is "1". Parentheses and commas inside a word are
        // part of it for the same reason; only a real separator ends a segment.
        var inSingle = false;
        var inDouble = false;
        foreach (var ch in command)
        {
            if (ch == '\'' && !inDouble) { inSingle = !inSingle; continue; }
            if (ch == '"' && !inSingle) { inDouble = !inDouble; continue; }
            if (inSingle || inDouble)
            {
                if (ch != '\n') current.Append(char.ToLowerInvariant(ch));
                continue;
            }

            switch (ch)
            {
                case ';':
                case '|':
                case '&':
                case '\n':
                    FlushSegment();
                    break;
                default:
                    if (char.IsWhiteSpace(ch)) FlushWord();
                    else current.Append(char.ToLowerInvariant(ch));
                    break;
            }
        }

        FlushSegment();
        return segments;
    }

    /// <summary>
    /// Requests a phone may not answer, whatever the page offers.
    ///
    /// The phone's approval is a signature over a nonce, and it is real authority. That is exactly why the
    /// set of things it can authorise has to be a rule in this process and not a list of buttons in a
    /// template: a phone is the device most likely to be lost, borrowed or looked over a shoulder, and the
    /// answers it can give are the ones that are small, local and reversible. Starting a shell, opening or
    /// closing the tunnel, changing a firewall rule or writing an environment variable is none of those -
    /// those are answered on the machine, by someone sitting at it.
    /// </summary>
    private static readonly string[] MachineOnly =
    {
        "shell.run", "shell.run_elevated", "tasks.start",
        "system.env_set", "system.env_set_machine",
        "network.firewall", "network.port_map_add", "network.port_map_remove",
        "ngrok.authtoken", "tunnel.start", "tunnel.stop",
        "profile.set", "elevation.set"
    };

    /// <summary>
    /// True when a request for this tool may be answered from a phone. Unknown or empty names are refused:
    /// the answer to "may a phone authorise this" has to be a yes that somebody wrote down.
    /// </summary>
    public static bool PhoneAnswerable(string? toolName)
    {
        if (string.IsNullOrWhiteSpace(toolName)) return false;
        var name = toolName.Trim().ToLowerInvariant();
        if (MachineOnly.Contains(name)) return false;
        // A name that carries one of these is a change to the machine's configuration or its credentials,
        // not to a file the owner was already looking at.
        foreach (var word in new[] { "credential", "secret", "token", "password", "elevation", "firewall", "tunnel" })
            if (name.Contains(word, StringComparison.Ordinal)) return false;
        return true;
    }

    /// <summary>
    /// True when a phone may start this tool from a saved entry. Two refusals in one place, because both
    /// callers - the dashboard that writes the list and the phone that starts from it - have to agree: the
    /// tool must be one a phone may answer for, and it must not be one the gate would hold, or the phone
    /// would be creating the very request it would then answer.
    /// </summary>
    public static bool CanStartFromPhone(string? toolName) =>
        PhoneAnswerable(toolName) && !NeedsConfirmation(toolName ?? "");

    /// <summary>The tools a phone can never answer, for the dashboard and for the tests.</summary>
    public static string[] MachineOnlyTools() => MachineOnly;

    /// <summary>The tools that always ask the owner, for the dashboard and for the tests.</summary>
    public static string[] GatedTools() => AlwaysConfirm.ToArray();

    public static string[] CoveredTools() => AlwaysConfirm
        .Concat(new[] { "any tool whose name says delete, remove, kill, uninstall, wipe, purge, truncate, revoke, reset or terminate" })
        .ToArray();

    /// <summary>True unless the owner switched it off. A missing or unreadable row means on.</summary>
    public bool IsEnabled()
    {
        try
        {
            using var conn = _db.Open();
            var rows = Sql.Query(conn, "SELECT value FROM settings WHERE key = $key LIMIT 1",
                r => r.GetString(0), ("$key", SettingKey));
            if (rows.Count == 0) return true;
            return !string.Equals(rows[0], "false", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return true;
        }
    }

    public bool Set(bool enabled)
    {
        var previous = IsEnabled();
        using var conn = _db.Open();
        Sql.Exec(conn, """
            INSERT INTO settings (key, value, updated_at) VALUES ($key, $value, $ts)
            ON CONFLICT(key) DO UPDATE SET value = $value, updated_at = $ts
            """,
            ("$key", SettingKey),
            ("$value", enabled ? "true" : "false"),
            ("$ts", DateTimeOffset.UtcNow.ToString("O")));
        return previous;
    }

    /// <summary>How long a refused or expired request stays answerable, so the caller can be told why.</summary>
    public static readonly TimeSpan DecisionMemory = TimeSpan.FromMinutes(15);

    /// <summary>Records a call that is waiting for the owner and returns it.</summary>
    public Pending Create(string tool, string? target, string? argsHash, string? client)
    {
        Prune();
        var entry = new Pending(
            Id: Guid.NewGuid().ToString("n")[..8],
            Tool: tool,
            Target: target,
            ArgsHash: argsHash,
            Client: client,
            CreatedAt: DateTimeOffset.UtcNow,
            ExpiresAt: DateTimeOffset.UtcNow + Lifetime,
            State: "pending",
            // A secret the caller never sees and the phone must sign over: it binds the answer to this one
            // request, so a signature captured from another approval cannot be replayed onto this one.
            Nonce: Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16))
                .Replace('+', '-').Replace('/', '_').TrimEnd('='));
        _pending[entry.Id] = entry;
        Persist(entry);
        return entry;
    }

    /// <summary>
    /// Writes the request down. The dictionary is what answers this process; the row is what survives it,
    /// what the admin API and the phone read, and what a restart still knows about.
    /// </summary>
    private void Persist(Pending entry)
    {
        try
        {
            using var conn = _db.Open();
            Sql.Exec(conn, """
                INSERT INTO confirmation_request (id, tool, target, args_hash, client, state, created_at, expires_at, nonce)
                VALUES ($id, $tool, $target, $hash, $client, $state, $created, $expires, $nonce)
                ON CONFLICT(id) DO UPDATE SET state = $state, expires_at = $expires
                """,
                ("$id", entry.Id), ("$tool", entry.Tool), ("$target", entry.Target), ("$hash", entry.ArgsHash),
                ("$client", entry.Client), ("$state", entry.State),
                ("$created", entry.CreatedAt.ToString("O")), ("$expires", entry.ExpiresAt.ToString("O")),
                ("$nonce", entry.Nonce));
        }
        catch (Exception)
        {
            // A record that cannot be written must not stop the gate: the in-memory answer still works,
            // and losing a row is worse than losing the request the owner is looking at.
        }
    }

    /// <summary>
    /// What is waiting, and what was recently decided, read from the table rather than from memory. This is
    /// what an agent and the phone see; it is a list of facts, and there is no way from here to answer one.
    /// </summary>
    public IReadOnlyList<Pending> Recent(int limit = 20)
    {
        var rows = new List<Pending>();
        try
        {
            using var conn = _db.Open();
            rows.AddRange(Sql.Query(conn, """
                SELECT id, tool, target, args_hash, client, state, created_at, expires_at, nonce
                FROM confirmation_request ORDER BY created_at DESC LIMIT $limit
                """,
                r => new Pending(
                    r.GetString(0),
                    r.GetString(1),
                    r.IsDBNull(2) ? null : r.GetString(2),
                    r.IsDBNull(3) ? null : r.GetString(3),
                    r.IsDBNull(4) ? null : r.GetString(4),
                    DateTimeOffset.TryParse(r.GetString(6), null, System.Globalization.DateTimeStyles.RoundtripKind, out var created) ? created : DateTimeOffset.UtcNow,
                    DateTimeOffset.TryParse(r.GetString(7), null, System.Globalization.DateTimeStyles.RoundtripKind, out var expires) ? expires : DateTimeOffset.UtcNow,
                    r.GetString(5),
                    r.GetString(8)),
                ("$limit", limit)));
        }
        catch (Exception)
        {
            return rows;
        }
        return rows;
    }

    /// <summary>
    /// Requests the table holds that this process is not holding.
    ///
    /// The core asks its own questions and writes them where the owner's screens read, and those rows are in the same
    /// table. This is how the dashboard shows a question this host never asked - a write waiting for an answer the owner
    /// could not otherwise see.
    /// </summary>
    public IReadOnlyList<Pending> FromStore(int limit = 20)
    {
        var now = DateTimeOffset.UtcNow;
        return Recent(limit)
            .Where(p => string.Equals(p.State, "pending", StringComparison.Ordinal) && p.ExpiresAt > now)
            .Where(p => !_pending.ContainsKey(p.Id))
            .OrderBy(p => p.CreatedAt)
            .ToList();
    }

    public IReadOnlyList<Pending> Waiting()
    {
        Prune();
        return _pending.Values.Where(p => p.State == "pending").OrderBy(p => p.CreatedAt).ToList();
    }

    public Pending? Find(string id) => id is not null && _pending.TryGetValue(id, out var p) ? p : null;

    /// <summary>
    /// A client was revoked while its requests were still waiting for the owner. They are answered as revoked, not
    /// silently dropped: the card keeps them, marked, so the record says the write did not finish and why. Returns how
    /// many were closed.
    /// </summary>
    public int CancelForClient(string? clientId)
    {
        if (string.IsNullOrWhiteSpace(clientId)) return 0;
        var closed = 0;
        foreach (var entry in _pending.Values.Where(p => p.State == "pending"
                     && string.Equals(p.Client, clientId, StringComparison.Ordinal)).ToList())
        {
            var cancelled = entry with { State = "revoked" };
            _pending[entry.Id] = cancelled;
            Persist(cancelled);
            closed++;
        }
        return closed;
    }

    /// <summary>The owner said yes. The entry stays approved until the call comes back, once.</summary>
    public Pending? Approve(string id)
    {
        Prune();
        if (id is null || !_pending.TryGetValue(id, out var entry) || entry.State != "pending") return null;
        var approved = entry with { State = "approved" };
        _pending[id] = approved;
        Persist(approved);
        return approved;
    }

    public Pending? Decline(string id)
    {
        Prune();
        if (id is null || !_pending.TryGetValue(id, out var entry) || entry.State != "pending") return null;
        var declined = entry with { State = "denied" };
        _pending[id] = declined;
        Persist(declined);
        return declined;
    }

    /// <summary>
    /// True when this exact call has been approved and the approval is now spent. Tool, target and
    /// arguments hash must all match; anything else is a different call and needs its own answer.
    /// </summary>
    public bool Consume(string tool, string? target, string? argsHash, out Pending? entry)
    {
        entry = null;
        Prune();
        var match = _pending.Values.FirstOrDefault(p =>
            p.State == "approved"
            && string.Equals(p.Tool, tool, StringComparison.OrdinalIgnoreCase)
            && string.Equals(p.Target ?? "", target ?? "", StringComparison.Ordinal)
            && string.Equals(p.ArgsHash ?? "", argsHash ?? "", StringComparison.Ordinal));

        if (match is null) return false;
        _pending.TryRemove(match.Id, out _);
        entry = match;
        return true;
    }

    /// <summary>
    /// Expiry is an answer, not a deletion. A request that ran out of time is kept for
    /// <see cref="DecisionMemory"/> so the caller that asked can be told what happened instead of asking
    /// again forever, and then it is dropped like any other finished request.
    /// </summary>
    private void Prune()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var (id, entry) in _pending.ToArray())
        {
            if (entry.State == "pending" && entry.ExpiresAt <= now)
            {
                _pending[id] = entry with { State = "expired" };
                continue;
            }
            if (entry.State != "pending" && entry.ExpiresAt + DecisionMemory <= now)
                _pending.TryRemove(id, out _);
        }
    }

    /// <summary>
    /// The answer already given for this exact call - declined or expired - told once. Null means there is
    /// nothing to report and the call should be asked about again.
    /// </summary>
    public Pending? TakeDecision(string tool, string? target, string? argsHash)
    {
        Prune();
        var match = _pending.Values
            .Where(p => p.State is "denied" or "expired"
                        && string.Equals(p.Tool, tool, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(p.Target ?? "", target ?? "", StringComparison.Ordinal)
                        && string.Equals(p.ArgsHash ?? "", argsHash ?? "", StringComparison.Ordinal))
            .OrderByDescending(p => p.CreatedAt)
            .FirstOrDefault();
        if (match is null) return null;
        _pending.TryRemove(match.Id, out _);
        return match;
    }

    public sealed record Pending(string Id, string Tool, string? Target, string? ArgsHash, string? Client,
        DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt, string State, string Nonce = "");
}
