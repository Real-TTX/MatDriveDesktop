using System.Globalization;
using System.Text;

namespace MatDriveDesktop.Core.Sync;

/// <summary>What is never synced (both ways): files of the systems and of office programs, temporary files, MatDrive's own partial downloads.</summary>
public static class IgnoreRules
{
    /// <summary>The suffix of a download on its way (<c>report.pdf.1234.matdrive-part</c>).</summary>
    public const string PartSuffix = ".matdrive-part";

    private static readonly HashSet<string> Names = new(StringComparer.OrdinalIgnoreCase) { "desktop.ini", "Thumbs.db", ".DS_Store", ".matdrive", "Icon\r" };

    /// <summary>The list for people (Einstellungen, README).</summary>
    public static readonly IReadOnlyList<string> Patterns = ["desktop.ini", "Thumbs.db", ".DS_Store", "~$*", "*.tmp", ".~lock.*", "*" + PartSuffix, ".matdrive"];

    public static bool IsIgnored(string name) =>
        Names.Contains(name)
        || name.StartsWith("~$", StringComparison.Ordinal)
        || name.StartsWith(".~lock.", StringComparison.Ordinal)
        || name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(PartSuffix, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// The names both sides accept: the server refuses a name a file system would change (MatDrive's NameRules: not empty, at most 255 characters, not "." or "..", none
/// of / \ : * ? " &lt; &gt; | and no control character, no space or dot at the end, no space at the start, none of CON, NUL, COM1 …) – the same rules Windows has, so one
/// check serves both. A name that fails is skipped with an error in "Aktivität", never renamed silently.
/// </summary>
public static class NameRules
{
    public const int MaxLength = 255;

    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>What is wrong with a name (German, for "Aktivität"), or null.</summary>
    public static string? Problem(string name)
    {
        if (name.Length == 0)
        {
            return T("Der Name ist leer.", "The name is empty.");
        }

        if (name.Length > MaxLength)
        {
            return F("Der Name ist zu lang (höchstens {0} Zeichen).", "The name is too long (at most {0} characters).", MaxLength);
        }

        if (name is "." or "..")
        {
            return T("„.“ und „..“ sind keine Namen.", "“.” and “..” aren’t names.");
        }

        if (name.Any(c => char.IsControl(c) || c is '/' or '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|'))
        {
            return T("Der Name enthält ein Zeichen, das nicht erlaubt ist (< > : \" / \\ | ? *).", "The name contains a character that isn’t allowed (< > : \" / \\ | ? *).");
        }

        if (name.EndsWith(' ') || name.EndsWith('.'))
        {
            return T("Der Name endet mit einem Leerzeichen oder Punkt.", "The name ends with a space or a period.");
        }

        if (name.StartsWith(' '))
        {
            return T("Der Name beginnt mit einem Leerzeichen.", "The name starts with a space.");
        }

        var stem = name.Split('.')[0].TrimEnd();
        return Reserved.Contains(stem) ? F("„{0}“ ist ein Name, den Windows für sich behält.", "“{0}” is a name Windows reserves for itself.", stem) : null;
    }

    /// <summary>"Angebot (Konflikt von PC-TERMINAL 2026-12-14 1530).docx" – the conflict copy keeps the extension; a name that would be too long is shortened.</summary>
    public static string ConflictName(string name, string computer, DateTimeOffset when, int attempt = 1)
    {
        var extension = Path.GetExtension(name);
        if (extension.Length > 20 || extension == name)
        {
            extension = "";
        }

        var stem = name[..^extension.Length];
        var number = attempt > 1 ? $" {attempt}" : "";
        var suffix = $" (Konflikt von {CleanComputer(computer)} {when.LocalDateTime.ToString("yyyy-MM-dd HHmm", CultureInfo.InvariantCulture)}{number})";
        var room = MaxLength - suffix.Length - extension.Length;
        if (stem.Length > room)
        {
            stem = stem[..Math.Max(1, room)].TrimEnd(' ', '.');
        }

        return stem + suffix + extension;
    }

    private static string CleanComputer(string computer)
    {
        var builder = new StringBuilder();
        foreach (var c in computer)
        {
            builder.Append(char.IsControl(c) || c is '/' or '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|' or '(' or ')' ? '-' : c);
        }

        var text = builder.ToString().Trim();
        return text.Length > 0 ? text : "Computer";
    }
}

/// <summary>Relative paths of the sync folder: '/' between the parts, NFC, compared as the file system compares (case-insensitive on Windows and macOS).</summary>
public static class SyncPath
{
    /// <summary>The comparer of paths on this system.</summary>
    public static StringComparer Comparer { get; } = OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

    /// <summary>The same as a <see cref="StringComparison"/>.</summary>
    public static StringComparison Comparison { get; } = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

    public static string Combine(string? parent, string name) => string.IsNullOrEmpty(parent) ? name : parent + "/" + name;

    public static string? Parent(string path)
    {
        var slash = path.LastIndexOf('/');
        return slash < 0 ? null : path[..slash];
    }

    public static string Name(string path) => path[(path.LastIndexOf('/') + 1)..];

    public static int Depth(string path) => path.Count(c => c == '/');

    /// <summary>True when <paramref name="path"/> is <paramref name="folder"/> or lies below it.</summary>
    public static bool IsAtOrBelow(string path, string folder) =>
        Comparer.Equals(path, folder) || (path.Length > folder.Length && path[folder.Length] == '/' && path.StartsWith(folder, Comparison));

    /// <summary><paramref name="path"/> below <paramref name="from"/> moved below <paramref name="to"/>.</summary>
    public static string Rebase(string path, string from, string to) => Comparer.Equals(path, from) ? to : to + path[from.Length..];

    public static string Normalize(string name) => name.IsNormalized(NormalizationForm.FormC) ? name : name.Normalize(NormalizationForm.FormC);

    /// <summary>The full path on this computer.</summary>
    public static string Full(string root, string path) => Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar));
}
