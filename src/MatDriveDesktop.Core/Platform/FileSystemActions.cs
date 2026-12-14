using System.Diagnostics;

namespace MatDriveDesktop.Core.Platform;

/// <summary>
/// What the system starts for an action of the app: a web address in the browser, a program or a file with its program. Only
/// <see cref="Business.ActionService"/> calls these; it checks first whether it may.
/// </summary>
internal static class FileSystemActions
{
    /// <summary>Tests see what would happen instead of the system doing it (verb, target).</summary>
    internal static Action<string, string>? ForTests { get; set; }

    /// <summary>Opens a web address or a file with the program the system has for it.</summary>
    public static void Open(string pathOrUrl)
    {
        if (ForTests is { } test)
        {
            test("open", pathOrUrl);
            return;
        }

        var startInfo = OperatingSystem.IsMacOS()
            ? new ProcessStartInfo("/usr/bin/open") { ArgumentList = { pathOrUrl }, UseShellExecute = false }
            : OperatingSystem.IsLinux()
                ? new ProcessStartInfo("xdg-open") { ArgumentList = { pathOrUrl }, UseShellExecute = false }
                : new ProcessStartInfo(pathOrUrl) { UseShellExecute = true };
        Process.Start(startInfo)?.Dispose();
    }

    /// <summary>Shows a file or folder selected in its folder (Explorer, Finder).</summary>
    public static void Reveal(string path)
    {
        if (ForTests is { } test)
        {
            test("reveal", path);
            return;
        }

        if (OperatingSystem.IsWindows())
        {
            Process.Start(new ProcessStartInfo("explorer.exe") { Arguments = $"/select,\"{path}\"", UseShellExecute = false })?.Dispose();
            return;
        }

        if (OperatingSystem.IsMacOS())
        {
            Process.Start(new ProcessStartInfo("/usr/bin/open") { ArgumentList = { "-R", path }, UseShellExecute = false })?.Dispose();
            return;
        }

        Open(Path.GetDirectoryName(path) ?? path);
    }

    /// <summary>Starts a program with its arguments (macOS: an app by name or bundle goes through "open -a").</summary>
    public static void Start(string program, string arguments)
    {
        if (ForTests is { } test)
        {
            test("start", $"{program} {arguments}".Trim());
            return;
        }

        if (OperatingSystem.IsMacOS() && (program.EndsWith(".app", StringComparison.OrdinalIgnoreCase) || !program.Contains('/')))
        {
            var open = new ProcessStartInfo("/usr/bin/open") { UseShellExecute = false, ArgumentList = { "-a", program } };
            if (arguments.Length > 0)
            {
                open.ArgumentList.Add("--args");
                foreach (var argument in arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                {
                    open.ArgumentList.Add(argument);
                }
            }

            Process.Start(open)?.Dispose();
            return;
        }

        Process.Start(new ProcessStartInfo(program, arguments) { UseShellExecute = OperatingSystem.IsWindows() })?.Dispose();
    }
}
