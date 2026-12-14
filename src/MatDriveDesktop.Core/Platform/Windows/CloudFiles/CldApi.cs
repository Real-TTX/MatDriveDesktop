using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace MatDriveDesktop.Core.Platform.Windows.CloudFiles;

/// <summary>
/// The few parts of the Cloud Files API (<c>cldapi.dll</c>, cfapi.h – Windows 10 1709+, as MatDrive uses it 1809+) and of kernel32/ntdll that the files on demand need,
/// declared by hand: blittable structures with the layouts of the 64-bit headers, source-generated imports (no NuGet).
/// </summary>
[SupportedOSPlatform("windows10.0.17763")]
internal static unsafe partial class CldApi
{
    // ---- callbacks ----

    public const uint CallbackFetchData = 0;
    public const uint CallbackCancelFetchData = 2;
    public const uint CallbackNotifyDelete = 9;
    public const uint CallbackNotifyRename = 11;
    public const uint CallbackNone = 0xFFFFFFFF;

    public const uint ConnectFlagRequireProcessInfo = 0x2;
    public const uint ConnectFlagRequireFullFilePath = 0x4;
    public const uint ConnectFlagBlockSelfImplicitHydration = 0x8;

    // ---- operations ----

    public const uint OperationTransferData = 0;
    public const uint OperationAckDelete = 6;
    public const uint OperationAckRename = 7;

    public const int StatusSuccess = 0;
    public const int StatusUnsuccessful = unchecked((int)0xC0000001);

    // ---- placeholders ----

    public const uint PlaceholderCreateFlagDisableOnDemandPopulation = 0x1;
    public const uint PlaceholderCreateFlagMarkInSync = 0x2;
    public const uint PlaceholderCreateFlagAlwaysFull = 0x8;

    public const uint UpdateFlagVerifyInSync = 0x1;
    public const uint UpdateFlagMarkInSync = 0x2;
    public const uint UpdateFlagDehydrate = 0x4;
    public const uint UpdateFlagDisableOnDemandPopulation = 0x10;

    public const uint ConvertFlagMarkInSync = 0x1;
    public const uint ConvertFlagDehydrate = 0x2;
    public const uint ConvertFlagAlwaysFull = 0x8;

    public const uint InSyncStateNotInSync = 0;
    public const uint InSyncStateInSync = 1;

    public const uint PinStateUnspecified = 0;
    public const uint PinStatePinned = 1;
    public const uint PinStateUnpinned = 2;
    public const uint SetPinFlagRecurse = 0x1;

    public const uint PlaceholderInfoBasic = 0;

    // ---- registration ----

    public const ushort HydrationPolicyFull = 2;
    public const ushort HydrationModifierNone = 0;
    public const ushort PopulationPolicyAlwaysFull = 3;
    public const uint InSyncPolicyTrackFileAll = 0x0055550F;
    public const uint HardlinkPolicyNone = 0;
    public const uint PlaceholderManagementDefault = 0;
    public const uint RegisterFlagUpdate = 0x1;
    public const uint RegisterFlagDisableOnDemandPopulationOnRoot = 0x2;
    public const uint RegisterFlagMarkInSyncOnRoot = 0x4;

    [StructLayout(LayoutKind.Sequential)]
    public struct CallbackInfo
    {
        public uint StructSize;
        public long ConnectionKey;
        public nint CallbackContext;
        public char* VolumeGuidName;
        public char* VolumeDosName;
        public uint VolumeSerialNumber;
        public long SyncRootFileId;
        public byte* SyncRootIdentity;
        public uint SyncRootIdentityLength;
        public long FileId;
        public long FileSize;
        public byte* FileIdentity;
        public uint FileIdentityLength;
        public char* NormalizedPath;
        public long TransferKey;
        public byte PriorityHint;
        public nint CorrelationVector;
        public nint ProcessInfo;
        public long RequestKey;
    }

    /// <summary>CF_CALLBACK_PARAMETERS: the union starts at 8; FetchData = Flags, RequiredFileOffset, RequiredLength, OptionalFileOffset, OptionalLength.</summary>
    [StructLayout(LayoutKind.Explicit)]
    public struct CallbackParameters
    {
        [FieldOffset(0)] public uint ParamSize;
        [FieldOffset(8)] public uint Flags;
        [FieldOffset(16)] public long RequiredFileOffset;
        [FieldOffset(24)] public long RequiredLength;
        [FieldOffset(32)] public long OptionalFileOffset;
        [FieldOffset(40)] public long OptionalLength;

        /// <summary>Rename: the target path (same place as RequiredFileOffset).</summary>
        [FieldOffset(16)] public char* RenameTargetPath;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct CallbackRegistration
    {
        public uint Type;
        public nint Callback;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct OperationInfo
    {
        public uint StructSize;
        public uint Type;
        public long ConnectionKey;
        public long TransferKey;
        public nint CorrelationVector;
        public nint SyncStatus;
        public long RequestKey;
    }

    /// <summary>CF_OPERATION_PARAMETERS: TransferData = Flags, CompletionStatus, Buffer, Offset, Length; AckDelete/AckRename = Flags, CompletionStatus.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 48)]
    public struct OperationParameters
    {
        public const uint TransferDataSize = 40;
        public const uint AckSize = 16;

        [FieldOffset(0)] public uint ParamSize;
        [FieldOffset(8)] public uint Flags;
        [FieldOffset(12)] public int CompletionStatus;
        [FieldOffset(16)] public nint Buffer;
        [FieldOffset(24)] public long Offset;
        [FieldOffset(32)] public long Length;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct FileBasicInfo
    {
        public long CreationTime;
        public long LastAccessTime;
        public long LastWriteTime;
        public long ChangeTime;
        public uint FileAttributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct FsMetadata
    {
        public FileBasicInfo BasicInfo;
        public long FileSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct PlaceholderCreateInfo
    {
        public char* RelativeFileName;
        public FsMetadata FsMetadata;
        public byte* FileIdentity;
        public uint FileIdentityLength;
        public uint Flags;
        public int Result;
        public long CreateUsn;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct SyncRegistration
    {
        public uint StructSize;
        public char* ProviderName;
        public char* ProviderVersion;
        public byte* SyncRootIdentity;
        public uint SyncRootIdentityLength;
        public byte* FileIdentity;
        public uint FileIdentityLength;
        public Guid ProviderId;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct SyncPolicies
    {
        public uint StructSize;
        public ushort HydrationPrimary;
        public ushort HydrationModifier;
        public ushort PopulationPrimary;
        public ushort PopulationModifier;
        public uint InSync;
        public uint HardLink;
        public uint PlaceholderManagement;
    }

    /// <summary>CF_PLACEHOLDER_BASIC_INFO without the identity bytes (they follow at <see cref="IdentityOffset"/>).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct PlaceholderBasicInfo
    {
        public const int IdentityOffset = 28;

        public uint PinState;
        public uint InSyncState;
        public long FileId;
        public long SyncRootFileId;
        public uint FileIdentityLength;
    }

    [LibraryImport("cldapi.dll", StringMarshalling = StringMarshalling.Utf16)]
    public static partial int CfRegisterSyncRoot(string syncRootPath, SyncRegistration* registration, SyncPolicies* policies, uint registerFlags);

    [LibraryImport("cldapi.dll", StringMarshalling = StringMarshalling.Utf16)]
    public static partial int CfUnregisterSyncRoot(string syncRootPath);

    [LibraryImport("cldapi.dll", StringMarshalling = StringMarshalling.Utf16)]
    public static partial int CfConnectSyncRoot(string syncRootPath, CallbackRegistration* callbackTable, nint callbackContext, uint connectFlags, out long connectionKey);

    [LibraryImport("cldapi.dll")]
    public static partial int CfDisconnectSyncRoot(long connectionKey);

    [LibraryImport("cldapi.dll")]
    public static partial int CfExecute(OperationInfo* operationInfo, OperationParameters* operationParameters);

    [LibraryImport("cldapi.dll")]
    public static partial int CfReportProviderProgress(long connectionKey, long transferKey, long providerProgressTotal, long providerProgressCompleted);

    [LibraryImport("cldapi.dll", StringMarshalling = StringMarshalling.Utf16)]
    public static partial int CfCreatePlaceholders(string baseDirectoryPath, PlaceholderCreateInfo* placeholderArray, uint placeholderCount, uint createFlags, out uint entriesProcessed);

    [LibraryImport("cldapi.dll")]
    public static partial int CfUpdatePlaceholder(SafeFileHandle fileHandle, FsMetadata* fsMetadata, byte* fileIdentity, uint fileIdentityLength, nint dehydrateRangeArray,
        uint dehydrateRangeCount, uint updateFlags, long* updateUsn, nint overlapped);

    [LibraryImport("cldapi.dll")]
    public static partial int CfConvertToPlaceholder(SafeFileHandle fileHandle, byte* fileIdentity, uint fileIdentityLength, uint convertFlags, long* convertUsn, nint overlapped);

    [LibraryImport("cldapi.dll")]
    public static partial int CfRevertPlaceholder(SafeFileHandle fileHandle, uint revertFlags, nint overlapped);

    [LibraryImport("cldapi.dll")]
    public static partial int CfSetInSyncState(SafeFileHandle fileHandle, uint inSyncState, uint inSyncFlags, long* inSyncUsn);

    [LibraryImport("cldapi.dll")]
    public static partial int CfSetPinState(SafeFileHandle fileHandle, uint pinState, uint pinFlags, nint overlapped);

    [LibraryImport("cldapi.dll")]
    public static partial int CfHydratePlaceholder(SafeFileHandle fileHandle, long startingOffset, long length, uint hydrateFlags, nint overlapped);

    [LibraryImport("cldapi.dll")]
    public static partial int CfDehydratePlaceholder(SafeFileHandle fileHandle, long startingOffset, long length, uint dehydrateFlags, nint overlapped);

    [LibraryImport("cldapi.dll")]
    public static partial int CfGetPlaceholderInfo(SafeFileHandle fileHandle, uint infoClass, byte* infoBuffer, uint infoBufferLength, out uint returnedLength);

    // ---- kernel32 / ntdll ----

    public const uint FileReadAttributes = 0x80;
    public const uint FileWriteAttributes = 0x100;
    public const uint FileReadData = 0x1;
    public const uint WriteDac = 0x40000;
    public const uint Delete = 0x10000;
    public const uint FileShareAll = 0x7;
    public const uint OpenExisting = 3;
    public const uint FileFlagBackupSemantics = 0x02000000;
    public const uint FileFlagOpenReparsePoint = 0x00200000;

    public const int FindExInfoBasic = 1;
    public const int FindExSearchNameMatch = 0;
    public const int FindFirstExLargeFetch = 2;

    public const sbyte PlaceholderCompatibilityExpose = 2;

    [StructLayout(LayoutKind.Sequential)]
    public struct Win32FindData
    {
        public uint FileAttributes;
        public uint CreationTimeLow;
        public uint CreationTimeHigh;
        public uint LastAccessTimeLow;
        public uint LastAccessTimeHigh;
        public uint LastWriteTimeLow;
        public uint LastWriteTimeHigh;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint Reserved0;
        public uint Reserved1;
        public fixed char FileName[260];
        public fixed char AlternateFileName[14];
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial SafeFileHandle CreateFile(string fileName, uint desiredAccess, uint shareMode, nint securityAttributes, uint creationDisposition,
        uint flagsAndAttributes, nint templateFile);

    [LibraryImport("kernel32.dll", EntryPoint = "FindFirstFileExW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial nint FindFirstFileEx(string fileName, int infoLevel, Win32FindData* findData, int searchOp, nint searchFilter, int additionalFlags);

    [LibraryImport("kernel32.dll", EntryPoint = "FindNextFileW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool FindNextFile(nint findHandle, Win32FindData* findData);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool FindClose(nint findHandle);

    /// <summary>Lets this process see placeholders as what they are (reparse points with the cloud tag) – the default may disguise them as plain files.</summary>
    [LibraryImport("ntdll.dll")]
    public static partial sbyte RtlSetProcessPlaceholderCompatibilityMode(sbyte mode);

    /// <summary>Throws an <see cref="IOException"/> with Windows' words for a failed HRESULT.</summary>
    public static void Check(int hresult, string what)
    {
        if (hresult < 0)
        {
            throw Failure(hresult, what);
        }
    }

    public static IOException Failure(int hresult, string what)
    {
        var message = Marshal.GetExceptionForHR(hresult)?.Message ?? $"0x{hresult:X8}";
        return new IOException($"{what}: {message}", hresult);
    }
}
