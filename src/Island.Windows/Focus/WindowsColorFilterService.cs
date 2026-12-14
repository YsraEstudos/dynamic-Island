using System.Runtime.InteropServices;
using Island.Core.Abstractions;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;

namespace Island.Windows.Focus;

/// <summary>
/// Turns the Windows <b>inverted</b> color filter on and off.
///
/// Writing the registry alone does not apply the filter (the settings UI also has to be told), and the
/// Win+Ctrl+C shortcut is off by default on Windows 11. So the working sequence, verified on a real machine, is:
/// remember the current state, select the inverted filter (FilterType 1) and enable the shortcut
/// (HotkeyEnabled 1), then send a real Win+Ctrl+C through SendInput — the OS toggles the filter itself and
/// writes Active/Configuration. Restore sends the shortcut again when needed and puts every captured
/// registry value back, including the shortcut setting.
/// </summary>
public sealed class WindowsColorFilterService(ILogger<WindowsColorFilterService>? log = null) : IColorFilterService
{
    private const string ColorFilteringKeyPath = @"Software\Microsoft\ColorFiltering";
    private const string AccessibilityKeyPath = @"Software\Microsoft\Windows NT\CurrentVersion\Accessibility";
    internal const int InvertedFilterType = 1;

    public ColorFilterState GetState()
    {
        int active = ReadInt("Active") ?? 0;
        int filterType = ReadInt("FilterType") ?? 0;
        int hotkeyEnabled = ReadInt("HotkeyEnabled") ?? 0;
        string configuration = ReadString(AccessibilityKeyPath, "Configuration") ?? string.Empty;
        return new ColorFilterState(active != 0, filterType, hotkeyEnabled, configuration);
    }

    public void ApplyInverted()
    {
        ColorFilterState before = GetState();
        WriteInt("FilterType", InvertedFilterType);
        WriteInt("HotkeyEnabled", 1);

        // A filter is already on: cycle it off and back on so the newly selected type is the one applied.
        if (before.Active)
        {
            Toggle();
            WaitForActive(active: false);
        }

        Toggle();
        WaitForActive(active: true);
    }

    public void Restore(ColorFilterState previous)
    {
        // The shortcut must work to toggle, whatever the user had it set to before the punishment.
        WriteInt("HotkeyEnabled", 1);
        ColorFilterState current = GetState();

        if (previous.Active && !current.Active)
        {
            if (current.FilterType != previous.FilterType) WriteInt("FilterType", previous.FilterType);
            Toggle();
            WaitForActive(active: true);
        }
        else if (!previous.Active && current.Active)
        {
            Toggle();
            WaitForActive(active: false);
        }
        else if (previous.Active && current.Active && current.FilterType != previous.FilterType)
        {
            Toggle();
            WaitForActive(active: false);
            WriteInt("FilterType", previous.FilterType);
            Toggle();
            WaitForActive(active: true);
        }

        WriteInt("FilterType", previous.FilterType);
        WriteInt("HotkeyEnabled", previous.HotkeyEnabled);
        WriteString(AccessibilityKeyPath, "Configuration", previous.Configuration);
    }

    /// <summary>Waits briefly for the OS to reflect a toggle in the registry. This only runs on punish/restore.</summary>
    private void WaitForActive(bool active)
    {
        for (int attempt = 0; attempt < 30; attempt++)
        {
            if (GetState().Active == active) return;
            Thread.Sleep(100);
        }
        log?.LogWarning("Color filter did not reach Active={Active} after the toggle shortcut.", active);
    }

    private void Toggle()
    {
        const ushort VK_LWIN = 0x5B;
        const ushort VK_CONTROL = 0x11;
        const ushort VK_C = 0x43;
        const uint KEYEVENTF_KEYUP = 0x0002;

        Input[] inputs =
        [
            new() { Type = 1, Data = new InputData { Keyboard = new KeyboardInput { Vk = VK_LWIN } } },
            new() { Type = 1, Data = new InputData { Keyboard = new KeyboardInput { Vk = VK_CONTROL } } },
            new() { Type = 1, Data = new InputData { Keyboard = new KeyboardInput { Vk = VK_C } } },
            new() { Type = 1, Data = new InputData { Keyboard = new KeyboardInput { Vk = VK_C, Flags = KEYEVENTF_KEYUP } } },
            new() { Type = 1, Data = new InputData { Keyboard = new KeyboardInput { Vk = VK_CONTROL, Flags = KEYEVENTF_KEYUP } } },
            new() { Type = 1, Data = new InputData { Keyboard = new KeyboardInput { Vk = VK_LWIN, Flags = KEYEVENTF_KEYUP } } },
        ];

        uint sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Input>());
        if (sent != inputs.Length)
        {
            log?.LogWarning("SendInput(Win+Ctrl+C) sent {Sent} of {Expected} inputs (error {Error}).", sent, inputs.Length, Marshal.GetLastWin32Error());
        }
    }

    private static int? ReadInt(string name)
    {
        using var key = Registry.CurrentUser.OpenSubKey(ColorFilteringKeyPath);
        return key?.GetValue(name) as int?;
    }

    private static string? ReadString(string keyPath, string name)
    {
        using var key = Registry.CurrentUser.OpenSubKey(keyPath);
        return key?.GetValue(name) as string;
    }

    private static void WriteInt(string name, int value)
    {
        using var key = Registry.CurrentUser.CreateSubKey(ColorFilteringKeyPath);
        key.SetValue(name, value, RegistryValueKind.DWord);
    }

    private static void WriteString(string keyPath, string name, string value)
    {
        using var key = Registry.CurrentUser.CreateSubKey(keyPath);
        key.SetValue(name, value, RegistryValueKind.String);
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, Input[] inputs, int size);

    [StructLayout(LayoutKind.Sequential)]
    private struct Input
    {
        public uint Type;
        public InputData Data;
    }

    // Sized like the largest INPUT union member (MOUSEINPUT): user32 rejects the call when the size is wrong.
    [StructLayout(LayoutKind.Explicit, Size = 32)]
    private struct InputData
    {
        [FieldOffset(0)] public KeyboardInput Keyboard;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardInput
    {
        public ushort Vk;
        public ushort Scan;
        public uint Flags;
        public uint Time;
        public nuint ExtraInfo;
    }
}
