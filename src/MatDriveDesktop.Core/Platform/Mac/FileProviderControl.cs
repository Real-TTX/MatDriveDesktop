using System.Text;
using System.Text.Json;
using MatDriveDesktop.Core.Infrastructure;

namespace MatDriveDesktop.Core.Platform.Mac;

/// <summary>A File Provider domain as <c>matdrive-fpctl</c> reports it (<see cref="UserEnabled"/>: macOS 15 adds a third-party provider switched off).</summary>
public sealed record FileProviderDomain(string Id, string DisplayName, bool UserEnabled, bool Disconnected, string? Url);

/// <summary>What <c>matdrive-fpctl info</c> answers: the app group the helper is signed with and where <c>account.json</c> goes.</summary>
public sealed record FileProviderInfo(string AppGroup, string Container, string AccountFile, bool SignedIn);

/// <summary><c>matdrive-fpctl</c> failed: its <c>error</c> and exit code (1 failed, 2 bad usage, 3 no such domain).</summary>
public sealed class FileProviderException(string message, int exitCode) : IOException(message)
{
    public int ExitCode { get; } = exitCode;

    public bool IsNoSuchDomain => ExitCode == 3;
}

/// <summary>
/// The account the File Provider extension signs in with (<c>account.json</c> in the app group, macos/README.md): <c>kind</c> <c>matcloud</c> = a device token (Bearer),
/// <c>matdrive</c> = e-mail + app password (HTTP Basic). Written through <c>matdrive-fpctl set-account</c> on stdin, never on a command line or in the log.
/// </summary>
public sealed record FileProviderAccount(string Server, string Kind, string? Token, string? Email, string? AppPassword, string DeviceName)
{
    public const string MatCloud = "matcloud";
    public const string MatDrive = "matdrive";

    /// <summary>The JSON of <c>account.json</c> (nulls left out).</summary>
    public string ToJson()
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("server", Server);
            writer.WriteString("kind", Kind);
            Optional(writer, "token", Token);
            Optional(writer, "email", Email);
            Optional(writer, "appPassword", AppPassword);
            writer.WriteString("deviceName", DeviceName);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    /// <summary>Never the secret in a log line.</summary>
    public override string ToString() => $"{Kind} account at {Server} ({DeviceName})";

    private static void Optional(Utf8JsonWriter writer, string name, string? value)
    {
        if (value is { Length: > 0 })
        {
            writer.WriteString(name, value);
        }
    }
}

/// <summary>
/// The helper <c>MatDrive.app/Contents/MacOS/matdrive-fpctl</c> (macos/README.md): add / remove the File Provider domain, signal the working set, the folder Finder
/// shows, the account file. Every command prints one JSON object with <c>ok</c>; a failure becomes a <see cref="FileProviderException"/>. The program is run through
/// <see cref="Runner"/> (tests: a fake that records the calls; never the real helper).
/// </summary>
public sealed class FileProviderControl
{
    public const string HelperName = "matdrive-fpctl";

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private readonly Runner _run;

    /// <summary>Runs the helper: its path, the arguments, the text for its stdin (null: none).</summary>
    public delegate ProcessResult Runner(string fileName, IReadOnlyList<string> arguments, string? standardInput);

    public FileProviderControl(string helperPath, Runner? runner = null)
    {
        HelperPath = helperPath;
        _run = runner ?? ((file, arguments, input) => ProcessRunner.Run(file, arguments, Timeout, input));
    }

    public string HelperPath { get; }

    /// <summary>Where the helper lies in an app bundle (null without a bundle).</summary>
    public static string? HelperOf(string? bundle) => bundle is null ? null : Path.Combine(bundle, "Contents", "MacOS", HelperName);

    /// <summary>The app group of the helper's signature – fails for an ad-hoc signed bundle (no app group entitlement): no File Provider then.</summary>
    public FileProviderInfo Info()
    {
        var answer = Call(null, "info");
        return new FileProviderInfo(Text(answer, "appGroup") ?? "", Text(answer, "container") ?? "", Text(answer, "accountFile") ?? "", Flag(answer, "signedIn", false));
    }

    /// <summary>Adds (or updates) the domain; Finder shows it under "Orte" as <c>~/Library/CloudStorage/MatDrive-&lt;displayName&gt;</c>.</summary>
    public FileProviderDomain AddDomain(string id, string displayName) => Domain(Call(null, "add-domain", id, displayName));

    /// <summary>Removes the domain; answers where changes not yet uploaded were kept (null: none). <paramref name="all"/> removes them too.</summary>
    public string? RemoveDomain(string id, bool all = false) => Text(all ? Call(null, "remove-domain", id, "--all") : Call(null, "remove-domain", id), "preservedUrl");

    /// <summary>The server changed: the system asks the extension for the changes of the working set.</summary>
    public void Signal(string id) => Call(null, "signal", id);

    /// <summary>The folder the person sees.</summary>
    public string? Url(string id) => Text(Call(null, "url", id), "url");

    public IReadOnlyList<FileProviderDomain> List()
    {
        var answer = Call(null, "list");
        return answer.TryGetProperty("domains", out var domains) && domains.ValueKind == JsonValueKind.Array
            ? domains.EnumerateArray().Select(Domain).ToList()
            : [];
    }

    /// <summary>Writes <c>account.json</c> (checked by the helper, mode 0600); answers its path.</summary>
    public string? SetAccount(FileProviderAccount account) => Text(Call(account.ToJson(), "set-account"), "accountFile");

    public void ClearAccount() => Call(null, "clear-account");

    private JsonElement Call(string? standardInput, params string[] arguments)
    {
        var result = _run(HelperPath, arguments, standardInput);
        var line = result.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault(l => l.StartsWith('{'));
        JsonElement answer = default;
        if (line is not null)
        {
            try
            {
                using var document = JsonDocument.Parse(line);
                answer = document.RootElement.Clone();
            }
            catch (JsonException)
            {
                line = null;
            }
        }

        if (line is null)
        {
            throw new FileProviderException(F("{0} {1}: keine Antwort ({2})", "{0} {1}: no answer ({2})", HelperName, arguments[0], result.Message.Length > 0 ? result.Message : F("Exit-Code {0}", "exit code {0}", result.ExitCode)),
                result.ExitCode == 0 ? 1 : result.ExitCode);
        }

        if (!Flag(answer, "ok", false) || result.ExitCode != 0)
        {
            throw new FileProviderException($"{HelperName} {arguments[0]}: {Text(answer, "error") ?? result.Message}", result.ExitCode == 0 ? 1 : result.ExitCode);
        }

        return answer;
    }

    private static FileProviderDomain Domain(JsonElement element) => new(
        Text(element, "id") ?? "",
        Text(element, "displayName") ?? "",
        Flag(element, "userEnabled", true), // older macOS: no switch, always on
        Flag(element, "disconnected", false),
        Text(element, "url"));

    private static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool Flag(JsonElement element, string name, bool fallback) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean()
            : fallback;
}
