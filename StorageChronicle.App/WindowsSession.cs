using System.ComponentModel;
using System.Runtime.InteropServices;

namespace StorageChronicle.App;

/// <summary>
/// Reads the current Windows session's sign-in time the same way the DiskJanitor
/// dispatcher does (WTSQuerySessionInformation, WTSSessionInfo), so schedule
/// predictions use the same anchor. The value cannot change while the app runs.
/// </summary>
internal static class WindowsSession
{
    private static readonly object Gate = new();
    private static DateTime? _cachedSignInUtc;

    public static DateTime SignInUtc
    {
        get
        {
            lock (Gate)
            {
                _cachedSignInUtc ??= ReadSignInUtc();
                return _cachedSignInUtc.Value;
            }
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WtsInfo
    {
        public int State;
        public uint SessionId, IncomingBytes, OutgoingBytes, IncomingFrames, OutgoingFrames;
        public uint IncomingCompressedBytes, OutgoingCompressedBytes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Station;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 17)] public string Domain;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 21)] public string User;
        public long ConnectTime, DisconnectTime, LastInputTime, LogonTime, CurrentTime;
    }

    [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool WTSQuerySessionInformation(IntPtr server, int session, int kind,
        out IntPtr buffer, out int bytes);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr buffer);

    private static DateTime ReadSignInUtc()
    {
        const int CurrentSession = -1;
        const int SessionInformation = 24; // WTSSessionInfo
        if (!WTSQuerySessionInformation(IntPtr.Zero, CurrentSession, SessionInformation, out IntPtr buffer, out int bytes))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            if (bytes < Marshal.SizeOf<WtsInfo>())
                throw new InvalidOperationException("Windows returned incomplete session information.");
            var info = Marshal.PtrToStructure<WtsInfo>(buffer);
            if (info.SessionId == 0 || info.LogonTime <= 0)
                throw new InvalidOperationException("Automatic checks need an interactive Windows sign-in.");
            return DateTime.FromFileTimeUtc(info.LogonTime);
        }
        finally { WTSFreeMemory(buffer); }
    }
}
