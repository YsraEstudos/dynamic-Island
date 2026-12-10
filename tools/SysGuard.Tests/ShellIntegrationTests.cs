namespace SysGuard.Tests;

using SysGuard.Connect;

public sealed class ShellIntegrationTests
{
    private const string Exe = @"C:\Program Files\SysGuard\SysGuard.exe";

    [Fact]
    public void The_command_quotes_the_path_and_the_file_placeholder()
    {
        string command = ShellIntegration.BuildCommand(Exe);

        Assert.StartsWith("\"" + Exe + "\"", command, StringComparison.Ordinal);
        Assert.EndsWith("--send \"%1\"", command, StringComparison.Ordinal);
    }

    [Fact]
    public void An_already_quoted_path_is_not_quoted_twice()
    {
        Assert.Equal("\"" + Exe + "\" --send \"%1\"", ShellIntegration.BuildCommand("\"" + Exe + "\""));
    }

    [Fact]
    public void Install_and_uninstall_toggle_the_entry()
    {
        var registry = new MemoryShellRegistry();
        var integration = new ShellIntegration(registry, Exe);

        Assert.False(integration.IsInstalled);

        Assert.True(integration.Install(out var error), error);
        Assert.True(integration.IsInstalled);
        Assert.Equal(integration.ExpectedCommand, registry.ReadCommand());
        Assert.False(integration.IsStale);

        Assert.True(integration.Uninstall(out error), error);
        Assert.False(integration.IsInstalled);
    }

    [Fact]
    public void An_entry_pointing_elsewhere_is_stale()
    {
        var registry = new MemoryShellRegistry();
        registry.Install("\"C:\\Outro\\SysGuard.exe\" --send \"%1\"", out _);

        var integration = new ShellIntegration(registry, Exe);

        Assert.True(integration.IsInstalled);
        Assert.True(integration.IsStale);

        Assert.True(integration.Install(out _));
        Assert.False(integration.IsStale);
    }

    [Fact]
    public void Uninstalling_when_absent_is_harmless()
    {
        var integration = new ShellIntegration(new MemoryShellRegistry(), Exe);

        Assert.True(integration.Uninstall(out var error), error);
        Assert.False(integration.IsInstalled);
    }

    [Fact]
    public void An_empty_path_is_refused()
    {
        Assert.Throws<ArgumentException>(() => new ShellIntegration(new MemoryShellRegistry(), " "));
        Assert.Throws<ArgumentException>(() => ShellIntegration.BuildCommand(string.Empty));
    }

    [Fact]
    public void The_menu_lives_on_files_folders_and_the_explorer_background()
    {
        // Três raízes, mesmo verbo: arquivo (*), pasta na lista (Directory) e fundo/árvore (Folder).
        Assert.Equal(
            new[]
            {
                @"Software\Classes\*\shell\GuardionConnect",
                @"Software\Classes\Directory\shell\GuardionConnect",
                @"Software\Classes\Folder\shell\GuardionConnect",
            },
            WindowsShellRegistry.MenuRootPaths);
    }

    [Fact]
    public void ResolveExecutable_points_at_a_real_executable_name()
    {
        string executable = ShellIntegration.ResolveExecutable();

        Assert.False(string.IsNullOrWhiteSpace(executable));
        Assert.EndsWith(".exe", executable, StringComparison.OrdinalIgnoreCase);
    }
}
