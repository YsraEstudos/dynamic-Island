using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Island.App.Shell;

namespace Island.Windows.Tests;

[Collection("Calendar WPF")]
public sealed class FileOrbitWindowTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Orbit_renders_compatible_actions_and_selection_does_not_execute(bool reduce)
    {
        WpfStaTestHost.Run(_ =>
        {
            var window = WpfStaTestHost.KeepOffscreen(new FileOrbitWindow(["example.png"], reduce));
            try
            {
                window.Show(); window.UpdateLayout();
                Assert.True(new Typeface(window.FontFamily, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal).TryGetGlyphTypeface(out var font));
                Assert.Contains(font.FamilyNames.Values, name => name.Contains("Sora", StringComparison.OrdinalIgnoreCase));
                Assert.InRange(window.Width, 410, 430);
                Assert.InRange(window.Height, 510, 530);
                var canvas = (Canvas)window.FindName("OrbitCanvas");
                var buttons = canvas.Children.OfType<Button>().Where(b => b.Tag is Island.Core.Files.FileAction).ToArray();
                if (!reduce)
                {
                    Assert.All(buttons, button => Assert.True(button.RenderTransform.Value.IsIdentity));
                    Pump(1150);
                }
                Assert.All(buttons, button => Assert.True(button.IsHitTestVisible));
                Assert.Equal(7, buttons.Length);
                Assert.DoesNotContain(buttons, b => b.Content.ToString()!.Contains("Áudio"));
                // The desktop must remain visible and clickable between the floating actions.
                var shell = (Border)window.FindName("Shell");
                Assert.True(shell.Background is null || shell.Background.Opacity == 0);
                Assert.True(shell.BorderThickness == new Thickness(0));
                Assert.Null(canvas.Background);
                var transparent = new RenderTargetBitmap(420, 520, 96, 96, PixelFormats.Pbgra32);
                transparent.Render(window);
                byte[] rgba = new byte[420 * 520 * 4]; transparent.CopyPixels(rgba, 420 * 4, 0);
                Assert.Equal(0, rgba[3]); // No page background: only sectors and the reference's hub.
                Assert.Equal("Escolha", ((TextBlock)window.FindName("HubTitle")).Text);
                Assert.All(buttons, button =>
                {
                    Assert.Equal(520, button.Width);
                    Assert.NotNull(button.Template.FindName("ActionVisual", button));
                    Assert.NotNull(((FrameworkElement)button.Content).FindName("ActionGlyph"));
                    var sector = Assert.IsType<Island.App.Shell.RadialSectorButton>(button);
                    Assert.False(sector.Sector.FillContains(new System.Windows.Point(260, 260)));
                });
                buttons.First(b => b.Tag is Island.Core.Files.FileAction.Images).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                if (!reduce) Pump(400);
                Assert.Equal(Visibility.Visible, ((FrameworkElement)window.FindName("OptionsPanel")).Visibility);
                Assert.True(((Button)window.FindName("RunButton")).IsEnabled);
                Assert.False(window.IsRunning);
                Assert.True(window.Width >= 560);
                if (!reduce) Pump(300);
                window.UpdateLayout();
                var bitmap = new RenderTargetBitmap(576, 680, 96, 96, PixelFormats.Pbgra32);
                bitmap.Render(window);
                var bytes = new byte[576 * 680 * 4]; bitmap.CopyPixels(bytes, 576 * 4, 0);
                Assert.Contains(bytes, b => b > 180);
                if (Environment.GetEnvironmentVariable("FILE_ORBIT_PREVIEW_DIR") is { Length: > 0 } dir)
                {
                    Directory.CreateDirectory(dir);
                    var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
                    using var stream = File.Create(Path.Combine(dir, "file-orbit-options.png")); encoder.Save(stream);
                    ((Button)window.FindName("BackButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.Equal(Visibility.Visible, ((FrameworkElement)window.FindName("ActionListPanel")).Visibility);
                    if (!reduce) Pump(700);
                    window.UpdateLayout();
                    var list = new RenderTargetBitmap(576, 680, 96, 96, PixelFormats.Pbgra32); list.Render(window);
                    var listEncoder = new PngBitmapEncoder(); listEncoder.Frames.Add(BitmapFrame.Create(list));
                    using (var listStream = File.Create(Path.Combine(dir, "file-orbit-actions.png"))) listEncoder.Save(listStream);
                    ((Button)window.FindName("RadialBackButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); window.UpdateLayout();
                    if (!reduce) Pump(1150);
                    Assert.Equal(420, window.Width); Assert.Equal(520, window.Height);
                    var orbit = new RenderTargetBitmap(420, 520, 96, 96, PixelFormats.Pbgra32); orbit.Render(window);
                    var second = new PngBitmapEncoder(); second.Frames.Add(BitmapFrame.Create(orbit));
                    using var other = File.Create(Path.Combine(dir, "file-orbit.png")); second.Save(other);
                    // A checkerboard preview makes the verified alpha channel visible in image viewers.
                    var tiles = new DrawingGroup();
                    tiles.Children.Add(new GeometryDrawing(System.Windows.Media.Brushes.WhiteSmoke, null, new RectangleGeometry(new Rect(0, 0, 24, 24))));
                    tiles.Children.Add(new GeometryDrawing(System.Windows.Media.Brushes.LightGray, null, new RectangleGeometry(new Rect(0, 0, 12, 12))));
                    tiles.Children.Add(new GeometryDrawing(System.Windows.Media.Brushes.LightGray, null, new RectangleGeometry(new Rect(12, 12, 12, 12))));
                    var checker = new DrawingBrush(tiles) { TileMode = TileMode.Tile, Viewport = new Rect(0, 0, 24, 24), ViewportUnits = BrushMappingMode.Absolute };
                    var visual = new DrawingVisual();
                    using (var drawing = visual.RenderOpen()) { drawing.DrawRectangle(checker, null, new Rect(0, 0, 420, 520)); drawing.DrawImage(orbit, new Rect(0, 0, 420, 520)); }
                    var preview = new RenderTargetBitmap(420, 520, 96, 96, PixelFormats.Pbgra32); preview.Render(visual);
                    var checkedEncoder = new PngBitmapEncoder(); checkedEncoder.Frames.Add(BitmapFrame.Create(preview));
                    using var checkedStream = File.Create(Path.Combine(dir, "file-orbit-transparency.png")); checkedEncoder.Save(checkedStream);
                    buttons[1].RaiseEvent(new System.Windows.Input.MouseEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0)
                    { RoutedEvent = System.Windows.Input.Mouse.MouseEnterEvent });
                    if (!reduce) Pump(400);
                    window.UpdateLayout();
                    Assert.Equal("Duplicados", ((TextBlock)window.FindName("HubTitle")).Text);
                    var highlighted = new RenderTargetBitmap(420, 520, 96, 96, PixelFormats.Pbgra32); highlighted.Render(window);
                    using (var drawing = visual.RenderOpen()) { drawing.DrawRectangle(checker, null, new Rect(0, 0, 420, 520)); drawing.DrawImage(highlighted, new Rect(0, 0, 420, 520)); }
                    var highlightedPreview = new RenderTargetBitmap(420, 520, 96, 96, PixelFormats.Pbgra32); highlightedPreview.Render(visual);
                    var highlightedEncoder = new PngBitmapEncoder(); highlightedEncoder.Frames.Add(BitmapFrame.Create(highlightedPreview));
                    using var highlightedStream = File.Create(Path.Combine(dir, "file-orbit-highlight.png")); highlightedEncoder.Save(highlightedStream);
                }
            }
            finally { window.Close(); if (window.IsVisible) Pump(500); }
        });
    }

    [Fact]
    public void Preview_reveal_starts_on_the_island_rectangle_and_settles_on_the_hint_pill()
    {
        WpfStaTestHost.Run(_ =>
        {
            var window = WpfStaTestHost.KeepOffscreen(new FileOrbitWindow(["example.pdf"], false));
            try
            {
                var work = new Rect(0, 0, 1920, 1080);
                var anchor = new Point(960, 400);
                double top = anchor.Y - 60 - 260 * (520 - 60) / 560;
                window.PlaceAt(anchor, work, new Rect(anchor.X - 62, top, 124, 36));
                window.Show(); window.UpdateLayout();
                var pill = (Border)window.FindName("HintPill");
                Point Corner() => pill.TranslatePoint(new Point(0, 0), window);
                // The first frame sits on the island (124 x 36), not on the final 210 x 46 capsule.
                Assert.InRange(Corner().X, 128, 150);
                Assert.InRange(Corner().Y, -13, 2);
                Assert.InRange(pill.ActualWidth, 123, 180);
                Assert.InRange(pill.ActualHeight, 35, 44);
                if (Environment.GetEnvironmentVariable("FILE_ORBIT_PREVIEW_DIR") is { Length: > 0 } dir)
                {
                    Directory.CreateDirectory(dir);
                    int frame = 0;
                    void Shot()
                    {
                        window.UpdateLayout();
                        var bitmap = new RenderTargetBitmap((int)window.Width, (int)window.Height, 96, 96, PixelFormats.Pbgra32);
                        bitmap.Render(window);
                        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
                        using var stream = File.Create(Path.Combine(dir, $"reveal-{frame++:00}.png")); encoder.Save(stream);
                    }
                    Shot();
                    foreach (int wait in new[] { 100, 120, 120, 160, 300, 400 }) { Pump(wait); Shot(); }
                }
                Pump(600); window.UpdateLayout();
                Assert.InRange(Corner().X, 104, 106);
                Assert.InRange(Corner().Y, 6, 8);
                Assert.InRange(pill.ActualWidth, 209, 211);
                Assert.InRange(pill.ActualHeight, 45, 47);
            }
            finally { window.Close(); if (window.IsVisible) Pump(500); }
        });
    }

    [Fact]
    public void Drag_preview_does_not_activate_or_execute_and_drop_keeps_choices_open()
    {
        WpfStaTestHost.Run(_ =>
        {
            var window = WpfStaTestHost.KeepOffscreen(new FileOrbitWindow(["example.png"], true));
            try
            {
                window.BeginDragPreview(); window.Show();
                Assert.True(window.IsDragPreview);
                Assert.False(window.ShowActivated);
                Assert.False(window.IsRunning);
                window.CompleteDrop();
                Assert.False(window.IsDragPreview);
                Assert.True(window.IsVisible);
                Assert.False(window.IsRunning);
            }
            finally { window.Close(); }
        });
    }

    [Theory]
    [InlineData("folder", 4)]
    [InlineData("video.mp4", 5)]
    [InlineData("photo.png", 7)]
    public void Reference_sectors_have_separate_hit_regions_and_details_stay_on_the_monitor(string input, int expected)
    {
        WpfStaTestHost.Run(_ =>
        {
            var window = WpfStaTestHost.KeepOffscreen(new FileOrbitWindow([input], true));
            try
            {
                var work = new Rect(-32500, -32500, 1000, 800);
                window.PlaceAt(work.BottomRight, work); window.Show(); window.UpdateLayout();
                var canvas = (Canvas)window.FindName("OrbitCanvas");
                var buttons = canvas.Children.OfType<Button>().Where(b => b.Tag is Island.Core.Files.FileAction).ToArray();
                Assert.Equal(expected, buttons.Length);
                for (int i = 0; i < buttons.Length; i++)
                {
                    var sector = Assert.IsType<Island.App.Shell.RadialSectorButton>(buttons[i]);
                    Assert.True(new Rect(0, 0, 520, 520).Contains(sector.Sector.Bounds));
                    var target = canvas.InputHitTest(Island.App.Shell.RadialSectorButton.Polar(sector.Angle, 164));
                    Assert.Same(sector, target);
                    Assert.NotSame(sector, canvas.InputHitTest(new System.Windows.Point(260, 260)));
                    for (int j = i + 1; j < buttons.Length; j++)
                    {
                        var other = Assert.IsType<Island.App.Shell.RadialSectorButton>(buttons[j]);
                        Assert.Equal(IntersectionDetail.Empty, sector.Sector.FillContainsWithDetail(other.Sector));
                    }
                }
                Rect radial = new(window.Left, window.Top, window.Width, window.Height);
                buttons[0].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var detailBounds = new Rect(window.Left, window.Top, window.Width, window.Height);
                Assert.True(work.Contains(detailBounds), $"Expected {work} to contain {detailBounds}");
                ((Button)window.FindName("BackButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal(Visibility.Visible, ((FrameworkElement)window.FindName("ActionListPanel")).Visibility);
                ((Button)window.FindName("RadialBackButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal(radial, new Rect(window.Left, window.Top, window.Width, window.Height));
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void Animated_menu_closes_after_its_short_exit_transition()
    {
        WpfStaTestHost.Run(_ =>
        {
            var window = WpfStaTestHost.KeepOffscreen(new FileOrbitWindow(["photo.png"], false));
            window.Show(); Pump(1150); window.Close();
            Assert.True(window.IsVisible);
            Pump(500);
            Assert.False(window.IsVisible);
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Hover_updates_the_reference_hub_and_return_clears_the_previous_selection(bool reduce)
    {
        WpfStaTestHost.Run(_ =>
        {
            var window = WpfStaTestHost.KeepOffscreen(new FileOrbitWindow(["photo.png"], reduce));
            try
            {
                window.Show(); window.UpdateLayout(); if (!reduce) Pump(1150);
                var canvas = (Canvas)window.FindName("OrbitCanvas");
                var button = canvas.Children.OfType<Button>().Single(b => b.Tag is Island.Core.Files.FileAction.Duplicates);
                button.RaiseEvent(new System.Windows.Input.MouseEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0)
                { RoutedEvent = System.Windows.Input.Mouse.MouseEnterEvent });
                if (!reduce) Pump(400);
                window.UpdateLayout();
                Assert.Equal("Duplicados", ((TextBlock)window.FindName("HubTitle")).Text);
                var shape = (System.Windows.Shapes.Path)((FrameworkElement)button.Content).FindName("SectorShape");
                var activeColor = ((SolidColorBrush)shape.Fill).Color;
                Assert.Equal(((byte)255, (byte)166, (byte)107, (byte)255), (activeColor.A, activeColor.R, activeColor.G, activeColor.B));
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                if (!reduce)
                {
                    button.RaiseEvent(new System.Windows.Input.MouseEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0)
                    { RoutedEvent = System.Windows.Input.Mouse.MouseLeaveEvent });
                    Assert.Equal("Duplicados", ((TextBlock)window.FindName("HubTitle")).Text);
                    Assert.Equal(16, ((Canvas)window.FindName("FeedbackCanvas")).Children.Count);
                    Pump(400);
                }
                Assert.False(window.IsRunning);
                Assert.Equal(Visibility.Visible, ((FrameworkElement)window.FindName("OptionsPanel")).Visibility);
                ((Button)window.FindName("BackButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal(Visibility.Visible, ((FrameworkElement)window.FindName("ActionListPanel")).Visibility);
                ((Button)window.FindName("RadialBackButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                if (!reduce) Pump(1150);
                window.UpdateLayout();
                Assert.Equal("Escolha", ((TextBlock)window.FindName("HubTitle")).Text);
                Assert.Equal(System.Windows.Media.Color.FromRgb(25, 27, 32), ((SolidColorBrush)shape.Fill).Color);
            }
            finally { window.Close(); if (window.IsVisible) Pump(500); }
        });
    }

    [Fact]
    public void Sheet_tiles_segments_and_sliders_configure_without_executing()
    {
        WpfStaTestHost.Run(_ =>
        {
            var window = WpfStaTestHost.KeepOffscreen(new FileOrbitWindow(["photo.png"], true));
            try
            {
                window.Show(); window.UpdateLayout();
                var canvas = (Canvas)window.FindName("OrbitCanvas");
                var images = canvas.Children.OfType<Button>().Single(b => b.Tag is Island.Core.Files.FileAction.Images);
                images.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var segments = (System.Windows.Controls.Primitives.UniformGrid)window.FindName("FormatSegments");
                Assert.Equal(3, segments.Children.Count);
                ((Button)segments.Children[2]).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal("webp", ((ComboBox)window.FindName("FormatInput")).SelectedItem);
                ((Slider)window.FindName("WidthSlider")).Value = 1280;
                ((Slider)window.FindName("QualitySlider")).Value = 64;
                Assert.Equal("1280", ((TextBox)window.FindName("WidthInput")).Text);
                Assert.Equal("64", ((TextBox)window.FindName("QualityInput")).Text);
                ((Button)window.FindName("BackButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var tiles = (System.Windows.Controls.Primitives.UniformGrid)window.FindName("ActionTiles");
                Assert.Equal(3, tiles.Columns); Assert.Equal(7, tiles.Children.Count);
                ((Button)tiles.Children.OfType<Button>().Single(b => b.Tag is Island.Core.Files.FileAction.Index)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Contains("índice", ((TextBlock)window.FindName("ActionTitle")).Text, StringComparison.OrdinalIgnoreCase);
                Assert.False(window.IsRunning);
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void Sheet_progress_finishes_only_after_creating_a_real_zip()
    {
        string root = Path.Combine(Path.GetTempPath(), "island-sheet-" + Guid.NewGuid());
        Directory.CreateDirectory(root);
        string input = Path.Combine(root, "example.txt"); File.WriteAllText(input, "arquivo original");
        try
        {
            WpfStaTestHost.Run(_ =>
            {
                var window = WpfStaTestHost.KeepOffscreen(new FileOrbitWindow([input], true));
                try
                {
                    window.Show(); window.UpdateLayout();
                    typeof(FileOrbitWindow).GetField("_destination", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.SetValue(window, root);
                    var canvas = (Canvas)window.FindName("OrbitCanvas");
                    canvas.Children.OfType<Button>().Single(b => b.Tag is Island.Core.Files.FileAction.Package).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.False(window.IsRunning);
                    ((Button)window.FindName("RunButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    for (int i = 0; i < 100 && window.IsRunning; i++) Pump(50);
                    Assert.False(window.IsRunning);
                    Assert.Equal("Concluído", ((TextBlock)window.FindName("ResultTitle")).Text);
                    Assert.Equal(Visibility.Visible, ((FrameworkElement)window.FindName("ResultPanel")).Visibility);
                    Assert.Equal(Visibility.Visible, ((Button)window.FindName("OpenButton")).Visibility);
                    string zip = Assert.Single(Directory.GetFiles(root, "*.zip", SearchOption.AllDirectories));
                    using var archive = System.IO.Compression.ZipFile.OpenRead(zip);
                    Assert.Equal("example.txt", Assert.Single(archive.Entries).Name);
                    Assert.Equal("arquivo original", File.ReadAllText(input));
                    ((Button)window.FindName("AnotherActionButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.Equal(Visibility.Visible, ((FrameworkElement)window.FindName("ActionListPanel")).Visibility);
                }
                finally { window.Close(); }
            });
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void Send_to_peer_sector_raises_SendToPeerRequested_with_paths()
    {
        string root = Path.Combine(Path.GetTempPath(), "island-send-peer-" + Guid.NewGuid());
        Directory.CreateDirectory(root);
        string input = Path.Combine(root, "hello.txt"); File.WriteAllText(input, "oi");
        try
        {
            WpfStaTestHost.Run(_ =>
            {
                var window = WpfStaTestHost.KeepOffscreen(new FileOrbitWindow([input], true));
                try
                {
                    window.Show(); window.UpdateLayout();
                    IReadOnlyList<string>? sent = null;
                    window.SendToPeerRequested += paths => sent = paths;
                    var canvas = (Canvas)window.FindName("OrbitCanvas");
                    var button = canvas.Children.OfType<Button>().Single(b =>
                        System.Windows.Automation.AutomationProperties.GetName(b) == "Enviar para outro PC");
                    // Setor extra do radial: não é um FileAction do catálogo.
                    Assert.False(button.Tag is Island.Core.Files.FileAction);
                    button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.NotNull(sent);
                    Assert.Equal([input], sent!);
                    Assert.False(window.IsVisible);
                }
                finally { if (window.IsVisible) window.Close(); }
            });
        }
        finally { Directory.Delete(root, true); }
    }

    private static void Pump(int milliseconds)
    {
        var frame = new System.Windows.Threading.DispatcherFrame();
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(milliseconds) };
        timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
        timer.Start(); System.Windows.Threading.Dispatcher.PushFrame(frame);
    }
}
