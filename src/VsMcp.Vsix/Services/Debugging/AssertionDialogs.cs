using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace VsMcp.Services.Debugging
{
    internal enum AssertionButton { Abort = 3, Retry = 4, Ignore = 5 }

    internal static class AssertionDialogs
    {
        private const string DialogClass = "#32770";
        private const uint GetTextMessage = 0x000D;
        private const uint CommandMessage = 0x0111;
        private const uint BlockAndAbortIfHungOrExited = 0x0023;
        private const int MaxControls = 64;
        private const int MaxDialogs = 16;

        internal sealed class Snapshot
        {
            public IntPtr Window;
            public uint Thread;
            public string Title;
            public bool Incomplete;
            public List<string> Text = new List<string>();
            public Dictionary<AssertionButton, IntPtr> Buttons = new Dictionary<AssertionButton, IntPtr>();
            public string Handle => FormatHandle(Window);

            public JObject Describe(int pid, long startTicks)
            {
                var result = new JObject
                {
                    ["windowHandle"] = Handle,
                    ["title"] = Title,
                    ["text"] = new JArray(Text),
                    ["buttons"] = new JArray(Buttons.Keys.Select(button => button.ToString().ToLowerInvariant())),
                    ["textIncomplete"] = Incomplete,
                    ["snapshotId"] = !Incomplete && Buttons.Count != 0 ? Fingerprint(pid, startTicks) : null,
                };
                return result;
            }

            public string Fingerprint(int pid, long startTicks)
            {
                var state = new JArray(pid, startTicks, Handle, Thread, Title,
                    new JArray(Text), new JArray(Buttons.Select(item => new JArray((int)item.Key, FormatHandle(item.Value)))));
                using (var sha = SHA256.Create())
                    return Convert.ToBase64String(sha.ComputeHash(Encoding.UTF8.GetBytes(state.ToString(Formatting.None))));
            }
        }

        public static List<Snapshot> List(int pid, CancellationToken token, out bool scanIncomplete)
        {
            var windows = new List<IntPtr>();
            scanIncomplete = false;
            SetLastError(0);
            if (!EnumWindows((window, _) =>
            {
                if (IsRuntimeDialog(window, pid)) windows.Add(window);
                return windows.Count <= MaxDialogs;
            }, IntPtr.Zero) && windows.Count <= MaxDialogs)
            {
                var error = Marshal.GetLastWin32Error();
                if (error != 0) throw new Win32Exception(error);
            }

            scanIncomplete = windows.Count > MaxDialogs;
            var clock = Stopwatch.StartNew();
            var assertions = new List<Snapshot>();
            foreach (var window in windows.Take(MaxDialogs))
            {
                token.ThrowIfCancellationRequested();
                var snapshot = Read(window, pid, clock);
                if (snapshot == null) continue;
                scanIncomplete |= snapshot.Incomplete;
                if (IsAssertion(snapshot)) assertions.Add(snapshot);
            }
            return assertions;
        }

        public static Snapshot Read(IntPtr window, int pid, Stopwatch clock, int budgetMilliseconds = 500)
        {
            if (!IsRuntimeDialog(window, pid)) return null;
            var thread = WindowThread(window, pid);
            var snapshot = new Snapshot { Window = window, Thread = thread, Title = Title(window) };
            var children = new List<IntPtr>();
            EnumChildWindows(window, (child, _) =>
            {
                children.Add(child);
                return children.Count <= MaxControls;
            }, IntPtr.Zero);
            snapshot.Incomplete = children.Count > MaxControls;
            foreach (var child in children.Take(MaxControls))
            {
                if (WindowThread(child, pid) != thread || !IsWindowVisible(child) || ClassName(child) != "Static") continue;
                // Non-text static controls include the message box icon.
                var style = GetWindowLongW(child, -16) & 0x1f;
                if (style == 3 || style == 14 || style == 15) continue;
                var text = ControlText(child, clock, budgetMilliseconds);
                snapshot.Incomplete |= text == null;
                if (!string.IsNullOrEmpty(text)) snapshot.Text.Add(text);
            }
            foreach (AssertionButton button in Enum.GetValues(typeof(AssertionButton)))
            {
                var child = GetDlgItem(window, (int)button);
                if (!IsButton(child, pid, thread)) continue;
                var caption = ControlText(child, clock, budgetMilliseconds);
                snapshot.Incomplete |= caption == null;
                if (string.Equals(caption?.Replace("&", "").Trim(), button.ToString(), StringComparison.OrdinalIgnoreCase))
                    snapshot.Buttons.Add(button, child);
            }
            return WindowThread(window, pid) == thread && IsRuntimeDialog(window, pid) ? snapshot : null;
        }

        public static bool IsAssertion(Snapshot snapshot) => snapshot.Text.Any(text =>
            text.Split('\n').Select(line => line.TrimStart()).Any(line =>
                line.StartsWith("Assertion failed!", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("Debug Assertion Failed!", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("ASSERT failure in ", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("ASSERT: ", StringComparison.OrdinalIgnoreCase)));

        public static bool TryParseHandle(string handle, out IntPtr window)
        {
            window = IntPtr.Zero;
            if (handle == null || !handle.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ||
                !long.TryParse(handle.Substring(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var value) ||
                value <= 0 || (IntPtr.Size == 4 && value > uint.MaxValue)) return false;
            window = IntPtr.Size == 4 ? new IntPtr(unchecked((int)value)) : new IntPtr(value);
            return true;
        }

        public static bool CanPost(Snapshot snapshot, int pid, AssertionButton button, IntPtr control) =>
            WindowThread(snapshot.Window, pid) == snapshot.Thread && IsRuntimeDialog(snapshot.Window, pid) &&
            GetDlgItem(snapshot.Window, (int)button) == control && IsButton(control, pid, snapshot.Thread);

        public static void Post(Snapshot snapshot, IntPtr control, AssertionButton button)
        {
            // The high word of WM_COMMAND is BN_CLICKED (zero). Queue once without activating the window.
            if (!PostMessageW(snapshot.Window, CommandMessage, new IntPtr((int)button), control))
                throw new Win32Exception();
        }

        public static bool IsVisible(Snapshot snapshot, int pid) =>
            WindowThread(snapshot.Window, pid) == snapshot.Thread && IsWindowVisible(snapshot.Window);

        public static async Task<string> WaitForCloseAsync(Snapshot snapshot, int pid)
        {
            var clock = Stopwatch.StartNew();
            while (IsVisible(snapshot, pid))
            {
                if (clock.ElapsedMilliseconds >= 2000) return "dispatchedUnverified";
                await Task.Delay(25).ConfigureAwait(false);
            }
            return "dialogClosed";
        }

        private static string FormatHandle(IntPtr handle) => "0x" + handle.ToString("X");

        private static bool IsRuntimeDialog(IntPtr window, int pid)
        {
            if (WindowThread(window, pid) == 0 || !IsWindowVisible(window) || ClassName(window) != DialogClass) return false;
            var title = Title(window);
            return title == "Microsoft Visual C++ Runtime Library" || title == "Microsoft Visual C++ Debug Library";
        }

        private static bool IsButton(IntPtr window, int pid, uint thread) =>
            WindowThread(window, pid) == thread && IsWindowVisible(window) &&
            IsWindowEnabled(window) && ClassName(window) == "Button";

        private static uint WindowThread(IntPtr window, int pid)
        {
            var thread = GetWindowThreadProcessId(window, out var owner);
            return owner == (uint)pid ? thread : 0;
        }

        private static string Title(IntPtr window)
        {
            var buffer = new StringBuilder(256);
            GetWindowTextW(window, buffer, buffer.Capacity);
            return buffer.ToString();
        }

        private static string ClassName(IntPtr window)
        {
            var buffer = new StringBuilder(64);
            GetClassNameW(window, buffer, buffer.Capacity);
            return buffer.ToString();
        }

        private static string ControlText(IntPtr window, Stopwatch clock, int budgetMilliseconds)
        {
            var timeout = Math.Min(40, budgetMilliseconds - clock.ElapsedMilliseconds);
            if (timeout <= 0) return null;
            var buffer = new StringBuilder(4096);
            var result = SendMessageTimeoutW(window, GetTextMessage, new IntPtr(buffer.Capacity), buffer,
                BlockAndAbortIfHungOrExited, (uint)timeout, out var count);
            return result == IntPtr.Zero || count.ToInt64() >= buffer.Capacity - 1 ? null : buffer.ToString();
        }

        private delegate bool WindowCallback(IntPtr window, IntPtr data);

        [DllImport("kernel32.dll")]
        private static extern void SetLastError(uint error);
        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool EnumWindows(WindowCallback callback, IntPtr data);
        [DllImport("user32.dll")]
        private static extern bool EnumChildWindows(IntPtr window, WindowCallback callback, IntPtr data);
        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr window, out uint pid);
        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr window);
        [DllImport("user32.dll")]
        private static extern bool IsWindowEnabled(IntPtr window);
        [DllImport("user32.dll")]
        private static extern IntPtr GetDlgItem(IntPtr window, int controlId);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int GetClassNameW(IntPtr window, StringBuilder buffer, int capacity);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int GetWindowTextW(IntPtr window, StringBuilder buffer, int capacity);
        [DllImport("user32.dll", ExactSpelling = true)]
        private static extern int GetWindowLongW(IntPtr window, int index);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern IntPtr SendMessageTimeoutW(IntPtr window, uint message, IntPtr wParam, StringBuilder lParam,
            uint flags, uint timeout, out IntPtr result);
        [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern bool PostMessageW(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
    }
}
