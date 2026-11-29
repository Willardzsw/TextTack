using System.Runtime.InteropServices;
using System.Windows.Threading;
using NLog;

namespace OverTranslate.Services;

/// <summary>
/// Swallows the user's own release of an Alt or Win key that <see cref="KeyboardInput"/> has already
/// released for them.
/// </summary>
/// <remarks>
/// <para>To send a plain Ctrl+C while the user still holds the Alt of Alt+E, the Alt is released by an
/// injected key-up. When the user's finger then leaves the key, a second Alt release arrives. Classic
/// programs ignore a release of a key that is already up, but the new Outlook (a browser engine) takes
/// it as a tap of Alt and shows its ribbon key tips. So, from just before the injected release until
/// the user's real one — at most <see cref="Window"/> — that real release is dropped here, and so are
/// the key's auto-repeats while it is held, which would otherwise put it down again behind the
/// system's back and leave it stuck once its release is dropped.</para>
///
/// <para>A low-level hook on a thread of its own, installed only while a key is armed. Keys this
/// application injects pass untouched.</para>
/// </remarks>
internal static class StrayReleaseGuard
{
    private static readonly Logger Log = LogManager.GetCurrentClassLogger();

    /// <summary>How long a release is waited for before the guard gives up and lets keys through.</summary>
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(5);

    private const int WH_KEYBOARD_LL = 13;
    private const int WM_KEYDOWN = 0x0100, WM_KEYUP = 0x0101, WM_SYSKEYDOWN = 0x0104, WM_SYSKEYUP = 0x0105;
    private const int LLKHF_INJECTED = 0x10;
    private const int VK_LMENU = 0xA4, VK_RMENU = 0xA5;

    [StructLayout(LayoutKind.Sequential)]
    private struct KBDLLHOOKSTRUCT
    {
        public int VkCode;
        public int ScanCode;
        public int Flags;
        public int Time;
        public IntPtr ExtraInfo;
    }

    private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

    // Kept in a field: Windows holds a raw pointer to this delegate.
    private static readonly LowLevelKeyboardProc Proc = HookCallback;
    private static readonly object Gate = new();

    // Hook thread only, after start.
    private static readonly HashSet<int> Armed = [];
    private static HookThread? _thread;
    private static IntPtr _hookId;
    private static DispatcherTimer? _timer;

    /// <summary>
    /// Arms the guard for these keys (Alt as VK_MENU, VK_LWIN, VK_RWIN) before their injected release
    /// is sent. Returns once the hook is in place.
    /// </summary>
    public static void Arm(IReadOnlyCollection<ushort> keys)
    {
        if (keys.Count == 0) return;

        HookThread thread;
        lock (Gate)
        {
            if (_thread?.Dispatcher is null)
            {
                _thread = new HookThread("OverTranslate stray release guard");
                _thread.Start();
            }
            thread = _thread;
        }

        try
        {
            thread.Invoke(() =>
            {
                foreach (var key in keys) Armed.Add(key);

                if (_hookId == IntPtr.Zero)
                {
                    _hookId = SetWindowsHookEx(WH_KEYBOARD_LL, Proc, GetModuleHandle(null), 0);
                    if (_hookId == IntPtr.Zero)
                    {
                        Log.Debug("Stray release guard hook failed (win32 error {Error})", Marshal.GetLastWin32Error());
                        Armed.Clear();
                        return;
                    }
                }

                _timer ??= new DispatcherTimer(DispatcherPriority.Normal, Dispatcher.CurrentDispatcher)
                {
                    Interval = Window,
                };
                _timer.Tick -= OnTimeout;
                _timer.Tick += OnTimeout;
                _timer.Stop();
                _timer.Start();
            });
        }
        catch (Exception ex)
        {
            // Without the guard the worst case is the menu hint the guard exists to prevent.
            Log.Debug(ex, "Stray release guard could not be armed");
        }
    }

    private static void OnTimeout(object? sender, EventArgs e)
    {
        Armed.Clear();
        Unhook();
    }

    private static void Unhook()
    {
        _timer?.Stop();
        if (_hookId == IntPtr.Zero) return;
        UnhookWindowsHookEx(_hookId);
        _hookId = IntPtr.Zero;
    }

    /// <summary>The key a low-level hook reports, folded onto what <see cref="Arm"/> is given.</summary>
    internal static int Normalize(int vk) => vk is VK_LMENU or VK_RMENU ? KeyboardInput.VK_MENU : vk;

    private static IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && Armed.Count > 0)
        {
            var key = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
            var vk = Normalize(key.VkCode);

            if ((key.Flags & LLKHF_INJECTED) == 0 && Armed.Contains(vk))
            {
                var message = (int)wParam;
                if (message is WM_KEYUP or WM_SYSKEYUP)
                {
                    Armed.Remove(vk);
                    if (Armed.Count == 0)
                        Dispatcher.CurrentDispatcher.BeginInvoke(() => { if (Armed.Count == 0) Unhook(); });
                    return 1;
                }

                if (message is WM_KEYDOWN or WM_SYSKEYDOWN)
                    return 1; // auto-repeat of the key still held
            }
        }

        return CallNextHookEx(_hookId, nCode, wParam, lParam);
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll")]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);
}
