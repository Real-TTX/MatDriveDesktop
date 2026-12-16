using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using MatDriveDesktop.Core.Sync;

namespace MatDriveDesktop.Core.Platform;

/// <summary>
/// The trash of the system for what was removed on the server: Windows' recycle bin (SHFileOperation with FOF_ALLOWUNDO), macOS' Trash (NSFileManager
/// trashItemAtURL – the Finder can put it back), elsewhere the XDG trash folder. A volume without a trash fails with an <see cref="IOException"/>: the file stays
/// (never a hard delete).
/// </summary>
public sealed class SystemRecycleBin : IRecycleBin
{
    public void Recycle(string fullPath)
    {
        if (OperatingSystem.IsWindows())
        {
            RecycleWindows(fullPath);
            return;
        }

        if (OperatingSystem.IsMacOS())
        {
            if (!Mac.MacTrash.MoveToTrash(fullPath))
            {
                throw new IOException(F("{0} konnte nicht in den Papierkorb gelegt werden.", "{0} couldn’t be moved to the trash.", fullPath));
            }

            return;
        }

        var trash = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Trash", "files");
        Directory.CreateDirectory(trash);
        var target = Path.Combine(trash, Path.GetFileName(fullPath) + "." + DateTime.UtcNow.Ticks);
        if (Directory.Exists(fullPath))
        {
            Directory.Move(fullPath, target);
        }
        else
        {
            File.Move(fullPath, target);
        }
    }

    [SupportedOSPlatform("windows")]
    private static void RecycleWindows(string path)
    {
        var operation = new ShFileOperation
        {
            Function = FoDelete,
            From = path + "\0\0",
            Flags = FofNoConfirmation | FofNoErrorUi | FofSilent | FofAllowUndo,
        };
        var result = SHFileOperation(ref operation);
        if (result != 0 || operation.AnyOperationsAborted)
        {
            throw new IOException(F("{0} konnte nicht in den Papierkorb gelegt werden (Fehler {1}). Ist die Datei geöffnet?", "{0} couldn’t be moved to the trash (error {1}). Is the file open?", path, result));
        }
    }

    private const uint FoDelete = 3;
    private const ushort FofSilent = 0x0004;
    private const ushort FofNoConfirmation = 0x0010;
    private const ushort FofAllowUndo = 0x0040;
    private const ushort FofNoErrorUi = 0x0400;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShFileOperation
    {
        public IntPtr Window;
        public uint Function;
        public string From;
        public string? To;
        public ushort Flags;
        [MarshalAs(UnmanagedType.Bool)]
        public bool AnyOperationsAborted;
        public IntPtr NameMappings;
        public string? ProgressTitle;
    }

#pragma warning disable SYSLIB1054 // a struct with strings: the classic marshaller is simpler here
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperation(ref ShFileOperation operation);
#pragma warning restore SYSLIB1054
}
