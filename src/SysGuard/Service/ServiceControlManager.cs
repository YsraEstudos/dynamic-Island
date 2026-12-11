using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace SysGuard;

/// <summary>Read-only service state queries through the Windows Service Control Manager.</summary>
internal static class ServiceControlManager
{
    private const uint ScManagerConnect = 0x0001;
    private const uint ServiceQueryStatus = 0x0004;
    private const int ScStatusProcessInfo = 0;

    /// <summary>
    /// Returns the Win32 service state (1–7), or -1 when the service cannot be queried. In
    /// particular, an access error is not treated as STOPPED, so the watchdog cannot start a service
    /// based on an incomplete read.
    /// </summary>
    internal static int GetStateCode(string serviceName)
    {
        if (!OperatingSystem.IsWindows()) return -1;

        using var manager = OpenSCManagerW(null, null, ScManagerConnect);
        if (manager.IsInvalid) return -1;

        using var service = OpenServiceW(manager, serviceName, ServiceQueryStatus);
        if (service.IsInvalid) return -1;

        if (!QueryServiceStatusEx(
                service,
                ScStatusProcessInfo,
                out ServiceStatusProcess status,
                (uint)Marshal.SizeOf<ServiceStatusProcess>(),
                out _))
        {
            return -1;
        }

        return status.CurrentState is >= 1 and <= 7 ? (int)status.CurrentState : -1;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatusProcess
    {
        public uint ServiceType;
        public uint CurrentState;
        public uint ControlsAccepted;
        public uint Win32ExitCode;
        public uint ServiceSpecificExitCode;
        public uint CheckPoint;
        public uint WaitHint;
        public uint ProcessId;
        public uint ServiceFlags;
    }

    private sealed class ScHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        private ScHandle() : base(ownsHandle: true) { }

        protected override bool ReleaseHandle() => CloseServiceHandle(handle);
    }

    [DllImport("advapi32.dll", EntryPoint = "OpenSCManagerW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ScHandle OpenSCManagerW(string? machineName, string? databaseName, uint desiredAccess);

    [DllImport("advapi32.dll", EntryPoint = "OpenServiceW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ScHandle OpenServiceW(ScHandle manager, string serviceName, uint desiredAccess);

    [DllImport("advapi32.dll", EntryPoint = "QueryServiceStatusEx", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryServiceStatusEx(
        ScHandle service,
        int infoLevel,
        out ServiceStatusProcess buffer,
        uint bufferSize,
        out uint bytesNeeded);

    [DllImport("advapi32.dll", EntryPoint = "CloseServiceHandle", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseServiceHandle(IntPtr serviceHandle);
}
