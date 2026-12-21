using System.Runtime.InteropServices;

namespace Island.Windows.VirtualDesktops;

/// <summary>
/// Gates the undocumented virtual desktop COM interface to the Windows build it was verified on. Calling a slot
/// of a changed vtable can crash the process with an access violation that no catch can handle, so any other
/// build turns the feature off before any COM object is created.
/// </summary>
internal static class VirtualDesktopBuildGate
{
    public const int SupportedMajor = 10;
    public const int SupportedMinor = 0;
    public const int SupportedBuild = 26300;

    public static bool IsSupported(int major, int minor, int build) =>
        major == SupportedMajor && minor == SupportedMinor && build == SupportedBuild;

    public static unsafe bool IsCurrentBuildSupported()
    {
        try
        {
            var info = new OsVersionInfoEx { Size = Marshal.SizeOf<OsVersionInfoEx>() };
            return RtlGetVersion(ref info) == 0 && IsSupported(info.MajorVersion, info.MinorVersion, info.BuildNumber);
        }
        catch (Exception)
        {
            // ntdll is always present on Windows; if anything goes wrong, keep the feature off.
            return false;
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private unsafe struct OsVersionInfoEx
    {
        public int Size;
        public int MajorVersion;
        public int MinorVersion;
        public int BuildNumber;
        public int PlatformId;
        private fixed char _servicePack[128];
        public ushort ServicePackMajor;
        public ushort ServicePackMinor;
        public ushort SuiteMask;
        public byte ProductType;
        public byte Reserved;
    }

    [DllImport("ntdll.dll")]
    private static extern int RtlGetVersion(ref OsVersionInfoEx info);
}
