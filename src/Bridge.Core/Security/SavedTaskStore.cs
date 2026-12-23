using System.Security.Cryptography;
using System.Text.Json;

namespace Bridge.Core.Security;

/// <summary>
/// A task the owner defined on the machine, which his phone is allowed to start.
///
/// This is the answer to "how can a phone start work without approving itself": the phone does not decide
/// what may run, it chooses from a list the owner wrote on the laptop. The list is edited from the laptop
/// only, a saved task may never name a tool the phone cannot answer for, and every start is journalled with
/// the entry it came from - so the worst a stolen phone can do is run something the owner already wrote
/// down, again.
/// </summary>
public sealed record SavedTask(string Id, string Name, string Tool, string ArgumentsJson, DateTimeOffset CreatedAt);

public static class SavedTaskStore
{
    public const int MaxEntries = 50;
    public const int MaxName = 80;
    public const int MaxArgumentsBytes = 8 * 1024;

    private static readonly object Gate = new();

    public static string PathFor(string dataDirectory) => Path.Combine(dataDirectory, "saved-tasks.json");

    public static IReadOnlyList<SavedTask> ReadAll(string dataDirectory)
    {
        lock (Gate)
        {
            var path = PathFor(dataDirectory);
            if (!File.Exists(path)) return Array.Empty<SavedTask>();
            try
            {
                return JsonSerializer.Deserialize<List<SavedTask>>(File.ReadAllText(path)) ?? new List<SavedTask>();
            }
            catch (Exception)
            {
                // An unreadable list is an empty list: the phone then starts nothing, which is the safe way
                // to fail when the thing being read is a permission.
                return Array.Empty<SavedTask>();
            }
        }
    }

    public static SavedTask? Find(string dataDirectory, string? id) =>
        string.IsNullOrWhiteSpace(id)
            ? null
            : ReadAll(dataDirectory).FirstOrDefault(t => string.Equals(t.Id, id.Trim(), StringComparison.Ordinal));

    /// <summary>
    /// Adds an entry. The caller has already refused the tools a phone may not run; this refuses the shape
    /// (a name, a tool, arguments that are an object, a bounded size) so a saved task is always something
    /// that can be shown to a person before it runs.
    /// </summary>
    public static SavedTask? Add(string dataDirectory, string? name, string? tool, string? argumentsJson, DateTimeOffset now,
        out string error)
    {
        error = "";
        var title = (name ?? "").Trim();
        var toolName = (tool ?? "").Trim();
        if (title.Length == 0) { error = "a saved task needs a name"; return null; }
        if (title.Length > MaxName) title = title[..MaxName];
        if (toolName.Length == 0) { error = "a saved task needs a tool"; return null; }

        var json = string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson!.Trim();
        if (System.Text.Encoding.UTF8.GetByteCount(json) > MaxArgumentsBytes)
        {
            error = "the arguments are larger than a saved task may carry";
            return null;
        }
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                error = "the arguments have to be a JSON object";
                return null;
            }
        }
        catch (JsonException)
        {
            error = "the arguments are not valid JSON";
            return null;
        }

        var entry = new SavedTask(
            Id: "saved-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(6)).ToLowerInvariant(),
            Name: title,
            Tool: toolName,
            ArgumentsJson: json,
            CreatedAt: now);

        lock (Gate)
        {
            var all = ReadAll(dataDirectory).ToList();
            if (all.Count >= MaxEntries)
            {
                error = "the list is full; remove an entry first";
                return null;
            }
            all.Add(entry);
            Write(dataDirectory, all);
        }
        return entry;
    }

    public static bool Remove(string dataDirectory, string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;
        lock (Gate)
        {
            var all = ReadAll(dataDirectory).ToList();
            var removed = all.RemoveAll(t => string.Equals(t.Id, id.Trim(), StringComparison.Ordinal)) > 0;
            if (removed) Write(dataDirectory, all);
            return removed;
        }
    }

    private static void Write(string dataDirectory, List<SavedTask> all)
    {
        var path = PathFor(dataDirectory);
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(all));
        File.Move(temporary, path, overwrite: true);
    }
}
