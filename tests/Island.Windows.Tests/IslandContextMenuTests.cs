using System.Windows;
using System.Windows.Controls;
using Island.App.Shell;

namespace Island.Windows.Tests;

/// <summary>
/// "Instalar atualização" must always be reachable: before any background check finds a release it is the item
/// that triggers the check-and-install flow, so hiding it would leave the user with no way to update
/// while the app was already running when the release came out.
/// </summary>
[Collection("Calendar WPF")]
public sealed class IslandContextMenuTests
{
    [Fact]
    public void InstallUpdate_IsAlwaysVisible_EvenBeforeAnyCheckFindsARelease()
    {
        WpfStaTestHost.Run(_ =>
        {
            var menu = new IslandContextMenu();
            var install = Assert.IsType<MenuItem>(menu.FindName("UpdateItem"));
            var check = Assert.IsType<MenuItem>(menu.FindName("CheckUpdateItem"));

            menu.SetUpdateAvailable(null);
            Assert.Equal(Visibility.Visible, install.Visibility);
            Assert.Equal(Visibility.Visible, check.Visibility);
            Assert.Equal("Instalar atualização", install.Header);

            menu.SetUpdateAvailable("v0.4.46");
            Assert.Equal(Visibility.Visible, install.Visibility);
            Assert.Equal("Instalar atualização (v0.4.46)", install.Header);

            menu.SetUpdateAvailable(null);
            Assert.Equal(Visibility.Visible, install.Visibility);
            Assert.Equal("Instalar atualização", install.Header);
        });
    }

    [Fact]
    public void Island_menu_has_no_Quit_action()
    {
        WpfStaTestHost.Run(_ =>
        {
            var menu = new IslandContextMenu();

            Assert.Null(menu.FindName("QuitItem"));
            Assert.DoesNotContain(menu.Items.OfType<MenuItem>(),
                item => string.Equals(item.Header?.ToString(), "Quit", StringComparison.OrdinalIgnoreCase));
        });
    }
}
