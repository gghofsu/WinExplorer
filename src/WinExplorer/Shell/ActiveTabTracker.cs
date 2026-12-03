namespace WinExplorer.Shell;

/// <summary>
/// Remembers which tab is active in each Explorer window, so a switch the engine did
/// not perform itself (a click on the tab strip, Ctrl+Tab, Ctrl+1..9) can be recognised
/// and the newly shown folder refreshed - Explorer can leave a freshly activated view
/// empty until it gets an F5. A first sighting only takes a baseline (a window appearing
/// must not trigger a refresh), and a tab is left alone for a short cooldown after it
/// was refreshed, so the engine's own switch - which refreshes through
/// <see cref="TabSwitcher"/> - is not followed by a second refresh. Thread safe.
/// </summary>
internal sealed class ActiveTabTracker
{
    /// <summary>How long a tab is left alone after it was refreshed.</summary>
    public const long RefreshCooldownMs = 1200;

    private readonly object _gate = new();
    private readonly Dictionary<nint, nint> _activeTabs = new();
    private readonly Dictionary<nint, long> _refreshedAt = new();

    /// <summary>
    /// Records the active tab of one Explorer window. Returns true when this is a
    /// switch away from a tab that was active before - the caller should consider
    /// refreshing the new tab. A first sighting or an unchanged tab returns false.
    /// </summary>
    public bool Observe(nint frame, nint activeTab)
    {
        if (frame == 0 || activeTab == 0)
            return false;

        lock (_gate)
        {
            if (_activeTabs.TryGetValue(frame, out var previous))
            {
                if (previous == activeTab)
                    return false;

                _activeTabs[frame] = activeTab;
                return true;
            }

            _activeTabs[frame] = activeTab;
            return false;
        }
    }

    /// <summary>True when the tab was not refreshed within the cooldown.</summary>
    public bool ShouldRefresh(nint tab, long now)
    {
        lock (_gate)
            return !_refreshedAt.TryGetValue(tab, out var at) || now - at >= RefreshCooldownMs;
    }

    /// <summary>Records that a refresh of the tab just finished.</summary>
    public void MarkRefreshed(nint tab, long now)
    {
        if (tab == 0)
            return;

        lock (_gate)
        {
            _refreshedAt[tab] = now;

            foreach (var stale in _refreshedAt
                         .Where(p => now - p.Value > RefreshCooldownMs * 4)
                         .Select(p => p.Key)
                         .ToList())
            {
                _refreshedAt.Remove(stale);
            }
        }
    }

    /// <summary>Forgets windows that no longer exist.</summary>
    public void Prune(IReadOnlyCollection<nint> liveFrames)
    {
        lock (_gate)
        {
            foreach (var frame in _activeTabs.Keys.Where(f => !liveFrames.Contains(f)).ToList())
                _activeTabs.Remove(frame);
        }
    }
}
