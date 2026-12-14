using System.Net;
using MatCloud.Contract.Drive;

namespace MatDriveDesktop.Core.Drive;

// The parts of /api/v1/drive that MatCloud's contract 1.32.0 does not have yet (docs/DESIGN.md "Server additions"): the change feed, the wait for changes, the sign-in
// in the browser of a standalone MatDrive and its info. The items, uploads and the quota are the contract's (MatCloud/Drive/DriveContract.cs). When contract 1.33.0
// brings the feed, the two feed records move to the contract's (CLAUDE.md "The MatCloud contract").

/// <summary>The routes of the feed, the wait and the standalone sign-in (the rest: <see cref="DriveContract"/>).</summary>
public static class DriveRoutes
{
    /// <summary>GET ?cursor=&amp;limit= → <see cref="DriveChangesPage"/>; 404 on a server without the feed.</summary>
    public const string Changes = DriveContract.Root + "/changes";

    /// <summary>GET ?cursor=&amp;timeout= → <see cref="DriveChangesWait"/>.</summary>
    public const string ChangesWait = DriveContract.Root + "/changes/wait";

    /// <summary>POST <see cref="DriveDeviceStartRequest"/> → <see cref="DriveDeviceStart"/> (a standalone MatDrive).</summary>
    public const string DeviceStart = DriveContract.Root + "/device/start";

    /// <summary>POST <see cref="DriveDevicePollRequest"/> → 202 pending / 200 done / 410 expired / 403 refused.</summary>
    public const string DevicePoll = DriveContract.Root + "/device/poll";

    /// <summary>GET (anonymous) → <see cref="DriveServerInfo"/>: tells a standalone MatDrive from a MatCloud.</summary>
    public const string Info = DriveContract.Root + "/info";

    /// <summary>The longest wait a server allows (seconds).</summary>
    public const int MaxWaitSeconds = 90;

    /// <summary>The wait the client asks for.</summary>
    public const int WaitSeconds = 55;

    /// <summary>The largest page of the feed.</summary>
    public const int MaxChangesPage = 1000;

    /// <summary>The app of the client (header <c>X-App</c>, the device sign-in).</summary>
    public const string App = "matdrive";

    public const string DeviceHeader = "X-Device-Name";

    public const string AppHeader = "X-App";
}

/// <summary>One change of the feed: the node's current state, or <see cref="Removed"/> (trashed, deleted, moved out of the drive, no longer visible).</summary>
public sealed record DriveChange(long Id, bool Removed, DriveItem? Item);

/// <summary>A page of the feed. <see cref="Reset"/>: the cursor is too old – list from 0 again and remove what is no longer seen.</summary>
public sealed record DriveChangesPage(string Cursor, bool HasMore, bool Reset, IReadOnlyList<DriveChange> Changes);

/// <summary>The answer of the wait: a change beyond the cursor exists (or the time ran out).</summary>
public sealed record DriveChangesWait(bool Changed, string? Cursor);

public sealed record DriveDeviceStartRequest(string App, string DeviceName);

public sealed record DriveDeviceStart(string DeviceCode, string UserCode, string VerificationUrl, int Interval, int ExpiresIn);

public sealed record DriveDevicePollRequest(string DeviceCode);

/// <summary>The answer of the poll: <c>pending</c>, or <c>done</c> with the app password (once).</summary>
public sealed record DriveDevicePoll(string Status, string? Email = null, string? Name = null, string? AppPassword = null);

public sealed record DriveServerInfo(string Product, string? Version, bool DeviceSignIn);

/// <summary>How the client signs its requests in.</summary>
public abstract record DriveCredentials
{
    /// <summary>MatCloud: the device token of the app <c>drive</c>.</summary>
    public sealed record Token(string Value) : DriveCredentials;

    /// <summary>A standalone MatDrive: the e-mail address and an app password (HTTP Basic).</summary>
    public sealed record AppPassword(string Email, string Password) : DriveCredentials;
}

/// <summary>
/// An answer of the API that is not a success: the status, the message of the server (German when the server speaks it), the field and – with 409 and 412 – the item
/// as it is now.
/// </summary>
public sealed class DriveApiException(HttpStatusCode status, string message, string? field = null, DriveItem? current = null) : Exception(message)
{
    public HttpStatusCode Status { get; } = status;

    public string? Field { get; } = field;

    public DriveItem? Current { get; } = current;

    public bool IsUnauthorized => Status == HttpStatusCode.Unauthorized;

    public bool IsNotFound => Status == HttpStatusCode.NotFound;

    /// <summary>412: the file changed since its ETag.</summary>
    public bool IsChangedMeanwhile => Status == HttpStatusCode.PreconditionFailed;

    /// <summary>409: the name is taken (or a move into itself).</summary>
    public bool IsNameTaken => Status == HttpStatusCode.Conflict;

    /// <summary>507: the space of the account is full.</summary>
    public bool IsQuotaFull => (int)Status == 507;
}
