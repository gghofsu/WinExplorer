using System.Runtime.InteropServices;
using WinExplorer.Core;
using WinExplorer.Interop;
using WinExplorer.Services;

namespace WinExplorer.Shell;

/// <summary>
/// The engine. A port of w4po/ExplorerTabUtility's <c>ExplorerWatcher</c>: File Explorer
/// tabs are tracked through the shell's <c>ShellWindows</c> collection and its
/// <c>WindowRegistered</c> event, new windows are hidden and reopened as tabs of the one
/// main window on the same virtual desktop, and a folder that is already open on that
/// desktop gets its existing tab selected and refreshed instead of a duplicate.
/// </summary>
/// <remarks>
/// <para>
/// Everything COM lives on one pumping STA thread (<see cref="StaExecutor"/>): the
/// <c>ShellWindows</c> object, the event sinks and the <see cref="ShellPathComparer"/>.
/// The decision logic runs on worker threads and funnels COM work back to that thread.
/// </para>
/// <para>
/// On Windows 11 every Explorer <i>tab</i> is one <see cref="IWebBrowser2"/> entry of the
/// collection: <c>HWND</c> is the frame (<c>CabinetWClass</c>) and
/// <c>IShellBrowser.GetWindow</c> answers the tab (<c>ShellTabWindowClass</c>). Tab
/// creation and selection use Explorer's own accelerator commands
/// (<c>0xA21B</c> = Ctrl+T, <c>0xA221</c> = Ctrl+1..9, <c>0xA021</c> = Ctrl+W).
/// </para>
/// </remarks>
internal sealed class ExplorerWatcher : IDisposable
{
    /// <summary>One tracked Explorer tab.</summary>
    private sealed class TabEntry
    {
        public required IWebBrowser2 Browser;
        public nint TabHandle;
        public nint FrameHandle;
        // Last known desktop is only for closed-tab history. Routing always queries live.
        public Guid? DesktopId;
        public long CreatedAt = Environment.TickCount64;
        public string Location = string.Empty;
        public string Name = string.Empty;
        public ComEventSubscription? Events;
        public WebBrowserEventsSink? Sink;

        /// <summary>True while the window is being folded into a tab (never a dedupe target).</summary>
        public bool Folding;
    }

    private readonly Logger _log;
    private readonly SettingsStore _settings;
    private readonly TabHistory _history;
    private readonly StaExecutor _sta;
    private readonly StaExecutor _hookSta;

    /// <summary>Tab handles the engine created itself (so the registered-window handler
    /// does not treat them as user-created tabs). Pruned by age.</summary>
    private readonly Dictionary<nint, long> _engineCreatedTabs = new();

    /// <summary>
    /// User-created tabs whose folder had not arrived yet when they were created
    /// (middle-click on a slow folder): their duplicate check is retried when the tab's
    /// navigation completes. Pruned by age.
    /// </summary>
    private readonly Dictionary<nint, long> _pendingDedupeTabs = new();

    private readonly List<TabEntry> _entries = new();
    private readonly object _gate = new();
    private readonly SemaphoreSlim _openLock = new(1, 1);

    private object? _shellWindows;
    private ShellWindowsEventsSink? _shellWindowsSink;
    private ComEventSubscription? _shellWindowsEvents;
    private ShellPathComparer? _comparer;
    private VirtualDesktopManager? _desktops;
    private VirtualDesktopManager? _hookDesktops;
    private readonly ExplorerWindowRouter _windowRouter = new();

    private NativeMethods.WinEventProc? _windowCallback;
    private nint _windowHook;

    private readonly Dictionary<nint, long> _hiddenWindows = new();
    private System.Threading.Timer? _healthTimer;
    private int _healthRunning;

    /// <summary>Active-tab baselines for spotting user-performed tab switches.</summary>
    private readonly ActiveTabTracker _activeTabs = new();
    private System.Threading.Timer? _tabSwitchTimer;
    private int _tabSwitchRunning;

    private long _startedAt;
    private bool _started;
    private bool _disposed;

    /// <summary>Keep hands off brand new windows for this long after start (session restore).</summary>
    private const int StartupGraceMs = 5000;

    /// <summary>How long a user-created tab may wait for its folder before the duplicate check gives up.</summary>
    private const int PendingDedupeTimeoutMs = 10000;

    /// <summary>How often windows are checked for a tab switch the engine did not perform.</summary>
    private const int TabSwitchPollMs = 300;

    public ExplorerWatcher(Logger log, SettingsStore settings, TabHistory history)
    {
        _log = log;
        _settings = settings;
        _history = history;
        _sta = new StaExecutor("WinExplorer.Shell", log: log);

        // The CREATE/SHOW win-event hook lives on its own thread that does nothing but
        // pump: callbacks arrive as posted messages, and the shell thread is busy with COM
        // work exactly when windows are being created - which would delay the hide.
        _hookSta = new StaExecutor("WinExplorer.Hook", log: log);
    }

    /// <summary>Human readable one-liners for the activity list.</summary>
    public event EventHandler<string>? Activity;

    public bool IsRunning => _started;

    private AppSettings Settings => _settings.Current;

    // ------------------------------------------------------------------
    // Lifecycle
    // ------------------------------------------------------------------

    public async Task StartAsync()
    {
        if (_started || _disposed)
            return;
        _started = true;
        _startedAt = Environment.TickCount64;

        await _sta.RunAsync(InitializeShellObjects).ConfigureAwait(false);
        await _hookSta.RunAsync(InstallWindowHook).ConfigureAwait(false);

        _healthTimer = new System.Threading.Timer(_ => HealthCheck(), null, 5000, 5000);
        _tabSwitchTimer = new System.Threading.Timer(_ => PollActiveTabs(), null,
            TabSwitchPollMs, TabSwitchPollMs);
        _log.Info("Explorer watcher started.");
    }

    public void Stop()
    {
        if (!_started)
            return;
        _started = false;

        _healthTimer?.Dispose();
        _healthTimer = null;

        _tabSwitchTimer?.Dispose();
        _tabSwitchTimer = null;

        try
        {
            _hookSta.RunAsync(RemoveWindowHook).Wait(2000);
        }
        catch
        {
            // ignore
        }

        try
        {
            _sta.RunAsync(DisposeShellObjects).Wait(3000);
        }
        catch
        {
            // Shutting down; Explorer may already be gone.
        }

        RevealHiddenWindows(onlyExpired: false);
        _log.Info("Explorer watcher stopped.");
    }

    /// <summary>Creates the shell objects and hooks. Runs on the STA thread.</summary>
    private void InitializeShellObjects()
    {
        _comparer = new ShellPathComparer();
        _desktops = new VirtualDesktopManager();

        _shellWindows = new ShellWindowsClass();

        // Track everything that is already open. Windows that exist before WinExplorer
        // starts are tracked (so dedupe sees them) but never folded away behind the
        // user's back; the explicit "consolidate" action is for that.
        ForEachShellWindow(browser =>
        {
            MarkSeen(browser);
            AddEntry(browser);
        });

        _shellWindowsSink = new ShellWindowsEventsSink(OnWindowRegistered, OnWindowRevoked);
        _shellWindowsEvents = ComEventSubscription.TryAdvise(
            _shellWindows, typeof(DShellWindowsEvents).GUID, _shellWindowsSink);

        if (_shellWindowsEvents is null)
            _log.Warn("Could not subscribe to the shell's WindowRegistered event.");
    }

    /// <summary>
    /// Hide brand new Explorer windows as soon as Windows creates them; the registered
    /// handler decides whether they become a tab or get shown again. CREATE is the earliest
    /// useful notification, and SHOW retries the hide in case the frame was not ready yet.
    /// Runs on the dedicated hook thread, which only pumps messages.
    /// </summary>
    private void InstallWindowHook()
    {
        if (_windowHook != 0)
            return;

        _hookDesktops = new VirtualDesktopManager();
        _windowCallback = OnExplorerWindowCreatedOrShown;
        _windowHook = NativeMethods.SetWinEventHook(
            NativeMethods.EVENT_OBJECT_CREATE, NativeMethods.EVENT_OBJECT_SHOW,
            0, _windowCallback, 0, 0,
            NativeMethods.WINEVENT_OUTOFCONTEXT | NativeMethods.WINEVENT_SKIPOWNPROCESS);
    }

    /// <summary>Removes the window hook. Must run on the thread that installed it.</summary>
    private void RemoveWindowHook()
    {
        if (_windowHook != 0)
        {
            NativeMethods.UnhookWinEvent(_windowHook);
            _windowHook = 0;
        }
        _windowCallback = null;
        _hookDesktops?.Dispose();
        _hookDesktops = null;
    }

    /// <summary>Releases the shell objects. Runs on the STA thread.</summary>
    private void DisposeShellObjects()
    {
        _shellWindowsEvents?.Dispose();
        _shellWindowsEvents = null;
        _shellWindowsSink = null;

        List<TabEntry> entries;
        lock (_gate)
        {
            entries = _entries.ToList();
            _entries.Clear();
        }

        foreach (var entry in entries)
            ReleaseEntry(entry);

        if (_shellWindows is not null)
        {
            try { Marshal.ReleaseComObject(_shellWindows); }
            catch { /* ignore */ }
            _shellWindows = null;
        }

        _comparer?.Dispose();
        _comparer = null;
        _desktops?.Dispose();
        _desktops = null;
        _windowRouter.Clear();
    }

    // ------------------------------------------------------------------
    // Tracking tabs (ShellWindows bookkeeping)
    // ------------------------------------------------------------------

    /// <summary>Enumerates the ShellWindows items. Runs on the STA thread.</summary>
    private void ForEachShellWindow(Action<IWebBrowser2> action)
    {
        if (_shellWindows is not IShellWindows typed)
            return;

        if (typed.get_Count(out var count) != 0)
            return;

        for (var i = 0; i < count; i++)
        {
            try
            {
                if (typed.Item(i, out var item) != 0 || item is not IWebBrowser2 browser)
                    continue;

                action(browser);
            }
            catch
            {
                // A window can disappear while we enumerate.
            }
        }
    }

    private static bool WasSeen(IWebBrowser2 browser)
    {
        try { return browser.GetProperty("WinExplorerSeen") is not null; }
        catch { return true; }
    }

    private static void MarkSeen(IWebBrowser2 browser)
    {
        try { browser.PutProperty("WinExplorerSeen", true); }
        catch { /* ignore */ }
    }

    /// <summary>Starts tracking one shell window (tab). Runs on the STA thread.</summary>
    private TabEntry? AddEntry(IWebBrowser2 browser)
    {
        var entry = new TabEntry { Browser = browser };

        try
        {
            entry.FrameHandle = (nint)browser.HWND;
            entry.DesktopId = _desktops?.GetWindowDesktopId(entry.FrameHandle);
            entry.TabHandle = GetTabHandle(browser);
            entry.Location = ReadLocation(browser);
            entry.Name = ReadName(browser);
        }
        catch
        {
            // The window closed while we were looking at it.
            return null;
        }

        entry.Sink = new WebBrowserEventsSink(
            navigateComplete: () => OnEntryNavigated(entry),
            quit: () => OnEntryQuit(entry));
        entry.Events = ComEventSubscription.TryAdvise(browser, typeof(DWebBrowserEvents2).GUID, entry.Sink);

        lock (_gate)
        {
            if (_entries.Any(e => ReferenceEquals(e.Browser, browser) ||
                                  (entry.TabHandle != 0 && e.TabHandle == entry.TabHandle)))
            {
                // Already tracked (double registration).
                entry.Events?.Dispose();
                return _entries.First(e => ReferenceEquals(e.Browser, browser) ||
                                           (entry.TabHandle != 0 && e.TabHandle == entry.TabHandle));
            }

            _entries.Add(entry);
        }

        return entry;
    }

    /// <summary>The ShellTabWindowClass handle a shell window belongs to. STA thread.</summary>
    private static nint GetTabHandle(IWebBrowser2 browser)
    {
        try
        {
            if (browser is not IServiceProviderNative provider)
                return 0;

            var service = ShellViewRefresher.TopLevelBrowserService;
            var iid = typeof(Interop.IShellBrowser).GUID;
            if (provider.QueryService(ref service, ref iid, out var shellBrowser) != 0 || shellBrowser is null)
                return 0;

            try
            {
                return shellBrowser.GetWindow(out var hwnd) == 0 ? hwnd : 0;
            }
            finally
            {
                Marshal.ReleaseComObject(shellBrowser);
            }
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>The folder a shell window shows, normalized. STA thread.</summary>
    private static string ReadLocation(IWebBrowser2 browser)
    {
        try
        {
            var url = browser.LocationURL;
            if (!string.IsNullOrWhiteSpace(url))
                return PathNormalizer.Normalize(url);
        }
        catch
        {
            // fall through
        }

        // Virtual folders (This PC, Recycle Bin, ...) report no URL; ask the folder itself:
        // Document.Folder.Self.Path - late bound, the Document object has no stable IID.
        try
        {
            var document = browser.Document;
            if (document is null)
                return string.Empty;

            try
            {
                var folder = document.GetType().InvokeMember("Folder",
                    System.Reflection.BindingFlags.GetProperty, null, document, null);
                if (folder is null)
                    return string.Empty;

                var self = folder.GetType().InvokeMember("Self",
                    System.Reflection.BindingFlags.GetProperty, null, folder, null);
                if (self is null)
                    return string.Empty;

                var path = self.GetType().InvokeMember("Path",
                    System.Reflection.BindingFlags.GetProperty, null, self, null) as string;

                return PathNormalizer.Normalize(path);
            }
            finally
            {
                if (Marshal.IsComObject(document))
                    Marshal.ReleaseComObject(document);
            }
        }
        catch
        {
            return string.Empty;
        }
    }

    private static string ReadName(IWebBrowser2 browser)
    {
        try { return browser.LocationName ?? string.Empty; }
        catch { return string.Empty; }
    }

    /// <summary>NavigateComplete2: keep the entry's location fresh. STA thread.</summary>
    private void OnEntryNavigated(TabEntry entry)
    {
        try
        {
            // Never clobber a known location with an empty read: the shell can report no
            // folder for a moment between two navigations, and the duplicate detection
            // runs on this value.
            var current = ReadLocation(entry.Browser);
            if (current.Length > 0)
            {
                entry.Location = current;
                entry.Name = ReadName(entry.Browser);
            }

            if (entry.TabHandle == 0)
                entry.TabHandle = GetTabHandle(entry.Browser);
            entry.DesktopId = _desktops?.GetWindowDesktopId(entry.FrameHandle) ?? entry.DesktopId;

            // A user-created tab whose folder had not arrived when it was created gets
            // one more duplicate check now that its navigation has completed.
            if (entry.TabHandle != 0 && IsPendingDedupe(entry.TabHandle))
                _ = Task.Run(() => RecheckUserTabAsync(entry));
        }
        catch
        {
            // The tab may be mid-close.
        }
    }

    /// <summary>OnQuit: the tab (or its whole window) closed. STA thread.</summary>
    private void OnEntryQuit(TabEntry entry)
    {
        lock (_gate)
            _entries.Remove(entry);

        if (!entry.Folding && entry.Location.Length > 0)
            _history.RecordClosed(entry.Location,
                desktopId: _desktops?.GetWindowDesktopId(entry.FrameHandle) ?? entry.DesktopId);

        ReleaseEntry(entry);
    }

    private static void ReleaseEntry(TabEntry entry)
    {
        try { entry.Events?.Dispose(); }
        catch { /* ignore */ }
        entry.Events = null;

        try
        {
            if (Marshal.IsComObject(entry.Browser))
                Marshal.ReleaseComObject(entry.Browser);
        }
        catch
        {
            // ignore
        }
    }

    /// <summary>Entries whose COM object died without an OnQuit (Explorer crash).</summary>
    private void PruneDeadEntries()
    {
        List<TabEntry> snapshot;
        lock (_gate)
            snapshot = _entries.ToList();

        foreach (var entry in snapshot)
        {
            var alive = entry.TabHandle != 0 && NativeMethods.IsWindow(entry.TabHandle);
            if (!alive)
            {
                try
                {
                    _ = entry.Browser.HWND;
                    alive = true;
                }
                catch
                {
                    alive = false;
                }
            }

            if (alive)
                continue;

            lock (_gate)
                _entries.Remove(entry);

            if (!entry.Folding && entry.Location.Length > 0)
                _history.RecordClosed(entry.Location, desktopId: entry.DesktopId);

            ReleaseEntry(entry);
        }
    }

    // ------------------------------------------------------------------
    // New windows → tabs
    // ------------------------------------------------------------------

    /// <summary>
    /// EVENT_OBJECT_CREATE is the first chance to cloak a new frame; EVENT_OBJECT_SHOW
    /// retries if the frame was not ready at creation. Runs on the dedicated hook thread.
    /// </summary>
    private void OnExplorerWindowCreatedOrShown(nint hook, uint eventType, nint hwnd,
        int idObject, int idChild, uint threadId, uint time)
    {
        if ((eventType != NativeMethods.EVENT_OBJECT_CREATE &&
             eventType != NativeMethods.EVENT_OBJECT_SHOW) ||
            idObject != 0 || idChild != 0 || hwnd == 0 || _disposed)
            return;

        try
        {
            var settings = Settings;
            if (!settings.Enabled || !settings.SingleWindowMode)
                return;

            if (Environment.TickCount64 - _startedAt < StartupGraceMs)
                return;

            if (NativeMethods.IsCtrlDown() && NativeMethods.IsShiftDown())
                return;

            if (!NativeMethods.HasClassName(hwnd, NativeMethods.ExplorerWindowClass))
                return;

            // A window we already track is not a new window (it is being shown again).
            List<nint> otherFrames;
            lock (_gate)
            {
                if (_entries.Any(e => e.FrameHandle == hwnd))
                    return;
                otherFrames = _entries.Where(e => !e.Folding)
                    .Select(e => e.FrameHandle).Distinct().ToList();
            }

            // The first window on EACH desktop stays visible. Never cloak a window
            // just because another desktop happens to have Explorer open already.
            var desktop = new ExplorerDesktopScope(_hookDesktops?.GetWindowDesktopId(hwnd));
            if (_hookDesktops is null || !otherFrames.Any(w => _hookDesktops.IsInScope(w, desktop)))
                return;

            if (WindowAnimator.Hide(hwnd))
            {
                lock (_gate)
                    _hiddenWindows[hwnd] = Environment.TickCount64;
            }
        }
        catch
        {
            // Never let the hook callback throw.
        }
    }

    /// <summary>ShellWindows.WindowRegistered: a new tab or window exists. STA thread.</summary>
    private void OnWindowRegistered(int cookie)
    {
        // Leave the event thread immediately; the shell is still inside Register().
        _ = Task.Run(ProcessRegisteredWindowAsync);
    }

    private void OnWindowRevoked(int cookie)
    {
        _ = Task.Run(() =>
        {
            try { PruneDeadEntries(); }
            catch { /* ignore */ }
        });
    }

    private async Task ProcessRegisteredWindowAsync()
    {
        TabEntry? entry = null;
        var keepHidden = false;

        try
        {
            var deliberateWindow = NativeMethods.IsCtrlDown() && NativeMethods.IsShiftDown();

            // The new entry may need a moment to surface in the collection.
            var deadline = Environment.TickCount64 + 2500;
            while (entry is null && Environment.TickCount64 < deadline)
            {
                entry = await _sta.RunWithTimeoutAsync<TabEntry?>(() =>
                {
                    TabEntry? found = null;
                    ForEachShellWindow(browser =>
                    {
                        if (found is not null || WasSeen(browser))
                            return;

                        MarkSeen(browser);
                        found = AddEntry(browser);
                    });
                    return found;
                }, null, 3000).ConfigureAwait(false);

                if (entry is null)
                    await Task.Delay(70).ConfigureAwait(false);
            }

            if (entry is null)
                return;

            // A brand new window can register before its first navigation finished, so its
            // location may still be empty; give NavigateComplete2 a moment to fill it in.
            if (entry.Location.Length == 0)
            {
                var found = entry;
                var locationDeadline = Environment.TickCount64 + 1500;
                while (found.Location.Length == 0 && Environment.TickCount64 < locationDeadline)
                {
                    await Task.Delay(60).ConfigureAwait(false);
                    if (found.Location.Length == 0)
                    {
                        await _sta.RunWithTimeoutAsync<bool>(() =>
                        {
                            try { found.Location = ReadLocation(found.Browser); }
                            catch { /* mid-navigation */ }
                            return true;
                        }, false, 1000).ConfigureAwait(false);
                    }
                }
            }

            var frame = entry.FrameHandle;
            var location = entry.Location;
            _log.Debug($"Shell window registered: tab 0x{entry.TabHandle:X} in 0x{frame:X} -> '{location}'.");

            var settings = Settings;

            if (deliberateWindow || !settings.Enabled)
                return;

            if (Environment.TickCount64 - _startedAt < StartupGraceMs)
                return;

            var frameTabs = frame != 0 ? ExplorerWindows.GetTabs(frame) : new List<nint>();

            // A tab added to an *existing* window (Ctrl+T, middle-click, "open in new
            // tab") is not a window to fold: bring it to the front - Explorer opens it in
            // the background - and keep the special folders at the left of the strip.
            // The tab's own window can register before it shows up in the frame's
            // z-order, so tracked siblings count as evidence too - missing a user-created
            // tab here is what turns a middle-click on an open folder into a permanent
            // duplicate tab.
            int siblings;
            lock (_gate)
            {
                // A tracked sibling whose tab handle never came back still proves the
                // window already had a tab; only a known-dead handle is not evidence.
                siblings = _entries.Count(e => e.FrameHandle == frame &&
                                               !ReferenceEquals(e, entry) &&
                                               (e.TabHandle == 0 || NativeMethods.IsWindow(e.TabHandle)));
            }

            var userTab = frameTabs.Count > 1 || siblings > 0;

            // Control Panel is not a folder; excluded folders are left alone entirely.
            if (location.Length > 0 &&
                (location.StartsWith(PathNormalizer.ControlPanel, StringComparison.OrdinalIgnoreCase) ||
                 settings.IsExcluded(PathNormalizer.Normalize(location))))
            {
                return;
            }

            if (userTab)
            {
                // The folder may still be loading (middle-click, "open in new tab");
                // HandleUserCreatedTabAsync waits for it before deciding duplicates.
                await HandleUserCreatedTabAsync(frame, entry, Math.Max(frameTabs.Count, siblings + 1))
                    .ConfigureAwait(false);
                return;
            }

            // Without a location the window's content cannot be reproduced in a tab;
            // folding it would lose whatever the user opened. Leave it alone.
            if (location.Length == 0)
                return;

            if (!settings.SingleWindowMode)
                return;

            // Choose a separate main window per desktop, including this frame in the
            // choice so the first window on a new desktop becomes its main window.
            var desktop = await CaptureDesktopScopeAsync(frame).ConfigureAwait(false);
            var mainWindow = await GetMainWindowAsync(desktop).ConfigureAwait(false);
            if (mainWindow == 0 || mainWindow == frame || frameTabs.Count != 1)
                return;

            // A tab the user just dragged out of a window is a deliberate window too:
            // its folder shows up in the history as "closed" a moment ago.
            if (_history.WasClosedRecently(location, 2000, desktop.Id))
                return;

            // From here on the window is ours: keep it invisible and move its folder over.
            if (WindowAnimator.Hide(frame))
            {
                lock (_gate)
                    _hiddenWindows[frame] = Environment.TickCount64;
            }

            entry.Folding = true;

            var result = await OpenAsTabInScopeAsync(location, desktop, activate: true,
                allowDuplicate: false, excludeFrame: frame, preferredWindow: mainWindow).ConfigureAwait(false);

            if (result.Succeeded && result.Outcome != OpenOutcome.OpenedNewWindow &&
                await IsWindowInScopeAsync(frame, desktop).ConfigureAwait(false) &&
                await IsWindowInScopeAsync(result.Window, desktop).ConfigureAwait(false))
            {
                keepHidden = true;

                await _sta.RunWithTimeoutAsync<bool>(() =>
                {
                    try { entry.Browser.Quit(); }
                    catch { /* it may already be gone */ }
                    return true;
                }, false, 3000).ConfigureAwait(false);

                Activity?.Invoke(this, result.Outcome == OpenOutcome.SwitchedToExistingTab
                    ? $"\"{PathNormalizer.ToDisplayName(location)}\" was already open - switched to its tab."
                    : $"Opened \"{PathNormalizer.ToDisplayName(location)}\" as a tab.");
            }
            else
            {
                entry.Folding = false;
                _log.Warn($"Window 0x{frame:X} ('{location}') could not be folded into a tab; it stays a window.");
            }
        }
        catch (Exception ex)
        {
            _log.Error("Handling a new Explorer window failed", ex);
        }
        finally
        {
            // Whatever happened: never leave an invisible window behind.
            if (!keepHidden && entry is not null)
                RevealWindow(entry.FrameHandle);

            RevealHiddenWindows(onlyExpired: true);
        }
    }

    private void RevealWindow(nint hwnd)
    {
        if (hwnd == 0)
            return;

        bool wasHidden;
        lock (_gate)
            wasHidden = _hiddenWindows.Remove(hwnd);

        if (wasHidden && NativeMethods.IsWindow(hwnd))
            WindowAnimator.Show(hwnd);
    }

    /// <summary>Shows hidden windows nobody claimed (safety net, like ETU's ShowAgain).</summary>
    private void RevealHiddenWindows(bool onlyExpired)
    {
        List<nint> stale;
        lock (_gate)
        {
            var now = Environment.TickCount64;
            stale = _hiddenWindows
                .Where(p => !onlyExpired || now - p.Value > 4000)
                .Select(p => p.Key)
                .ToList();

            foreach (var hwnd in stale)
                _hiddenWindows.Remove(hwnd);
        }

        foreach (var hwnd in stale)
        {
            if (NativeMethods.IsWindow(hwnd))
                WindowAnimator.Show(hwnd);
        }
    }

    // ------------------------------------------------------------------
    // Tabs the user creates inside a window
    // ------------------------------------------------------------------

    /// <summary>
    /// A new tab appeared in an existing window: Ctrl+T, a middle-clicked folder, or
    /// "Open in new tab". Explorer leaves middle-click tabs in the background, so a unique
    /// tab is brought to the front. If its folder is already open, the redundant tab is
    /// closed and the existing one is selected (and refreshed); special folders keep their
    /// fixed position. The folder is settled first - the tab registers while its first
    /// navigation is still running - so the duplicate check never runs against an empty
    /// or transient folder.
    /// </summary>
    private async Task HandleUserCreatedTabAsync(nint frame, TabEntry entry, int tabCount)
    {
        // Tabs the engine creates itself are navigated and placed by OpenAsTabAsync.
        // User-created tabs wait on _openLock, so an engine tab created at the same time
        // will have been marked by the time this handler gets to inspect it.
        if (IsEngineCreatedTab(entry.TabHandle))
            return;

        // The tab window can appear after its ShellWindows entry; without the handle the
        // tab can neither be selected nor excluded from the duplicate search.
        var tab = await WaitForTabHandleAsync(entry, 1500).ConfigureAwait(false);
        if (tab == 0 || IsEngineCreatedTab(tab))
            return;

        // A middle-clicked folder is still on its way into the tab. Wait until the folder
        // stops changing - deciding the duplicate question on an empty or transient folder
        // is exactly how the same folder ends up in two tabs.
        var (settled, folder) = await WaitForSettledLocationAsync(entry, 2500).ConfigureAwait(false);
        var desktop = await CaptureDesktopScopeAsync(frame).ConfigureAwait(false);

        await _openLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (IsEngineCreatedTab(entry.TabHandle) || !NativeMethods.IsWindow(entry.TabHandle) ||
                !await IsWindowInScopeAsync(frame, desktop).ConfigureAwait(false))
                return;

            if (settled && folder.Length > 0)
            {
                ClearPendingDedupe(entry.TabHandle);

                // Control Panel is not a folder; excluded folders are left alone entirely.
                if (folder.StartsWith(PathNormalizer.ControlPanel, StringComparison.OrdinalIgnoreCase) ||
                    Settings.IsExcluded(folder))
                    return;

                // Explorer creates the tab before we learn where it is going. If that
                // folder already has a tab, close this just-created duplicate and select
                // the original.
                var existing = await FindExistingTabAsync(folder, desktop, excludeTab: entry.TabHandle)
                    .ConfigureAwait(false);
                if (existing is not null)
                {
                    // Make the just-created tab active first so Ctrl+W is routed to this
                    // duplicate, even when Explorer initially opened it in the background.
                    if (!await IsWindowInScopeAsync(existing.Value.Frame, desktop).ConfigureAwait(false) ||
                        !await SelectNewTabAsync(frame, entry.TabHandle).ConfigureAwait(false))
                        return;
                    entry.Folding = true;
                    NativeMethods.SendMessage(entry.TabHandle, NativeMethods.WM_COMMAND,
                        NativeMethods.ExplorerCommandCloseTab, 0);
                    await SwitchToExistingTabWithRetryAsync(existing.Value.Frame, existing.Value.Tab, desktop)
                        .ConfigureAwait(false);
                    _history.Forget(folder, desktop.Id);
                    _log.Info($"Closed a duplicate user-created tab for '{folder}' and switched to the existing tab.");
                    return;
                }
            }
            else
            {
                // The folder never showed up in time; the duplicate check runs again when
                // the tab's navigation completes (see OnEntryNavigated). That event may
                // already have fired - Busy can outlive NavigateComplete2 - so schedule
                // the retry here as well: whichever run finds the pending mark first does
                // the check, the other one exits.
                RememberPendingDedupe(entry.TabHandle);
                var pending = entry;
                _ = Task.Run(() => RecheckUserTabAsync(pending));
            }

            await SelectNewTabAsync(frame, entry.TabHandle).ConfigureAwait(false);

            // Placement at the left needs the folder; with an unsettled folder there is
            // nothing to place yet.
            var settings = Settings;
            if (!settled || !settings.KeepSpecialFoldersFirst ||
                SpecialFolders.Rank(folder) is not int rank)
                return;

            if (FrameHasSpecialOfRank(frame, rank, excludeTab: entry.TabHandle))
                return;

            // The new tab sits at the end of the strip and already shows the folder, so
            // the same rotation as for engine-created tabs applies; when the folder
            // already belongs at the end (false), there is nothing to do.
            await TryPlaceSpecialFolderAsync(frame, tabCount - 1, entry, folder, rank)
                .ConfigureAwait(false);
        }
        finally
        {
            _openLock.Release();
        }
    }

    /// <summary>
    /// One more duplicate check for a user-created tab whose folder was unknown when the
    /// tab appeared: either the navigation it was waiting for has now completed or the
    /// short retry fired. If the folder is already open the late tab is closed and the
    /// existing tab selected and refreshed - the same treatment a fast tab gets in
    /// <see cref="HandleUserCreatedTabAsync"/>. The pending mark, measured from the
    /// tab's creation, bounds the whole retry loop.
    /// </summary>
    private async Task RecheckUserTabAsync(TabEntry entry)
    {
        try
        {
            var tab = entry.TabHandle;
            if (tab == 0 || !IsPendingDedupe(tab))
                return;

            if (IsEngineCreatedTab(tab) || entry.Folding || !NativeMethods.IsWindow(tab))
            {
                ClearPendingDedupe(tab);
                return;
            }

            // Wait for the folder outside the open queue: a slow folder must not block
            // unrelated opens while it settles.
            var (settled, folder) = await WaitForSettledLocationAsync(entry, 1500)
                .ConfigureAwait(false);
            if (!settled || folder.Length == 0)
            {
                // Still moving (chained navigations): the pending mark stays - its
                // timestamp is measured from the tab's creation, so the whole retry
                // loop is bounded by the pending window - and the check is retried
                // shortly instead of trusting the next NavigateComplete, which may
                // already have fired.
                if (IsPendingDedupe(tab))
                {
                    _ = Task.Run(async () =>
                    {
                        await Task.Delay(600).ConfigureAwait(false);
                        await RecheckUserTabAsync(entry).ConfigureAwait(false);
                    });
                }
                return;
            }

            await _openLock.WaitAsync().ConfigureAwait(false);
            try
            {
                // Another run may have finished the job while this one waited for the
                // queue, and the user may have navigated the tab on in the meantime.
                if (!IsPendingDedupe(tab))
                    return;
                ClearPendingDedupe(tab);

                if (IsEngineCreatedTab(tab) || entry.Folding || !NativeMethods.IsWindow(tab) ||
                    !string.Equals(entry.Location, folder, StringComparison.OrdinalIgnoreCase))
                    return;

                var desktop = await CaptureDesktopScopeAsync(entry.FrameHandle).ConfigureAwait(false);
                var existing = await FindExistingTabAsync(folder, desktop, excludeTab: tab).ConfigureAwait(false);
                if (existing is null)
                    return;

                var frame = entry.FrameHandle != 0 ? entry.FrameHandle : NativeMethods.GetParent(tab);
                if (!await IsWindowInScopeAsync(existing.Value.Frame, desktop).ConfigureAwait(false) ||
                    !await SelectTabByHandleAsync(frame, tab).ConfigureAwait(false))
                    return;
                entry.Folding = true;
                NativeMethods.SendMessage(tab, NativeMethods.WM_COMMAND,
                    NativeMethods.ExplorerCommandCloseTab, 0);
                await SwitchToExistingTabWithRetryAsync(existing.Value.Frame, existing.Value.Tab, desktop)
                    .ConfigureAwait(false);
                _history.Forget(folder, desktop.Id);
                _log.Info($"Closed a duplicate user-created tab for '{folder}' (folder arrived late) and switched to the existing tab.");
            }
            finally
            {
                _openLock.Release();
            }
        }
        catch (Exception ex)
        {
            _log.Warn($"Late duplicate check failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Selects a tab that was just appended at the end of the strip. One Ctrl+&lt;last&gt;
    /// normally does it; the index walk is only the fallback.
    /// </summary>
    private static async Task<bool> SelectNewTabAsync(nint frame, nint tab)
    {
        var tabs = ExplorerWindows.GetTabs(frame);
        if (tabs.Count == 0 || !tabs.Contains(tab))
            return false;
        if (tabs[0] == tab)
            return true;

        SelectTabByIndex(frame, tabs.Count - 1);
        var active = await WaitForActiveTabChangeAsync(frame, tabs[0], 600).ConfigureAwait(false);
        if (active == tab)
            return true;

        return await SelectTabByHandleAsync(frame, tab).ConfigureAwait(false);
    }

    private bool IsEngineCreatedTab(nint tabHandle)
    {
        lock (_gate)
            return _engineCreatedTabs.ContainsKey(tabHandle);
    }

    private void RememberEngineCreatedTab(nint tabHandle)
    {
        var now = Environment.TickCount64;
        lock (_gate)
        {
            foreach (var old in _engineCreatedTabs.Where(p => now - p.Value > 15000).Select(p => p.Key).ToList())
                _engineCreatedTabs.Remove(old);

            _engineCreatedTabs[tabHandle] = now;
        }
    }

    // ------------------------------------------------------------------
    // User-created tabs whose folder arrives late
    // ------------------------------------------------------------------

    private void RememberPendingDedupe(nint tabHandle)
    {
        var now = Environment.TickCount64;
        lock (_gate)
        {
            foreach (var old in _pendingDedupeTabs
                         .Where(p => now - p.Value > PendingDedupeTimeoutMs)
                         .Select(p => p.Key).ToList())
            {
                _pendingDedupeTabs.Remove(old);
            }

            // Keep the original timestamp: the window is measured from creation, not
            // from the last retry.
            if (!_pendingDedupeTabs.ContainsKey(tabHandle))
                _pendingDedupeTabs[tabHandle] = now;
        }
    }

    private bool IsPendingDedupe(nint tabHandle)
    {
        lock (_gate)
        {
            if (!_pendingDedupeTabs.TryGetValue(tabHandle, out var since))
                return false;

            if (Environment.TickCount64 - since > PendingDedupeTimeoutMs)
            {
                _pendingDedupeTabs.Remove(tabHandle);
                return false;
            }

            return true;
        }
    }

    private void ClearPendingDedupe(nint tabHandle)
    {
        lock (_gate)
            _pendingDedupeTabs.Remove(tabHandle);
    }

    private bool FrameHasSpecialOfRank(nint frame, int rank, nint excludeTab)
    {
        lock (_gate)
        {
            return _entries.Any(e => e.FrameHandle == frame &&
                                     e.TabHandle != excludeTab &&
                                     SpecialFolders.Rank(e.Location) == rank);
        }
    }

    /// <summary>
    /// The tab's <c>ShellTabWindowClass</c> handle, waiting for the shell to create the
    /// window (it can register with <c>ShellWindows</c> first). 0 when it never appears.
    /// </summary>
    private async Task<nint> WaitForTabHandleAsync(TabEntry entry, int timeoutMs)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (true)
        {
            if (entry.TabHandle != 0)
            {
                if (NativeMethods.IsWindow(entry.TabHandle))
                    return entry.TabHandle;
                return 0;
            }

            await _sta.RunWithTimeoutAsync<bool>(() =>
            {
                try { entry.TabHandle = GetTabHandle(entry.Browser); }
                catch { /* mid-creation */ }
                return true;
            }, false, 1500).ConfigureAwait(false);

            if (entry.TabHandle != 0)
                return NativeMethods.IsWindow(entry.TabHandle) ? entry.TabHandle : 0;

            if (Environment.TickCount64 >= deadline)
                return 0;

            await Task.Delay(50).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Waits until the tab's folder is known and stays put. A user-created tab registers
    /// before its first navigation is done (middle-click, "Open in new tab"), and a new
    /// tab page can show a transient folder on the way there; deciding the duplicate
    /// question against an empty or transient folder is exactly how the same folder ends
    /// up in two tabs. <c>Busy</c> keeps the wait going while a navigation is in flight
    /// and the quiet window covers the gap between two navigations.
    /// </summary>
    private async Task<(bool Settled, string Location)> WaitForSettledLocationAsync(TabEntry entry,
        int timeoutMs)
    {
        const int pollMs = 100;
        const int quietMs = 300;

        var deadline = Environment.TickCount64 + timeoutMs;
        var last = string.Empty;
        var stableSince = Environment.TickCount64;

        while (true)
        {
            var (current, busy) = await _sta.RunWithTimeoutAsync(() =>
            {
                string location;
                bool isBusy;
                try { location = ReadLocation(entry.Browser); }
                catch { location = string.Empty; }

                // Unknown counts as "still navigating": a guess must not settle the tab.
                try { isBusy = entry.Browser.Busy; }
                catch { isBusy = true; }

                if (location.Length > 0)
                {
                    entry.Location = location;
                    entry.Name = ReadName(entry.Browser);
                }

                return (location, isBusy);
            }, (string.Empty, true), 1500).ConfigureAwait(false);

            var location = current.Length > 0 ? current : entry.Location;

            if (location.Length > 0 && !busy &&
                string.Equals(location, last, StringComparison.OrdinalIgnoreCase))
            {
                if (Environment.TickCount64 - stableSince >= quietMs)
                    return (true, PathNormalizer.Normalize(location));
            }
            else
            {
                last = location;
                stableSince = Environment.TickCount64;
            }

            // A candidate that is quietly accumulating its quiet window gets that window
            // even when the deadline passes; only a still-empty or still-changing tab
            // gives up on time.
            var settling = location.Length > 0 && !busy &&
                           string.Equals(location, last, StringComparison.OrdinalIgnoreCase);
            if (Environment.TickCount64 >= deadline && !settling)
                return (false, PathNormalizer.Normalize(location));

            await Task.Delay(pollMs).ConfigureAwait(false);
        }
    }

    // ------------------------------------------------------------------
    // Opening folders
    // ------------------------------------------------------------------

    /// <summary>
    /// Shows <paramref name="location"/> according to the rules: switch to the tab that
    /// already shows it on this desktop, otherwise add a tab to this desktop's main
    /// window (special folders go to the left), otherwise open its first window.
    /// </summary>
    public async Task<OpenResult> OpenAsTabAsync(string location, bool activate = true,
        bool allowDuplicate = false, nint excludeFrame = 0, nint preferredWindow = 0)
    {
        var desktop = await CaptureDesktopScopeAsync(excludeFrame).ConfigureAwait(false);
        return await OpenAsTabInScopeAsync(location, desktop, activate, allowDuplicate,
            excludeFrame, preferredWindow).ConfigureAwait(false);
    }

    private async Task<OpenResult> OpenAsTabInScopeAsync(string location, ExplorerDesktopScope desktop,
        bool activate = true, bool allowDuplicate = false, nint excludeFrame = 0, nint preferredWindow = 0)
    {
        var path = PathNormalizer.Normalize(location);
        if (path.Length == 0)
            path = ShellDefaults.GetLaunchLocation();

        await _openLock.WaitAsync().ConfigureAwait(false);
        try
        {
            // A queued merge must not follow a source window that was moved to a
            // different desktop while waiting for another open to finish.
            if (excludeFrame != 0 && !await IsWindowInScopeAsync(excludeFrame, desktop).ConfigureAwait(false))
                return new OpenResult(OpenOutcome.Failed, path, Message: "The source window changed desktops.");

            var settings = Settings;
            var dedupe = !allowDuplicate &&
                         settings.WhenAlreadyOpen == AlreadyOpenBehavior.SwitchToExistingTab;

            if (dedupe)
            {
                var existing = await FindExistingTabAsync(path, desktop, excludeFrame).ConfigureAwait(false);
                if (existing is not null &&
                    await SwitchToExistingTabWithRetryAsync(existing.Value.Frame, existing.Value.Tab,
                        desktop, activate).ConfigureAwait(false))
                {
                    _history.Forget(path, desktop.Id);
                    _log.Info($"Switched to the tab that already shows '{path}'.");
                    return new OpenResult(OpenOutcome.SwitchedToExistingTab, path,
                        existing.Value.Frame, existing.Value.Tab);
                }

                if (existing is not null)
                {
                    // The switch failed twice. Confirm the folder is really still open
                    // before giving up: a tab closed (or moved to another desktop) in the
                    // meantime must not block a fresh open, but a folder that is still
                    // shown somewhere must never get a second copy.
                    existing = await FindExistingTabAsync(path, desktop, excludeFrame)
                        .ConfigureAwait(false);
                    if (existing is not null)
                    {
                        _log.Warn($"'{path}' is already open but its tab could not be selected; not opening a duplicate.");
                        return new OpenResult(OpenOutcome.Failed, path,
                            Message: "That folder is already open, but its tab could not be brought to the front.");
                    }
                }
            }

            var mainWindow = await GetMainWindowAsync(desktop, excludeFrame, preferredWindow)
                .ConfigureAwait(false);
            if (mainWindow == 0)
                return OpenNewWindow(path);

            var tabsBefore = ExplorerWindows.GetTabs(mainWindow);
            if (tabsBefore.Count == 0)
            {
                // No tab support (pre-22H2 build): a window is the only honest fallback.
                return OpenNewWindow(path);
            }

            // Ctrl+T. Explorer appends the new tab at the end of the strip and selects it.
            NativeMethods.PostMessage(tabsBefore[0], NativeMethods.WM_COMMAND,
                NativeMethods.ExplorerCommandNewTab, 0);

            var newTab = await WaitForNewTabAsync(mainWindow, tabsBefore, 2000).ConfigureAwait(false);
            if (newTab == 0)
            {
                _log.Warn("Explorer did not create a tab; opening a window instead.");
                return OpenNewWindow(path);
            }

            // Mark it ours so the registered-window handler leaves it alone.
            RememberEngineCreatedTab(newTab);

            var entry = await WaitForEntryAsync(newTab, 2500).ConfigureAwait(false);
            if (entry is null)
            {
                // Without the COM object the tab cannot be navigated; take it back.
                NativeMethods.SendMessage(newTab, NativeMethods.WM_COMMAND,
                    NativeMethods.ExplorerCommandCloseTab, 0);
                _log.Warn("The new tab never registered with the shell; opening a window instead.");
                return OpenNewWindow(path);
            }

            // A special folder goes to its fixed place on the left - also when it was
            // requested as an explicit new tab - unless a tab with the same special
            // folder already keeps that place.
            var placed = false;
            if (settings.KeepSpecialFoldersFirst &&
                SpecialFolders.Rank(path) is int rank &&
                !FrameHasSpecialOfRank(mainWindow, rank, excludeTab: newTab))
            {
                placed = await TryPlaceSpecialFolderAsync(mainWindow, tabsBefore.Count, entry, path, rank)
                    .ConfigureAwait(false);
            }

            if (!placed)
                await NavigateAsync(entry, path).ConfigureAwait(false);

            if (activate)
                await ActivateWindowAsync(mainWindow).ConfigureAwait(false);

            _history.Forget(path, desktop.Id);
            _log.Info($"Opened '{path}' as a tab in 0x{mainWindow:X}.");
            return new OpenResult(OpenOutcome.OpenedNewTab, path, mainWindow, newTab);
        }
        catch (Exception ex)
        {
            _log.Error($"Opening '{path}' failed", ex);
            return new OpenResult(OpenOutcome.Failed, path, Message: ex.Message);
        }
        finally
        {
            _openLock.Release();
        }
    }

    /// <summary>Opens a real window (explicit request, or nothing to put a tab into).</summary>
    public OpenResult OpenNewWindow(string location)
    {
        var path = PathNormalizer.Normalize(location);
        if (path.Length == 0)
            path = ShellDefaults.GetLaunchLocation();

        try
        {
            NativeMethods.BypassForegroundLock();

            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "explorer.exe",
                // A bare path can make Explorer itself reuse a window on another
                // desktop, bypassing our routing. /n explicitly requests a new frame.
                Arguments = BuildNewWindowArguments(path),
                UseShellExecute = false
            });

            _log.Info($"Opened '{path}' in a new window.");
            return new OpenResult(OpenOutcome.OpenedNewWindow, path);
        }
        catch (Exception ex)
        {
            _log.Error($"Opening a window for '{path}' failed", ex);
            return new OpenResult(OpenOutcome.Failed, path, Message: ex.Message);
        }
    }

    internal static string BuildNewWindowArguments(string path) => $"/n,\"{path}\"";

    /// <summary>Opens a second tab with the folder of the active tab (duplicates allowed).</summary>
    public async Task<OpenResult> DuplicateActiveTabAsync(nint window = 0)
    {
        var desktop = await CaptureDesktopScopeAsync().ConfigureAwait(false);
        var frame = await GetMainWindowAsync(desktop,
            preferred: window != 0 ? window : ExplorerWindows.GetForegroundWindow()).ConfigureAwait(false);
        if (frame == 0)
            return new OpenResult(OpenOutcome.Failed, string.Empty, Message: "No File Explorer window is open.");

        var activeTab = ExplorerWindows.GetActiveTab(frame);
        var entry = FindEntryByTab(activeTab);
        if (entry is null || entry.Location.Length == 0)
            return new OpenResult(OpenOutcome.Failed, string.Empty, Message: "The active tab reports no folder.");

        return await OpenAsTabInScopeAsync(entry.Location, desktop, activate: true, allowDuplicate: true,
            preferredWindow: frame).ConfigureAwait(false);
    }

    /// <summary>Reopens the most recently closed folder as a tab.</summary>
    public async Task<OpenResult> ReopenLastClosedAsync(nint window = 0)
    {
        var desktop = await CaptureDesktopScopeAsync().ConfigureAwait(false);
        var closed = _history.TakeMostRecent(desktop.Id);
        if (closed is null)
            return new OpenResult(OpenOutcome.Failed, string.Empty, Message: "No recently closed folder.");

        return await OpenAsTabInScopeAsync(closed.Path, desktop, activate: true, preferredWindow: window)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Folds other windows on the current desktop into that desktop's main window.
    /// Explicit action (tray menu / --single-window); other desktops are left alone.
    /// </summary>
    public async Task<int> ConsolidateAsync(nint keepWindow = 0)
    {
        var desktop = await CaptureDesktopScopeAsync().ConfigureAwait(false);
        var target = await GetMainWindowAsync(desktop,
            preferred: keepWindow != 0 ? keepWindow : ExplorerWindows.GetForegroundWindow()).ConfigureAwait(false);
        if (target == 0)
            return 0;

        var folded = 0;
        var frames = await _sta.RunWithTimeoutAsync(() => ExplorerWindows.GetWindows()
            .Where(w => w != target && _desktops?.IsInScope(w, desktop) == true).ToList(),
            new List<nint>(), 2000).ConfigureAwait(false);
        foreach (var frame in frames)
        {
            List<TabEntry> tabs;
            lock (_gate)
                tabs = _entries.Where(e => e.FrameHandle == frame).ToList();

            if (tabs.Count == 0)
                continue;

            if (tabs.Any(t => t.Location.Length == 0) ||
                tabs.Any(t => Settings.IsExcluded(t.Location)) ||
                tabs.Any(t => t.Location.StartsWith(PathNormalizer.ControlPanel, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            var allMoved = true;
            foreach (var tab in tabs)
            {
                tab.Folding = true;
                var result = await OpenAsTabInScopeAsync(tab.Location, desktop, activate: false,
                    excludeFrame: frame, preferredWindow: target).ConfigureAwait(false);

                if (!result.Succeeded || result.Outcome == OpenOutcome.OpenedNewWindow)
                {
                    tab.Folding = false;
                    allMoved = false;
                    break;
                }
            }

            if (!allMoved || !await IsWindowInScopeAsync(frame, desktop).ConfigureAwait(false) ||
                !await IsWindowInScopeAsync(target, desktop).ConfigureAwait(false))
            {
                foreach (var tab in tabs)
                    tab.Folding = false;
                continue;
            }

            await _sta.RunWithTimeoutAsync<bool>(() =>
            {
                foreach (var tab in tabs)
                {
                    try { tab.Browser.Quit(); }
                    catch { /* already gone */ }
                }
                return true;
            }, false, 4000).ConfigureAwait(false);

            folded++;
        }

        if (folded > 0)
        {
            await ActivateWindowAsync(target).ConfigureAwait(false);
            Activity?.Invoke(this, folded == 1
                ? "Folded an extra Explorer window into tabs."
                : $"Folded {folded} extra Explorer windows into tabs.");
        }

        return folded;
    }

    // ------------------------------------------------------------------
    // Dedupe / tab selection
    // ------------------------------------------------------------------

    private async Task<bool> SwitchToExistingTabAsync(nint frame, nint tab, ExplorerDesktopScope desktop,
        bool activate = true)
    {
        if (!await IsWindowInScopeAsync(frame, desktop).ConfigureAwait(false))
            return false;

        return await TabSwitcher.SwitchAsync(frame, tab, activate, ActivateWindowAsync,
            SelectTabByHandleAsync, RefreshTabAsync).ConfigureAwait(false);
    }

    /// <summary>
    /// Tries the switch twice: an already-open folder must never end up with a second
    /// copy just because the first attempt landed while the destination window was
    /// still activating or the tab strip was mid-switch.
    /// </summary>
    private async Task<bool> SwitchToExistingTabWithRetryAsync(nint frame, nint tab,
        ExplorerDesktopScope desktop, bool activate = true)
    {
        if (await SwitchToExistingTabAsync(frame, tab, desktop, activate).ConfigureAwait(false))
            return true;

        await Task.Delay(250).ConfigureAwait(false);
        return await SwitchToExistingTabAsync(frame, tab, desktop, activate).ConfigureAwait(false);
    }

    /// <summary>
    /// Refresh the actual folder view after selection has finished and its navigation is
    /// quiet. IWebBrowser2.Refresh alone can silently do nothing during a tab switch.
    /// </summary>
    private async Task RefreshTabAsync(nint tab)
    {
        var entry = FindEntryByTab(tab);
        if (entry is null)
            return;

        await WaitForSettledLocationAsync(entry, 1500).ConfigureAwait(false);
        var refreshed = await _sta.RunWithTimeoutAsync(() =>
        {
            if (!NativeMethods.IsWindow(tab))
                return false;

            if (entry.Browser is IServiceProviderNative provider && ShellViewRefresher.TryRefresh(provider, tab))
                return true;

            // Some shell versions do not expose a view through the browser service.
            // Keep the automation refresh as a fallback, and report failures, not success.
            try
            {
                entry.Browser.Refresh();
                return true;
            }
            catch { return false; }
        }, false, 2000).ConfigureAwait(false);

        if (!refreshed)
            _log.Warn($"Could not refresh Explorer tab 0x{tab:X} ('{entry.Location}').");
        else
            _activeTabs.MarkRefreshed(tab, Environment.TickCount64);
    }

    /// <summary>The tab that already shows this folder on the request's desktop, or null.</summary>
    private async Task<(nint Frame, nint Tab)?> FindExistingTabAsync(string path, ExplorerDesktopScope desktop,
        nint excludeFrame = 0, nint excludeTab = 0)
    {
        List<TabEntry> snapshot;
        lock (_gate)
        {
            // TabHandle == 0 and location == "" entries are kept: both are retried live
            // below. Dropping them here would make a tab whose handle registration lost
            // a race (or whose location was recorded as empty) invisible to duplicate
            // detection - an already-open folder then always earned a second copy.
            snapshot = _entries
                .Where(e => !e.Folding &&
                            e.TabHandle != excludeTab &&
                            e.FrameHandle != excludeFrame)
                .ToList();
        }

        if (snapshot.Count == 0)
            return null;

        return await _sta.RunWithTimeoutAsync<(nint Frame, nint Tab)?>(() =>
        {
            // Query desktop membership live, not from the tab's registration time: the
            // user may have moved its window in Task View.
            var candidates = new List<TabEntry>();
            foreach (var entry in snapshot)
            {
                if (entry.Folding || _desktops?.IsInScope(entry.FrameHandle, desktop) != true)
                    continue;

                // The tab window can appear after the ShellWindows entry registers.
                if (entry.TabHandle == 0)
                    entry.TabHandle = GetTabHandle(entry.Browser);

                if (entry.TabHandle == excludeTab || entry.TabHandle == 0 ||
                    !NativeMethods.IsWindow(entry.TabHandle))
                    continue;

                // Re-read the folder now: the location recorded at registration or at
                // the last NavigateComplete can be empty or stale (a virtual folder
                // whose Document was not ready), and matching against it is exactly how
                // an already-open folder earned a duplicate tab. An empty read never
                // clobbers a known location.
                try
                {
                    var live = ReadLocation(entry.Browser);
                    if (live.Length > 0)
                    {
                        entry.Location = live;
                        entry.Name = ReadName(entry.Browser);
                    }
                }
                catch
                {
                    // The tab may be mid-close; keep the last known location.
                }

                if (entry.Location.Length > 0)
                    candidates.Add(entry);
            }

            foreach (var entry in candidates)
            {
                if (string.Equals(entry.Location, path, StringComparison.OrdinalIgnoreCase))
                    return (entry.FrameHandle, entry.TabHandle);
            }

            foreach (var entry in candidates)
            {
                if (_comparer is not null && _comparer.IsEquivalent(entry.Location, path))
                    return (entry.FrameHandle, entry.TabHandle);
            }

            return null;
        }, null, 4000).ConfigureAwait(false);
    }

    /// <summary>
    /// Brings one specific tab to the front of its window, ETU style: select position
    /// 0, 1, 2, ... until the tab in front is the right one (the z-order only tells us
    /// which tab is active, not where the others sit in the strip).
    /// </summary>
    private static async Task<bool> SelectTabByHandleAsync(nint frame, nint tab)
    {
        var tabs = ExplorerWindows.GetTabs(frame);
        if (tabs.Count == 0 || !tabs.Contains(tab))
            return false;

        var active = tabs[0];
        for (var i = 0; i < tabs.Count && active != tab; i++)
        {
            SelectTabByIndex(frame, i);
            active = await WaitForActiveTabChangeAsync(frame, active, 600).ConfigureAwait(false);
        }

        return active == tab;
    }

    /// <summary>Ctrl+1..n (0xA221): selects the tab at a 0-based strip position.</summary>
    private static void SelectTabByIndex(nint frame, int index) =>
        NativeMethods.SendMessage(frame, NativeMethods.WM_COMMAND,
            NativeMethods.ExplorerCommandSelectTab, index + 1);

    private static async Task<nint> WaitForActiveTabChangeAsync(nint frame, nint previous, int timeoutMs)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            var active = NativeMethods.FindWindowEx(frame, 0, NativeMethods.ExplorerTabClass, null);
            if (active != 0 && active != previous)
                return active;

            await Task.Delay(30).ConfigureAwait(false);
        }

        return NativeMethods.FindWindowEx(frame, 0, NativeMethods.ExplorerTabClass, null);
    }

    private static async Task<nint> WaitForNewTabAsync(nint frame, IReadOnlyCollection<nint> before, int timeoutMs)
    {
        var known = before.ToHashSet();
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            foreach (var tab in ExplorerWindows.GetTabs(frame))
            {
                if (!known.Contains(tab))
                    return tab;
            }

            await Task.Delay(40).ConfigureAwait(false);
        }

        return 0;
    }

    private TabEntry? FindEntryByTab(nint tabHandle)
    {
        if (tabHandle == 0)
            return null;

        lock (_gate)
            return _entries.FirstOrDefault(e => e.TabHandle == tabHandle);
    }

    private async Task<TabEntry?> WaitForEntryAsync(nint tabHandle, int timeoutMs)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            var entry = FindEntryByTab(tabHandle);
            if (entry is not null)
                return entry;

            // The WindowRegistered event normally beats us to it; this is the fallback for
            // the moment the event is still being dispatched.
            await _sta.RunWithTimeoutAsync<bool>(() =>
            {
                ForEachShellWindow(browser =>
                {
                    if (WasSeen(browser))
                        return;

                    MarkSeen(browser);
                    AddEntry(browser);
                });
                return true;
            }, false, 2000).ConfigureAwait(false);

            entry = FindEntryByTab(tabHandle);
            if (entry is not null)
                return entry;

            await Task.Delay(50).ConfigureAwait(false);
        }

        return null;
    }

    // ------------------------------------------------------------------
    // Navigation
    // ------------------------------------------------------------------

    /// <summary>Navigates one tab to a folder (Navigate2 on its shell window object).</summary>
    private async Task NavigateAsync(TabEntry entry, string path)
    {
        // The entry is updated optimistically so a follow-up dedupe within the next few
        // hundred milliseconds already sees the new folder; NavigateComplete2 corrects it.
        entry.Location = path;
        entry.Name = PathNormalizer.ToDisplayName(path);

        await _sta.RunWithTimeoutAsync<bool>(() =>
        {
            object url = path;
            object empty = Type.Missing;

            // Folder names with '#' break the URL form of Navigate2; hand the shell the
            // folder object instead (same trick as ETU).
            if (path.Contains('#'))
            {
                var folder = GetShellNamespace(path);
                if (folder is not null)
                    url = folder;
            }

            entry.Browser.Navigate2(ref url, ref empty, ref empty, ref empty, ref empty);
            return true;
        }, false, 5000).ConfigureAwait(false);
    }

    /// <summary>Shell.Application.NameSpace(path), late bound. STA thread.</summary>
    private static object? GetShellNamespace(string path)
    {
        try
        {
            var type = Type.GetTypeFromProgID("Shell.Application");
            if (type is null)
                return null;

            var shell = Activator.CreateInstance(type);
            if (shell is null)
                return null;

            try
            {
                return shell.GetType().InvokeMember("NameSpace",
                    System.Reflection.BindingFlags.InvokeMethod, null, shell, new object[] { path });
            }
            finally
            {
                Marshal.ReleaseComObject(shell);
            }
        }
        catch
        {
            return null;
        }
    }

    // ------------------------------------------------------------------
    // Special folder ordering (Home, This PC, Desktop, Downloads first)
    // ------------------------------------------------------------------

    /// <summary>
    /// Puts a freshly created tab's special folder at its fixed place on the left.
    /// </summary>
    /// <remarks>
    /// Explorer can only append tabs at the end of the strip, so the folder - not the tab -
    /// is moved: the contents of the leading tabs are shifted one place to the right (at
    /// most four navigations, the special group is never larger) and the special folder
    /// lands in the tab at its position. One normal folder may move to the new tab at the
    /// end; no folder is ever lost.
    /// <para>
    /// Positions: <c>k</c> = how many special tabs rank before the new one (its target
    /// position), <c>m</c> = how many special tabs exist. Specials always sit at positions
    /// <c>0..m-1</c> because this method is the only thing that places them.
    /// </para>
    /// </remarks>
    private async Task<bool> TryPlaceSpecialFolderAsync(nint frame, int tabCountBefore,
        TabEntry newEntry, string path, int rank)
    {
        try
        {
            int k, m;
            lock (_gate)
            {
                var ranks = _entries
                    .Where(e => e.FrameHandle == frame && e.TabHandle != newEntry.TabHandle)
                    .Select(e => SpecialFolders.Rank(e.Location))
                    .Where(r => r is not null)
                    .Select(r => r!.Value)
                    .ToList();

                m = ranks.Count;
                k = ranks.Count(r => r < rank);
            }

            // Already belongs at the end - the plain navigation puts it there.
            if (k >= tabCountBefore)
                return false;

            m = Math.Min(m, tabCountBefore);

            // The strip positions whose tab handles are needed: k..m-1 are the specials
            // that shift right; position m (the first normal tab) is displaced to the end
            // when it exists.
            var lastWalk = Math.Min(m, tabCountBefore - 1);

            var handles = new nint[lastWalk + 1];
            var previous = NativeMethods.FindWindowEx(frame, 0, NativeMethods.ExplorerTabClass, null);
            for (var i = k; i <= lastWalk; i++)
            {
                SelectTabByIndex(frame, i);
                var active = await WaitForActiveTabChangeAsync(frame, previous, 600).ConfigureAwait(false);
                if (active == 0 || active == newEntry.TabHandle)
                    return false;

                handles[i] = active;
                previous = active;
            }

            // Every position needs a known folder, otherwise a tab's content could be lost.
            var entries = new TabEntry[lastWalk + 1];
            for (var i = k; i <= lastWalk; i++)
            {
                var entry = FindEntryByTab(handles[i]);
                if (entry is null || entry.Location.Length == 0)
                    return false;
                entries[i] = entry;
            }

            // Shift right, starting from the end of the group.
            if (m < tabCountBefore)
            {
                // The first normal folder moves to the new tab at the end of the strip.
                await NavigateAsync(newEntry, entries[m].Location).ConfigureAwait(false);
                for (var i = m; i >= k + 1; i--)
                    await NavigateAsync(entries[i], entries[i - 1].Location).ConfigureAwait(false);
            }
            else
            {
                // Every tab is special: the new tab at the end is the group's new last slot.
                await NavigateAsync(newEntry, entries[m - 1].Location).ConfigureAwait(false);
                for (var i = m - 1; i >= k + 1; i--)
                    await NavigateAsync(entries[i], entries[i - 1].Location).ConfigureAwait(false);
            }

            // The target position receives the special folder and stays selected.
            await NavigateAsync(entries[k], path).ConfigureAwait(false);
            SelectTabByIndex(frame, k);
            return true;
        }
        catch (Exception ex)
        {
            _log.Warn($"Could not place '{path}' at the left of the strip: {ex.Message}");
            return false;
        }
    }

    // ------------------------------------------------------------------
    // Main window
    // ------------------------------------------------------------------

    private Task<ExplorerDesktopScope> CaptureDesktopScopeAsync(nint sourceFrame = 0) =>
        _sta.RunWithTimeoutAsync(() => _desktops?.CaptureScope(sourceFrame) ?? default,
            default(ExplorerDesktopScope), 2000);

    private Task<bool> IsWindowInScopeAsync(nint frame, ExplorerDesktopScope desktop) =>
        _sta.RunWithTimeoutAsync(() => _desktops?.IsInScope(frame, desktop) == true, false, 2000);

    /// <summary>The main window on the request's desktop, never a window on another desktop.</summary>
    private Task<nint> GetMainWindowAsync(ExplorerDesktopScope desktop, nint excludeFrame = 0, nint preferred = 0) =>
        _sta.RunWithTimeoutAsync(() =>
        {
            HashSet<nint> folding;
            lock (_gate)
                folding = _entries.Where(e => e.Folding).Select(e => e.FrameHandle).ToHashSet();

            var windows = ExplorerWindows.GetWindows()
                .Where(w => !folding.Contains(w))
                .Select(w => new ExplorerWindowInfo(w, _desktops?.GetWindowDesktopId(w),
                    ExplorerWindows.GetTabs(w).Count, _desktops?.IsOnCurrentDesktop(w) == true))
                .ToList();
            return _windowRouter.GetMainWindow(desktop, windows, excludeFrame, preferred);
        }, (nint)0, 2500);

    /// <summary>Never pull the user back to another desktop when delayed shell work finishes.</summary>
    private async Task ActivateWindowAsync(nint frame)
    {
        await _sta.RunWithTimeoutAsync(() =>
        {
            return _desktops?.IsOnCurrentDesktop(frame) == true && WindowAnimator.Activate(frame);
        }, false, 2000).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------
    // Health / diagnostics
    // ------------------------------------------------------------------

    /// <summary>Recreates the shell objects when Explorer restarted, prunes dead tabs.</summary>
    private async void HealthCheck()
    {
        if (_disposed || !_started)
            return;

        if (Interlocked.Exchange(ref _healthRunning, 1) == 1)
            return;

        try
        {
            PruneDeadEntries();
            RevealHiddenWindows(onlyExpired: true);

            var healthy = await _sta.RunWithTimeoutAsync(() =>
            {
                try
                {
                    return _shellWindows is IShellWindows typed && typed.get_Count(out _) == 0;
                }
                catch
                {
                    return false;
                }
            }, false, 4000).ConfigureAwait(false);

            if (!healthy)
            {
                _log.Warn("The shell stopped answering (Explorer restart?); reconnecting.");
                await _sta.RunAsync(() =>
                {
                    DisposeShellObjects();
                    InitializeShellObjects();
                }).ConfigureAwait(false);
            }
            else
            {
                // Windows that appeared while we were blind (missed events).
                await _sta.RunWithTimeoutAsync<bool>(() =>
                {
                    ForEachShellWindow(browser =>
                    {
                        if (WasSeen(browser))
                            return;

                        MarkSeen(browser);
                        AddEntry(browser);
                    });
                    return true;
                }, false, 3000).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            _log.Debug($"Watcher health check failed: {ex.Message}");
        }
        finally
        {
            Interlocked.Exchange(ref _healthRunning, 0);
        }
    }

    /// <summary>
    /// Refreshes the folder of a tab the user switched to themselves (a click on the
    /// tab strip, Ctrl+Tab, Ctrl+1..9): Explorer can leave a freshly activated view
    /// empty until it is refreshed. Switches performed by the engine refresh through
    /// <see cref="TabSwitcher"/> while the open queue is busy, so for those this poll
    /// only updates the baseline. Runs on a timer thread.
    /// </summary>
    private void PollActiveTabs()
    {
        if (_disposed || !_started)
            return;

        if (Interlocked.Exchange(ref _tabSwitchRunning, 1) == 1)
            return;

        try
        {
            // Paused means "leave Explorer alone" - the baseline simply stays stale and
            // the first switch after resuming is refreshed.
            if (!Settings.Enabled)
                return;

            List<nint> frames;
            lock (_gate)
            {
                frames = _entries
                    .Where(e => !e.Folding && e.TabHandle != 0)
                    .Select(e => e.FrameHandle)
                    .Distinct()
                    .ToList();
            }

            // The engine's own selection walks run under the open lock and refresh
            // themselves; refreshing in the middle of a walk would fight it.
            var engineBusy = _openLock.CurrentCount == 0;
            var now = Environment.TickCount64;

            foreach (var frame in frames)
            {
                var active = ExplorerWindows.GetActiveTab(frame);
                if (active == 0 || !_activeTabs.Observe(frame, active))
                    continue;

                if (engineBusy || !_activeTabs.ShouldRefresh(active, now) ||
                    FindEntryByTab(active) is null)
                    continue;

                var tab = active;
                _ = Task.Run(async () =>
                {
                    try { await RefreshTabAsync(tab).ConfigureAwait(false); }
                    catch { /* a closing Explorer must not kill the poll */ }
                });
            }

            _activeTabs.Prune(frames);
        }
        catch (Exception ex)
        {
            _log.Debug($"Tab switch poll failed: {ex.Message}");
        }
        finally
        {
            Interlocked.Exchange(ref _tabSwitchRunning, 0);
        }
    }

    /// <summary>Everything the watcher currently knows, one line per tab (for --probe).</summary>
    public List<string> DescribeTabs()
    {
        lock (_gate)
        {
            return _entries
                .Select(e => $"window 0x{e.FrameHandle:X}  tab 0x{e.TabHandle:X}  " +
                             $"'{e.Location}' ({(e.Name.Length > 0 ? e.Name : "?")})")
                .ToList();
        }
    }

    public int TrackedTabCount
    {
        get { lock (_gate) return _entries.Count; }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        Stop();
        _hookSta.Dispose();
        _sta.Dispose();
        _openLock.Dispose();
    }
}
