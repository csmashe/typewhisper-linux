using System.Diagnostics;

namespace TypeWhisper.Linux.Services.ActiveWindow;

/// <summary>
///     Finds the focused element of one app's active window over AT-SPI. Unlike <see cref="AtSpiEventClient" />
///     it listens to no events and connects only for the check, so it needs no correction learning. It reads
///     states and roles, never a field's text.
/// </summary>
internal sealed class AtSpiFocusedFieldProbe(
    Func<CancellationToken, Task<IAccessibleTree?>> connect,
    Func<TimeSpan, CancellationToken, Task>? delay = null,
    TimeSpan? budget = null
) : IFocusedFieldProbe
{
    // An app reports the focus a moment after its window comes to the front.
    private const int Attempts = 8;
    private const int MaxElements = 1000;
    private static readonly TimeSpan s_retryDelay = TimeSpan.FromMilliseconds(50);
    // A hung app elsewhere on the desktop must not use up the time for the target.
    private static readonly TimeSpan s_lookupLimit = TimeSpan.FromMilliseconds(500);
    // How long to keep looking for a focused password field after an editable field was found.
    private static readonly TimeSpan s_secondFieldLimit = TimeSpan.FromMilliseconds(300);

    private readonly Func<TimeSpan, CancellationToken, Task> _delay = delay ?? Task.Delay;
    private readonly TimeSpan _budget = budget ?? TimeSpan.FromSeconds(2);

    public AtSpiFocusedFieldProbe()
        : this(AtSpiAccessibleTree.ConnectAsync) { }

    public async Task<FocusedField> CheckAsync(int? processId, string? windowTitle, bool waitForFocus, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(_budget);
        var exposed = false;
        try
        {
            using var tree = await connect(limit.Token).ConfigureAwait(false);
            if (tree is null)
            {
                return FocusedField.NotFound;
            }

            var (apps, title) = await FindAppsAsync(tree, processId, windowTitle, limit.Token).ConfigureAwait(false);
            if (apps.Count == 0)
            {
                return FocusedField.NotFound;
            }

            exposed = true;
            foreach (var app in apps)
            {
                await tree.UnlockAsync(app, limit.Token).ConfigureAwait(false);
            }

            var result = FocusedField.NotFound;
            var attempts = waitForFocus ? Attempts : 1;
            for (var attempt = 1; attempt <= attempts; attempt++)
            {
                result = await ScanAsync(tree, apps, title, attempt == attempts, limit.Token).ConfigureAwait(false);
                // Neither may be final: focus can still be on its way from a container into a field.
                if (result is not (FocusedField.NotFound or FocusedField.NotEditable))
                {
                    break;
                }

                if (attempt < attempts)
                {
                    await _delay(s_retryDelay, limit.Token).ConfigureAwait(false);
                }
            }

            return result;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            Trace.WriteLine($"[FocusedField] Check failed: {ex.GetType().Name}");
            return exposed ? FocusedField.Unchecked : FocusedField.NotFound;
        }
    }

    // The app by process, else by the title of one of its windows. The title is returned only when it was needed.
    private static async Task<(List<AtSpiElementRef> Apps, string? Title)> FindAppsAsync(
        IAccessibleTree tree,
        int? processId,
        string? windowTitle,
        CancellationToken ct
    )
    {
        var apps = await tree.GetAppsAsync(ct).ConfigureAwait(false);
        if (processId is { } pid)
        {
            var owned = await WhereAsync(
                apps, async (app, token) => await tree.GetProcessIdAsync(app.BusName, token).ConfigureAwait(false) == pid, ct
            ).ConfigureAwait(false);
            if (owned.Count > 0)
            {
                return (owned, null);
            }
        }

        if (string.IsNullOrWhiteSpace(windowTitle))
        {
            return ([], null);
        }

        var titled = await WhereAsync(
            apps,
            async (app, token) => (await WindowsAsync(tree, app, windowTitle, false, token).ConfigureAwait(false)).Count > 0,
            ct
        ).ConfigureAwait(false);
        return (titled, windowTitle);
    }

    private static async Task<List<AtSpiElementRef>> WhereAsync(
        List<AtSpiElementRef> apps,
        Func<AtSpiElementRef, CancellationToken, Task<bool>> matches,
        CancellationToken ct
    )
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(s_lookupLimit);
        var found = await Task.WhenAll(apps.Select(async app =>
        {
            try
            {
                // ReSharper disable once AccessToDisposedClosure -- WhenAll is awaited before the using ends.
                return await matches(app, limit.Token).ConfigureAwait(false);
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                return false;
            }
        })).ConfigureAwait(false);
        return apps.Where((_, index) => found[index]).ToList();
    }

    private static async Task<List<AtSpiElementRef>> WindowsAsync(
        IAccessibleTree tree,
        AtSpiElementRef app,
        string? title,
        bool activeOnly,
        CancellationToken ct
    )
    {
        var windows = new List<AtSpiElementRef>();
        foreach (var window in await tree.GetChildrenAsync(app, ct).ConfigureAwait(false))
        {
            try
            {
                if ((!activeOnly || AtSpiEventClient.HasState(
                        await tree.GetStatesAsync(window, ct).ConfigureAwait(false), AtSpiEventClient.StateActiveBit))
                    && (title is null || await tree.GetWindowTitleAsync(window, ct).ConfigureAwait(false) == title))
                {
                    windows.Add(window);
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // A window that just closed must not hide the app's other windows.
                Trace.WriteLine($"[FocusedField] Window skipped: {ex.GetType().Name}");
            }
        }

        return windows;
    }

    private static async Task<FocusedField> ScanAsync(
        IAccessibleTree tree,
        List<AtSpiElementRef> apps,
        string? title,
        bool lastAttempt,
        CancellationToken ct
    )
    {
        var windows = new List<AtSpiElementRef>();
        foreach (var app in apps)
        {
            windows.AddRange(await WindowsAsync(tree, app, title, true, ct).ConfigureAwait(false));
        }

        // Some toolkits never mark a window active, so the last attempt looks in all of the app's windows.
        if (windows.Count == 0 && lastAttempt)
        {
            foreach (var app in apps)
            {
                windows.AddRange(await WindowsAsync(tree, app, title, false, ct).ConfigureAwait(false));
            }
        }

        var results = new List<FocusedField>();
        foreach (var window in windows)
        {
            results.Add(await ScanWindowAsync(tree, window, ct).ConfigureAwait(false));
        }

        return Strictest(results);
    }

    private static async Task<FocusedField> ScanWindowAsync(IAccessibleTree tree, AtSpiElementRef window, CancellationToken ct)
    {
        Queue<AtSpiElementRef> queue;
        var searched = false;
        try
        {
            // Large pages have more elements than the walk below may visit.
            queue = new Queue<AtSpiElementRef>(await tree.FindFocusedAsync(window, ct).ConfigureAwait(false));
            searched = true;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            queue = new Queue<AtSpiElementRef>([window]);
        }

        // The walk continues below a focused element: a container can report the focus along with its field.
        var startedFrom = queue.ToHashSet();
        var results = new List<FocusedField>();
        if (queue.Count >= AtSpiAccessibleTree.MaxMatches)
        {
            // The search may have left out a focused password field.
            results.Add(FocusedField.Unchecked);
        }

        var seen = new HashSet<AtSpiElementRef>();
        long? editableSince = null;
        while (queue.TryDequeue(out var element))
        {
            // Only the walk is cut short: an element the search returned as focused may be a password field.
            if (editableSince is { } since && Stopwatch.GetElapsedTime(since) > s_secondFieldLimit
                                           && startedFrom.IsSubsetOf(seen))
            {
                break;
            }

            if (!seen.Add(element))
            {
                continue;
            }

            if (seen.Count > MaxElements)
            {
                // After an editable field, refusing would block every large app that can't be searched.
                if (editableSince is null)
                {
                    results.Add(FocusedField.Unchecked);
                }

                break;
            }

            try
            {
                var states = await tree.GetStatesAsync(element, ct).ConfigureAwait(false);
                if (element != window && AtSpiEventClient.HasState(states, AtSpiEventClient.StateFocusedBit))
                {
                    var field = await ClassifyAsync(tree, element, states, ct).ConfigureAwait(false);
                    // ReSharper disable once ConvertIfStatementToSwitchStatement -- a switch would have to list the results that need nothing.
                    if (field is FocusedField.Password)
                    {
                        return field;
                    }

                    if (field is FocusedField.Editable)
                    {
                        editableSince ??= Stopwatch.GetTimestamp();
                    }

                    results.Add(field);
                }

                // A second element can report the focus too and be a password field, so an editable field doesn't end
                // the check. A search has already returned every focused element, up to its limit.
                if (searched && editableSince is not null)
                {
                    continue;
                }

                foreach (var child in await tree.GetChildrenAsync(element, ct).ConfigureAwait(false))
                {
                    queue.Enqueue(child);
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // An element that vanished during the walk ends only its own branch, but a focused element or window
                // that can't be read may hold a password field.
                Trace.WriteLine($"[FocusedField] Element skipped: {ex.GetType().Name}");
                if (startedFrom.Contains(element))
                {
                    results.Add(FocusedField.Unchecked);
                }
            }
        }

        return Strictest(results);
    }

    private static async Task<FocusedField> ClassifyAsync(
        IAccessibleTree tree,
        AtSpiElementRef element,
        uint states,
        CancellationToken ct
    )
    {
        uint role;
        try
        {
            role = await tree.GetRoleAsync(element, ct).ConfigureAwait(false);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return FocusedField.Unchecked;
        }

        if (role == AtSpiEventClient.RolePasswordText)
        {
            return FocusedField.Password;
        }

        if (!AtSpiEventClient.HasState(states, AtSpiEventClient.StateEditableBit))
        {
            return FocusedField.NotEditable;
        }

        return AtSpiEventClient.IsReadableCaretContextRole(role) ? FocusedField.Editable : FocusedField.Unchecked;
    }

    private static FocusedField Strictest(List<FocusedField> results)
    {
        return ((FocusedField[])
                [FocusedField.Password, FocusedField.Unchecked, FocusedField.Editable, FocusedField.NotEditable])
            .FirstOrDefault(results.Contains, FocusedField.NotFound);
    }
}
