using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Automation;

namespace Routines.Windows.Interop;

internal static class InputAndUiHelper
{
    private const int INPUT_KEYBOARD = 1;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const uint KEYEVENTF_UNICODE = 0x0004;
    private const int SW_RESTORE = 9;

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public int type;
        public INPUTUNION u;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct INPUTUNION
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    public static bool FocusProcessWindow(string processNameOrAlias)
    {
        var clean = Path.GetFileNameWithoutExtension(processNameOrAlias.Trim());
        var candidates = Process.GetProcesses()
            .Where(p => p.MainWindowHandle != IntPtr.Zero &&
                        p.ProcessName.Contains(clean, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(p => p.StartTimeSafe())
            .ToList();

        var target = candidates.FirstOrDefault();
        if (target is null) return false;

        if (IsIconic(target.MainWindowHandle))
            ShowWindow(target.MainWindowHandle, SW_RESTORE);
        return SetForegroundWindow(target.MainWindowHandle);
    }

    private static DateTime StartTimeSafe(this Process p)
    {
        try { return p.StartTime; } catch { return DateTime.MinValue; }
    }

    public static void SendText(string text, bool pressEnter)
    {
        var inputs = new List<INPUT>(text.Length * 2 + 2);
        foreach (var ch in text)
        {
            if (ch == '\r') continue;
            if (ch == '\n')
            {
                AddVkPress(inputs, 0x0D);
                continue;
            }
            inputs.Add(new INPUT
            {
                type = INPUT_KEYBOARD,
                u = new INPUTUNION { ki = new KEYBDINPUT { wScan = ch, dwFlags = KEYEVENTF_UNICODE } }
            });
            inputs.Add(new INPUT
            {
                type = INPUT_KEYBOARD,
                u = new INPUTUNION { ki = new KEYBDINPUT { wScan = ch, dwFlags = KEYEVENTF_UNICODE | KEYEVENTF_KEYUP } }
            });
        }
        if (pressEnter) AddVkPress(inputs, 0x0D);

        if (inputs.Count > 0)
            SendInput((uint)inputs.Count, inputs.ToArray(), Marshal.SizeOf<INPUT>());
    }

    public static bool SendHotkeyChord(string chordSequence)
    {
        // Supports sequences like "Ctrl+K Ctrl+O" or single chords like "Ctrl+Shift+P" or "Enter"
        var chords = chordSequence.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (chords.Length == 0) return false;

        foreach (var chord in chords)
        {
            var keys = chord.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var vks = new List<ushort>();
            foreach (var k in keys)
            {
                if (!TryParseVirtualKey(k, out var vk)) return false;
                vks.Add(vk);
            }

            var inputs = new List<INPUT>();
            foreach (var vk in vks)
                inputs.Add(new INPUT { type = INPUT_KEYBOARD, u = new INPUTUNION { ki = new KEYBDINPUT { wVk = vk } } });
            for (int i = vks.Count - 1; i >= 0; i--)
                inputs.Add(new INPUT { type = INPUT_KEYBOARD, u = new INPUTUNION { ki = new KEYBDINPUT { wVk = vks[i], dwFlags = KEYEVENTF_KEYUP } } });

            SendInput((uint)inputs.Count, inputs.ToArray(), Marshal.SizeOf<INPUT>());
            if (chords.Length > 1) Thread.Sleep(120);
        }
        return true;
    }

    public static (bool Ok, string Message) ClickOrFillElement(string? processName, string elementName, string? valueToSet)
    {
        AutomationElement? root = null;
        if (!string.IsNullOrWhiteSpace(processName))
        {
            var clean = Path.GetFileNameWithoutExtension(processName.Trim());
            var proc = Process.GetProcesses()
                .FirstOrDefault(p => p.MainWindowHandle != IntPtr.Zero &&
                                     p.ProcessName.Contains(clean, StringComparison.OrdinalIgnoreCase));
            if (proc is not null)
                root = AutomationElement.FromHandle(proc.MainWindowHandle);
        }

        if (root is null)
        {
            var fg = GetForegroundWindow();
            if (fg == IntPtr.Zero) return (false, "No foreground window available");
            root = AutomationElement.FromHandle(fg);
        }

        var cond = new OrCondition(
            new PropertyCondition(AutomationElement.NameProperty, elementName),
            new PropertyCondition(AutomationElement.AutomationIdProperty, elementName));

        var found = root.FindFirst(TreeScope.Descendants, cond);
        if (found is null)
        {
            // Fallback: substring case-insensitive scan across interactive descendants (capped for responsiveness)
            var all = root.FindAll(TreeScope.Descendants, System.Windows.Automation.Condition.TrueCondition);
            for (int i = 0; i < Math.Min(all.Count, 500); i++)
            {
                var name = all[i].Current.Name;
                if (!string.IsNullOrEmpty(name) && name.Contains(elementName, StringComparison.OrdinalIgnoreCase))
                {
                    found = all[i];
                    break;
                }
            }
        }

        if (found is null)
            return (false, $"UI element '{elementName}' not found");

        if (valueToSet is not null && found.TryGetCurrentPattern(ValuePattern.Pattern, out var valPat))
        {
            ((ValuePattern)valPat).SetValue(valueToSet);
            return (true, $"Set '{found.Current.Name}' value");
        }

        if (found.TryGetCurrentPattern(InvokePattern.Pattern, out var invPat))
        {
            ((InvokePattern)invPat).Invoke();
            return (true, $"Invoked UI element '{found.Current.Name}'");
        }

        if (found.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var selPat))
        {
            ((SelectionItemPattern)selPat).Select();
            return (true, $"Selected UI element '{found.Current.Name}'");
        }

        found.SetFocus();
        return (true, $"Focused UI element '{found.Current.Name}'");
    }

    private static void AddVkPress(List<INPUT> list, ushort vk)
    {
        list.Add(new INPUT { type = INPUT_KEYBOARD, u = new INPUTUNION { ki = new KEYBDINPUT { wVk = vk } } });
        list.Add(new INPUT { type = INPUT_KEYBOARD, u = new INPUTUNION { ki = new KEYBDINPUT { wVk = vk, dwFlags = KEYEVENTF_KEYUP } } });
    }

    private static bool TryParseVirtualKey(string token, out ushort vk)
    {
        vk = 0;
        var t = token.Trim().ToUpperInvariant();
        switch (t)
        {
            case "CTRL": case "CONTROL": vk = 0x11; return true;
            case "ALT": case "MENU": vk = 0x12; return true;
            case "SHIFT": vk = 0x10; return true;
            case "WIN": case "LWIN": vk = 0x5B; return true;
            case "ENTER": case "RETURN": vk = 0x0D; return true;
            case "TAB": vk = 0x09; return true;
            case "ESC": case "ESCAPE": vk = 0x1B; return true;
            case "SPACE": vk = 0x20; return true;
            case "BACK": case "BACKSPACE": vk = 0x08; return true;
            case "DEL": case "DELETE": vk = 0x2E; return true;
            case "UP": vk = 0x26; return true;
            case "DOWN": vk = 0x28; return true;
            case "LEFT": vk = 0x25; return true;
            case "RIGHT": vk = 0x27; return true;
            case "/": case "SLASH": vk = 0xBF; return true;
        }
        if (t.Length == 1 && t[0] is >= 'A' and <= 'Z') { vk = t[0]; return true; }
        if (t.Length == 1 && t[0] is >= '0' and <= '9') { vk = t[0]; return true; }
        if (t.StartsWith('F') && int.TryParse(t[1..], out var fn) && fn is >= 1 and <= 24)
        {
            vk = (ushort)(0x6F + fn);
            return true;
        }
        return false;
    }
}
