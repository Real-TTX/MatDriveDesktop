using Avalonia.Controls;
using MatDriveDesktop.Core.Business;

namespace MatDriveDesktop.Setup;

/// <summary>
/// Opens the setup (<see cref="SyncSetupWindow"/>) once at a time: after a sign-in when the account has not been set up, from the Übersicht card, the title bar and
/// the tray ("Einrichtung fortsetzen …"). When the setup ended the main window shows the overview.
/// </summary>
internal static class SetupCoordinator
{
    private static SyncSetupWindow? _window;

    /// <summary>The setup window on the screen (null: none).</summary>
    public static SyncSetupWindow? Window => _window;

    /// <summary>Shows the setup in front of <paramref name="owner"/> (or alone when the owner is hidden); an open one comes to the front.</summary>
    /// <param name="integration">A choice to start with (from "Nur in der App" back to a folder); null = the one of the settings.</param>
    public static SyncSetupWindow Show(Window? owner, Core.Models.IntegrationMode? integration = null)
    {
        if (_window is { } open)
        {
            open.Activate();
            return open;
        }

        var window = new SyncSetupWindow(integration);
        window.Finished += (_, _) =>
        {
            _window = null;
            if (owner is MainWindow main)
            {
                main.ShowOverview();
                main.RefreshStatus();
            }
        };
        _window = window;
        if (owner is { IsVisible: true })
        {
            window.WindowStartupLocation = WindowStartupLocation.CenterOwner;
            window.Show(owner);
        }
        else
        {
            window.Show();
        }

        window.Activate();
        return window;
    }

    /// <summary>After a sign-in: the setup when the account needs it, else the sync starts again (the same account signed in again).</summary>
    public static async Task AfterSignInAsync(Window? owner)
    {
        if (SetupService.IsRequiredNow)
        {
            Show(owner);
            return;
        }

        await SyncService.RestartAsync();
    }
}
