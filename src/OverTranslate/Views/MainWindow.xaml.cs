using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Windows;
using System.Windows.Forms;
using System.Windows.Interop;
using NLog;
using OverTranslate.Layout;
using OverTranslate.Services;
using OverTranslate.Services.Ocr;
using OverTranslate.Views.Capture;
using OverTranslate.Views.Overlay;
using OverTranslate.Views.Realtime;
using OverTranslate.Views.Settings;
using OverTranslate.Views.Shell;
using OverTranslate.Views.Translation;

namespace OverTranslate.Views;

public partial class MainWindow : Window
{
    private static readonly Logger Log = LogManager.GetCurrentClassLogger();

    private NotifyIcon? _notifyIcon;
    private TrayMenuWindow? _trayMenu;
    private GlobalHotkey? _hotkey;
    private GlobalHotkey? _windowHotkey;
    private GlobalHotkey? _realtimePauseHotkey;
    private GlobalHotkey? _quickLookupHotkey;
    private GlobalHotkey? _quickTranslateHotkey;
    private GlobalHotkey? _quickAppendHotkey;
    private GlobalHotkey? _pinHotkey;
    private GlobalHotkey? _stickyNoteHotkey;
    private GlobalHotkey? _stickyNoteNewHotkey;
    private GlobalAuxiliaryHotkeys? _auxiliaryHotkeys;
    private OverlayWindow? _overlayWindow;
    private ScreenCaptureWindow? _captureWindow;
    private ToolbarWindow? _toolbarWindow;
    private AnnotationPanelWindow? _annotationPanel; // only while 標記 is on
    private AnnotationShortcutHook? _annotationKeys;  // likewise

    // Which tool 標記 has in hand. Reset by every new capture and kept nowhere else: what it is for
    // is closing the panel and reopening it inside one capture without putting the tool down. The
    // colour and the widths are preferences and live in CaptureSettings.Annotation instead.
    private Models.AnnotationTool _annotationTool = AnnotationPanelWindow.DefaultTool;
    private GlobalEscapeHook? _escapeHook; // lives for the whole capture session, see CloseAll
    private CaptureKeyHook? _copyKeys;     // Ctrl+C = 截圖, while the toolbar is up
    private CaptureKeyHook? _captureKeys;  // F5 = 重新截圖, Ctrl+A = 全螢幕, for the whole capture
    private bool _refreshingCapture;
    private SystemRecoveryYield? _recoveryYield; // same lifetime; lets Task Manager out from under the layers
    private CancellationTokenSource? _sessionCts; // cancelled on teardown so abandoned work stops
    private EventHandler? _overlayClosedHandler; // tracked so we can detach before re-translate
    // Recognition and translation are not owned here — see AppServices. This window is one of two
    // callers, not the holder, and the call sites below name AppServices directly so that reading
    // any one of them shows where the engine comes from.

    // The voice for the capture toolbar's speak button. Its own instance rather than the
    // translation page's: the two are separate places with separate stop buttons, and one shared
    // player would have the page's speaker silently stop a capture that is still reading.
    private readonly TtsService _tts = new();

    // Kept alive so toolbar translate can re-run OCR/translation on the current selection
    private List<OcrTextBlock> _lastOcrBlocks = [];

    // The ungrouped lines of the recognition that produced Blocks, for 表格識別 on 複製文字. Keyed by
    // the very list so a reused recognition still finds its lines and nothing else can.
    private (List<OcrTextBlock> Blocks, List<OcrTextBlock> Lines)? _ocrLines;

    // Shared by 翻譯 and 複製原文: both recognise the same crop with the same arguments.
    private readonly CaptureOcrReuse _ocrReuse = new();

    // What the translator answered, one entry per group. Copying, the translation window and the
    // toolbar read this, and they must keep reading it: placement below may cut a group up so that
    // each source line gets its own share on screen, and a sentence handed back to the user in
    // pieces is a worse answer than the one it was translated as.
    private List<TranslatedBlock> _lastTranslatedBlocks = [];

    // The same translation after placement, with the colours sampled from underneath each of these
    // boxes. This is what the overlay draws, and the only list whose indices line up with it.
    private List<TranslatedBlock> _lastColoredBlocks = [];

    // Built alongside those colours and kept with them, so the overlay restored after a failed
    // re-translation is the overlay that was there — bubble backgrounds included.
    private CaptureBubbleBackdrop? _lastBackdrop;
    private double _lastSelPhysLeft;
    private double _lastSelPhysTop;
    private double _lastSelPhysWidth;
    private double _lastSelPhysHeight;
    private bool _lastVerticalText;
    // The target those bubbles are in. Restoring them after a failed re-translation into another
    // target used to draw them in the new target's font and punctuation forms — Japanese columns
    // in Segoe UI, once the new target was one set across (#315).
    private string _lastTargetLang = "";
    private int _selectionSessionId;

    public MainWindow()
    {
        InitializeComponent();
    }

    /// <summary>
    /// A few seconds after start, once the startup work is out of the way: see
    /// <see cref="ScreenCaptureWindow.WarmUp"/>. Skipped when a capture got there first — that one
    /// has done the same work for real.
    /// </summary>
    private void WarmUpCaptureSoon()
    {
        var timer = new System.Windows.Threading.DispatcherTimer(
            System.Windows.Threading.DispatcherPriority.ApplicationIdle, Dispatcher)
        {
            Interval = TimeSpan.FromSeconds(3),
        };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (_capturedOnce || HasActiveSession) return;
            try { ScreenCaptureWindow.WarmUp(); }
            catch (Exception ex) { Log.Warn(ex, "Warming up the capture window failed"); }
        };
        timer.Start();
    }

    /// <summary>Whether a capture has been started in this process.</summary>
    private bool _capturedOnce;

    public void InitializeApp()
    {
        var helper = new WindowInteropHelper(this);
        helper.EnsureHandle();

        // The service reports every end of playback — natural, failed, or stopped — and the toolbar
        // button has to come back from ⏹ to the speaker whichever it was. Start is reflected on the
        // press instead, so the icon does not wait on the fetch.
        _tts.StateChanged += (_, _) => _toolbarWindow?.SetSpeaking(_tts.IsActive);

        InitNotifyIcon();
        Views.Pin.PinWindow.EditRequested += pin => Dispatcher.Invoke(() => _ = EditPinAsync(pin));
        RegisterHotkey();
        MouseEnhanceService.Instance.Apply(SettingsService.Instance.Current.MouseEnhance);
        StartupService.MigrateLegacyEntry();
        Views.StickyNote.StickyNoteManager.RestoreAll();
        Views.StickyNote.StickyNoteManager.WarmUp();
        TopmostKeeper.Start(() => _captureWindow is not null);
        IdleMemory.Busy = () => _captureWindow is not null;
        WarmUpCaptureSoon();
        ShowStartupBalloon();
        _ = CheckForUpdateOnStartupAsync();

        // The one thing about a realtime session that has to reach the user outside this
        // application: the window they were watching closed, so the session is over and they are
        // looking at whatever was behind it.
        RealtimeSessionController.Instance.SessionEnded += OnRealtimeSessionEnded;

        // A session composes the monitor without this application's overlays and cannot be told
        // about a window created after it started, so a popup left up would be read back into the
        // subtitles — see OnQuickLookupHotkeyPressed, which is the half that keeps a new one out.
        RealtimeSessionController.Instance.StateChanged += OnRealtimeStateChanged;

        // Starts in the tray, as the startup notice says. The window opens from the tray, a
        // shortcut, or launching the program again while it runs.
    }

    private void OnRealtimeStateChanged(object? sender, EventArgs e) =>
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!RealtimeSessionController.Instance.IsActive) return;

            QuickLookup.QuickLookupWindow.Dismiss();
            QuickLookup.SelectionLabelWindow.DismissAll();
            QuickTranslate.QuickTranslateHintWindow.Dismiss();
        }));

    private void OnRealtimeSessionEnded(object? sender, string message) =>
        Dispatcher.Invoke(() => ShowTrayNotification(
            LocalizationService.Get("S.Realtime.SessionEndedTitle"), message));

    private void InitNotifyIcon()
    {
        _notifyIcon = new NotifyIcon { Visible = true };
        ShowMasterState();
        SettingsService.Instance.MasterEnabledChanged += (_, _) => Dispatcher.Invoke(ApplyMasterEnabled);
        LocalizationService.LanguageChanged += (_, _) => Dispatcher.Invoke(ShowMasterState);

        _notifyIcon.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)  OnTrayLeftClick();
            if (e.Button == MouseButtons.Right) ShowTrayMenu();
        };
    }

    private System.Drawing.Icon? _trayIconOn, _trayIconOff;

    /// <summary>The tray icon in colour while 總開關 is on, grey while it is off.</summary>
    private void ShowMasterState()
    {
        if (_notifyIcon is null) return;
        bool on = SettingsService.Instance.Current.MasterEnabled;
        _notifyIcon.Icon = on
            ? _trayIconOn ??= AppIconService.CreateTrayIcon()
            : _trayIconOff ??= AppIconService.CreateDisabledTrayIcon();
        _notifyIcon.Text = on ? "TextTack" : LocalizationService.Get("S.Tray.PausedTooltip");
    }

    /// <summary>總開關 flipped: take or give back every shortcut and the mouse tools at once.</summary>
    private void ApplyMasterEnabled()
    {
        MouseEnhanceService.Instance.Apply(SettingsService.Instance.Current.MouseEnhance);
        ReRegisterHotkey();
        ShowMasterState();
        ShellWindow.Current?.RefreshHotkeyHints();
    }

    /// <summary>
    /// Binds the shortcuts the settings say should be live, highest priority first.
    /// </summary>
    /// <remarks>
    /// Through <see cref="HotkeyBindings"/> rather than one <c>Register</c> call per shortcut,
    /// because two of them can want the same combination and Windows resolves that badly: it keys a
    /// registration by window and combination, so the second claim is refused, <c>RegisterHotKey</c>
    /// returns false, and nothing else happens — one shortcut stops working and no code here would
    /// know which. Which one lost would also be whichever happened to be registered second, an
    /// ordering nobody chose.
    ///
    /// The settings page refuses to RECORD a combination another shortcut holds, so this is not
    /// reachable by editing. It is reachable two other ways, and both are the point: settings.json is
    /// a text file someone can edit, and shipping a new shortcut hands every existing installation a
    /// default it never agreed to — anyone already using that combination for something else would
    /// have had one of the two go quiet.
    ///
    /// A shortcut with no action would be absent from the table below rather than registered against
    /// nothing: claiming a combination globally takes it away from every other application, which is
    /// a real cost to pay for a key that would do nothing.
    /// </remarks>
    private void RegisterHotkey()
    {
        var settings = SettingsService.Instance.Current;
        var hwnd = new WindowInteropHelper(this).Handle;

        _hotkey = new GlobalHotkey(GlobalHotkey.CaptureId);
        _hotkey.HotkeyPressed += OnHotkeyPressed;

        // Deliberately quiet, unlike the one above: no startup notification and nothing in the
        // interface naming it. It saves a trip to the tray for a user who already knows it is
        // there, and a user who does not loses nothing by never finding it.
        _windowHotkey = new GlobalHotkey(GlobalHotkey.TranslationWindowId);
        _windowHotkey.HotkeyPressed += OnTranslationWindowHotkeyPressed;

        _realtimePauseHotkey = new GlobalHotkey(GlobalHotkey.RealtimePauseId);
        _realtimePauseHotkey.HotkeyPressed += OnRealtimePauseHotkeyPressed;

        _quickLookupHotkey = new GlobalHotkey(GlobalHotkey.QuickLookupId);
        _quickLookupHotkey.HotkeyPressed += OnQuickLookupHotkeyPressed;

        _quickTranslateHotkey = new GlobalHotkey(GlobalHotkey.QuickTranslateId);
        _quickTranslateHotkey.HotkeyPressed += OnQuickTranslateHotkeyPressed;

        _quickAppendHotkey = new GlobalHotkey(GlobalHotkey.QuickAppendId);
        _quickAppendHotkey.HotkeyPressed += OnQuickAppendHotkeyPressed;

        _pinHotkey = new GlobalHotkey(GlobalHotkey.PinId);
        _pinHotkey.HotkeyPressed += OnPinHotkeyPressed;

        _stickyNoteHotkey = new GlobalHotkey(GlobalHotkey.StickyNoteId);
        _stickyNoteHotkey.HotkeyPressed += OnStickyNoteHotkeyPressed;

        _stickyNoteNewHotkey = new GlobalHotkey(GlobalHotkey.StickyNoteNewId);
        _stickyNoteNewHotkey.HotkeyPressed += OnStickyNoteNewHotkeyPressed;

        var hooks = new Dictionary<HotkeyAction, GlobalHotkey>
        {
            [HotkeyAction.Capture] = _hotkey,
            [HotkeyAction.TranslationWindow] = _windowHotkey,
            [HotkeyAction.RealtimePause] = _realtimePauseHotkey,
            [HotkeyAction.QuickLookup] = _quickLookupHotkey,
            [HotkeyAction.QuickTranslate] = _quickTranslateHotkey,
            [HotkeyAction.QuickAppend] = _quickAppendHotkey,
            [HotkeyAction.Pin] = _pinHotkey,
            [HotkeyAction.StickyNote] = _stickyNoteHotkey,
            [HotkeyAction.StickyNoteNew] = _stickyNoteNewHotkey,
        };

        // 總開關 off: nothing is claimed — no combinations, no mouse buttons, no key sequences —
        // until it is turned back on, which comes through here again.
        if (!settings.MasterEnabled)
        {
            Log.Info("Hotkeys not registered: the master switch is off");
            return;
        }

        var resolved = HotkeyBindings.Resolve(settings);
        foreach (var binding in resolved)
        {
            if (binding.ShadowedBy is { } holder)
            {
                // Warn rather than Debug: the user pressed a key and nothing happened, and this line
                // is the only place that says why.
                Log.Warn(
                    "Hotkey {Action} not registered: {Holder} already claims that trigger",
                    binding.Action, holder);
                continue;
            }

            if (!binding.Enabled)
            {
                Log.Info("Hotkey {Action} is switched off in settings", binding.Action);
                continue;
            }

            if (HotkeyBindings.IsUnset(binding.Trigger))
            {
                Log.Info("Hotkey {Action} is switched on but has no shortcut set", binding.Action);
                continue;
            }

            // Reachable through a hand-edited settings.json or one an older version wrote — the
            // settings page refuses to record it — and refused here for the reason it is refused
            // there: a bare typing key, or the Ctrl+C / Ctrl+V this application sends itself.
            if (binding.Refused)
            {
                Log.Warn(
                    "Hotkey {Action} treated as not set: the stored trigger (modifiers {Modifiers}, key {VirtualKey}) cannot be bound",
                    binding.Action, binding.Trigger.Modifiers, binding.Trigger.VirtualKey);
                continue;
            }

            if (binding.InputKind == OverTranslate.Models.ShortcutInputKind.Keyboard &&
                hooks.TryGetValue(binding.Action, out var hook))
            {
                hook.Register(hwnd, binding.Modifiers, binding.VirtualKey);
            }
        }

        _auxiliaryHotkeys = new GlobalAuxiliaryHotkeys();
        _auxiliaryHotkeys.ShortcutPressed += OnAuxiliaryHotkeyPressed;
        _auxiliaryHotkeys.Register(resolved);
    }

    /// <param name="copiedSince">
    /// Set when the shortcut was Ctrl+C+C, whose first Ctrl+C already copied the selection — see
    /// <see cref="SelectedTextReader.ReadAsync"/>. Only the two features that read a selection use it.
    /// </param>
    private void OnAuxiliaryHotkeyPressed(HotkeyAction action, uint? copiedSince)
    {
        switch (action)
        {
            case HotkeyAction.Capture:
                OnHotkeyPressed(this, EventArgs.Empty);
                break;
            case HotkeyAction.TranslationWindow:
                OnTranslationWindowHotkeyPressed(this, EventArgs.Empty);
                break;
            case HotkeyAction.RealtimePause:
                OnRealtimePauseHotkeyPressed(this, EventArgs.Empty);
                break;
            case HotkeyAction.QuickLookup:
                StartQuickLookup(pinned: false, copiedSince);
                break;
            case HotkeyAction.QuickTranslate:
                RunQuickTranslate(copiedSince);
                break;
            case HotkeyAction.QuickAppend:
                RunQuickTranslate(copiedSince, append: true);
                break;
            case HotkeyAction.Pin:
                OnPinHotkeyPressed(this, EventArgs.Empty);
                break;
            case HotkeyAction.StickyNote:
                OnStickyNoteHotkeyPressed(this, EventArgs.Empty);
                break;
            case HotkeyAction.StickyNoteNew:
                OnStickyNoteNewHotkeyPressed(this, EventArgs.Empty);
                break;
        }
    }

    /// <summary>
    /// A released copy asks the user's own GitHub repository once per start, after the startup
    /// notice has had its moment; a newer release is announced, and clicking the notice opens 設定.
    /// </summary>
    private async Task CheckForUpdateOnStartupAsync()
    {
        if (!AppUpdateService.CanUpdate || !SettingsService.Instance.Current.AutoCheckUpdates) return;
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(15));
            var release = await AppUpdateService.CheckAsync();
            if (release is null || _notifyIcon is null) return;
            Views.Settings.UpdatePanel.LastFound = release;
            _notifyIcon.BalloonTipClicked -= OnUpdateBalloonClicked;
            _notifyIcon.BalloonTipClicked += OnUpdateBalloonClicked;
            _notifyIcon.BalloonTipClosed += (_, _) => _notifyIcon.BalloonTipClicked -= OnUpdateBalloonClicked;
            ShowTrayNotification(
                LocalizationService.Get("S.Update.NotifyTitle"),
                LocalizationService.Format("S.Update.NotifyBody", release.Version.ToString(3)));
        }
        catch (Exception ex)
        {
            // Offline, GitHub busy: nothing the user asked for failed, so the log is enough.
            Log.Info(ex, "Startup update check failed");
        }
    }

    private void OnUpdateBalloonClicked(object? sender, EventArgs e)
    {
        if (_notifyIcon is not null) _notifyIcon.BalloonTipClicked -= OnUpdateBalloonClicked;
        OpenSettings();
    }

    /// <summary>Exits the way 結束 does, for the update script waiting on this process.</summary>
    public void ExitForUpdate() => ExitApp();

    private void ShowStartupBalloon()
    {
        if (!SettingsService.Instance.Current.MasterEnabled)
        {
            ShowTrayNotification(
                LocalizationService.Get("S.Main.MinimizedTitle"),
                LocalizationService.Get("S.Main.PausedBody"));
            return;
        }

        var hotkeyDisplay = SettingsService.Instance.Current.HotkeyDisplay;
        var shortcutText = string.IsNullOrWhiteSpace(hotkeyDisplay)
            ? LocalizationService.Get("S.Main.DefaultShortcutName")
            : hotkeyDisplay;

        ShowTrayNotification(
            LocalizationService.Get("S.Main.MinimizedTitle"),
            LocalizationService.Format("S.Main.MinimizedBody", shortcutText));
    }

    /// <summary>
    /// A notification through the tray icon, which Windows presents in its own notification centre.
    /// </summary>
    /// <remarks>
    /// The notice on the capture toolbar (<see cref="ToolbarWindow.ShowNotice"/>) is for things that
    /// belong to a capture — it appears on the bar the user just pressed and disappears with it.
    /// Something the user caused from outside any capture, such as a shortcut that declined to start
    /// one, has no such anchor, and telling them through the shell they already associate with this
    /// application is both less startling and something they can go back and read.
    /// </remarks>
    private void ShowTrayNotification(string title, string message)
    {
        if (_notifyIcon == null) return;

        _notifyIcon.BalloonTipTitle = title;
        _notifyIcon.BalloonTipText = message;
        _notifyIcon.BalloonTipIcon = ToolTipIcon.Info;
        _notifyIcon.ShowBalloonTip(3000);
    }

    /// <summary>
    /// Gives every registered key combination back to Windows, for as long as the settings page is
    /// recording a shortcut; <see cref="ReRegisterHotkey"/> takes them again.
    /// </summary>
    /// <remarks>
    /// A registered combination never reaches the window with the focus: Windows turns it into the
    /// shortcut's own message instead. So pressing one that is already in use — Alt+F2, 新建便利貼
    /// by default — into a recording box made a note and recorded nothing. The mouse buttons and key
    /// sequences are stood down for the same time by <see cref="GlobalAuxiliaryHotkeys.Paused"/>.
    /// </remarks>
    public void ReleaseKeyboardHotkeys()
    {
        _hotkey?.Unregister();
        _windowHotkey?.Unregister();
        _realtimePauseHotkey?.Unregister();
        _quickLookupHotkey?.Unregister();
        _quickTranslateHotkey?.Unregister();
        _quickAppendHotkey?.Unregister();
        _pinHotkey?.Unregister();
        _stickyNoteHotkey?.Unregister();
        _stickyNoteNewHotkey?.Unregister();
    }

    /// <summary>
    /// Rebinds every shortcut, after any one of them has been changed.
    /// </summary>
    /// <remarks>
    /// All of them rather than the one that changed, because the cost is two Win32 calls and the
    /// alternative is a second entry point that has to be kept in step with which setting the
    /// settings page happened to write.
    /// </remarks>
    public void ReRegisterHotkey()
    {
        ReleaseKeyboardHotkeys();
        _auxiliaryHotkeys?.Dispose();
        _auxiliaryHotkeys = null;
        RegisterHotkey();
    }

    /// <summary>
    /// Starts a capture, standing a running realtime session down for its duration.
    /// </summary>
    /// <remarks>
    /// This shortcut used to pause and resume a running session, on the reasoning that a session
    /// rules a capture out anyway — so the key was free for the whole of a session that may run for
    /// hours, and pausing is what a user in front of one keeps needing. It was still one key with two
    /// meanings, and the reader could neither choose what to press for the frequent one nor put it
    /// where their hands are while a game has the screen. 暫停 / 繼續 has its own shortcut now — see
    /// <see cref="OnRealtimePauseHotkeyPressed"/> — and this key means the one thing it is named after.
    ///
    /// A session no longer turns the key away. It stands down instead — paused and off the screen for
    /// as long as the capture is up, then back the way it was; see
    /// <see cref="Services.Realtime.RealtimeCaptureInterlude"/> for why that is better than the
    /// refusal it replaces. Block framing is the one state still refused, and silently: the user is
    /// mid-gesture on a layer covering the whole screen, and a notification about a second feature is
    /// not what that press is asking about.
    /// </remarks>
    private void OnHotkeyPressed(object? sender, EventArgs e)
    {
        // From GlobalHotkey it is raised by WM_HOTKEY on this thread, so the last message's time is
        // the key press and the difference how long the press waited behind other work. The other
        // shortcut kinds (mouse buttons, Ctrl+C+C) arrive another way, with no such time.
        double? queued = sender is GlobalHotkey ? unchecked(Environment.TickCount - GetMessageTime()) : null;
        Dispatcher.Invoke(() => RunCaptureYieldingRealtimeAsync("hotkey", queued));
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern int GetMessageTime();

    /// <summary>
    /// Starts a capture from the 截圖翻譯 button on a running session's own control bar.
    /// </summary>
    /// <remarks>
    /// The same door as the shortcut, opened by someone who is looking at the session rather than
    /// remembering a key. Nothing here is specific to that: the bar goes off the screen with the
    /// rest of the session's layers, exactly as it does for a capture started any other way.
    /// </remarks>
    public void StartCaptureFromRealtimeBar() =>
        Dispatcher.Invoke(() => RunCaptureYieldingRealtimeAsync("realtime-bar"));

    /// <summary>
    /// A capture with a realtime session, if there is one, stood down around it.
    /// </summary>
    /// <remarks>
    /// Shared by the shortcut and the control bar so the two cannot answer differently. The nav
    /// rail's button has the same pair around it but hides the shell as well, which is why it keeps
    /// its own path.
    /// </remarks>
    private async Task RunCaptureYieldingRealtimeAsync(string origin, double? queuedMs = null)
    {
        var timing = new CaptureStartupTiming(queuedMs);

        // A capture over a running 長截圖 would be read into the long picture.
        if (LongShotSession.Current is not null)
        {
            Log.Info("Capture ({Origin}) ignored: a long screenshot is running", origin);
            return;
        }
        if (!RealtimeSessionController.Instance.TryYieldToCapture()) return;
        timing.Mark("realtime");

        try
        {
            await RunCaptureSessionAsync(origin, timing: timing);
        }
        finally
        {
            // A session left on screen keeps the realtime layers away until it is torn down, and
            // CloseAll is where they come back. Nothing here means the user cancelled during
            // selection — the session they interrupted must not be left stood down for it.
            if (!HasActiveSession)
                RealtimeSessionController.Instance.ResumeAfterCapture();
        }
    }

    /// <summary>
    /// The 即時翻譯 shortcut: each press is the next step from wherever a session is (#324).
    /// </summary>
    /// <remarks>
    /// <para>No session: block framing, as 選取翻譯區塊 on the page would — with the blocks from
    /// the last sitting put back, which is most of what makes this worth a key. Framing: 開始翻譯.
    /// Translating: pause and resume, which is all this key used to do. Ending stays with the bar's
    /// close button, as before.</para>
    ///
    /// <para>The first press frames rather than translating outright, even with blocks remembered.
    /// They are physical pixels from an earlier sitting over whatever was on the screen then; a
    /// press that put them back and started reading would translate the wrong places the moment
    /// the scene had moved, with nothing to show it had. One more press is the price of seeing
    /// them first.</para>
    ///
    /// <para>When the settings cannot start a session — no window picked, the picked one not open —
    /// the translation window opens on the page that can fix it, saying why. Not a notification:
    /// the press already asked for the screen to change, and the next thing the user has to do is
    /// on that page anyway. Silent only while a capture is up, which is the one rule every other
    /// shortcut here keeps too.</para>
    /// </remarks>
    private void OnRealtimePauseHotkeyPressed(object? sender, EventArgs e) =>
        Dispatcher.Invoke(OnRealtimeShortcut);

    private void OnRealtimeShortcut()
    {
        var controller = Views.Realtime.RealtimeSessionController.Instance;
        if (controller.IsActive)
        {
            if (controller.IsTranslating) controller.TogglePause();
            else controller.StartTranslatingFromShortcut();
            return;
        }

        if (IsCapturing) return;

        var quickStart = Views.Realtime.RealtimeQuickStart.From(SettingsService.Instance.Current);
        if (quickStart.Request is not { } request)
        {
            Log.Info("Realtime shortcut did not start a session: {Reason}", quickStart.RefusalKey);
            ShellWindow.ShowOrActivate(ShellPage.Realtime).ShowRealtimeShortcutRefusal(quickStart.RefusalKey!);
            return;
        }

        // Null when the shell is closed to the tray, which is the common case for a shortcut and
        // means there is nothing to put away.
        controller.Start(request, ShellWindow.Current);
    }

    /// <summary>
    /// Brings 取詞翻譯's popup up over whatever the user is reading, unpinned.
    /// </summary>
    /// <remarks>
    /// Not a toggle, unlike the shortcut below it: pressed again it refills the popup with the new
    /// selection rather than dismissing it, because the popup already goes away on its own and the
    /// thing a second press means is "this word now".
    ///
    /// Unpinned, because dismissing itself is what makes this shortcut cheap to press: it is used
    /// on a word mid-sentence, and a popup left behind after every press would be litter the user
    /// has to clear. <see cref="StartQuickLookupFromShell"/> is the door that opens it pinned.
    /// </remarks>
    private void OnQuickLookupHotkeyPressed(object? sender, EventArgs e) =>
        StartQuickLookup(pinned: false);

    /// <summary>
    /// Replaces the selection with its translation, in whatever the user is writing in.
    /// </summary>
    /// <remarks>
    /// Turned away in the same two states as 取詞翻譯 and for the same reasons — a capture in
    /// progress is a gesture of the user's not to be interrupted, and so are blocks being framed.
    /// A realtime session that is translating is not one of them (#326): replying in a chat whose
    /// other side is being translated is what someone would want both for at once, and the session
    /// leaves the card out of what it reads. Silently in both cases: this shortcut is silent whenever
    /// it has nothing to do, and one refusal that talks would be the exception nobody expects.
    /// </remarks>
    private void OnQuickTranslateHotkeyPressed(object? sender, EventArgs e) => RunQuickTranslate(null);

    /// <summary>追加翻譯: the same flow and guards, pasting after the selection instead of over it.</summary>
    private void OnQuickAppendHotkeyPressed(object? sender, EventArgs e) => RunQuickTranslate(null, append: true);

    private void RunQuickTranslate(uint? copiedSince, bool append = false) =>
        Dispatcher.Invoke(async () =>
        {
            if (HasActiveSession) return;
            if (RealtimeSessionController.Instance is { IsActive: true, IsTranslating: false }) return;

            await Views.QuickTranslate.QuickTranslateFlow.RunAsync(copiedSince, append);
        });

    /// <summary>
    /// Opens 取詞翻譯 from the shell window's nav rail, pinned.
    /// </summary>
    /// <remarks>
    /// Through <see cref="StartQuickLookup"/> rather than calling <c>SummonAsync</c> itself: the two
    /// states a popup must not appear in are about the screen, not about which control asked, and a
    /// second entry point with its own guards is one that can fall out of step with them. The rail's
    /// own button being disabled during a realtime session is a presentation detail on top of this,
    /// not a replacement for it.
    ///
    /// Pinned, which is the one thing this door does differently. Someone arriving by the shortcut
    /// has already been told what it does; someone who found the feature in the nav rail is meeting
    /// it, and a popup that dismissed itself the moment they looked back at their text would be a
    /// rule they were never told — they would press the button again, and again. The pin is on the
    /// popup's own header for them to turn off once they know.
    ///
    /// The shell stays where it is. Unlike a capture, this puts a popup over the screen rather than
    /// photographing it, so there is nothing to get out of the way of.
    /// </remarks>
    public void StartQuickLookupFromShell() => StartQuickLookup(pinned: true);

    /// <summary>
    /// The one way in to 取詞翻譯, holding the guards both doors have to pass.
    /// </summary>
    /// <remarks>
    /// Turned away in the two states where a window of ours must not appear, both of them gestures
    /// in progress. During a capture the user is framing or reading a screen of their own and a popup
    /// dropped into it takes the foreground away mid-gesture — the same reason the translation
    /// window stays out, and silent for the same reason. Framing realtime blocks is the same kind of
    /// moment, on a layer over the whole screen; that one is announced, because the shortcut is
    /// otherwise available everywhere and silence would read as breakage.
    ///
    /// A session that is translating no longer turns it away (#326). It used to, because the session
    /// would have read the popup back as part of the screen; it leaves every window of ours out of
    /// what it reads now, and keeps the popup above its subtitles.
    /// </remarks>
    private void StartQuickLookup(bool pinned, uint? copiedSince = null) =>
        Dispatcher.Invoke(async () =>
        {
            if (HasActiveSession) return;
            if (RefuseWhileFramingBlocks()) return;

            await Views.QuickLookup.QuickLookupWindow.SummonAsync(pinned, copiedSince);
        });

    /// <summary>
    /// Opens the translation window, and during a realtime session brings its layers to the front
    /// instead — the same two answers the tray icon gives, for the same reasons.
    /// </summary>
    /// <remarks>
    /// It never closes the window: every other way in opens or activates, and a shortcut that also
    /// dismissed would be the one thing in the application whose meaning depends on what is already
    /// on screen.
    ///
    /// Two states it does nothing in, for opposite reasons.
    ///
    /// A realtime session is not one of them. The window is no use during a session, but the
    /// shortcut is the fastest way to a control bar that something else has covered, so it does
    /// what the tray icon does and lifts the layers instead.
    ///
    /// A capture in progress is. The selection layer, the overlay and the toolbar are a single
    /// piece of work with its own controls, and dropping a window into the middle of it takes the
    /// foreground away from a screen the user is in the act of framing or reading. The toolbar has
    /// a button for everything reachable from there, so nothing is lost by staying out. Silently,
    /// unlike the capture shortcut's own refusal: that one announces itself because it is the
    /// feature's main entry point and its silence would read as breakage, while this is a
    /// convenience nothing advertises and a notification would be more intrusive than the miss.
    /// </remarks>
    /// <summary>
    /// Brings the shell up, or puts it away when it is already the window in front.
    /// </summary>
    /// <remarks>
    /// A toggle rather than a summons: this is a global shortcut, so it is pressed without looking
    /// for anything to click, and the way back out should be the same key rather than a trip to the
    /// window's own close button.
    ///
    /// Closed, not hidden — the shell is destroyed on close and rebuilt on the next open, which is
    /// what the tray menu's own close already does. IsActive rather than a foreground-window
    /// check: a global hotkey does not move focus, so the window that was in front when the key
    /// went down is still the active one when this runs.
    /// </remarks>
    private void OnTranslationWindowHotkeyPressed(object? sender, EventArgs e) =>
        Dispatcher.Invoke(() =>
        {
            if (HasActiveSession) return;

            if (ShellWindow.Current is { IsActive: true } shell)
            {
                shell.Close();
                return;
            }

            OnTrayLeftClick();
        });

    /// <summary>
    /// Turns 取詞翻譯 away while realtime blocks are being framed, and says why.
    /// </summary>
    /// <remarks>
    /// Only framing: a session that is translating leaves the popup out of what it reads (#326).
    /// Framing is a layer over the whole screen that the user is drawing on, and a popup opened into
    /// it would be under that layer a second later.
    ///
    /// Told rather than ignored, because the shortcut is otherwise available everywhere and silence
    /// would read as breakage — see <see cref="StartQuickLookup"/>, which is the only way in here.
    /// </remarks>
    private bool RefuseWhileFramingBlocks()
    {
        if (Views.Realtime.RealtimeSessionController.Instance is not { IsActive: true, IsTranslating: false })
            return false;

        ShowTrayNotification(
            LocalizationService.Get("S.Main.RealtimeRunningTitle"),
            LocalizationService.Get("S.Main.RealtimeRunningBody"));
        return true;
    }

    /// <summary>
    /// Starts a capture from the shell window's nav rail. The shell has to leave the screen first:
    /// <see cref="RunCaptureSessionAsync"/> grabs the desktop with a synchronous CopyFromScreen, so
    /// a still-visible shell ends up baked into the very image the user is about to select from.
    /// <see cref="WindowScreenPresence.HideAndWaitForScreen"/> is what makes that ordering real —
    /// it does not return until the compositor has presented a frame without the window.
    /// </summary>
    public void StartCaptureFromShell(Window shell)
    {
        // Stands a running session down exactly as the shortcut does, and refuses in the one state
        // that shortcut refuses in. The rail's button is disabled while blocks are being framed, so
        // this is the guard rather than the notice — but it is the one that actually enforces the
        // rule, and a disabled button is a presentation detail a future layout change could drop.
        if (!RealtimeSessionController.Instance.TryYieldToCapture()) return;

        if (HasActiveSession)
        {
            CloseAll("shell-button toggle");
            return;
        }

        _shellHiddenForCapture = shell;
        WindowScreenPresence.HideAndWaitForScreen(shell);

        // Started inline, not queued. This used to go through the dispatcher at Background
        // priority, which sits *below* Input: hiding the shell hands activation to another window
        // and the user is already moving the mouse toward what they want to select, so the queued
        // capture kept being overtaken by that input and started whenever the stream happened to
        // pause. There is nothing left to wait for either — HideAndWaitForScreen has already
        // cleared the screen, and the button whose press feedback the deferral used to protect is
        // no longer visible.
        _ = RunShellCaptureAsync();
    }

    private async Task RunShellCaptureAsync()
    {
        try
        {
            await RunCaptureSessionAsync("shell-button");
        }
        catch (Exception ex)
        {
            // Nothing awaits this task, so an escaping exception would otherwise be silent.
            Log.Error(ex, "Capture started from the shell window failed");
        }
        finally
        {
            // A live session owns the screen, and the shell stays away until it ends — CloseAll and
            // the overlay's own teardown both restore it. No session here means the user cancelled
            // during selection, and a window that vanished because they pressed a button inside it
            // must come straight back. A realtime session stood down for this capture is in exactly
            // the same position, and comes back at the same two moments.
            if (!HasActiveSession)
            {
                RestoreShellAfterCapture();
                RealtimeSessionController.Instance.ResumeAfterCapture();
            }
        }
    }

    // Set for the lifetime of a shell-initiated capture. Null for hotkey captures, which never hid
    // anything and so have nothing to put back.
    private Window? _shellHiddenForCapture;

    /// <summary>The pin hidden while it is open in the capture toolbar, to show again afterwards.</summary>
    private Views.Pin.PinWindow? _pinBeingEdited;

    /// <summary>
    /// 編輯 / 翻譯 on a pin: the pin opened in the ordinary capture toolbar, with the box already
    /// on it, so it can be translated, marked up, copied or pinned again like any capture.
    /// </summary>
    /// <remarks>
    /// The desktop is frozen with the pin out of the way and its own picture laid back in where it
    /// was showing, at the size it was showing — opaque whatever the pin's opacity, and without
    /// its shadow — so the box frames exactly the picture.
    /// </remarks>
    private async Task EditPinAsync(Views.Pin.PinWindow pin)
    {
        if (HasActiveSession || _captureWindow is not null) return;

        Bitmap frozen;
        System.Drawing.Rectangle box;
        try
        {
            pin.FinishZoomNow();
            box = pin.PictureBounds;
            WindowScreenPresence.HideAndWaitForScreen(pin);

            var desktop = ScreenGeometry.VirtualDesktopBounds();
            frozen = new Bitmap(desktop.Width, desktop.Height);
            using (var g = Graphics.FromImage(frozen))
            {
                g.CopyFromScreen(desktop.Left, desktop.Top, 0, 0, desktop.Size, CopyPixelOperation.SourceCopy);
                using var picture = BitmapInterop.ToGdiBitmap(pin.Image);
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
                g.DrawImage(picture, new System.Drawing.Rectangle(
                    box.Left - desktop.Left, box.Top - desktop.Top, box.Width, box.Height));
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Could not open the pin for editing");
            pin.Show();
            return;
        }

        _pinBeingEdited = pin;
        try
        {
            await RunCaptureSessionAsync("pin-edit", frozen, box);
        }
        finally
        {
            // A session that never got going has nothing that would put the pin back.
            if (!HasActiveSession) RestorePinAfterCapture();
        }
    }

    private void RestorePinAfterCapture()
    {
        var pin = _pinBeingEdited;
        _pinBeingEdited = null;
        if (pin is null || !pin.IsLoaded) return;
        try { pin.Show(); }
        catch (Exception ex) { Log.Warn(ex, "Could not show the pin again after editing it"); }
    }

    private void RestoreShellAfterCapture()
    {
        RestorePinAfterCapture();

        var shell = _shellHiddenForCapture;
        _shellHiddenForCapture = null;
        // Already visible when the toolbar's 開啟翻譯視窗 carried the result into it, which shows
        // the shell itself before tearing the session down.
        if (shell is null || shell.IsVisible) return;

        try
        {
            shell.Show();
            shell.Activate();
        }
        catch (Exception ex)
        {
            // Racing an app shutdown that already destroyed the window. Nothing left to restore,
            // and it must not take the session teardown down with it.
            Log.Warn(ex, "Could not restore the shell window after a capture");
        }
    }

    /// <param name="frozen">
    /// The desktop to capture from, already taken — a pin being edited supplies its own, with the
    /// pinned picture laid into it. Null takes the screen as it is now.
    /// </param>
    /// <param name="preset">A box to start with, in physical pixels, instead of one to drag out.</param>
    /// <param name="timing">Started when the shortcut was handled, for the log line on how long the start took.</param>
    private async Task RunCaptureSessionAsync(
        string origin = "hotkey", Bitmap? frozen = null, System.Drawing.Rectangle? preset = null,
        CaptureStartupTiming? timing = null)
    {
        timing ??= new CaptureStartupTiming();
        if (HasActiveSession)
        {
            frozen?.Dispose();
            CloseAll($"{origin} toggle");
            return;
        }

        Bitmap screenshot;
        System.Drawing.Rectangle screenBounds;
        CaptureElementPicker? picker = null;
        try
        {
            screenBounds = ScreenGeometry.VirtualDesktopBounds();
            if (frozen is not null)
            {
                screenshot = frozen;
            }
            else
            {
                screenshot = new Bitmap(screenBounds.Width, screenBounds.Height);
                using var g = Graphics.FromImage(screenshot);
                g.CopyFromScreen(screenBounds.Left, screenBounds.Top, 0, 0,
                    screenBounds.Size, CopyPixelOperation.SourceCopy);
                timing.Mark("screenshot");

                // 自動選取: the windows as they are in the picture, listed before the capture covers them.
                // Only for a fresh capture: a pin being edited starts with its own box.
                var capture = SettingsService.Instance.Current.Capture;
                if (preset is null && (capture.AutoSelectWindow || capture.AutoSelectElement))
                {
                    try { picker = CaptureElementPicker.Snapshot(screenBounds); }
                    catch (Exception ex) { Log.Warn(ex, "Listing windows for auto-select failed"); }
                    timing.Mark("list windows");
                }
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Screen capture failed — aborting selection");
            return;
        }

        // After the capture, never before: with the level enabled this queries every monitor and
        // writes a multi-line record, which on the way in would delay the freeze the user just
        // asked for. The values it reports are the same either side of the capture.
        DisplayDiagnostics.LogSnapshot(origin);
        timing.Mark("display log");

        // Anything that escapes from here would leave the full-screen dim window on top of the
        // desktop with no owner left to close it, so the whole session setup is guarded.
        try
        {
            Log.Info("Capture session starting, origin={Origin}, bounds={Bounds}", origin, screenBounds);
            _capturedOnce = true;
            var captureWindow = new ScreenCaptureWindow(screenshot, screenBounds);
            timing.Mark("build window");
            captureWindow.StartupTiming = timing;
            if (preset is { } box) captureWindow.PresetSelection(box);
            captureWindow.UseHoverPicker(picker);
            picker = null;
            _captureWindow = captureWindow;

            // The box stays adjustable until translation starts, so the toolbar anchored to it has to
            // keep up. Only the toolbar: the overlay carries no bubbles yet at this stage, and the
            // crop is re-read from the window at translate time.
            captureWindow.SelectionAdjusted += (_, selection) =>
            {
                _lastSelPhysLeft   = selection.Left;
                _lastSelPhysTop    = selection.Top;
                _lastSelPhysWidth  = selection.Width;
                _lastSelPhysHeight = selection.Height;
                _toolbarWindow?.FollowSelection(selection);
                // OCR geometry belongs to the old crop until the user recognises this one. Cleared
                // off the overlay only when there was some: the overlay is a transparent window the
                // size of the desktop, and redrawing it for nothing on every move was a cost.
                if (_lastOcrBlocks.Count > 0)
                    _overlayWindow?.ShowOcrDebug([], selection.Left, selection.Top);
                _lastOcrBlocks = [];
                _ocrReuse.Clear();

                // The marks stay where they were drawn; what moves is the window onto them. See
                // OverlayWindow.SetAnnotationBounds for why that is the way round it is.
                _overlayWindow?.SetAnnotationBounds(
                    selection.Left, selection.Top, selection.Width, selection.Height);

                // 標記 cannot be on while the box is being dragged — it takes the box away for
                // exactly that reason — but the toolbar this hangs from moves with the box, and a
                // panel that stayed put would be pointing at nothing.
                PlaceAnnotationPanel();
            };

            // 雙擊完成 and 右鍵取消 (Snipaste-style). Each checks its own switch before raising.
            captureWindow.FinishRequested += (_, _) =>
            {
                if (ReferenceEquals(_captureWindow, captureWindow)) CopyScreenshot(forceClose: true);
            };
            captureWindow.PinRequested += (_, _) =>
            {
                if (ReferenceEquals(_captureWindow, captureWindow)) PinSelection();
            };
            // 右鍵: the box goes and the frozen picture stays for another; with no box, the capture
            // ends (the window closes itself for that).
            captureWindow.ReselectRequested += (_, _) =>
            {
                if (ReferenceEquals(_captureWindow, captureWindow)) ReselectInCapture(captureWindow);
            };
            captureWindow.RefreshRequested += (_, _) => RefreshCaptureScreenshot();

            captureWindow.Show();
            timing.Mark("show");

            // Diagnostic: where the dim window physically landed and at what scale, versus the
            // screenBounds the screenshot was taken with. A difference between the two is the
            // misalignment users report, and Stretch="Fill" makes it invisible otherwise.
            DisplayDiagnostics.LogSnapshot("capture-window-shown", captureWindow);
            timing.Mark("shown log");

            // After Show, not before: everything on the path between creating the window and
            // presenting it delays the first frame, during which the window's black background
            // is what the user sees. The hook is still installed within the same dispatcher
            // pass, so Esc is live long before anyone can press it.
            // Release any previous one first — this hook swallows Esc process-wide, so an
            // orphaned instance would break Esc across the entire desktop, which is far worse
            // than the stuck overlay it exists to prevent.
            DisposeSessionHooks();
            _escapeHook = GlobalEscapeHook.Install(() => CloseAll("esc hook"));
            _captureKeys = CaptureKeyHook.Install(
                new CaptureKeyHook.Binding(CaptureKeyHook.VK_F5, false, RefreshCaptureScreenshot),
                new CaptureKeyHook.Binding(CaptureKeyHook.VK_A, true, () => _captureWindow?.SelectScreenUnderPointer()));

            // Paired with the Esc hook and for the same reason: these windows cover the screen, so
            // both ways out of a session that has gone wrong have to be set up before it can.
            _recoveryYield = SystemRecoveryYield.Install(ApplyCaptureTopmost);
            timing.Mark("hooks");

            CancelSession();
            _sessionCts = new CancellationTokenSource();

            await AwaitSelectionAsync(captureWindow);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Capture session setup failed — tearing down overlay windows");
            picker?.Dispose();
            CloseAll("setup failed");
            screenshot.Dispose();
        }
    }

    /// <summary>
    /// Waits for a box on the frozen picture and puts the toolbar and the overlay up for it — the
    /// first time, and again each time a right-click has taken the box away.
    /// </summary>
    private async Task AwaitSelectionAsync(ScreenCaptureWindow captureWindow)
    {
        try
        {
            bool selected = await captureWindow.WaitForSelectionAsync();
            if (!ReferenceEquals(_captureWindow, captureWindow)) return;
            if (!selected || !captureWindow.HasSelection)
            {
                // Also reached when the capture window cancelled itself (its own Esc fallback, or a
                // right-click with no box), which never goes through CloseAll — so the session is
                // torn down here too, the shell and the realtime layers given back with it.
                CloseAll("selection cancelled");
                return;
            }

            var settings      = SettingsService.Instance.Current;
            var selection     = captureWindow.Selection;
            EnterOverlayState(captureWindow, selection, [], [], settings.SourceLanguage, hasTranslated: false);

            // Fire in the same pass that built the overlay, before it paints: the toolbar's first
            // frame already reads "翻譯中..." and the overlay's first frame already shows "辨識中".
            // Deferring this to a later dispatcher pass only adds a visible gap where the toolbar
            // sits idle after the selection is done.
            if (settings.AutoTranslateAfterSelection)
                _toolbarWindow?.RequestTranslate();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Capture session setup failed — tearing down overlay windows");
            CloseAll("setup failed");
        }
    }

    /// <summary>
    /// 右鍵 on a drawn box: the toolbar, the overlay and their marks go, the frozen picture stays,
    /// and the capture waits for a new box — Snipaste's way. A second right-click, with no box,
    /// ends the capture.
    /// </summary>
    private void ReselectInCapture(ScreenCaptureWindow captureWindow)
    {
        if (!captureWindow.IsEditable) return;
        Log.Info("Capture box dropped by right click; waiting for a new one");

        _selectionSessionId++;
        CancelSession();
        _sessionCts = new CancellationTokenSource();
        _ocrReuse.Clear();
        _tts.Stop();
        _copyKeys?.Dispose();
        _copyKeys = null;

        CloseAnnotationPanel();
        if (_overlayWindow != null && _overlayClosedHandler != null)
            _overlayWindow.Closed -= _overlayClosedHandler;
        CloseWindow(_overlayWindow, w => w.CloseOverlay(), nameof(OverlayWindow));
        _overlayWindow = null;
        CloseWindow(_toolbarWindow, w => w.Close(), nameof(ToolbarWindow));
        _toolbarWindow = null;
        _lastOcrBlocks = [];
        _lastTranslatedBlocks = [];
        _lastColoredBlocks = [];

        captureWindow.ClearSelection();
        captureWindow.Activate();
        _ = AwaitSelectionAsync(captureWindow);
    }

    /// <summary>
    /// F5 / 重新截圖: a fresh picture of the desktop under the capture, the box kept where it is.
    /// </summary>
    /// <remarks>
    /// The session's own windows are cloaked for the moment it takes — out of the compositor, so out
    /// of the picture, without the activation and z-order changes hiding them would bring. Only while
    /// the box is still the user's: a translation is painted onto the picture it was read from.
    /// </remarks>
    private async void RefreshCaptureScreenshot()
    {
        if (_refreshingCapture || _captureWindow is not { } captureWindow || !captureWindow.IsEditable) return;
        _refreshingCapture = true;

        var handles = new[] { (Window?)captureWindow, _overlayWindow, _toolbarWindow, _annotationPanel }
            .OfType<Window>()
            .Select(w => new System.Windows.Interop.WindowInteropHelper(w).Handle)
            .Where(h => h != IntPtr.Zero)
            .ToList();
        try
        {
            foreach (var h in handles) WindowScreenPresence.SetCloaked(h, cloaked: true);
            // A frame or two for the compositor to put up the desktop without them.
            await Task.Delay(120);
            if (!ReferenceEquals(_captureWindow, captureWindow)) return;

            var bounds = captureWindow.PhysicalBounds;
            var shot = new Bitmap(bounds.Width, bounds.Height);
            try
            {
                using var g = Graphics.FromImage(shot);
                g.CopyFromScreen(bounds.Left, bounds.Top, 0, 0, bounds.Size, CopyPixelOperation.SourceCopy);
            }
            catch
            {
                shot.Dispose();
                throw;
            }
            captureWindow.ReplaceScreenshot(shot);

            // The windows as they are in the new picture; listed while this session's own are
            // still cloaked, so none of them is among what can be framed.
            if (captureWindow.OffersHoverBoxes)
            {
                try { captureWindow.UseHoverPicker(CaptureElementPicker.Snapshot(bounds)); }
                catch (Exception ex) { Log.Warn(ex, "Listing windows for auto-select failed"); }
            }

            // What was read and drawn belonged to the old picture.
            _ocrReuse.Clear();
            if (_lastOcrBlocks.Count > 0)
                _overlayWindow?.ShowOcrDebug([], _lastSelPhysLeft, _lastSelPhysTop);
            _lastOcrBlocks = [];
            _overlayWindow?.SetAnnotationBackdrop(captureWindow.ScreenshotSource);
            Log.Info("Capture screenshot refreshed");
        }
        catch (Exception ex)
        {
            Log.Warn(ex, "Refreshing the capture screenshot failed; the old one stays");
        }
        finally
        {
            foreach (var h in handles) WindowScreenPresence.SetCloaked(h, cloaked: false);
            _refreshingCapture = false;
        }
    }

    private void EnterOverlayState(
        ScreenCaptureWindow captureWindow,
        System.Windows.Rect selection,
        List<TranslatedBlock> blocks,
        List<OcrTextBlock> ocrBlocks,
        string srcLang,
        bool hasTranslated)
    {
        _selectionSessionId++;
        _lastOcrBlocks     = ocrBlocks;
        _lastTranslatedBlocks = blocks;
        _lastColoredBlocks = blocks;
        _lastSelPhysLeft   = selection.Left;
        _lastSelPhysTop    = selection.Top;
        _lastSelPhysWidth  = selection.Width;
        _lastSelPhysHeight = selection.Height;
        _lastVerticalText  = false;

        _annotationTool = SettingsService.Instance.Current.Capture.Annotation.StartingTool();

        // From the box being settled to the toolbar being up, step by step: logged when slow.
        var timing = new CaptureStartupTiming();
        var settings = SettingsService.Instance.Current;
        _lastTargetLang = settings.TargetLanguage;
        ShowOverlay(
            blocks,
            ocrBlocks,
            selection.Left,
            selection.Top,
            selection.Width,
            selection.Height,
            srcLang,
            settings.TargetLanguage,
            verticalText: false);

        _overlayWindow?.SetAnnotationBounds(
            selection.Left, selection.Top, selection.Width, selection.Height);
        timing.Mark("overlay");

        var toolbar  = new ToolbarWindow(
            selection.Left, selection.Top, selection.Width, selection.Height,
            srcLang, settings.TargetLanguage);
        timing.Mark("build toolbar");
        toolbar.Owner = captureWindow;
        toolbar.TranslateRequested      += OnTranslateRequested;
        toolbar.OpenWindowRequested     += OnOpenWindowRequested;
        toolbar.CopyTextRequested       += OnCopyTextRequested;
        toolbar.CopyScreenshotRequested += OnCopyScreenshotRequested;
        toolbar.PinRequested            += (_, _) => PinSelection();
        toolbar.SaveAsRequested         += (_, _) => SaveSelectionAs();
        toolbar.ScanCodeRequested       += (_, _) => ScanCodesInSelection();
        toolbar.LongShotRequested       += (_, _) => StartLongShot();
        // 長截圖 reads the live screen under the selection, which over a pin being edited is the pin.
        if (_pinBeingEdited is not null) toolbar.HideLongShot();
        toolbar.CloseAllRequested       += (_, _) => CloseAll("toolbar close");
        toolbar.BubblesVisibilityChanged += (_, visible) => _overlayWindow?.SetBubblesVisible(visible);
        toolbar.SpeakToggleRequested    += OnSpeakToggleRequested;
        toolbar.SpeakStopRequested      += (_, _) => _tts.Stop();
        toolbar.AnnotateModeChanged     += OnAnnotateModeChanged;
        _toolbarWindow = toolbar;

        // Ctrl+C copies the screenshot like the toolbar's 截圖, following 截圖後自動關閉.
        _copyKeys?.Dispose();
        _copyKeys = CaptureKeyHook.Install(new CaptureKeyHook.Binding(CaptureKeyHook.VK_C, true, () =>
        {
            if (ReferenceEquals(_toolbarWindow, toolbar)) CopyScreenshot(forceClose: false);
        }));
        timing.Mark("copy key hook");
        toolbar.SetTranslationState(hasTranslated);
        toolbar.SetToggleEnabled(blocks.Count > 0);
        toolbar.SetSpeakableText(SourceTextForSpeech().Length > 0);
        toolbar.Show();
        timing.Mark("show toolbar");

        ApplyCaptureTopmost();
        timing.Mark("topmost");
        if (timing.ElapsedMs >= SlowSelectionMs)
            Log.Info("Capture selection timing, {Steps}", timing.Describe());
    }

    /// <summary>Putting the overlay and the toolbar up for a settled box is logged when it takes this long.</summary>
    private const double SlowSelectionMs = 60;

    // On re-translate: update the existing overlay in-place to avoid z-order fights with
    // ScreenCaptureWindow (both Topmost — close+reopen loses the z-position race).
    // On first call: create a new overlay and wire its Closed handler.
    private void ShowOverlay(
        List<TranslatedBlock> blocks,
        IReadOnlyList<OcrTextBlock> ocrBlocks,
        double selPhysLeft,
        double selPhysTop,
        double selPhysWidth,
        double selPhysHeight,
        string sourceLang,
        string targetLang,
        bool verticalText,
        CaptureBubbleBackdrop? backdrop = null)
    {
        if (_overlayWindow != null)
        {
            _overlayWindow.UpdateBlocks(
                blocks,
                ocrBlocks,
                selPhysLeft,
                selPhysTop,
                selPhysWidth,
                selPhysHeight,
                sourceLang,
                targetLang,
                verticalText,
                backdrop);
            return;
        }

        _overlayWindow = new OverlayWindow(
            blocks,
            ocrBlocks,
            selPhysLeft,
            selPhysTop,
            selPhysWidth,
            selPhysHeight,
            sourceLang,
            targetLang,
            verticalText,
            backdrop);
        if (_captureWindow != null)
            _overlayWindow.Owner = _captureWindow;
        _overlayWindow.SetAnnotationBackdrop(_captureWindow?.ScreenshotSource);
        // This runs when the overlay closes on its own (Esc via the keyboard hook). Same fault
        // tolerance as CloseAll: a throwing toolbar Close() must not strand the capture window's
        // full-screen dim layer, which is the one window the user cannot get rid of.
        _overlayClosedHandler = (_, _) =>
        {
            _selectionSessionId++;
            DisposeSessionHooks();
            CancelSession();
            CloseAnnotationPanel();
            CloseWindow(_toolbarWindow, w => w.Close(), nameof(ToolbarWindow));
            _toolbarWindow = null;
            CloseWindow(_captureWindow, w => w.Close(), nameof(ScreenCaptureWindow));
            _captureWindow = null;
            _overlayWindow = null;
            RestoreShellAfterCapture();
        };
        _overlayWindow.Closed += _overlayClosedHandler;
        _overlayWindow.AnnotationsChanged += (_, _) =>
            _annotationPanel?.SetHistoryState(
                _overlayWindow?.CanUndoAnnotation == true, _overlayWindow?.CanRedoAnnotation == true);

        // The marks are drawn by the overlay and shown by the capture window — see
        // OverlayWindow.InkLayer for why they are not shown where they are drawn.
        _overlayWindow.InkLayerChanged += (_, _) =>
        {
            if (_overlayWindow is { } overlay)
                _captureWindow?.ShowOverlayContent(overlay.CaptureHostedLayers);
        };

        _overlayWindow.Show();
    }

    private async void OnTranslateRequested(object? sender, TranslateRequest req)
    {
        var requestToolbar = sender as ToolbarWindow;
        var requestCaptureWindow = _captureWindow;
        var requestSessionId = _selectionSessionId;
        // Captured now: _sessionCts is replaced by the next capture, and this request must keep
        // observing the token belonging to the session it was started for.
        var cancellationToken = _sessionCts?.Token ?? CancellationToken.None;
        var settings = SettingsService.Instance.Current;
        var selRect  = requestCaptureWindow?.Selection
            ?? new System.Windows.Rect(_lastSelPhysLeft, _lastSelPhysTop, _lastSelPhysWidth, _lastSelPhysHeight);

        if (AppServices.Translation.RequiresApiKey && string.IsNullOrWhiteSpace(settings.ApiKey))
        {
            ShowNotice(
                LocalizationService.Get("S.Main.MissingApiKeyTitle"),
                LocalizationService.Get("S.Main.MissingApiKeyBody"));
            return;
        }

        requestToolbar?.SetBusy(true);

        // Each stage's share of the wait, for the line written when the bubbles are up. Recognition,
        // the engine and the backdrop repair are each "the slow one" on some machine or screen, and
        // a report of a slow capture says nothing about which without this.
        var started = Stopwatch.GetTimestamp();
        long ocrMs = 0, translateMs = 0, backdropMs = 0;

        // Whether the frame may still be handed back: this run is what locked it, and recognition —
        // the one stage a redrawn box would fix — has not got past finding text yet. Cleared the
        // moment there is text to translate, because from there the box is settled for good: the
        // bubbles are laid out against it, so it must not move under them even if the engine fails.
        bool frameStillRestorable = false;

        try
        {
            if (requestCaptureWindow == null || !requestCaptureWindow.PrepareForProcessing(out frameStillRestorable))
            {
                ShowNotice(
                    LocalizationService.Get("S.Main.RecogniseFailedTitle"),
                    LocalizationService.Get("S.Main.NoImageBody"));
                return;
            }

            _lastSelPhysLeft   = requestCaptureWindow.Selection.Left;
            _lastSelPhysTop    = requestCaptureWindow.Selection.Top;
            _lastSelPhysWidth  = requestCaptureWindow.Selection.Width;
            _lastSelPhysHeight = requestCaptureWindow.Selection.Height;
            selRect = requestCaptureWindow.Selection;

            // The capture window owns CroppedBitmap and disposes it the instant it closes (Esc,
            // CloseAll, re-capture). OCR runs on a thread pool thread and the colour sampling below
            // happens after a second await, so both would read freed GDI+ memory if they used that
            // instance directly. Take our own copy up front — cloning here is safe because we are
            // still on the UI thread with no await since PrepareForTranslation — and let its
            // lifetime match this request instead of the window's.
            using var workBitmap = ClonePixels(requestCaptureWindow.CroppedBitmap!);

            var stage = Stopwatch.GetTimestamp();
            var recognition = await RecognizeCropAsync(
                requestCaptureWindow,
                workBitmap,
                req.SourceLang,
                req.IsVerticalText,
                req.LayoutMode,
                () => IsCurrentSelectionSession(requestSessionId, requestToolbar, requestCaptureWindow),
                cancellationToken);
            if (recognition is not (var recognizedBlocks, var ocrReused))
                return;
            ocrMs = ElapsedMs(stage);

            _lastOcrBlocks = recognizedBlocks;
            if (_lastOcrBlocks.Count == 0)
            {
                requestToolbar?.SetTranslationState(false);
                if (frameStillRestorable) requestCaptureWindow.RestoreSelectionEditing();
                ShowNotice(
                    LocalizationService.Get("S.Main.NoTextTitle"),
                    LocalizationService.Get("S.Main.NoTextBody"), NoticeKind.Info);
                return;
            }

            frameStillRestorable = false;

            _overlayWindow?.ShowProcessing(
                _lastSelPhysLeft,
                _lastSelPhysTop,
                _lastSelPhysWidth,
                _lastSelPhysHeight,
                LocalizationService.Get("S.Main.Translating"));

            // Recognition is available even while translation is still pending.
            _overlayWindow?.ShowOcrDebug(_lastOcrBlocks, _lastSelPhysLeft, _lastSelPhysTop);

            // Where every bubble goes and what colour it is, worked out now rather than after the
            // translation: none of it depends on the text — see CaptureBubbleShapes. Placement has
            // to come before the colours, because it decides the boxes the overlay will draw, and a
            // colour sampled from a box that is about to be cut into four is the average of four
            // backgrounds — the group box of a wrapped paragraph spans whatever the page put between
            // its lines.
            var layoutMode = CaptureLayoutPolicy.ForApplication(req.LayoutMode);
            var bubbles = new CaptureBubbleShapes(_lastOcrBlocks, layoutMode, req.IsVerticalText, req.TargetLang);

            // Re-use sampled colours from the previous overlay, but only where the block at that
            // index is recognisably the same block. Re-translating after switching capture mode,
            // re-drawing the selection, or simply letting the detector wobble all change how many
            // boxes there are and where they sit, and a colour re-used across that lands a bubble
            // in the colours of whatever used to be at its index — quietly, with nothing on screen
            // to say the picture underneath was never looked at. Re-sampling costs a pass over the
            // crop, next to nothing beside the OCR and the translation.
            var previousVerticalText = _lastVerticalText;
            var coloredShapes = bubbles.Shapes
                .Select((b, i) =>
                {
                    if (SampledColorReuse.CanReuse(
                            _lastColoredBlocks, i, b, req.IsVerticalText, previousVerticalText))
                    {
                        return b with
                        {
                            BackgroundColor = _lastColoredBlocks[i].BackgroundColor,
                            TextColor       = _lastColoredBlocks[i].TextColor
                        };
                    }

                    // A group off a tilted card is read from inside the card: its upright box and
                    // the gaps between its upright lines are mostly the page beside it. A row on a
                    // vertical page has its lines one above the other, as any paragraph across does.
                    var (bg, fg) = b.Tilt is { } tilt
                        ? SourceTextColorSampler.ForCaptureOverlay(workBitmap, tilt.SampleArea)
                        : SourceTextColorSampler.ForCaptureOverlay(
                            workBitmap, b.Bounds, b.SourceLineBounds, req.IsVerticalText && !b.RunsAcross);
                    return b with { BackgroundColor = bg, TextColor = fg };
                })
                .ToList();
            bubbles.Colour(coloredShapes);

            // Off the UI thread, and alongside the translation rather than after it: this repairs the
            // whole capture once, under the same boxes, for every bubble that is about to be drawn
            // over it. Null on failure, and the overlay then paints flat colour. Awaited before this
            // request is left, whatever happens, because it reads this request's copy of the crop.
            var backdropTask = Task.Run(() =>
            {
                var repairStarted = Stopwatch.GetTimestamp();
                var repaired = CaptureBubbleBackdrop.Create(workBitmap, coloredShapes, cancellationToken);
                backdropMs = ElapsedMs(repairStarted);
                return repaired;
            }, cancellationToken);

            stage = Stopwatch.GetTimestamp();
            var translation = AppServices.Translation.TranslateAsync(
                _lastOcrBlocks, req.SourceLang, req.TargetLang, settings.ApiKey,
                cancellationToken: cancellationToken);
            CaptureBubbleBackdrop? backdrop;
            try
            {
                backdrop = await backdropTask;
            }
            catch
            {
                // The translation is left to the session's cancellation; what it throws is seen.
                _ = translation.ContinueWith(t => t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                throw;
            }

            var (translated, _) = await translation;
            if (!IsCurrentSelectionSession(requestSessionId, requestToolbar, requestCaptureWindow))
                return;
            translateMs = ElapsedMs(stage);

            _lastTranslatedBlocks = [.. translated];

            // The answer lines up with what was read block for block; should it ever not, it is
            // placed and coloured on its own.
            var coloredTranslated = bubbles.Final(translated)
                ?? [.. OverlayPlacement.Place(translated, layoutMode, req.IsVerticalText, req.TargetLang)
                    .Select(b =>
                    {
                        var (bg, fg) = b.Tilt is { } tilt
                            ? SourceTextColorSampler.ForCaptureOverlay(workBitmap, tilt.SampleArea)
                            : SourceTextColorSampler.ForCaptureOverlay(
                                workBitmap, b.Bounds, b.SourceLineBounds, req.IsVerticalText && !b.RunsAcross);
                        return b with { BackgroundColor = bg, TextColor = fg };
                    })];

            _lastColoredBlocks = coloredTranslated;
            _lastVerticalText = req.IsVerticalText;
            _lastTargetLang = req.TargetLang;
            _lastBackdrop = backdrop;
            ShowOverlay(
                coloredTranslated,
                _lastOcrBlocks,
                _lastSelPhysLeft,
                _lastSelPhysTop,
                _lastSelPhysWidth,
                _lastSelPhysHeight,
                req.SourceLang,
                req.TargetLang,
                req.IsVerticalText,
                backdrop);
            requestToolbar?.SetTranslationState(true);
            requestToolbar?.SetToggleEnabled(coloredTranslated.Count > 0);
            requestToolbar?.SetEngineBadge(AppServices.Translation.LastEngineUsage);

            // Sizes and times only, never the text: this is Info, in every diagnostic bundle.
            // The backdrop runs alongside the translation, so the two times overlap.
            Log.Info("Capture translation done in {Total} ms: {Width}x{Height}, {Blocks} blocks, " +
                     "ocr {Ocr} ms{Reused:l}, translate {Translate} ms, backdrop {Backdrop} ms",
                ElapsedMs(started), workBitmap.Width, workBitmap.Height, _lastOcrBlocks.Count,
                ocrMs, ocrReused ? " (reused)" : "", translateMs, backdropMs);
        }
        // The session was torn down (Esc, re-capture, toolbar close) while this was in flight.
        // Expected and user-initiated — it must stay completely silent, with no error toast.
        catch (OperationCanceledException)
        {
            Log.Debug("Translate request abandoned — capture session ended");
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("sequence contains no elements", StringComparison.OrdinalIgnoreCase))
        {
            Log.Debug(ex, "OCR produced no text blocks");
            if (!IsCurrentSelectionSession(requestSessionId, requestToolbar, requestCaptureWindow))
                return;

            requestToolbar?.SetTranslationState(false);
            if (frameStillRestorable) requestCaptureWindow?.RestoreSelectionEditing();
            ShowNotice(
                LocalizationService.Get("S.Main.NoTextTitle"),
                LocalizationService.Get("S.Main.NoTextBody"), NoticeKind.Info);
        }
        catch (Exception ex)
        {
            // How far it got, and how long that took: a timeout reads differently from a refusal.
            Log.Error(ex, "Translate request failed after {Elapsed} ms (src={Src}, tgt={Tgt}, selection={Sel}, " +
                          "ocr {Ocr} ms, translate {Translate} ms)",
                ElapsedMs(started), req.SourceLang, req.TargetLang, selRect, ocrMs, translateMs);
            if (!IsCurrentSelectionSession(requestSessionId, requestToolbar, requestCaptureWindow))
                return;

            // On failure, restore old bubbles so the overlay isn't left blank
            _overlayWindow?.UpdateBlocks(
                _lastColoredBlocks,
                _lastOcrBlocks,
                _lastSelPhysLeft,
                _lastSelPhysTop,
                _lastSelPhysWidth,
                _lastSelPhysHeight,
                req.SourceLang,
                _lastTargetLang,
                _lastVerticalText,
                _lastBackdrop);
            requestToolbar?.SetTranslationState(_lastColoredBlocks.Count > 0);
            requestToolbar?.SetToggleEnabled(_lastColoredBlocks.Count > 0);
            ShowNotice(
                LocalizationService.Get("S.Main.TranslateFailedTitle"),
                LocalizationService.Format("S.Main.TranslateFailedBody", ex.Message));
        }
        finally
        {
            if (IsCurrentSelectionSession(requestSessionId, requestToolbar, requestCaptureWindow))
            {
                _overlayWindow?.RestoreIdle(_lastColoredBlocks.Count > 0);

                // Tied to a translation being on screen, not merely to recognition having run: the
                // 複製文字 button also recognises, and the box stays editable after it, so text on
                // its own is no promise that what would be read still matches the selection. A
                // re-translate that fails keeps the button, because its bubbles are still up.
                requestToolbar?.SetSpeakableText(
                    _lastColoredBlocks.Count > 0 && SourceTextForSpeech().Length > 0);
                requestToolbar?.SetBusy(false);
            }
        }
    }

    // Deep copy of a capture crop, owned by the caller. Clone(Rectangle, PixelFormat) allocates a
    // fresh GDI+ bitmap and copies the pixels, so the copy stays valid after the source is disposed.
    private static Bitmap ClonePixels(Bitmap source) =>
        source.Clone(new Rectangle(0, 0, source.Width, source.Height), source.PixelFormat);

    /// <summary>
    /// Recognises the locked crop, or hands back its last recognition when nothing recognition
    /// sees has changed — see <see cref="CaptureOcrReuse"/>.
    /// </summary>
    /// <param name="captureWindow">
    /// The window the crop was cut from, locked for this request; with its selection, what
    /// identifies the picture.
    /// </param>
    /// <param name="workBitmap">This request's copy of the crop, which is what is actually read.</param>
    /// <returns>
    /// The blocks, and whether they are the last recognition handed back; null when the session this
    /// request belongs to has moved on in the meantime.
    /// </returns>
    private async Task<(List<OcrTextBlock> Blocks, bool Reused)?> RecognizeCropAsync(
        ScreenCaptureWindow captureWindow,
        Bitmap workBitmap,
        string sourceLang,
        bool verticalText,
        CaptureLayoutMode requestedLayout,
        Func<bool> stillCurrent,
        CancellationToken cancellationToken)
    {
        var layoutMode = CaptureLayoutPolicy.ForApplication(requestedLayout);
        var region     = captureWindow.Selection;
        var modelIdentity = AppServices.Ocr.ModelIdentity;
        if (_ocrReuse.TryGet(captureWindow, region, sourceLang, verticalText, layoutMode, out var reused, modelIdentity))
        {
            Log.Debug("Re-using the last recognition of this crop ({Count} blocks)", reused.Count);
            return (reused, true);
        }

        _overlayWindow?.ShowProcessing(
            _lastSelPhysLeft,
            _lastSelPhysTop,
            _lastSelPhysWidth,
            _lastSelPhysHeight,
            LocalizationService.Get("S.Main.Recognising"));

        var lines = new List<OcrTextBlock>();
        var recognized = await AppServices.Ocr.RecognizeAsync(
            workBitmap, sourceLang, cancellationToken, verticalText, layoutMode, lines);
        if (!stillCurrent()) return null;
        _ocrLines = (recognized, lines);

        if (modelIdentity == AppServices.Ocr.ModelIdentity)
            _ocrReuse.Remember(captureWindow, region, sourceLang, verticalText, layoutMode, recognized, modelIdentity);
        return (recognized, false);
    }

    private static long ElapsedMs(long since) => (long)Stopwatch.GetElapsedTime(since).TotalMilliseconds;

    private async void OnCopyTextRequested(object? sender, CopyTextRequest req)
    {
        var requestToolbar = sender as ToolbarWindow;
        var requestCaptureWindow = _captureWindow;
        var requestSessionId = _selectionSessionId;
        var cancellationToken = _sessionCts?.Token ?? CancellationToken.None;
        var selRect = CurrentSelectionRect();

        if (req.Kind != CopyTextKind.RecognizeSource)
        {
            try
            {
                var cachedText = req.Kind == CopyTextKind.Translation
                    ? JoinWithoutLineBreaks(_lastTranslatedBlocks.Select(block => block.TranslatedText))
                    : SourceTextForCopy();
                CopyCaptureText(cachedText, req.Kind);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Copy cached capture text failed (kind={Kind})", req.Kind);
                ShowNotice(
                    LocalizationService.Get("S.Main.CopyFailedTitle"),
                    LocalizationService.Get("S.Main.CopyTextFailedBody"));
            }
            return;
        }

        requestToolbar?.SetRecognitionBusy(true);

        // Copying text needs the region held still while it is read, nothing more, so the frame goes
        // back to the user afterwards — but only if this is what locked it. A frame already locked
        // by a translation belongs to that translation and stays put.
        bool frameLockedByThisCopy = false;

        try
        {
            if (requestCaptureWindow == null || !requestCaptureWindow.PrepareForProcessing(out frameLockedByThisCopy))
            {
                ShowNotice(
                    LocalizationService.Get("S.Main.RecogniseFailedTitle"),
                    LocalizationService.Get("S.Main.NoImageBody"));
                return;
            }

            _lastSelPhysLeft   = requestCaptureWindow.Selection.Left;
            _lastSelPhysTop    = requestCaptureWindow.Selection.Top;
            _lastSelPhysWidth  = requestCaptureWindow.Selection.Width;
            _lastSelPhysHeight = requestCaptureWindow.Selection.Height;
            selRect = requestCaptureWindow.Selection;

            using var workBitmap = ClonePixels(requestCaptureWindow.CroppedBitmap!);

            var recognition = await RecognizeCropAsync(
                requestCaptureWindow,
                workBitmap,
                req.SourceLang,
                req.IsVerticalText,
                req.LayoutMode,
                () => IsCurrentSelectionSession(requestSessionId, requestToolbar, requestCaptureWindow),
                cancellationToken);
            if (recognition is not (var recognizedBlocks, _))
                return;

            _lastOcrBlocks = recognizedBlocks;
            _overlayWindow?.ShowOcrDebug(_lastOcrBlocks, _lastSelPhysLeft, _lastSelPhysTop);
            if (_lastOcrBlocks.Count == 0)
            {
                ShowNotice(
                    LocalizationService.Get("S.Main.NoTextTitle"),
                    LocalizationService.Get("S.Main.NoTextBody"), NoticeKind.Info);
                return;
            }

            CopyCaptureText(SourceTextForCopy(), CopyTextKind.Source);
        }
        catch (OperationCanceledException)
        {
            Log.Debug("Copy text request abandoned — capture session ended");
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Copy text request failed (src={Src}, selection={Sel})", req.SourceLang, selRect);
            if (!IsCurrentSelectionSession(requestSessionId, requestToolbar, requestCaptureWindow))
                return;

            ShowNotice(
                LocalizationService.Get("S.Main.CopyFailedTitle"),
                LocalizationService.Get("S.Main.CopyTextFailedBody"));
        }
        finally
        {
            if (IsCurrentSelectionSession(requestSessionId, requestToolbar, requestCaptureWindow))
            {
                _overlayWindow?.RestoreIdle(_lastColoredBlocks.Count > 0);
                if (frameLockedByThisCopy) requestCaptureWindow?.RestoreSelectionEditing();
                requestToolbar?.SetRecognitionBusy(false);
            }
        }
    }

    /// <summary>
    /// The recognised original as 複製文字 copies it: tab-separated rows when the lines stand in
    /// columns (表格識別, pastes into a spreadsheet cell by cell), otherwise one line as before.
    /// </summary>
    private string SourceTextForCopy()
    {
        if (_ocrLines is { } recorded && ReferenceEquals(recorded.Blocks, _lastOcrBlocks) &&
            TableLayout.TryFormat(recorded.Lines) is { } table)
        {
            Log.Info("Copying recognised text as a table ({Lines} lines)", recorded.Lines.Count);
            return table;
        }
        return JoinWithoutLineBreaks(_lastOcrBlocks.Select(block => block.Text));
    }

    /// <summary>
    /// Puts one side of the capture on the clipboard and says which side it was.
    /// </summary>
    /// <param name="text">The recognised original or the translation, already joined into one line</param>
    /// <param name="kind">Which of the two was copied, so the confirmation names the right one</param>
    private void CopyCaptureText(string text, CopyTextKind kind)
    {
        // Tabs kept: a table's first cell may be empty, and its tab keeps the row in step.
        var payload = text.Trim(' ', '\r', '\n');
        if (payload.Trim().Length == 0) payload = "";

        // Blocks made only of whitespace get this far: they count as recognised text but leave
        // nothing to paste, and a "已複製" over an untouched clipboard is the one thing the user
        // cannot check without switching away.
        if (payload.Length == 0)
        {
            ShowNotice(
                LocalizationService.Get("S.Main.NoTextTitle"),
                LocalizationService.Get("S.Main.NoTextBody"), NoticeKind.Info);
            return;
        }

        ClipboardWriter.SetText(payload);

        // 複製文字 / 複製譯文後自動關閉: the copy is what was asked for, and the notice would only
        // flash on a toolbar about to go — as 截圖後自動關閉 does. Reached only once the text is on
        // the clipboard; a failure above or a throw from SetText keeps the capture up.
        var capture = SettingsService.Instance.Current.Capture;
        if (kind == CopyTextKind.Translation ? capture.CloseAfterCopyTranslation : capture.CloseAfterCopyText)
        {
            CloseAll(kind == CopyTextKind.Translation ? "copy translation and close" : "copy text and close");
            return;
        }

        ShowNotice(
            LocalizationService.Get("S.Main.CopiedTitle"),
            LocalizationService.Get(
                kind == CopyTextKind.Translation
                    ? "S.Main.TranslationCopiedBody"
                    : "S.Main.TextCopiedBody"),
            NoticeKind.Success);
    }

    // Builds the "copy screenshot" image by compositing what the user actually sees in the
    // selection — WITHOUT OverTranslate's own editing chrome. The background is the clean original
    // capture (so the selection border/handles are never included), and the translation bubbles
    // (when present) are rendered on top. The loading indicator is excluded because the bubble
    // layers are empty while processing, so RenderBubblesForSelection returns null then.
    private void OnCopyScreenshotRequested(object? sender, EventArgs e) => CopyScreenshot(forceClose: false);

    /// <summary>
    /// 貼圖: the selection as the user sees it, pinned where it was taken from, and the capture ended.
    /// </summary>
    private void PinSelection()
    {
        try
        {
            var image = ComposeSelectionImage();
            if (image is null)
            {
                ShowNotice(
                    LocalizationService.Get("S.Main.CopyFailedTitle"),
                    LocalizationService.Get("S.Main.NoImageBody"));
                return;
            }

            int x = (int)Math.Round(_lastSelPhysLeft), y = (int)Math.Round(_lastSelPhysTop);
            CloseAll("pin");
            Views.Pin.PinWindow.Pin(image, x, y);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Pinning the selection failed");
        }
    }

    /// <summary>
    /// 另存為: the selection as the user sees it, written to a file and format of their choosing.
    /// The capture ends first: it is full screen and topmost, and the dialog would open under it.
    /// </summary>
    private void SaveSelectionAs()
    {
        try
        {
            var image = ComposeSelectionImage();
            if (image is null)
            {
                ShowNotice(
                    LocalizationService.Get("S.Main.CopyFailedTitle"),
                    LocalizationService.Get("S.Main.NoImageBody"));
                return;
            }

            CloseAll("save as");
            Dispatcher.BeginInvoke(() => ScreenshotSaveService.SaveAs(null, image, "S.Toolbar.SaveAs"),
                System.Windows.Threading.DispatcherPriority.Background);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Saving the selection failed");
        }
    }

    /// <summary>
    /// 識別二維碼: the QR and bar codes in the selection, read off the clean capture. Found, the
    /// capture ends and their text shows where the selection was; not found, the capture stays for
    /// another try with a notice saying so.
    /// </summary>
    private async void ScanCodesInSelection()
    {
        var captureWindow = _captureWindow;
        var toolbar = _toolbarWindow;
        var image = captureWindow?.CreateSelectionImage();
        if (captureWindow is null || image is null)
        {
            ShowNotice(
                LocalizationService.Get("S.Code.NoneTitle"),
                LocalizationService.Get("S.Main.NoImageBody"));
            return;
        }

        var selection = captureWindow.Selection;
        IReadOnlyList<ScannedCode> codes;
        try
        {
            using var bitmap = BitmapInterop.ToGdiBitmap(image);
            codes = await Task.Run(() => CodeScanService.Scan(bitmap));
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Scanning the selection for codes failed");
            if (ReferenceEquals(_toolbarWindow, toolbar))
                ShowNotice(
                    LocalizationService.Get("S.Code.NoneTitle"),
                    LocalizationService.Get("S.Code.NoneBody"));
            return;
        }

        // The capture may have been closed or replaced while the picture was being read.
        if (!ReferenceEquals(_toolbarWindow, toolbar)) return;

        if (codes.Count == 0)
        {
            ShowNotice(
                LocalizationService.Get("S.Code.NoneTitle"),
                LocalizationService.Get("S.Code.NoneBody"),
                NoticeKind.Info);
            return;
        }

        CloseAll("scan code");
        CodeResultWindow.Show(codes,
            (int)Math.Round(selection.Left), (int)Math.Round(selection.Bottom) + 6,
            TranslateScannedText);
    }

    /// <summary>
    /// 長截圖: the capture ends and the selection becomes the region read while the user scrolls.
    /// Started a moment later, once the capture's own windows are off the screen — otherwise the
    /// first frame would be the dimmed capture.
    /// </summary>
    private void StartLongShot()
    {
        var captureWindow = _captureWindow;
        if (captureWindow is null) return;

        var selection = captureWindow.Selection;
        var region = new System.Drawing.Rectangle(
            (int)Math.Round(selection.Left), (int)Math.Round(selection.Top),
            (int)Math.Round(selection.Width), (int)Math.Round(selection.Height));
        if (region.Width < 16 || region.Height < 16) return;

        CloseAll("long screenshot");
        var delay = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        delay.Tick += (_, _) =>
        {
            delay.Stop();
            LongShotSession.Start(region);
        };
        delay.Start();
    }

    /// <summary>A scanned code's 翻譯: its text into the translation page, translated there.</summary>
    private static void TranslateScannedText(string text)
    {
        var shell = ShellWindow.ShowOrActivate(ShellPage.Translation);
        shell.TranslationPage.SetContent(
            text, "", OverTranslate.Models.LanguageData.AutomaticSourceLanguage, SettingsService.Instance.Current.TargetLanguage);
    }

    /// <summary>
    /// The global 貼圖 shortcut (F3 by default): pins whatever is on the clipboard under the pointer,
    /// the way Snipaste's F3 does. Pinning the selection during a capture is a capture gesture of its
    /// own — see CaptureSettings.PinSelectionTrigger.
    /// </summary>
    /// <summary>
    /// 便利貼: over a note, switches its 滑鼠穿透 on or off; otherwise makes a note from the
    /// clipboard under the pointer.
    /// </summary>
    private void OnStickyNoteHotkeyPressed(object? sender, EventArgs e) => Dispatcher.Invoke(() =>
    {
        if (Views.StickyNote.StickyNoteManager.TryTogglePassThroughUnderPointer()) return;
        _ = Views.StickyNote.StickyNoteManager.CreateFromClipboardAsync(
            message => ShowTrayNotification(LocalizationService.Get("S.Note.Title"), message));
    });

    /// <summary>新建便利貼: a blank note under the pointer, ready to type into.</summary>
    private void OnStickyNoteNewHotkeyPressed(object? sender, EventArgs e) => Dispatcher.Invoke(() =>
        Views.StickyNote.StickyNoteManager.CreateBlank());

    private void OnPinHotkeyPressed(object? sender, EventArgs e) => Dispatcher.Invoke(() =>
    {
        // Over a pin that lets clicks through, the shortcut gives it its clicks back — the one way
        // to reach a pin that cannot be clicked, short of the tray menu.
        if (Views.Pin.PinWindow.TryDisablePassThroughUnderPointer()) return;

        try
        {
            var cursor = System.Windows.Forms.Cursor.Position;
            // Pictures first — a copied picture, picture files, the PNG chat apps and browsers copy —
            // then text drawn as a card. Several files become several pins, stepped down and right.
            IReadOnlyList<System.Windows.Media.Imaging.BitmapSource> pictures = Views.Pin.ClipboardPictures.Read();
            if (pictures.Count == 0 &&
                System.Windows.Clipboard.ContainsText() &&
                System.Windows.Clipboard.GetText() is { } text &&
                !string.IsNullOrWhiteSpace(text))
            {
                pictures = [Views.Pin.PinWindow.RenderText(
                    text.Length > 4000 ? text[..4000] : text,
                    ScreenGeometry.ScaleAt(cursor.X, cursor.Y))];
            }

            if (pictures.Count == 0)
            {
                ShowTrayNotification(
                    LocalizationService.Get("S.Pin.Title"),
                    LocalizationService.Get("S.Pin.ClipboardEmpty"));
                return;
            }

            int step = (int)Math.Round(28 * ScreenGeometry.ScaleAt(cursor.X, cursor.Y));
            for (int i = 0; i < pictures.Count; i++)
                Views.Pin.PinWindow.Pin(pictures[i], cursor.X + i * step, cursor.Y + i * step);
        }
        catch (Exception ex)
        {
            // The clipboard is shared with every other application and can be locked for a moment.
            Log.Warn(ex, "Pinning the clipboard failed");
            ShowTrayNotification(
                LocalizationService.Get("S.Pin.Title"),
                LocalizationService.Get("S.Pin.ClipboardEmpty"));
        }
    });

    /// <summary>
    /// The selection as the user sees it — the clean capture, with the bubbles and the marks on top
    /// and none of the editing chrome — or null when there is no usable selection.
    /// </summary>
    private System.Windows.Media.Imaging.BitmapSource? ComposeSelectionImage()
    {
        var background = _captureWindow?.CreateSelectionImage();
        if (background is null) return null;

        int w = background.PixelWidth;
        int h = background.PixelHeight;

        // Any 文字 box still open is laid down first, so the picture has the words that are showing.
        _overlayWindow?.FinishText();
        var bubbles = _overlayWindow?.RenderOverlayForSelection(
            _lastSelPhysLeft, _lastSelPhysTop, w, h);

        // 圓角: the corners cut away, transparent, the way the box showed them.
        double corner = SettingsService.Instance.Current.Capture.RoundedCorners
            ? Math.Min(_captureWindow!.CornerRadiusPixels, Math.Min(w, h) / 2.0)
            : 0;
        if (bubbles is null && corner <= 0) return background;

        var dv = new System.Windows.Media.DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            var bounds = new System.Windows.Rect(0, 0, w, h);
            if (corner > 0) dc.PushClip(new System.Windows.Media.RectangleGeometry(bounds, corner, corner));
            dc.DrawImage(background, bounds);
            if (bubbles is not null) dc.DrawImage(bubbles, bounds);
            if (corner > 0) dc.Pop();
        }
        var composed = new System.Windows.Media.Imaging.RenderTargetBitmap(
            w, h, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
        composed.Render(dv);
        composed.Freeze();
        return composed;
    }

    /// <param name="forceClose">
    /// True for the double-click finish, which always ends the capture once the picture is safely
    /// copied (and saved, when saving is on) whatever 截圖後自動關閉 says.
    /// </param>
    private void CopyScreenshot(bool forceClose)
    {
        try
        {
            // How long the way out took, step by step, for the one log line CloseAll writes.
            var timing = new CaptureStartupTiming();
            var result = ComposeSelectionImage();
            if (result is null)
            {
                ShowNotice(
                    LocalizationService.Get("S.Main.CopyFailedTitle"),
                    LocalizationService.Get("S.Main.NoImageBody"));
                return;
            }
            timing.Mark("compose");

            ClipboardImage.Set(result, SettingsService.Instance.Current.Capture.RoundedCorners);
            timing.Mark("clipboard");
            _toolbarWindow?.ShowScreenshotCopied();

            var settings = SettingsService.Instance.Current;
            bool closeAfter = forceClose || settings.Capture.CloseAfterCopy;
            if (!settings.SaveScreenshotToDisk)
            {
                // 截圖後自動關閉 (#323): the copy is the whole of what was asked for, and the notice
                // would only flash on a toolbar that is about to go.
                if (closeAfter)
                {
                    CloseAll("copy and close", timing);
                    return;
                }

                ShowNotice(
                    LocalizationService.Get("S.Main.CopiedTitle"),
                    LocalizationService.Get("S.Main.CopiedBody"), NoticeKind.Success);
                return;
            }

            // Saving is a bonus on top of the copy — a failed write must not read as a failed copy.
            try
            {
                var savedPath = ScreenshotSaveService.Save(result, settings.ScreenshotSavePath);
                timing.Mark("save");

                // Closed only once the file is written. A failed save below keeps the capture up,
                // since its notice is the only place the user would learn the file is not there.
                if (closeAfter)
                {
                    CloseAll("copy and close", timing);
                    return;
                }

                ShowNotice(
                    LocalizationService.Get("S.Main.CopiedTitle"),
                    LocalizationService.Format("S.Main.CopiedAndSavedBody", savedPath), NoticeKind.Success);
            }
            catch (Exception ex)
            {
                Log.Warn(ex, "Screenshot copied to clipboard but saving to disk failed");
                ShowNotice(
                    LocalizationService.Get("S.Main.CopiedSaveFailedTitle"),
                    LocalizationService.Format("S.Main.CopiedSaveFailedBody", ex.Message));
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Copy screenshot failed");
            ShowNotice(
                LocalizationService.Get("S.Main.CopyFailedTitle"),
                LocalizationService.Format("S.Main.CopyFailedBody", ex.Message));
        }
    }

    /// <summary>
    /// Reads the recognised source text aloud, or stops it if it is already being read.
    /// </summary>
    /// <remarks>
    /// The whole recognised text in one go, joined exactly the way the translation window is opened
    /// with it. The blocks are how the picture was cut up for recognition — one per line of a
    /// subtitle, one per label on a form — not how the sentence was written, so reading them one at
    /// a time would deliver a paragraph as a list of fragments with a pause after each.
    ///
    /// The source text rather than the translation: this is for hearing how the thing on screen is
    /// said, which is also why it needs a real source language and why the button is switched off
    /// until it has one. See <c>ToolbarWindow.RenderSpeakButton</c>.
    /// </remarks>
    private async void OnSpeakToggleRequested(object? sender, EventArgs e)
    {
        if (_tts.IsActive) { _tts.Stop(); return; }
        if (_toolbarWindow is not { } toolbar) return;

        var text = SourceTextForSpeech();
        if (text.Length == 0) return;

        var lang = toolbar.CurrentSourceLang;
        // Belt and braces: the button is already disabled on 自動, and a voice picked for a language
        // nobody chose reads English aloud in Chinese.
        if (Models.LanguageData.IsAutomaticSource(lang)) return;

        // Shown on the press rather than waited for: fetching the audio takes a moment, and the one
        // thing the user needs immediately is the way to stop it.
        toolbar.SetSpeaking(true);
        try
        {
            await _tts.SpeakAsync(text, lang);
        }
        catch (Exception ex)
        {
            Log.Warn(ex, "Toolbar text-to-speech failed");
            ShowNotice(
                LocalizationService.Get("S.Main.SpeakFailedTitle"),
                LocalizationService.Format("S.Main.SpeakFailedBody", ex.Message));
        }
    }

    private string SourceTextForSpeech() =>
        JoinWithoutLineBreaks(_lastOcrBlocks.Select(b => b.Text)).Trim();

    private System.Windows.Rect CurrentSelectionRect() => new(
        _lastSelPhysLeft, _lastSelPhysTop, _lastSelPhysWidth, _lastSelPhysHeight);

    private void OnOpenWindowRequested(object? sender, EventArgs e)
    {
        var srcText = JoinWithoutLineBreaks(_lastOcrBlocks.Select(b => b.Text));
        var tgtText = JoinWithoutLineBreaks(_lastTranslatedBlocks.Select(b => b.TranslatedText));
        var srcLang = _toolbarWindow?.CurrentSourceLang ?? SettingsService.Instance.Current.SourceLanguage;
        var tgtLang = _toolbarWindow?.CurrentTargetLang ?? SettingsService.Instance.Current.TargetLanguage;

        var shell = ShellWindow.ShowOrActivate(ShellPage.Translation);
        shell.TranslationPage.SetContent(srcText, tgtText, srcLang, tgtLang);

        CloseAll("open translation window"); // close overlay, dim background, and toolbar
    }

    private static string JoinWithoutLineBreaks(IEnumerable<string> parts) =>
        string.Join(" ", parts.Select(text => text.Replace('\r', ' ').Replace('\n', ' ')));

    /// <param name="reason">
    /// Which way out asked for this, for the log line below. A session that flashes and vanishes has
    /// several possible causes — Esc, a second press of the key or the button, an exception — and
    /// without this they all read the same.
    /// </param>
    /// <param name="timing">
    /// Already running, with the steps that led here (composing and copying the picture), when the
    /// caller has some: the log line on how long the way out took then covers them too.
    /// </param>
    private void CloseAll(string reason, CaptureStartupTiming? timing = null)
    {
        bool hadSession = HasActiveSession;
        timing ??= new CaptureStartupTiming();

        // Paired with "Capture session starting": between them they show whether a session the user
        // reports as stuck ever actually ended.
        Log.Info("Tearing down capture session, reason={Reason} (overlay={Overlay}, toolbar={Toolbar}, capture={Capture})",
            reason, _overlayWindow != null, _toolbarWindow != null, _captureWindow != null);
        _selectionSessionId++;
        DisposeSessionHooks();
        timing.Mark("hooks");
        CancelSession();
        _ocrReuse.Clear();

        // A voice reading a selection that is no longer on screen has nothing left to be about, and
        // nothing would be left to stop it: the button that does is going with the toolbar.
        _tts.Stop();

        // Detach handler before closing so we drive the teardown order ourselves
        if (_overlayWindow != null && _overlayClosedHandler != null)
            _overlayWindow.Closed -= _overlayClosedHandler;

        // Each window is torn down independently: the capture window paints a full-screen dim layer
        // that is click-through once processing starts, so if an earlier Close() threw we must still
        // reach it. Clearing the field first also guarantees the state never claims a window that is
        // actually gone, which would make the next hotkey press a no-op teardown.
        // Before the overlay: closing the panel gives the pen back and takes the overlay out of
        // click-through mode, and doing that to a window that has already gone is a needless throw
        // on the one teardown path that must never leave a window behind.
        CloseAnnotationPanel();
        timing.Mark("annotation panel");

        CloseWindow(_overlayWindow, w => w.CloseOverlay(), nameof(OverlayWindow));
        _overlayWindow = null;
        timing.Mark("overlay");

        CloseWindow(_toolbarWindow, w => w.Close(), nameof(ToolbarWindow));
        _toolbarWindow = null;
        timing.Mark("toolbar");

        CloseWindow(_captureWindow, w => w.Close(), nameof(ScreenCaptureWindow));
        _captureWindow = null;
        timing.Mark("capture window");

        // Last, so a shell hidden for this capture comes back only once the screen is clear of the
        // dim layer and overlay it would otherwise be raised behind.
        RestoreShellAfterCapture();

        // And the realtime layers after that, for the same reason twice over: they are topmost, so
        // they would come back over a capture still being torn down. Unconditional — it does nothing
        // unless this capture is the one that stood a session down.
        RealtimeSessionController.Instance.ResumeAfterCapture();
        timing.Mark("restore");

        // The frozen desktop and the crop went with the windows; give their memory back.
        IdleMemory.ReleaseSoon();

        // The other half of "Capture start timing": a capture slow to leave the screen is traced to
        // the step that held it.
        if (hadSession)
            Log.Info("Capture end timing, reason={Reason}, {Steps}", reason, timing.Describe());
    }

    /// <summary>
    /// 標記 was switched on or off on the capture toolbar.
    /// </summary>
    /// <remarks>
    /// Three things move together and none of them makes sense without the others: the panel of
    /// tools appears, the overlay takes the pointer so a drag inside the box becomes a stroke, and
    /// the box stops being draggable because that same drag used to move it. Switching off puts all
    /// three back. The marks are not part of it — they stay on screen either way, which is what
    /// makes this a mode for editing them rather than a mode for having them.
    /// </remarks>
    private void OnAnnotateModeChanged(object? sender, bool annotating)
    {
        if (!annotating || _overlayWindow is null || _toolbarWindow is null)
        {
            CloseAnnotationPanel();
            return;
        }

        // Never two panels. Nothing reaches here twice today — the button is a toggle and the mode
        // is switched off before anything reopens it — but a second one would be an orphan window
        // with no way back to it. Only the window is closed, deliberately: CloseAnnotationPanel also
        // unchecks the button, and the button is the thing that has just been pressed.
        CloseWindow(_annotationPanel, w => w.Close(), nameof(AnnotationPanelWindow));
        _annotationPanel = null;

        var panel = new AnnotationPanelWindow(
            _annotationTool, SettingsService.Instance.Current.Capture.Annotation);
        if (_captureWindow != null) panel.Owner = _captureWindow;
        panel.SettingsChanged += (_, _) => ApplyAnnotationSettings();
        panel.UndoRequested   += (_, _) => _overlayWindow?.UndoAnnotation();
        panel.RedoRequested   += (_, _) => _overlayWindow?.RedoAnnotation();
        _annotationPanel = panel;

        _captureWindow?.SetAnnotationHold(true);
        _overlayWindow.BeginAnnotating(panel.Tool, panel.InkColor, panel.Thickness, panel.InkOpacity);
        _overlayWindow.SetAnnotationTextStyle(
            panel.TextSize, panel.TextBold, panel.TextItalic, panel.TextUnderline, panel.TextStrikethrough,
            panel.TextOutlineColor, panel.TextOutlineWidth);
        _overlayWindow.KeepTextEditingOnPress = panel.ContainsPhysical;
        _overlayWindow.AnnotationSizeWheel -= OnAnnotationSizeWheel;
        _overlayWindow.AnnotationSizeWheel += OnAnnotationSizeWheel;

        // Ctrl+Z and Ctrl+Y, for as long as the panel is up. Nothing in this session takes the
        // keyboard focus, so the two buttons on the panel are otherwise the only way to reach these.
        _annotationKeys?.Dispose();
        _annotationKeys = AnnotationShortcutHook.Install(
            () => _overlayWindow?.UndoAnnotation(),
            () => _overlayWindow?.RedoAnnotation());

        panel.Show();
        PlaceAnnotationPanel();
        RaiseToolbarsAboveInk();
        panel.SetHistoryState(_overlayWindow.CanUndoAnnotation, _overlayWindow.CanRedoAnnotation);
    }

    /// <summary>The wheel turned during a stroke or with a 文字 box open (#373): the panel owns the sizes.</summary>
    private void OnAnnotationSizeWheel(int notches) => _annotationPanel?.NudgeSize(notches);

    /// <summary>
    /// Pushes what the panel now says onto the pen, and holds it for the rest of this capture.
    /// </summary>
    private void ApplyAnnotationSettings()
    {
        if (_annotationPanel is null) return;

        _annotationTool = _annotationPanel.Tool;

        _overlayWindow?.SetAnnotationTool(_annotationPanel.Tool);
        _overlayWindow?.SetAnnotationColor(_annotationPanel.InkColor);
        _overlayWindow?.SetAnnotationThickness(_annotationPanel.Thickness);
        _overlayWindow?.SetAnnotationOpacity(_annotationPanel.InkOpacity);
        _overlayWindow?.SetAnnotationTextStyle(
            _annotationPanel.TextSize, _annotationPanel.TextBold, _annotationPanel.TextItalic,
            _annotationPanel.TextUnderline, _annotationPanel.TextStrikethrough,
            _annotationPanel.TextOutlineColor, _annotationPanel.TextOutlineWidth);

        // Deliberately not placed again. 螢光筆 carries a control the other two do not, so the panel
        // is wider in that mode — and left alone it simply grows to the right, because the window
        // keeps its left edge and sizes to its content. Re-centring it would be the tidier result on
        // paper and much the worse one in use: the tool buttons are on the left, the user has just
        // pressed one, and re-centring pulls the whole row out from under the pointer. The row they
        // are working in stays put; the panel gets longer beside it.
        //
        // Off the right of the monitor is allowed rather than nudged back on, for the same reason:
        // a panel that shifted left only when it was near an edge would move for reasons the user
        // cannot see. Centred again on the next open — see OnAnnotateModeChanged.
    }

    /// <summary>
    /// Puts both toolbars in front of the ink layer.
    /// </summary>
    /// <remarks>
    /// Said rather than inherited from the order the windows happened to be created in. While 標記
    /// is on, the ink surface covers the whole selection and the toolbar is placed inside it
    /// whenever there is no room outside — so anything that lifted the ink over the buttons would
    /// leave the user holding a pen and no way to put it down. In front, the buttons keep their own
    /// pointer and their own cursor, and a stroke dragged across them carries on underneath because
    /// the ink surface holds the mouse capture for the length of the drag.
    /// </remarks>
    private void RaiseToolbarsAboveInk()
    {
        // Not while the session has stepped aside for Task Manager. Coming forward here would put
        // the two toolbars back over the window everything else just made room for, and 標記 can be
        // switched on while the layers are already behind it. Placing them is the recovery watch's
        // job in that state, and it does the whole session in one go.
        if (_recoveryYield?.HasYielded == true)
        {
            ApplyCaptureTopmost();
            return;
        }

        if (_toolbarWindow is { } toolbar) AlwaysOnTop.Reassert(toolbar);
        if (_annotationPanel is { } panel) AlwaysOnTop.Reassert(panel);
    }

    private void PlaceAnnotationPanel()
    {
        if (_annotationPanel is null || _toolbarWindow is null) return;
        var (visible, scale) = _toolbarWindow.VisiblePhysicalBounds();
        _annotationPanel.PlaceNear(visible, scale);
    }

    /// <summary>
    /// Puts the panel away and hands the box and the pointer back.
    /// </summary>
    /// <remarks>
    /// Safe to call when 標記 was never on, and called from every teardown path for that reason. The
    /// toolbar is told last and told silently — see ToolbarWindow.ExitAnnotateMode — so that a
    /// session ending does not come back round through this method a second time.
    /// </remarks>
    private void CloseAnnotationPanel()
    {
        // First: this one is process-wide and swallows Ctrl+Z, so it must never outlive the mode
        // that justifies taking it.
        _annotationKeys?.Dispose();
        _annotationKeys = null;

        _overlayWindow?.EndAnnotating();
        if (_overlayWindow is not null) _overlayWindow.KeepTextEditingOnPress = null;
        _captureWindow?.SetAnnotationHold(false);

        // The panel edits the preferences in memory as the user goes; they are written once here
        // rather than on every step of a slider drag.
        if (_annotationPanel is not null) SettingsService.Instance.Save();

        CloseWindow(_annotationPanel, w => w.Close(), nameof(AnnotationPanelWindow));
        _annotationPanel = null;

        _toolbarWindow?.ExitAnnotateMode();
    }

    // The Esc hook is process-wide and swallows Esc, so it must never outlive the session that owns
    // it; the recovery watch goes with it because there is nothing left to yield the top to.
    private void DisposeSessionHooks()
    {
        _escapeHook?.Dispose();
        _escapeHook = null;

        _copyKeys?.Dispose();
        _copyKeys = null;

        _captureKeys?.Dispose();
        _captureKeys = null;

        _recoveryYield?.Dispose();
        _recoveryYield = null;
    }

    // Puts the session's windows where the recovery watch says they belong. Called both when it
    // changes its mind and after a window is created, since the overlay and the toolbar are built
    // after the selection is drawn and would otherwise come up on top of a Task Manager already out.
    private void ApplyCaptureTopmost()
    {
        bool onTop = _recoveryYield?.HasYielded != true;

        // Bottom of the stack first: each one steps in directly behind the recovery window, so the
        // last one placed ends up highest and the layers keep their own order among themselves.
        foreach (var window in new Window?[]
                 { _captureWindow, _overlayWindow, _toolbarWindow, _annotationPanel })
        {
            if (window is null) continue;

            window.Topmost = onTop;

            // Both halves or neither. A step-aside that could not be completed — Task Manager gone
            // between the event and here — would otherwise leave the layer out of the topmost band
            // and still in front of it, which is worse than never having moved.
            if (!onTop && !AlwaysOnTop.PlaceBehind(window, _recoveryYield!.RecoveryWindow))
                window.Topmost = true;
        }
    }

    // Signals recognition/translation started by this session to stop. The source is not disposed
    // here: work already in flight still holds the token, and disposing it underneath them would
    // throw. Letting it be collected is the safe trade for an object this small.
    private void CancelSession()
    {
        _sessionCts?.Cancel();
        _sessionCts = null;
    }

    private static void CloseWindow<T>(T? window, Action<T> close, string name) where T : Window
    {
        if (window == null) return;
        try
        {
            close(window);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to close {Window} — forcing teardown of the remaining windows", name);
        }
    }

    // Last-resort teardown for the unhandled-exception handler. Returns whether a capture session
    // was actually torn down, which is what tells the caller the app is back in a clean state.
    internal bool ForceCloseOverlays()
    {
        if (!HasActiveSession) return false;

        CloseAll("unhandled exception");
        return true;
    }

    // The Esc hook counts: it is process-wide, so a session that left only the hook behind still
    // needs tearing down even though every window is already gone.
    private bool HasActiveSession =>
        _overlayWindow != null || _toolbarWindow != null || _captureWindow != null || _escapeHook != null;

    /// <summary>
    /// Whether a screenshot capture — selection, overlay or toolbar — is on screen right now, so
    /// the other feature can decline to start on top of it.
    /// </summary>
    public bool IsCapturing => HasActiveSession;

    private bool IsCurrentSelectionSession(int sessionId, ToolbarWindow? toolbar, ScreenCaptureWindow? captureWindow) =>
        sessionId == _selectionSessionId &&
        ReferenceEquals(toolbar, _toolbarWindow) &&
        ReferenceEquals(captureWindow, _captureWindow);

    private static void OpenSettings() => ShellWindow.ShowOrActivate(ShellPage.Settings);

    /// <summary>A switch flipped from the tray menu: save it and put it into effect at once.</summary>
    private void OnTrayFeatureToggle(OverTranslate.Models.FeatureToggle toggle, bool on)
    {
        SettingsService.Instance.SetFeatureToggle(toggle, on);
        if (OverTranslate.Models.FeatureToggles.IsMouse(toggle))
            MouseEnhanceService.Instance.Apply(SettingsService.Instance.Current.MouseEnhance);
        else
            ReRegisterHotkey();
        ShellWindow.Current?.RefreshHotkeyHints();
    }

    private void ShowTrayMenu()
    {
        if (_trayMenu != null) return;
        _trayMenu = new TrayMenuWindow();
        _trayMenu.SetMasterEnabled(SettingsService.Instance.Current.MasterEnabled);
        _trayMenu.MasterToggleRequested += on => SettingsService.Instance.SetMasterEnabled(on);
        _trayMenu.OpenTranslationRequested += (_, _) => OnTrayLeftClick();
        _trayMenu.SetRealtimeRunning(Views.Realtime.RealtimeSessionController.Instance.IsActive);
        _trayMenu.OpenSettingsRequested    += (_, _) => OpenSettings();
        _trayMenu.SetPinPassThroughVisible(Views.Pin.PinWindow.AnyPassThrough);
        _trayMenu.PinPassThroughOffRequested += (_, _) => Views.Pin.PinWindow.DisableAllPassThrough();
        _trayMenu.SetNotePassThroughVisible(Views.StickyNote.StickyNoteManager.AnyPassThrough);
        _trayMenu.NotePassThroughOffRequested += (_, _) => Views.StickyNote.StickyNoteManager.DisableAllPassThrough();
        _trayMenu.NewNoteRequested         += (_, _) => Views.StickyNote.StickyNoteManager.CreateBlank();
        _trayMenu.ExitRequested            += (_, _) => ExitApp();
        var current = SettingsService.Instance.Current;
        _trayMenu.SetFeatureToggles(OverTranslate.Models.FeatureToggles.Shown(current)
            .Select(t => (t, OverTranslate.Models.FeatureToggles.Get(current, t))));
        _trayMenu.FeatureToggleRequested   += OnTrayFeatureToggle;
        _trayMenu.Closed                   += (_, _) => _trayMenu = null;
        _trayMenu.Show();
    }

    /// <summary>
    /// Opens the shell, or — while a realtime session owns the screen — puts its layers back on
    /// top instead.
    /// </summary>
    /// <remarks>
    /// The window is no use during a session: the layers cover the screen and the session's own
    /// controls are the only thing to interact with. So the click is spent on the one thing the
    /// user might actually need it for, which is reaching a control bar that something else has
    /// covered. Without it the only way out of that would be killing the application from the
    /// tray, which takes the block layout with it.
    /// </remarks>
    private static void OnTrayLeftClick()
    {
        if (Views.Realtime.RealtimeSessionController.Instance.IsActive)
        {
            Views.Realtime.RealtimeSessionController.Instance.BringToFront();
            return;
        }

        OpenShell();
    }

    /// <remarks>
    /// No page named: both ways in here — this shortcut and the tray's left click — mean "show me
    /// the window", so it opens on whichever page it was last left on.
    /// </remarks>
    private static void OpenShell() => ShellWindow.ShowOrActivate();

    private void ExitApp()
    {
        // Its overlays are Topmost and click-through; left behind by a shutdown they would be
        // painted onto the desktop with no process left to close them.
        RealtimeSessionController.Instance.Stop();
        DisposeSessionHooks();
        _hotkey?.Dispose();
        _windowHotkey?.Dispose();
        _realtimePauseHotkey?.Dispose();
        _quickLookupHotkey?.Dispose();
        _quickTranslateHotkey?.Dispose();
        _quickAppendHotkey?.Dispose();
        _pinHotkey?.Dispose();
        _stickyNoteHotkey?.Dispose();
        _stickyNoteNewHotkey?.Dispose();
        Views.StickyNote.StickyNoteManager.Shutdown();
        _auxiliaryHotkeys?.Dispose();
        _auxiliaryHotkeys = null;
        MouseEnhanceService.Instance.Dispose();
        if (_notifyIcon != null)
        {
            _notifyIcon.Visible = false;
            _notifyIcon.Dispose();
        }
        System.Windows.Application.Current.Shutdown();
    }

    private void ShowNotice(string title, string message, NoticeKind kind = NoticeKind.Error)
    {
        if (_toolbarWindow is { } toolbar)
        {
            toolbar.ShowNotice(title, message, kind);
            return;
        }

        // Every caller is answering a button on the toolbar, so this is a session that closed while
        // the work behind the button was still running. Nothing on screen is left to say it on.
        Log.Info("Toolbar notice dropped with no toolbar open, kind={Kind}, title=\"{Title}\"", kind, title);
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        ExitApp();
    }
}
