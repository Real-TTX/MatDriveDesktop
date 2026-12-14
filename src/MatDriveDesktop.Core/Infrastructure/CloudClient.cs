using MatCloud.Contract;

namespace MatDriveDesktop.Core.Infrastructure;

/// <summary>
/// The sign-in calls of MatDrive to a MatCloud: a thin wrapper around <see cref="MatCloudClient"/> (the copied contract) for the app <see cref="CloudApps.Drive"/> –
/// the sign-in in the browser, the hand-over of MatLauncher, the sign-out. The files themselves go through <see cref="Drive.DriveClient"/>. Only
/// <see cref="Business.AccountService"/> uses it. Errors are <see cref="CloudException"/> of the contract.
/// </summary>
internal sealed class CloudClient : IDisposable
{
    private readonly MatCloudClient _client;

    private CloudClient(string serverUrl, string? token) =>
        _client = new MatCloudClient(serverUrl, token, Drive.DriveClient.UserAgent, HandlerForTests?.Invoke());

    /// <summary>Tests talk to an in-memory server.</summary>
    internal static Func<HttpMessageHandler>? HandlerForTests { get; set; }

    public static CloudClient Create(string serverUrl, string? token) => new(serverUrl, token);

    public Task<DeviceLinkStart> StartLinkAsync(string deviceName, CancellationToken cancellationToken) =>
        _client.StartLinkAsync(new DeviceLinkRequest(deviceName, AppInfo.PlatformName, AppInfo.Version, CloudApps.Drive), cancellationToken);

    public Task<DeviceLoginResponse> WaitForLinkAsync(DeviceLinkStart start, CancellationToken cancellationToken) =>
        _client.WaitForLinkAsync(start, cancellationToken);

    public Task<DeviceLoginResponse?> RedeemHandoffAsync(DeviceHandoff handoff, CancellationToken cancellationToken) =>
        _client.RedeemHandoffAsync(handoff, cancellationToken);

    public Task LogoutAsync(CancellationToken cancellationToken) => _client.LogoutAsync(cancellationToken);

    public void Dispose() => _client.Dispose();
}
