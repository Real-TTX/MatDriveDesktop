using System.Runtime.InteropServices;

namespace MatDriveDesktop.Core.Platform;

/// <summary>
/// How far one notch of the mouse wheel scrolls a list, as the system says (Windows: Maus › "Mehrere Zeilen gleichzeitig", <c>SPI_GETWHEELSCROLLLINES</c>; the Explorer
/// scrolls that many rows). Avalonia does not tell it; elsewhere 3 rows.
/// </summary>
public static partial class WheelSettings
{
    /// <summary>Rows per notch when the system does not say (the Explorer's and Windows' default).</summary>
    public const int DefaultLines = 3;

    /// <summary>"Eine Bildschirmseite" (<c>WHEEL_PAGESCROLL</c>): a notch scrolls a page.</summary>
    public const int PageScroll = -1;

    private const uint GetWheelScrollLines = 0x0068;

    /// <summary>Rows per notch (1–100), or <see cref="PageScroll"/>.</summary>
    public static int ScrollLines()
    {
        if (!OperatingSystem.IsWindows())
        {
            return DefaultLines;
        }

        try
        {
            if (!SystemParametersInfo(GetWheelScrollLines, 0, out var lines, 0))
            {
                return DefaultLines;
            }

            return lines switch
            {
                uint.MaxValue => PageScroll,
                0 => DefaultLines, // "0 rows" would make the wheel do nothing: the default instead
                > 100 => 100,
                _ => (int)lines,
            };
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
            return DefaultLines;
        }
    }

    [LibraryImport("user32.dll", EntryPoint = "SystemParametersInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SystemParametersInfo(uint action, uint param, out uint value, uint winIni);
}
