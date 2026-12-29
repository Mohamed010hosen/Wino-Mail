using CommunityToolkit.Mvvm.Messaging;
using Wino.Core.Domain.Messaging.UI;
using Wino.Core.Domain.Models.Platform;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Serilog;
using WinUIEx;
using Wino.Core.Domain.Interfaces;
using Wino.Mail.Rendering;
using Wino.Mail.WinUI.Interfaces;
using Wino.Tuval;
using Wino.Mail.WinUI.Models;

namespace Wino.Mail.WinUI.Services;

public partial class WinoWindowManager : IWinoWindowManager
{
    public event EventHandler<WindowEx?>? ActiveWindowChanged;
    public event EventHandler<WindowEx>? WindowRemoved;

    private const uint ProcessPowerThrottlingInformation = 4;
    private const uint ProcessPowerThrottlingCurrentVersion = 1;
    private const uint ProcessPowerThrottlingExecutionSpeed = 0x1;
    private const uint NormalPriorityClass = 0x20;
    private const uint IdlePriorityClass = 0x40;

    private readonly MailWindowActivity _activity;
    private readonly MailEngineHost _mailEngine;
    private readonly object _syncLock = new();
    // The theme service depends on the window manager, so it is resolved lazily here.
    private readonly Lazy<INewThemeService> _themeService;
    private readonly Dictionary<(WinoWindowKind Kind, string Name), WindowEx> _windows = [];
    private readonly Dictionary<WindowEx, (WinoWindowKind Kind, string Name)> _windowKeys = [];
    private readonly Dictionary<WindowEx, AppWindow> _appWindows = [];
    private readonly HashSet<WindowEx> _visibleWindows = [];
    private DispatcherQueueTimer? _focusGraceTimer;
    private int _backgroundModeEpoch;
    private CancellationTokenSource? _backgroundModeCancellation;
    private bool _isBackgroundResourceSavingEnabled;
    private bool _hiddenMode;
    private bool _syncTrimPending;
    private long _lastSyncTick;
    private long _lastTrimTick;

    public WindowEx? ActiveWindow { get; private set; }

    public WinoWindowManager(Lazy<INewThemeService> themeService, MailWindowActivity activity, MailEngineHost mailEngine)
    {
        _themeService = themeService;
        _activity = activity;
        _mailEngine = mailEngine;
        WeakReferenceMessenger.Default.Register<WinoWindowManager, AccountSynchronizationCompleted>(
            this, static (manager, _) => manager.OnSyncFinished());
    }

    public async Task<WindowEx> ShowThemedWindowAsync(WinoWindowKind kind, Func<WindowEx> factory, string? name = null)
    {
        if (GetWindow(kind, name) is { } existingWindow)
        {
            ActivateWindow(existingWindow);
            return existingWindow;
        }

        var window = CreateWindow(kind, factory, name);

        // CreateWindow made it the active window, which is the one the theme service targets.
        // Do not show it before its theme resources and backdrop are ready.
        await _themeService.Value.ApplyThemeToActiveWindowAsync();
        ActivateWindow(window);

        return window;
    }

    public WindowEx CreateWindow(WinoWindowKind kind, Func<WindowEx> factory, string? name = null)
    {
        LeaveBackgroundResourceSavingMode();

        var key = CreateKey(kind, name);

        lock (_syncLock)
        {
            if (_windows.TryGetValue(key, out var existingWindow))
            {
                ActiveWindow = existingWindow;
                ActiveWindowChanged?.Invoke(this, existingWindow);
                return existingWindow;
            }
        }

        var newWindow = factory();

        lock (_syncLock)
        {
            if (_windows.TryGetValue(key, out var existingWindow))
            {
                ActiveWindow = existingWindow;
                ActiveWindowChanged?.Invoke(this, existingWindow);
                return existingWindow;
            }

            TrackWindow(key, newWindow);
            ActiveWindow = newWindow;
            ActiveWindowChanged?.Invoke(this, newWindow);
            return newWindow;
        }
    }

    public WindowEx? GetWindow(WinoWindowKind kind, string? name = null)
    {
        lock (_syncLock)
        {
            _windows.TryGetValue(CreateKey(kind, name), out var window);
            return window;
        }
    }

    public WindowEx? GetWindow(string name)
    {
        var normalizedName = NormalizeName(name);

        lock (_syncLock)
        {
            return _windows
                .Where(x => x.Key.Name.Equals(normalizedName, StringComparison.OrdinalIgnoreCase))
                .Select(x => x.Value)
                .FirstOrDefault();
        }
    }

    public IReadOnlyList<WindowEx> GetWindows()
    {
        lock (_syncLock)
        {
            return _windows.Values.Distinct().ToList();
        }
    }

    public void ActivateWindow(WindowEx window)
    {
        if (!window.DispatcherQueue.HasThreadAccess)
        {
            window.DispatcherQueue.TryEnqueue(() => ActivateWindow(window));
            return;
        }

        LeaveBackgroundResourceSavingMode();

        // Show and Activate do not restore a minimized window. A relaunch or tray request must
        // bring it back on screen, for example the welcome window after a taskbar relaunch.
        if (window.AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter)
            presenter.Restore();

        window.Show();
        window.BringToFront();
        window.Activate();

        lock (_syncLock)
        {
            _visibleWindows.Add(window);
            ActiveWindow = window;
        }

        ActiveWindowChanged?.Invoke(this, window);
    }

    public bool ActivateWindow(WinoWindowKind kind, string? name = null)
    {
        var window = GetWindow(kind, name);
        if (window == null)
            return false;

        ActivateWindow(window);
        return true;
    }

    public void HideWindow(WindowEx window)
    {
        if (!window.DispatcherQueue.HasThreadAccess)
        {
            window.DispatcherQueue.TryEnqueue(() => HideWindow(window));
            return;
        }

        window.Hide();
        var hasVisibleWindows = false;

        lock (_syncLock)
        {
            _visibleWindows.Remove(window);

            if (ReferenceEquals(ActiveWindow, window))
            {
                ActiveWindow = null;
                ActiveWindowChanged?.Invoke(this, null);
            }

            hasVisibleWindows = HasVisibleWindowsLocked();
        }

        if (!hasVisibleWindows)
        {
            EnterBackgroundResourceSavingMode();
        }
    }

    public bool HideWindow(WinoWindowKind kind, string? name = null)
    {
        var window = GetWindow(kind, name);
        if (window == null)
            return false;

        HideWindow(window);
        return true;
    }

    private void TrackWindow((WinoWindowKind Kind, string Name) key, WindowEx window)
    {
        _windows[key] = window;
        _windowKeys[window] = key;
        window.Activated += WindowActivated;
        window.Closed += WindowClosed;
        var appWindow = window.AppWindow;
        _appWindows[window] = appWindow;
        appWindow.Changed += AppWindowChanged;
        UiScale.UiScaleController.RegisterWindow(window, key.Kind);
    }

    // Personal build: minimizing is not a close. Track all windows so a visible draft keeps normal priority.
    private void AppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (!args.DidPresenterChange && !args.DidVisibilityChange && !args.DidSizeChange)
            return;

        bool visible;
        lock (_syncLock)
        {
            var window = _appWindows.FirstOrDefault(pair => pair.Value.Id.Value == sender.Id.Value).Key;
            if (window == null)
                return;

            var shown = sender.IsVisible && sender.Presenter is not OverlappedPresenter { State: OverlappedPresenterState.Minimized };
            if (!(shown ? _visibleWindows.Add(window) : _visibleWindows.Remove(window)))
                return;

            visible = HasVisibleWindowsLocked();
        }

        if (visible)
            LeaveBackgroundResourceSavingMode();
        else
            EnterBackgroundResourceSavingMode();
    }

    private void WindowActivated(object sender, WindowActivatedEventArgs args)
    {
        if (sender is not WindowEx window)
            return;

        if (args.WindowActivationState == WindowActivationState.Deactivated)
        {
            // Personal build: wait through quick Alt-Tab switches and transfers to another Wino window.
            if (!_isBackgroundResourceSavingEnabled && _focusGraceTimer is null)
            {
                var timer = window.DispatcherQueue.CreateTimer();
                timer.Interval = TimeSpan.FromSeconds(30);
                timer.IsRepeating = false;
                timer.Tick += FocusGraceElapsed;
                _focusGraceTimer = timer;
                timer.Start();
            }
            return;
        }

        LeaveBackgroundResourceSavingMode();

        lock (_syncLock)
        {
            if (_windowKeys.ContainsKey(window))
            {
                _visibleWindows.Add(window);
                ActiveWindow = window;
                ActiveWindowChanged?.Invoke(this, window);
            }
        }
    }

    private void WindowClosed(object sender, WindowEventArgs args)
    {
        if (sender is not WindowEx window)
            return;

        var shouldEnterBackgroundResourceSavingMode = false;

        lock (_syncLock)
        {
            if (!_windowKeys.TryGetValue(window, out var key))
                return;

            window.Activated -= WindowActivated;
            window.Closed -= WindowClosed;
            if (_appWindows.Remove(window, out var appWindow))
                appWindow.Changed -= AppWindowChanged;

            var wasActiveWindow = ReferenceEquals(ActiveWindow, window);

            if (wasActiveWindow)
            {
                ActiveWindow = null;
            }

            _windowKeys.Remove(window);
            _windows.Remove(key);
            _visibleWindows.Remove(window);
            WindowRemoved?.Invoke(this, window);

            if (wasActiveWindow)
            {
                ActiveWindowChanged?.Invoke(this, null);
            }

            shouldEnterBackgroundResourceSavingMode = !HasVisibleWindowsLocked();
        }

        if (shouldEnterBackgroundResourceSavingMode)
        {
            EnterBackgroundResourceSavingMode();
        }
    }

    private bool HasVisibleWindowsLocked() => _visibleWindows.Any(window => _windowKeys.ContainsKey(window));

    private void FocusGraceElapsed(DispatcherQueueTimer timer, object args)
    {
        if (timer != _focusGraceTimer)
            return;

        CancelFocusGrace();
        if (!OwnsForegroundWindow())
            EnterSavingMode(allowVisible: true);
    }

    private static bool OwnsForegroundWindow()
    {
        GetWindowThreadProcessId(GetForegroundWindow(), out var processId);
        return processId == Environment.ProcessId;
    }

    private void CancelFocusGrace()
    {
        if (_focusGraceTimer is not { } timer)
            return;

        _focusGraceTimer = null;
        timer.Stop();
        timer.Tick -= FocusGraceElapsed;
    }

    public void EnterBackgroundResourceSavingMode() => EnterSavingMode(allowVisible: false);

    private void EnterSavingMode(bool allowVisible)
    {
        if (IsApplicationExiting())
        {
            LeaveBackgroundResourceSavingMode();
            return;
        }

        var epoch = 0;
        CancellationTokenSource? previousCancellation;
        CancellationToken cancellationToken;

        lock (_syncLock)
        {
            // An unfocused window can subsequently close. Release the shell in that case too.
            if ((!allowVisible && HasVisibleWindowsLocked()) ||
                (_isBackgroundResourceSavingEnabled && (allowVisible || _hiddenMode)))
                return;

            previousCancellation = _backgroundModeCancellation;
            var cancellation = new CancellationTokenSource();
            _backgroundModeCancellation = cancellation;
            cancellationToken = cancellation.Token;

            _hiddenMode = !allowVisible;
            _syncTrimPending = false;
            _lastTrimTick = Environment.TickCount64;
            _isBackgroundResourceSavingEnabled = true;
            epoch = ++_backgroundModeEpoch;
        }

        CancelAndDispose(previousCancellation);
        CancelFocusGrace();
        _activity.SetActive(false);
        SetEfficiencyMode(true);
        // Trim decoded images on the UI thread. Trim does not construct a reader on a login launch.
        try { _mailEngine.Trim(MemoryTrimLevel.Low); }
        catch (Exception ex) { Log.Debug(ex, "Could not trim mail renderer caches."); }
        ScheduleWorkingSetTrim(epoch, allowVisible, cancellationToken);
    }

    private void LeaveBackgroundResourceSavingMode()
    {
        CancellationTokenSource? previousCancellation;

        lock (_syncLock)
        {
            previousCancellation = _backgroundModeCancellation;
            _backgroundModeCancellation = null;
            _backgroundModeEpoch++;
            _hiddenMode = false;
            _syncTrimPending = false;
            _isBackgroundResourceSavingEnabled = false;
        }

        CancelAndDispose(previousCancellation);
        CancelFocusGrace();
        // Personal build: restore on every activation, even if another program changed our priority.
        SetEfficiencyMode(false);
        _activity.SetActive(true);
    }

    private static void CancelAndDispose(CancellationTokenSource? cancellation)
    {
        if (cancellation is null)
            return;

        try
        {
            cancellation.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            cancellation.Dispose();
        }
    }

    // Completion arrives on a worker thread. Coalesce bursts without polling or
    // scheduling UI work. Only one delayed check per background session can be pending.
    private void OnSyncFinished()
    {
        lock (_syncLock)
        {
            if (!_hiddenMode || HasVisibleWindowsLocked())
                return;

            if (_backgroundModeCancellation is not { } cancellation)
                return;

            _lastSyncTick = Environment.TickCount64;
            if (_syncTrimPending)
                return;

            _syncTrimPending = true;
            var cancellationToken = cancellation.Token;
            _ = TrimAfterSyncAsync(_backgroundModeEpoch, cancellationToken);
        }
    }

    private async Task TrimAfterSyncAsync(int epoch, CancellationToken cancellationToken)
    {
        const int quietMs = 15_000;
        const int cooldownMs = 300_000;
        var delay = Math.Max(quietMs, cooldownMs - (_lastSyncTick - _lastTrimTick));
        while (true)
        {
            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(delay), cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            lock (_syncLock)
            {
                if (epoch != _backgroundModeEpoch)
                    return;

                var now = Environment.TickCount64;
                delay = quietMs - (now - _lastSyncTick);
                if (delay > 0)
                    continue;

                _syncTrimPending = false;
                if (!_hiddenMode || HasVisibleWindowsLocked() || now - _lastTrimTick < cooldownMs ||
                    Environment.WorkingSet < 96L * 1024 * 1024 || OwnsForegroundWindow())
                    return;

                _lastTrimTick = now;
            }

            TrimWorkingSet();
            return;
        }
    }

    private void ScheduleWorkingSetTrim(int epoch, bool allowVisible, CancellationToken cancellationToken)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            bool releaseShell;
            lock (_syncLock)
            {
                if (epoch != _backgroundModeEpoch ||
                    !_isBackgroundResourceSavingEnabled ||
                    (allowVisible ? OwnsForegroundWindow() : HasVisibleWindowsLocked()) ||
                    IsApplicationExiting())
                {
                    return;
                }
                releaseShell = !allowVisible && _windows.Count == 0;
            }

            TrimWorkingSet(releaseShell);
        });
    }

    private static void TrimWorkingSet(bool releaseShell = false)
    {
        try
        {
            // Allow detached XAML and composition objects to be finalized even
            // if the resident process does not allocate enough to trigger a full GC.
            GC.Collect(GC.MaxGeneration, releaseShell ? GCCollectionMode.Forced : GCCollectionMode.Optimized, blocking: false);

            if (!SetProcessWorkingSetSizeEx(GetCurrentProcess(), nuint.MaxValue, nuint.MaxValue, 0))
            {
                Log.Debug("SetProcessWorkingSetSizeEx failed while trimming Wino working set. ErrorCode: {ErrorCode}", Marshal.GetLastPInvokeError());
            }
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Failed to trim Wino working set after entering background mode.");
        }
    }

    private static void SetEfficiencyMode(bool enabled)
    {
        try
        {
            var processHandle = GetCurrentProcess();
            var state = new ProcessPowerThrottlingState
            {
                Version = ProcessPowerThrottlingCurrentVersion,
                // Personal build: explicitly turn EcoQoS off in the foreground, retaining control of the flag.
                ControlMask = ProcessPowerThrottlingExecutionSpeed,
                StateMask = enabled ? ProcessPowerThrottlingExecutionSpeed : 0
            };

            if (!SetProcessInformation(
                processHandle,
                ProcessPowerThrottlingInformation,
                ref state,
                (uint)Marshal.SizeOf<ProcessPowerThrottlingState>()))
            {
                Log.Debug("SetProcessInformation failed while {Action} Wino efficiency mode. ErrorCode: {ErrorCode}",
                    enabled ? "enabling" : "disabling",
                    Marshal.GetLastPInvokeError());
            }

            if (!SetPriorityClass(processHandle, enabled ? IdlePriorityClass : NormalPriorityClass))
            {
                Log.Debug("SetPriorityClass failed while {Action} Wino efficiency mode. ErrorCode: {ErrorCode}",
                    enabled ? "enabling" : "disabling",
                    Marshal.GetLastPInvokeError());
            }
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Failed to {Action} Wino efficiency mode.", enabled ? "enable" : "disable");
        }
    }

    private static bool IsApplicationExiting()
        => (Application.Current as App)?.IsExiting == true;

    private static (WinoWindowKind Kind, string Name) CreateKey(WinoWindowKind kind, string? name)
    {
        var resolvedName = NormalizeName(name ?? kind.ToString());
        return (kind, string.IsNullOrWhiteSpace(resolvedName) ? kind.ToString() : resolvedName);
    }

    private static string NormalizeName(string name) => name.Trim();

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessPowerThrottlingState
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
    }

    [LibraryImport("user32.dll")]
    private static partial nint GetForegroundWindow();

    [LibraryImport("user32.dll")]
    private static partial uint GetWindowThreadProcessId(nint windowHandle, out uint processId);

    [LibraryImport("kernel32.dll")]
    private static partial IntPtr GetCurrentProcess();

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetProcessWorkingSetSizeEx(
        IntPtr hProcess,
        nuint dwMinimumWorkingSetSize,
        nuint dwMaximumWorkingSetSize,
        uint flags);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetPriorityClass(IntPtr hProcess, uint dwPriorityClass);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetProcessInformation(
        IntPtr hProcess,
        uint processInformationClass,
        ref ProcessPowerThrottlingState processInformation,
        uint processInformationSize);
}
