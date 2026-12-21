using System.Diagnostics;
using System.Globalization;
using System.IO;
using Island.App.Audio;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using Island.App.Composition;
using Island.App.Diagnostics;
using Island.App.Shell;
using Island.App.ViewModels;
using Island.App.Widgets;
using Island.Core.Abstractions;
using Island.Core.Application;
using Island.Core.Clipboard;
using Island.Core.Capture;
using Island.Core.Pomodoro;
using Island.Core.Progress;
using Island.Core.Tasks;
using Island.Windows.Focus;
using Island.Windows.Input;
using Island.Windows.Pomodoro;
using Island.Core.Configuration;
using Island.Core.Fakes;
using Island.Core.GameNotes;
using Island.Core.Mental;
using Island.Core.Models;
using Island.Core.Notes;
using Island.Core.Performance;
using Island.Windows.Configuration;
using Island.Windows.Display;
using Island.Windows.Guardian;
using Island.Windows.Mental;
using Island.Windows.Phone;
using Island.Windows.Shell;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;
using Serilog;
using MessageBox = System.Windows.MessageBox;

namespace Island.App;

public partial class App : System.Windows.Application
{

    /// <summary>Demo: a looping fake playlist plus periodic volume changes, so every state can be seen without real media.</summary>
    private void StartDemo(IServiceProvider sp)
    {
        var media = sp.GetRequiredService<FakeMediaService>();
        var vol = sp.GetRequiredService<FakeVolumeService>();
        var progress = sp.GetRequiredService<FakeProgressFeed>();
        media.SetPlaylist(
            new MediaInfo("Blue Hour", "Nova Coast", null, true, TimeSpan.FromSeconds(83), TimeSpan.FromSeconds(214), "demo"),
            new MediaInfo("Glass Tides", "Nova Coast", null, true, TimeSpan.Zero, TimeSpan.FromSeconds(187), "demo"));
        var hist = sp.GetRequiredService<ClipboardHistory>();
        hist.Add(ClipboardItem.FromText("Meet at the studio at four. Bring the new cut."));
        hist.Add(ClipboardItem.FromText("#1219ED"));
        hist.Add(ClipboardItem.FromText("https://weeknight.kitchen/nachos"));
        hist.Add(ClipboardItem.FromText("A better clipboard?"));
        int n = 0;
        _demoTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _demoTimer.Tick += (_, _) =>
        {
            n++;
            media.Tick(TimeSpan.FromSeconds(1));
            if (n % 30 == 5) coordinatorNotice("Caps Lock ativado", "Letras maiúsculas", NoticeGlyphs.CapsOn);
            if (n % 30 == 10) coordinatorNotice("Caps Lock desativado", "Letras minúsculas", NoticeGlyphs.CapsOff);
            if (n % 30 == 15) coordinatorNotice("Bluetooth conectado", "Fones de ouvido", NoticeGlyphs.BluetoothOn);
            if (n % 30 == 20) coordinatorNotice("Bluetooth desconectado", "Fones de ouvido", NoticeGlyphs.BluetoothOff);
            if (n % 30 == 25) coordinatorNotice("USB conectado", "Dispositivo de armazenamento", NoticeGlyphs.UsbOn);
            if (n % 30 == 0) coordinatorNotice("USB removido", "Dispositivo de armazenamento", NoticeGlyphs.UsbOff);
            if (n % 12 == 0) vol.SetLevel(vol.Current.Level >= 90 ? 30 : vol.Current.Level + 15);
            if (n % 40 == 0) _ = media.NextAsync();
            // Demo task: climbs from 0 to 100 in about 12 s, then finishes. A new id every 30 s cycle.
            int step = n % 30;
            string taskId = $"demo-{n / 30}";
            if (step == 1) progress.Push(new ProgressUpdate(taskId, "Cortar: aula.mp4", "Corte", ProgressState.Running, 0.0, null, "SuperPrograma"));
            else if (step is >= 2 and <= 13) progress.Push(new ProgressUpdate(taskId, "Cortar: aula.mp4", "Corte", ProgressState.Running, (step - 1) * 100.0 / 12.0, null, "SuperPrograma"));
            else if (step == 14) progress.Push(new ProgressUpdate(taskId, "Cortar: aula.mp4", "Corte", ProgressState.Done, 100.0, "Corte concluído", "SuperPrograma"));
        };
        _demoTimer.Start();

        void coordinatorNotice(string title, string subtitle, string glyph) =>
            sp.GetRequiredService<IslandCoordinator>().Post(new IslandEvent.NoticeRaised(new Notice(title, subtitle, glyph)));
    }

    /// <summary>Parses <c>--soak</c> (10 minutes) or <c>--soak=minutes</c>. Returns null when no soak run is requested.</summary>
    private static TimeSpan? ParseSoak(string[] args)
    {
        const double DefaultMinutes = 10;
        foreach (string arg in args)
        {
            if (arg == "--soak") return TimeSpan.FromMinutes(DefaultMinutes);
            if (!arg.StartsWith("--soak=", StringComparison.OrdinalIgnoreCase)) continue;

            string value = arg["--soak=".Length..];
            if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double minutes)
                && minutes > 0 && minutes <= 24 * 60)
            {
                return TimeSpan.FromMinutes(minutes);
            }

            Log.Warning("Invalid --soak value '{Value}'; using {Default} minutes", value, DefaultMinutes);
            return TimeSpan.FromMinutes(DefaultMinutes);
        }
        return null;
    }

}
