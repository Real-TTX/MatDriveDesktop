using System.Globalization;

namespace MatDriveDesktop.Core.Business;

/// <summary>What the Explorer's context menu, a Finder action or a <c>matdrive://</c> address asks the running app to do with one item.</summary>
public enum AppCommandKind
{
    /// <summary>"Freigeben …": the dialog of links and people.</summary>
    Share,

    /// <summary>"Link kopieren": the first link (or a new one) to the clipboard, with a notification.</summary>
    CopyLink,

    /// <summary>"Versionen …": the dialog of versions (files).</summary>
    Versions,

    /// <summary>"Im Browser öffnen".</summary>
    OpenWeb,
}

/// <summary>
/// A command for one item: by its <see cref="Path"/> in the synced folder (Windows' context menu: <c>MatDrive.exe --share "C:\Users\anna\MatDrive\Plan.pdf"</c>) or by
/// its <see cref="ItemId"/> (macOS' Finder: <c>matdrive://share?id=12</c>). <see cref="RequestId"/>: the request file of the Finder action that came with it (handled once).
/// </summary>
public sealed record AppCommand(AppCommandKind Kind, string? Path = null, long? ItemId = null, string? RequestId = null);

/// <summary>
/// The command line and the addresses of the commands (docs/DESIGN.md "Explorer and Finder"): <c>--share &lt;path&gt;</c>, <c>--copy-link &lt;path&gt;</c>,
/// <c>--versions &lt;path&gt;</c>, <c>--open-web &lt;path&gt;</c>, and <c>matdrive://share?id=12</c> (also <c>copy-link</c>, <c>versions</c>, <c>open-web</c>, optional
/// <c>&amp;request=&lt;id&gt;</c>). The single instance hands them to the running MatDrive.
/// </summary>
public static class AppCommands
{
    public const string Scheme = "matdrive";

    public const string ShareArgument = "--share";

    public const string CopyLinkArgument = "--copy-link";

    public const string VersionsArgument = "--versions";

    public const string OpenWebArgument = "--open-web";

    private static readonly (AppCommandKind Kind, string Argument, string Host)[] Names =
    [
        (AppCommandKind.Share, ShareArgument, "share"),
        (AppCommandKind.CopyLink, CopyLinkArgument, "copy-link"),
        (AppCommandKind.Versions, VersionsArgument, "versions"),
        (AppCommandKind.OpenWeb, OpenWebArgument, "open-web"),
    ];

    /// <summary>The argument of a kind (<c>--share</c>).</summary>
    public static string ArgumentOf(AppCommandKind kind) => Names.First(n => n.Kind == kind).Argument;

    /// <summary>The host of a kind in an address (<c>share</c>).</summary>
    public static string HostOf(AppCommandKind kind) => Names.First(n => n.Kind == kind).Host;

    /// <summary>The command of a command line: one of the four arguments followed by a path, or a <c>matdrive://</c> address among the arguments; null when there is none.</summary>
    public static AppCommand? FromArguments(IReadOnlyList<string> args)
    {
        for (var index = 0; index < args.Count; index++)
        {
            var arg = args[index];
            if (arg.StartsWith(Scheme + ":", StringComparison.OrdinalIgnoreCase) && FromUrl(arg) is { } fromUrl)
            {
                return fromUrl;
            }

            var name = Names.FirstOrDefault(n => string.Equals(n.Argument, arg, StringComparison.OrdinalIgnoreCase));
            if (name.Argument is null)
            {
                continue;
            }

            var path = index + 1 < args.Count ? args[index + 1].Trim().Trim('"') : "";
            return path.Length == 0 || path.StartsWith("--", StringComparison.Ordinal) ? null : new AppCommand(name.Kind, Path: path);
        }

        return null;
    }

    /// <summary><c>matdrive://share?id=12&amp;request=…</c> → the command; null for anything else (another scheme, an unknown host, no id).</summary>
    public static AppCommand? FromUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !string.Equals(uri.Scheme, Scheme, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        // matdrive://share?id=12 has the host "share"; matdrive:share?id=12 has it as the path
        var host = uri.Host.Length > 0 ? uri.Host : uri.AbsolutePath.Trim('/');
        var name = Names.FirstOrDefault(n => string.Equals(n.Host, host.Trim('/'), StringComparison.OrdinalIgnoreCase));
        if (name.Host is null)
        {
            return null;
        }

        var query = uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(part => part.Split('=', 2))
            .Where(pair => pair.Length == 2)
            .GroupBy(pair => pair[0], StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => Uri.UnescapeDataString(group.First()[1]), StringComparer.OrdinalIgnoreCase);
        if (!query.TryGetValue("id", out var idText) || !long.TryParse(idText, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0)
        {
            return null;
        }

        var request = query.GetValueOrDefault("request");
        return new AppCommand(name.Kind, ItemId: id, RequestId: request is { Length: > 0 and <= 64 } && request.All(c => char.IsAsciiLetterOrDigit(c) || c == '-') ? request : null);
    }

    /// <summary>The address of a command for an item (<c>matdrive://versions?id=12</c>).</summary>
    public static string ToUrl(AppCommandKind kind, long itemId, string? requestId = null) =>
        $"{Scheme}://{HostOf(kind)}?id={itemId.ToString(CultureInfo.InvariantCulture)}{(requestId is null ? "" : "&request=" + Uri.EscapeDataString(requestId))}";
}
