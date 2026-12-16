using System.Runtime.Versioning;
using MatDriveDesktop.Core.Business;
using Microsoft.Win32;

namespace MatDriveDesktop.Core.Platform.Windows;

/// <summary>The part of the registry the shell's verbs live in: <c>HKCU\Software\Classes</c> (tests: a dictionary, never the real registry).</summary>
public interface IClassesRegistry
{
    /// <summary>Sets a value (<paramref name="name"/> null: the default value), making the key when it is not there.</summary>
    void SetValue(string key, string? name, string value);

    /// <summary>A value, or null when the key or the value is not there.</summary>
    string? GetValue(string key, string? name);

    /// <summary>Deletes a key with everything below it (nothing when it is not there).</summary>
    void DeleteTree(string key);
}

/// <summary><c>HKCU\Software\Classes</c> (or another key of the user for the self test).</summary>
[SupportedOSPlatform("windows")]
public sealed class CurrentUserClasses(string basePath = @"Software\Classes") : IClassesRegistry
{
    public string BasePath { get; } = basePath;

    public void SetValue(string key, string? name, string value)
    {
        using var subKey = Registry.CurrentUser.CreateSubKey($@"{BasePath}\{key}", writable: true);
        subKey.SetValue(name ?? "", value, RegistryValueKind.String);
    }

    public string? GetValue(string key, string? name)
    {
        using var subKey = Registry.CurrentUser.OpenSubKey($@"{BasePath}\{key}");
        return subKey?.GetValue(name ?? "") as string;
    }

    public void DeleteTree(string key) => Registry.CurrentUser.DeleteSubKeyTree($@"{BasePath}\{key}", throwOnMissingSubKey: false);
}

/// <summary>
/// MatDrive in the Explorer's context menu (Windows, "Im Explorer": docs/DESIGN.md "Explorer and Finder"): classic shell verbs of the user –
/// <c>HKCU\Software\Classes\*\shell\MatDrive</c> (files) and <c>…\Directory\shell\MatDrive</c> (folders) – each a cascading menu "MatDrive" (<c>MUIVerb</c>, an empty
/// <c>SubCommands</c> and the commands in its own <c>shell</c> key): Freigeben …, Link kopieren, Versionen … (files only), Im Browser öffnen. <c>AppliesTo</c> =
/// <c>System.ItemPathDisplay:~&lt;"&lt;folder&gt;\"</c> (an AQS condition: the path begins with the synced folder and its backslash), so the menu shows only for items
/// below the folder – never for the folder itself or anywhere else. A command runs <c>"MatDrive.exe" --share "%1"</c> (and <c>--copy-link</c>, <c>--versions</c>,
/// <c>--open-web</c>); the single instance hands it to the running MatDrive (<see cref="AppCommands"/>). Windows 11 shows them under "Weitere Optionen anzeigen"
/// (its new menu takes only programs with a package identity).
/// </summary>
public static class ShellMenu
{
    /// <summary>The name of the verb (the key under <c>shell</c>).</summary>
    public const string VerbName = "MatDrive";

    /// <summary>The menu's title.</summary>
    public const string Title = "MatDrive";

    /// <summary>One value of the registration: the key (below <c>Software\Classes</c>), its name (null: the default value) and the value.</summary>
    public sealed record Entry(string Key, string? Name, string Value);

    /// <summary>The key of the verb of files (<c>*</c>) or folders (<c>Directory</c>).</summary>
    public static string VerbKey(bool folders) => $@"{(folders ? "Directory" : "*")}\shell\{VerbName}";

    /// <summary>The commands of the menu, in their order: files have "Versionen …" too.</summary>
    public static IReadOnlyList<AppCommandKind> Commands(bool folders) =>
        folders ? [AppCommandKind.Share, AppCommandKind.CopyLink, AppCommandKind.OpenWeb] : [AppCommandKind.Share, AppCommandKind.CopyLink, AppCommandKind.Versions, AppCommandKind.OpenWeb];

    /// <summary>The words of a command in the menu.</summary>
    public static string Label(AppCommandKind kind) => kind switch
    {
        AppCommandKind.Share => T("Freigeben …", "Share …"),
        AppCommandKind.CopyLink => T("Link kopieren", "Copy link"),
        AppCommandKind.Versions => T("Versionen …", "Versions …"),
        _ => T("Im Browser öffnen", "Open in browser"),
    };

    /// <summary>
    /// The condition of the menu: the item's path begins with the folder and a backslash (<c>System.ItemPathDisplay:~&lt;"C:\Users\anna\MatDrive\"</c>; <c>~&lt;</c> = "begins
    /// with", the quotes keep spaces). "C:\Users\anna\MatDrive" itself and "C:\Users\anna\MatDrive alt\x" do not begin with it.
    /// </summary>
    public static string AppliesTo(string root) => $"System.ItemPathDisplay:~<\"{root.Trim().TrimEnd('\\', '/')}\\\""; // a full Windows path (the engine's folder)

    /// <summary>The command line of a command (<c>"C:\…\MatDrive.exe" --share "%1"</c>).</summary>
    public static string CommandLine(string executable, AppCommandKind kind) => $"\"{executable}\" {AppCommands.ArgumentOf(kind)} \"%1\"";

    /// <summary>Every value of the registration for the synced folder <paramref name="root"/> and the program <paramref name="executable"/>.</summary>
    public static IReadOnlyList<Entry> Entries(string root, string executable)
    {
        var icon = $"\"{executable}\",0";
        var entries = new List<Entry>();
        foreach (var folders in new[] { false, true })
        {
            var verb = VerbKey(folders);
            entries.Add(new Entry(verb, "MUIVerb", Title));
            entries.Add(new Entry(verb, "Icon", icon));
            entries.Add(new Entry(verb, "AppliesTo", AppliesTo(root)));
            entries.Add(new Entry(verb, "SubCommands", ""));
            var commands = Commands(folders);
            for (var index = 0; index < commands.Count; index++)
            {
                var sub = $@"{verb}\shell\{index + 1:00}-{AppCommands.HostOf(commands[index])}";
                entries.Add(new Entry(sub, "MUIVerb", Label(commands[index])));
                entries.Add(new Entry($@"{sub}\command", null, CommandLine(executable, commands[index])));
            }
        }

        return entries;
    }

    /// <summary>Writes the menu (an older one goes first: the folder or the program may have moved).</summary>
    public static void Register(IClassesRegistry registry, string root, string executable)
    {
        Unregister(registry);
        foreach (var entry in Entries(root, executable))
        {
            registry.SetValue(entry.Key, entry.Name, entry.Value);
        }
    }

    /// <summary>Takes the menu away (files and folders).</summary>
    public static void Unregister(IClassesRegistry registry)
    {
        registry.DeleteTree(VerbKey(folders: false));
        registry.DeleteTree(VerbKey(folders: true));
    }

    /// <summary>The menu is there for exactly this folder and program.</summary>
    public static bool IsRegistered(IClassesRegistry registry, string root, string executable) =>
        Entries(root, executable).All(entry => registry.GetValue(entry.Key, entry.Name) == entry.Value);
}
