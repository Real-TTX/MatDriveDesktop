using Avalonia;
using Avalonia.Controls;
using MatDesktop;

namespace MatDriveDesktop;

internal static class Program
{
    /// <summary>
    /// One program for everything (App decides): the application and - on Windows - its setup. The application ends through "Beenden" (tray / menu bar) – when its
    /// window closes only with "Anwendung ins Tray minimieren" off (TrayBehavior).
    /// </summary>
    [STAThread]
    public static int Main(string[] args)
    {
        // "Jetzt neu starten" of the setting Language: the new process waits until the old one has ended (it is then the first instance).
        args = MatDesktop.MatRestart.WaitForPrevious(args);

        // First of all: no error ends MatDrive without a report (and on Windows a message box).
        var isSnapshot = args.Contains(Snapshot.Argument);
        Core.Infrastructure.ProblemReports.Install(showMessageBox: !args.Contains(SelfTest.Argument) && !isSnapshot);

        // The self test and the snapshots work in a fresh folder of their own (before anything reads the data folder).
        if (args.Contains(SelfTest.Argument) || isSnapshot)
        {
            Environment.SetEnvironmentVariable(Core.Infrastructure.AppPaths.DataDirectoryVariable,
                Path.Combine(Path.GetTempPath(), isSnapshot ? "matdrive-snapshot" : "matdrive-self-test", Guid.NewGuid().ToString("N")));
        }

        // The snapshots draw the windows headless: no screen, no tray, no shortcut, no single-instance check.
        if (isSnapshot)
        {
            return Snapshot.Run(args);
        }

        // A Mac opens no window while its display sleeps (Avalonia cannot start): the start waits until somebody wakes it.
        MatDesktop.MatDisplay.WaitUntilOn(args);
        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args, ShutdownMode.OnExplicitShutdown);
    }

    /// <summary>Also used by the XAML previewer.</summary>
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .UseMatFonts()
            // "Anwendung ins Tray minimieren" on: it starts in the menu bar only, the Dock shows it while its window is open (TrayBehavior); off: an ordinary app.
            // DisableDefaultApplicationMenuItems: the menu of the program has its own items in German (MatAppMenu). Here and not with UseMatAppMenu(): Avalonia keeps
            // only the last MacOSPlatformOptions, the two would undo each other.
            .With(new MacOSPlatformOptions { ShowInDock = !Core.Business.SettingsService.Get().MinimizeToTray, DisableDefaultApplicationMenuItems = true })
            .With(new Win32PlatformOptions { OverlayPopups = true })
            .LogToTrace();
}
