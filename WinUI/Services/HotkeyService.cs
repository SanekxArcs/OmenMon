using System.Runtime.InteropServices;
using System.Text.Json.Serialization;
using Windows.System;

namespace OmenMon.WinUI.Services;

// Values match the MOD_* flags of RegisterHotKey
[Flags]
public enum HotkeyModifiers { None = 0, Alt = 1, Ctrl = 2, Shift = 4, Win = 8 }

public sealed record Hotkey(HotkeyModifiers Modifiers, VirtualKey Key) {

    // A plain key (or Shift + key) would be taken away from every other
    // application, so only the function keys may go without a modifier
    [JsonIgnore]
    public bool IsAllowed =>
        (Modifiers & ~HotkeyModifiers.Shift) != 0 || Key is >= VirtualKey.F1 and <= VirtualKey.F24;

    public override string ToString() => Prefix(Modifiers) + KeyName(Key);

    public static string Prefix(HotkeyModifiers modifiers) {
        string text = "";
        foreach(var flag in new[] { HotkeyModifiers.Ctrl, HotkeyModifiers.Alt, HotkeyModifiers.Shift, HotkeyModifiers.Win })
            if(modifiers.HasFlag(flag))
                text += flag + "+";
        return text;
    }

    private static string KeyName(VirtualKey key) {
        if(key is >= VirtualKey.Number0 and <= VirtualKey.Number9)
            return ((char) key).ToString();
        if(key is >= VirtualKey.NumberPad0 and <= VirtualKey.NumberPad9)
            return "Num " + (key - VirtualKey.NumberPad0);
        if(Enum.IsDefined(key))
            return key.ToString();
        // Punctuation keys have no VirtualKey name; the top bit marks a dead key
        uint c = MapVirtualKey((uint) key, 2) & 0x7FFFFFFF;
        return c > ' ' ? ((char) c).ToString() : $"Key {(int) key}";
    }

    [DllImport("user32.dll", EntryPoint = "MapVirtualKeyW")]
    private static extern uint MapVirtualKey(uint code, uint mapType);

}

// System-wide shortcuts that switch to a profile. They are registered on a
// message-only window, so they work with the main window hidden or never opened.
// Used from the UI thread only: its message loop delivers WM_HOTKEY.
public sealed class HotkeyService : IDisposable {

    private const int WM_HOTKEY = 0x0312;
    private const int GWLP_WNDPROC = -4;
    private const uint MOD_NOREPEAT = 0x4000;
    private static readonly IntPtr HWND_MESSAGE = -3;

    private delegate IntPtr WndProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

    private readonly ProfileService profiles;
    private readonly WndProc proc;   // Kept in a field so it is not collected
    private readonly IntPtr previousProc;
    private readonly IntPtr hwnd;

    private readonly Dictionary<int, (string ProfileId, Hotkey Hotkey)> registered = new();
    private readonly HashSet<string> failed = new();

    // While a shortcut is being recorded, registered ones go here instead of switching
    public Action<Hotkey>? Recorder { get; set; }

    public HotkeyService(ProfileService profiles) {
        this.profiles = profiles;
        proc = OnMessage;
        hwnd = CreateWindowEx(0, "STATIC", "OmenMon Hotkeys", 0, 0, 0, 0, 0, HWND_MESSAGE, 0, 0, 0);
        if(hwnd != 0)
            previousProc = SetWindowLongPtr(hwnd, GWLP_WNDPROC, Marshal.GetFunctionPointerForDelegate(proc));
    }

    // True if Windows refused the profile's shortcut, usually because another application has it
    public bool IsFailed(string profileId) => failed.Contains(profileId);

    // Brings the registered shortcuts in line with the profile settings
    public void Sync() {
        var wanted = profiles.Settings.Profiles
            .Where(p => p.Hotkey != null)
            .Select(p => (ProfileId: p.Id, Hotkey: p.Hotkey!))
            .ToList();
        if(failed.Count == 0 && wanted.SequenceEqual(registered.OrderBy(r => r.Key).Select(r => r.Value)))
            return;

        Clear();
        for(int id = 0; id < wanted.Count; id++) {
            var (profileId, hotkey) = wanted[id];
            if(hwnd != 0 && hotkey.IsAllowed
                && RegisterHotKey(hwnd, id, (uint) hotkey.Modifiers | MOD_NOREPEAT, (uint) hotkey.Key))
                registered[id] = wanted[id];
            else
                failed.Add(profileId);
        }
    }

    private void Clear() {
        foreach(int id in registered.Keys)
            UnregisterHotKey(hwnd, id);
        registered.Clear();
        failed.Clear();
    }

    private IntPtr OnMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam) {
        if(message != WM_HOTKEY)
            return CallWindowProc(previousProc, window, message, wParam, lParam);
        // An exception must not cross into native code
        try {
            if(registered.TryGetValue((int) wParam, out var entry)) {
                if(Recorder != null)
                    Recorder(entry.Hotkey);
                else
                    profiles.Choose(entry.ProfileId);
            }
        } catch(Exception e) {
            CrashLog.Write("Hotkey", e);
        }
        return 0;
    }

    public void Dispose() {
        Clear();
        if(hwnd != 0)
            DestroyWindow(hwnd);
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hwnd, int id, uint modifiers, uint key);

    [DllImport("user32.dll")]
    private static extern bool UnregisterHotKey(IntPtr hwnd, int id);

    [DllImport("user32.dll", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowEx(uint exStyle, string className, string windowName, uint style,
        int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hwnd);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hwnd, int index, IntPtr value);

    [DllImport("user32.dll", EntryPoint = "CallWindowProcW")]
    private static extern IntPtr CallWindowProc(IntPtr previous, IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

}
