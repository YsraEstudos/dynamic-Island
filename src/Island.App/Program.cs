using System.Runtime.CompilerServices;
using Island.App.Shell;
using Island.Windows.Guardian;
using SysGuard;

namespace Island.App;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (ClipboardReader.RunIfRequested(args) is { } clipboardExitCode)
            return clipboardExitCode;

        if (GuardianHost.IsGuardianInvocation(args))
            return GuardianHost.Run(args);

        if (SysGuardEntry.HasMode(args))
            return SysGuardEntry.Run(args);

        return RunWpfApp();
    }

    // Isolated in a non-inlined method so worker/guardian/SysGuard modes never JIT-load WPF assemblies.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunWpfApp()
    {
        System.Windows.Media.RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;
        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }
}
