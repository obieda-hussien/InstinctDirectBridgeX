// Elevated helper host. Started on demand by the bridge through a UAC consent prompt.
// The real IPC surface lands in phase 4; this entry point exists so the project builds and ships.
namespace Bridge.Elevated;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        var pipe = GetArg(args, "--pipe");
        if (string.IsNullOrWhiteSpace(pipe))
        {
            Console.Error.WriteLine("Bridge.Elevated: missing --pipe <name>. This executable is started by the bridge host, not by hand.");
            return 2;
        }
        Console.Error.WriteLine("Bridge.Elevated: elevated IPC is not implemented yet (phase 4).");
        return 3;
    }

    private static string? GetArg(string[] args, string name)
    {
        for (var i = 0; i < args.Length - 1; i++)
            if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase)) return args[i + 1];
        return null;
    }
}
