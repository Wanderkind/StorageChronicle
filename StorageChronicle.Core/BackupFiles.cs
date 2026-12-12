using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace StorageChronicle.Core;

/// <summary>Where a backup file is, which file it is and what it contains, observed through one open handle.</summary>
public sealed record BackupFileIdentity(string FinalPath, uint VolumeSerial, string FileIndex, long SizeBytes, uint Links, bool IsReparsePoint);

/// <summary>
/// Handle-based observation and deletion of database backups. A file is opened once without following
/// reparse points and without sharing write or delete access, identified through that handle, hashed
/// through that handle and, only when everything matches, marked for deletion through that same handle.
/// A file replaced, moved, linked or rewritten between planning and deletion is therefore never removed.
/// </summary>
internal static class BackupFiles
{
    private const uint GenericRead = 0x80000000;
    private const uint DeleteAccess = 0x00010000;
    private const uint OpenExisting = 3;
    private const uint FlagOpenReparsePoint = 0x00200000;
    private const uint FlagSequentialScan = 0x08000000;
    private const uint AttributeReparsePoint = 0x400;

    /// <summary>Opens for reading, and for deletion when asked, while refusing other writers and deleters.</summary>
    internal static SafeFileHandle Open(string path, bool forDelete)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Backup management needs Windows file identities.");
        var handle = CreateFileW(path, GenericRead | (forDelete ? DeleteAccess : 0), (uint)FileShare.Read, IntPtr.Zero,
            OpenExisting, FlagOpenReparsePoint | FlagSequentialScan, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            int error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            throw error is 2 or 3
                ? new FileNotFoundException("The backup file no longer exists.", path)
                : new IOException($"The backup file could not be opened ({new Win32Exception(error).Message}).");
        }
        return handle;
    }

    internal static BackupFileIdentity Observe(SafeFileHandle handle)
    {
        if (!GetFileInformationByHandle(handle, out var info))
            throw new IOException("The backup file identity is unavailable (" + new Win32Exception(Marshal.GetLastPInvokeError()).Message + ").");
        var buffer = new char[1024];
        uint length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, 0);
        if (length == 0 || length >= buffer.Length)
            throw new IOException("The backup file location could not be resolved.");
        string final = new string(buffer, 0, (int)length);
        if (final.StartsWith(@"\\?\UNC\", StringComparison.Ordinal))
            final = @"\\" + final[8..];
        else if (final.StartsWith(@"\\?\", StringComparison.Ordinal))
            final = final[4..];
        ulong index = ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow;
        long size = (long)(((ulong)info.FileSizeHigh << 32) | info.FileSizeLow);
        return new(final, info.VolumeSerialNumber, index.ToString("X16"), size, info.NumberOfLinks,
            (info.FileAttributes & AttributeReparsePoint) != 0);
    }

    /// <summary>SHA-256 of the file contents, read through the given handle.</summary>
    internal static string Fingerprint(SafeFileHandle handle, CancellationToken cancellationToken)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[1 << 20];
        long offset = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int read = RandomAccess.Read(handle, buffer, offset);
            if (read == 0)
                break;
            hash.AppendData(buffer, 0, read);
            offset += read;
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    /// <summary>Observes and hashes a file without keeping it open.</summary>
    internal static (BackupFileIdentity Identity, string Fingerprint) Describe(string path, CancellationToken cancellationToken)
    {
        using var handle = Open(path, forDelete: false);
        return (Observe(handle), Fingerprint(handle, cancellationToken));
    }

    /// <summary>Marks the open file for deletion; it disappears when the handle closes.</summary>
    internal static void MarkForDeletion(SafeFileHandle handle)
    {
        var disposition = new FileDispositionInfo { DeleteFile = 1 };
        if (!SetFileInformationByHandle(handle, 4, ref disposition, (uint)Marshal.SizeOf<FileDispositionInfo>()))
            throw new IOException("The backup file could not be deleted (" + new Win32Exception(Marshal.GetLastPInvokeError()).Message + ").");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileTime { public uint Low; public uint High; }

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public FileTime CreationTime;
        public FileTime LastAccessTime;
        public FileTime LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileDispositionInfo { public byte DeleteFile; }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string fileName, uint access, uint share, IntPtr security,
        uint creation, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out ByHandleFileInformation information);

    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, [Out] char[] path, uint length, uint flags);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int informationClass,
        ref FileDispositionInfo information, uint size);
}
