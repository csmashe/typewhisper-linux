using System.Diagnostics;
using Tmds.DBus.Protocol;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services;

namespace TypeWhisper.Linux.Services.ActiveWindow;

/// <summary>
///     Persistent, event-driven client for the AT-SPI accessibility bus, backed by
///     the managed <c>Tmds.DBus.Protocol</c> binding. It registers for
///     <c>object:state-changed:focused</c> and <c>object:text-changed</c> signals and
///     raises .NET events carrying the source element's (bus name, object path). Unlike
///     <see cref="AtSpiUrlExtractor" /> — which spawns a <c>busctl</c> process per read
///     and is only invoked on demand — this keeps focus tracking connected and opens
///     a second connection for text changes only while tracking edits.
///     <para>
///         Everything is best-effort: if the a11y bus is unreachable (headless, minimal,
///         or remote sessions) <see cref="EnsureStartedAsync" /> returns <c>false</c> and
///         the feature that depends on it simply no-ops.
///     </para>
/// </summary>
public sealed class AtSpiEventClient : IAtSpiEventClient, IDisposable
{
    // ReSharper disable once InconsistentNaming -- "a11y" is the standard accessibility numeronym (a + 11 letters + y) mirroring the org.a11y.Bus service name; ReSharper's PascalCase splitter mis-reads "11y" and wants the non-standard "A11Y".
    private const string A11yBusName = "org.a11y.Bus";
    // ReSharper disable once InconsistentNaming -- see A11yBusName; keep the "a11y" numeronym mirroring the bus path.
    private const string A11yBusPath = "/org/a11y/bus";
    // ReSharper disable once InconsistentNaming -- see A11yBusName; keep the "a11y" numeronym mirroring the bus interface.
    private const string A11yBusInterface = "org.a11y.Bus";

    internal const string RegistryBusName = "org.a11y.atspi.Registry";
    private const string RegistryPath = "/org/a11y/atspi/registry";
    private const string RegistryInterface = "org.a11y.atspi.Registry";
    internal const string RegistryRootPath = "/org/a11y/atspi/accessible/root";

    // How many top-level children (windows) of each application root get the Chromium
    // unlock poke; one window is the normal case, a few more cover multi-window apps.
    private const int MaxPokedChildren = 4;

    private const string EventObjectInterface = "org.a11y.atspi.Event.Object";
    private const string TextInterface = "org.a11y.atspi.Text";
    private const string ComponentInterface = "org.a11y.atspi.Component";
    internal const string AccessibleInterface = "org.a11y.atspi.Accessible";
    internal const string PropertiesInterface = "org.freedesktop.DBus.Properties";

    // ATSPI_COORD_TYPE_SCREEN: GetExtents returns the element's box in global screen pixels
    // (not window- or parent-relative), which is what we need to place the toast beside it.
    private const uint CoordTypeScreen = 0;

    // ATSPI_COORD_TYPE_WINDOW: the same box relative to the element's top-level window. Only read
    // on Wayland, where it tells global SCREEN extents apart from window-relative ones.
    private const uint CoordTypeWindow = 1;

    private const string FocusedStateName = "focused";
    private const int StateGained = 1;

    // AT-SPI event names driven through RegisterEvent. focused is registered
    // permanently (focus tracking must run before any dictation arms); text-changed is
    // registered on demand only while a holder needs it — see AcquireTextChangedEvents.
    private const string FocusedEventName = "object:state-changed:focused";
    private const string TextChangedEventName = "object:text-changed";

    // Retry failed text connections a bounded number of times while a lease is live.
    private const int MaxTextEventReconcileAttempts = 4;
    private static readonly TimeSpan s_textEventRetryDelay = TimeSpan.FromSeconds(1);

    // LibreOffice Writer alternates focus between the caret paragraph and the document's
    // root pane, so two entries would suffice there; a few more absorb apps that flap
    // across additional structural nodes.
    private const int RecentFocusCapacity = 8;

    // AtspiRole.PASSWORD_TEXT — confirmed against the existing extractor's role numbering
    // (ROLE_FRAME = 23) which shares the same AtspiRole enum.
    internal const uint RolePasswordText = 40;
    private const uint RoleInvalid = 0;
    private const uint RoleUnknown = 67;

    // AtspiStateType bit positions within GetState's first bitfield word. ACTIVE marks a
    // toolkit's currently activated top-level window; FOCUSED the widget holding keyboard
    // focus. FOCUSED is 12 — 11 is FOCUSABLE, a classic off-by-one when reading the enum.
    internal const int StateActiveBit = 1;
    internal const int StateEditableBit = 7;
    internal const int StateFocusedBit = 12;

    // Bounds for the cold-start focus bootstrap (TryBootstrapFocusAsync): how many top-level
    // windows per application get a state probe, and the breadth-first budget inside an
    // active window. Generous enough to reach a focused widget nested in structural panes
    // (LibreOffice Writer's caret paragraph sits ~4 levels down) while keeping the one-off
    // scan bounded against pathological trees.
    private const int MaxBootstrapWindowsPerApp = 8;
    private const int MaxBootstrapDepth = 10;
    private const int MaxBootstrapNodesPerWindow = 250;

    // How many FOCUSED elements one bootstrap seeds into the focus history. More than one
    // matters: a structural node can hold FOCUSED without any Text interface (LibreOffice's
    // document frame), so consumers need the sibling candidates too.
    private const int MaxBootstrapSeeds = 4;

    // One-shot calls target arbitrary third-party apps, and a hung target (stopped process,
    // busy main loop) would otherwise pin the awaiting task forever — Tmds.DBus 0.92 applies
    // no timeout of its own — stalling the serialized commit chain with it. WaitOrAbandonAsync
    // leaves the pending reply entry behind until the reply or a disconnect arrives; that is
    // bounded and far preferable to an unbounded stall.
    private static readonly TimeSpan s_callTimeout = TimeSpan.FromSeconds(4);

    // Hard ceiling on one cold-start focus walk. Every underlying call is already bounded by
    // s_callTimeout, but a degraded tree with hundreds of slow-but-not-hung nodes could sum
    // those per-call timeouts into minutes and stall the arm long after the correction happened.
    // When it trips, the arm proceeds without focus and the next dictation retries.
    private static readonly TimeSpan s_bootstrapDeadline = TimeSpan.FromSeconds(5);

    private static readonly MessageValueReader<bool> s_readBoolean =
        static (message, _) => message.GetBodyReader().ReadBool();

    private static readonly MessageValueReader<string> s_readString =
        static (m, _) => m.GetBodyReader().ReadString();

    private static readonly MessageValueReader<int> s_readVariantInt32 =
        static (m, _) => m.GetBodyReader().ReadVariantValue().GetInt32();

    internal static readonly MessageValueReader<uint> s_readUInt32 =
        static (m, _) => m.GetBodyReader().ReadUInt32();

    private static readonly MessageValueReader<int> s_readInt32 =
        static (m, _) => m.GetBodyReader().ReadInt32();

    // Text.GetSelection's "(ii)" reply: start and end character offsets.
    private static readonly MessageValueReader<(int Start, int End)> s_readOffsetPair =
        static (m, _) =>
        {
            var reader = m.GetBodyReader();
            var start = reader.ReadInt32();
            return (start, reader.ReadInt32());
        };

    // Reads Accessible.GetState's "au" reply — two 32-bit words of AtspiStateType bits. Only
    // word 0 is needed (ACTIVE=1 and FOCUSED=12 both live there).
    private static readonly MessageValueReader<uint> s_readStateSetWord0 =
        static (m, _) =>
        {
            var reader = m.GetBodyReader();
            var end = reader.ReadArrayStart(DBusType.UInt32);
            uint word0 = 0;
            var index = 0;
            while (reader.HasNext(end))
            {
                var value = reader.ReadUInt32();
                if (index++ == 0)
                {
                    word0 = value;
                }
            }

            return word0;
        };

    // GetExtents' reply body is a single D-Bus struct "(iiii)" = (x, y, width, height) in screen
    // pixels. AlignStruct() advances to the 8-byte struct boundary (a no-op when the struct leads
    // the body, but correct regardless) before the four Int32 members are read in order.
    private static readonly MessageValueReader<AtSpiScreenRect> s_readExtents =
        static (m, _) =>
        {
            var reader = m.GetBodyReader();
            reader.AlignStruct();
            var x = reader.ReadInt32();
            var y = reader.ReadInt32();
            var width = reader.ReadInt32();
            var height = reader.ReadInt32();
            return new AtSpiScreenRect(x, y, width, height);
        };

    // Reads a D-Bus a(so) array — the (unique bus name, object path) pairs the registry
    // and Accessible.GetChildren return.
    internal static readonly MessageValueReader<List<AtSpiElementRef>> s_readElementRefArray =
        static (m, _) =>
        {
            var reader = m.GetBodyReader();
            var list = new List<AtSpiElementRef>();
            var end = reader.ReadArrayStart(DBusType.Struct);
            while (reader.HasNext(end))
            {
                var bus = reader.ReadString();
                var path = reader.ReadObjectPath().ToString();
                list.Add(new AtSpiElementRef(bus, path));
            }

            return list;
        };

    // Reads a NameOwnerChanged body (s name, s oldOwner, s newOwner); only the new owner
    // matters (empty = the name went away, non-empty = a new registryd took over).
    private static readonly MessageValueReader<string> s_readNameOwnerChanged =
        static (m, _) =>
        {
            var reader = m.GetBodyReader();
            reader.ReadString(); // name (already filtered by Arg0)
            reader.ReadString(); // old owner
            return reader.ReadString();
        };

    // Reads the leading (detail: string, detail1: int) of an AT-SPI event body
    // (full signature "siiv(so)"); the source element is taken from the message
    // header (sender + path), matching how libatspi/pyatspi derive event.source.
    private static readonly MessageValueReader<AtSpiSignal> s_readSignal =
        static (m, _) =>
        {
            var reader = m.GetBodyReader();
            var detail = reader.ReadString();
            var detail1 = reader.ReadInt32();
            return new AtSpiSignal(
                m.SenderAsString ?? string.Empty,
                m.PathAsString ?? string.Empty,
                detail,
                detail1
            );
        };

    // Longest changed text worth decoding; terminals can report whole screens of output.
    private const int MaxTextEditLength = 8192;

    // Text-changed bodies are (detail, offset, length, text). The text is a plain variant string,
    // but some toolkits leave it out or send another type.
    private static readonly MessageValueReader<AtSpiTextSignal> s_readTextSignal =
        static (m, _) =>
        {
            var reader = m.GetBodyReader();
            var detail = reader.ReadString();
            var offset = reader.ReadInt32();
            var value =
                m.SignatureAsString.StartsWith("siiv", StringComparison.Ordinal)
                && reader.ReadInt32() <= MaxTextEditLength
                    ? reader.ReadVariantValue()
                    : default;
            var text = value.Type == VariantValueType.String ? value.GetString() : null;

            return new AtSpiTextSignal(
                m.SenderAsString ?? string.Empty,
                m.PathAsString ?? string.Empty,
                ToTextEdit(detail, offset, text)
            );
        };

    private readonly IErrorLogService _errorLog;
    private readonly string? _busAddress;
    private readonly Lock _focusLock = new();
    private readonly SemaphoreSlim _startGate = new(1, 1);

    // Guards the {_disposed, _started, IsRunning} triple and TearDownConnection's snapshot-and-null
    // of the connection/subscription fields. TryStartAsync writes them outside it: starts serialize
    // on _startGate, and a post-disposal publish is swept by EnsureStartedAsync's _disposed
    // re-check. Dispose can't use _startGate — it is synchronous and would stall mid-connect.
    private readonly Lock _lifecycleLock = new();

    // Serialize listener setup and registry restarts. The count survives StopAsync; the
    // bus address and dedicated connection belong to this focus session only. The
    // lifecycle lock lets teardown close even an in-progress text connection.
    private readonly SemaphoreSlim _textEventReconcileGate = new(1, 1);
    private int _textChangedRefCount;
    private string? _textEventAddress;
    private DBusConnection? _textConnection;

    // Bounded most-recent-first focus history behind _focusLock; see GetRecentFocusedElements.
    private readonly List<AtSpiElementRef> _recentFocused = [];

    // Unique bus names already sent the Chromium web-content unlock poke on the current
    // connection (unique names are never recycled within a bus lifetime). Behind _focusLock.
    private readonly HashSet<string> _pokedApps = [];

    // Per-app poke tasks still running on the current connection, keyed by unique bus name, so
    // a second concurrent sweep joins the in-flight work instead of treating a not-yet-unlocked
    // app as done. Behind _focusLock; an entry moves to _pokedApps on success or is dropped on
    // failure so a later arm retries it.
    private readonly Dictionary<string, Task> _pokesInFlight = [];

    private AtSpiElementRef? _currentFocused;

    // Advances for every valid focused gain/loss and fences a cold-start scan against focus
    // changes observed after that scan began. Guarded by _focusLock and deliberately never reset:
    // connection-lifecycle invalidation remains the bootstrap CTS's responsibility.
    private long _focusEventGeneration;

    // In-flight cold-start focus scan, so concurrent bootstrap callers share one walk
    // instead of each traversing the bus. Behind _focusLock; cleared when the scan settles.
    private Task<AtSpiElementRef?>? _focusBootstrap;

    // Cancels the in-flight bootstrap: fires on its own deadline (s_bootstrapDeadline) and is
    // tripped by StopAsync so a scan started on a now-dead connection cannot seed focus from it.
    // Paired with _focusBootstrap and identity-checked so a settling old scan never clears a
    // newer connection's slot. Behind _focusLock.
    private CancellationTokenSource? _focusBootstrapCts;
    private DBusConnection? _connection;
    private bool _disposed;
    private bool _loggedUnavailable;
    private bool _started;
    private IDisposable? _stateSubscription;
    private IDisposable? _registryOwnerSubscription;

    // 1 once a signal observer reported a fatal connection error and a reset was scheduled;
    // back to 0 when a fresh connection starts. Ensures one reset per dead connection.
    private int _resetScheduled;

    private long _connectionId;
    private Task _startupFocusScan = Task.CompletedTask;

    // Set once a bus accepted a connection or hung: from then on a stopped client means "lost", not "none here".
    private volatile bool _serviceSeen;
    private volatile bool _serviceMissing;

    public AtSpiEventClient(IErrorLogService errorLog)
    {
        _errorLog = errorLog;
    }

    // Explicit address for isolated buses without changing the process-wide environment.
    internal AtSpiEventClient(IErrorLogService errorLog, string busAddress) : this(errorLog)
    {
        _busAddress = busAddress;
    }

    public void Dispose()
    {
        lock (_lifecycleLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            // Consumers that must not start the listeners themselves gate on IsRunning; leaving it
            // true after disposal would send them at a torn-down connection.
            _started = false;
            IsRunning = false;
        }

        TearDownConnection();

        // _startGate is deliberately NOT disposed: fire-and-forget reconciles and arms can still be
        // mid-wait at shutdown, and a disposed semaphore would fault their WaitAsync or their
        // finally's Release. SemaphoreSlim needs disposal only when its AvailableWaitHandle is used
        // — same rationale as TargetAppCorrectionLearningService's listen gate.
    }

    // The single teardown point, so the startup-failure, stop, disposal and
    // disposed-while-connecting paths can't drift apart. Detaches under the lock and disposes
    // outside it, so racing callers can't double-dispose or run bus teardown while holding it.
    private void TearDownConnection()
    {
        IDisposable? stateSubscription;
        DBusConnection? textConnection;
        IDisposable? registryOwnerSubscription;
        DBusConnection? connection;
        lock (_lifecycleLock)
        {
            stateSubscription = _stateSubscription;
            textConnection = _textConnection;
            registryOwnerSubscription = _registryOwnerSubscription;
            connection = _connection;
            _stateSubscription = null;
            _textConnection = null;
            _textEventAddress = null;
            _registryOwnerSubscription = null;
            _connection = null;
        }

        Close(textConnection);
        Close(stateSubscription);
        Close(registryOwnerSubscription);
        Close(connection);
    }

    private static void Close(IDisposable? resource)
    {
        try
        {
            resource?.Dispose();
        }
        catch
        {
            // A dying bus must not prevent teardown of the other subscriptions.
        }
    }

    public event Action<AtSpiElementRef>? FocusChanged;
    public event Action<AtSpiElementRef, AtSpiTextEdit?>? TextChanged;

    public AtSpiElementRef? CurrentFocusedElement
    {
        get
        {
            lock (_focusLock)
            {
                return _currentFocused;
            }
        }
    }

    public IReadOnlyList<AtSpiElementRef> GetRecentFocusedElements()
    {
        lock (_focusLock)
        {
            return [.. _recentFocused];
        }
    }

    public event Action? RunningChanged;

    public bool IsRunning
    {
        get;
        private set
        {
            if (field == value)
            {
                return;
            }

            field = value;
            // Mirrors the FocusChanged/TextChanged boundaries: a throwing subscriber must not abort the
            // Dispose/StopAsync teardown that flips this flag.
            try
            {
                RunningChanged?.Invoke();
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"[AtSpiEventClient] RunningChanged subscriber threw: {ex.Message}");
            }
        }
    }

    public long ConnectionId => Interlocked.Read(ref _connectionId);

    public AtSpiFocusTracking FocusTracking
    {
        get
        {
            if (_disposed || _serviceMissing)
            {
                return AtSpiFocusTracking.Unavailable;
            }

            if (!IsRunning)
            {
                return _serviceSeen ? AtSpiFocusTracking.Lost : AtSpiFocusTracking.Pending;
            }

            return Volatile.Read(ref _startupFocusScan).IsCompleted
                ? AtSpiFocusTracking.Ready
                : AtSpiFocusTracking.Pending;
        }
    }

    // Null when stopped, or when the element was seen on an earlier connection.
    private DBusConnection? ConnectionOf(AtSpiElementRef element)
    {
        // Read before the id, which changes before a new connection is published.
        var conn = Volatile.Read(ref _connection);
        return element.ConnectionId == 0 || element.ConnectionId == ConnectionId ? conn : null;
    }

    public async Task<bool> EnsureStartedAsync()
    {
        // Fast path only — the authoritative check happens under the gate below.
        if (_disposed)
        {
            return false;
        }

        if (_started)
        {
            return IsRunning;
        }

        await _startGate.WaitAsync().ConfigureAwait(false);
        try
        {
            // Dispose can land during the wait; connecting after its teardown would build a
            // connection nothing ever closes.
            if (_disposed)
            {
                return false;
            }

            if (_started)
            {
                return IsRunning;
            }

            var started = await TryStartAsync().ConfigureAwait(false);
            // Only now, so that a first start still counts as pending.
            if (ConnectionId != 0)
            {
                _serviceSeen = true;
            }

            _serviceMissing = !_serviceSeen;

            // TryStartAsync awaits, so Dispose may have swept past this brand-new connection while
            // it was being built. Test and publish together, or this overwrites its cleared state.
            lock (_lifecycleLock)
            {
                if (!_disposed)
                {
                    IsRunning = started;
                    // Only cache success. On failure TryStartAsync has already torn down any
                    // partial connection, so leaving _started false lets a later call retry
                    // (e.g. the a11y bus became available, or a transient connect error cleared).
                    _started = started;
                    return started;
                }
            }

            // Disposed while connecting: drop what we just built. Idempotent, so it's safe even
            // when Dispose's own teardown already claimed it.
            TearDownConnection();
            return false;
        }
        finally
        {
            _startGate.Release();
        }
    }

    public IDisposable AcquireTextChangedEvents()
    {
        lock (_lifecycleLock)
        {
            _textChangedRefCount++;
        }

        // Connecting must not block the paste or dictation arm. The reconciler checks
        // the live count under the same lock before publishing a new connection.
        _ = ReconcileTextChangedAsync();

        return new TextChangedLease(this);
    }

    // Releases one text-changed lease. Idempotent per handle: the handle guards its own
    // double-dispose, so this runs at most once per acquire.
    private void ReleaseTextChangedEvents()
    {
        DBusConnection? connection;
        lock (_lifecycleLock)
        {
            if (--_textChangedRefCount > 0)
            {
                return;
            }

            // Don't wait for a pending RegisterEvent reply before closing the last lease.
            connection = _textConnection;
            _textConnection = null;
        }

        // A subscriber may be waiting for a lock held by the releasing caller.
        // Tmds disposal waits for that subscriber, so close off the caller thread.
        // The identity check in HandleTextChanged already rejects later signals.
        if (connection is not null)
        {
            _ = Task.Run(() => Close(connection));
        }
    }

    // AT-SPI 2.60 can announce DeregisterEvent to GTK4 yet keep the entry in
    // GetRegisteredEvents. Disconnecting a dedicated listener drops its registration
    // and signal match together, without unbalancing GTK's listener count or
    // disturbing the permanent focus connection.
    private async Task ReconcileTextChangedAsync(int attempt = 0, DBusConnection? restarted = null)
    {
        await _textEventReconcileGate.WaitAsync().ConfigureAwait(false);
        try
        {
            DBusConnection? previous;
            DBusConnection next;
            lock (_lifecycleLock)
            {
                if (_disposed || _textChangedRefCount == 0 || _textEventAddress is not { } address)
                {
                    return;
                }

                previous = _textConnection;
                if (restarted is null && previous is not null)
                {
                    return;
                }

                // Ignore a late restart notification from a prior focus connection.
                if (restarted is not null && !ReferenceEquals(restarted, _connection))
                {
                    return;
                }

                next = new DBusConnection(address);
                _textConnection = next;
            }

            Close(previous);
            try
            {
                await next.ConnectAsync().AsTask().WaitOrAbandonAsync(s_callTimeout).ConfigureAwait(false);
                // The connection owns this match and closes it on the last lease.
                await next.AddMatchAsync(
                    new MatchRule
                    {
                        Type = MessageType.Signal,
                        Interface = EventObjectInterface,
                        Member = "TextChanged",
                    },
                    s_readTextSignal,
                    notification => HandleTextChanged(next, notification),
                    emitOnCapturedContext: false,
                    flags: ObserverFlags.EmitOnConnectionFailed
                ).AsTask().WaitOrAbandonAsync(s_callTimeout).ConfigureAwait(false);
                await RegisterEventAsync(next, TextChangedEventName).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"[AtSpiEventClient] text-changed registration failed: {ex.Message}");
                DropTextConnection(next, attempt + 1);
            }
        }
        finally
        {
            _textEventReconcileGate.Release();
        }
    }

    private void DropTextConnection(DBusConnection connection, int nextAttempt)
    {
        lock (_lifecycleLock)
        {
            if (!ReferenceEquals(_textConnection, connection))
            {
                return;
            }

            _textConnection = null;
        }

        Close(connection);
        if (nextAttempt < MaxTextEventReconcileAttempts)
        {
            _ = RetryReconcileTextChangedAsync(nextAttempt);
        }
    }

    private async Task RetryReconcileTextChangedAsync(int attempt)
    {
        try
        {
            await Task.Delay(s_textEventRetryDelay).ConfigureAwait(false);
            if (!_disposed)
            {
                await ReconcileTextChangedAsync(attempt).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            Trace.WriteLine(
                $"[AtSpiEventClient] text-changed reconcile retry failed: {ex.Message}"
            );
        }
    }

    public async Task StopAsync()
    {
        // Dispose already tore the connection down; a late reconcile or observer-error reset has
        // nothing left to stop.
        if (_disposed)
        {
            return;
        }

        await _startGate.WaitAsync().ConfigureAwait(false);
        try
        {
            TearDownConnection();
            // Reset so the next EnsureStartedAsync reconnects fresh rather than returning
            // the stale cached availability.
            _started = false;
            IsRunning = false;

            lock (_focusLock)
            {
                _currentFocused = null;
                _recentFocused.Clear();
                // A scan still in flight ran against the dead connection; cancel it (so it can't
                // seed focus from a torn-down element) and drop it so the next bootstrap on a
                // fresh connection starts its own walk instead of joining it.
                _focusBootstrapCts?.Cancel();
                _focusBootstrap = null;
                _focusBootstrapCts = null;
                // Unique names may outlive our connection, but a fresh connection re-pokes
                // cheaply and correctly (apps keep their unlocked state anyway). In-flight pokes
                // against the dead connection settle on their own; drop their bookkeeping.
                _pokedApps.Clear();
                _pokesInFlight.Clear();
            }
        }
        finally
        {
            _startGate.Release();
        }
    }

    public Task<string?> TryReadTextAsync(AtSpiElementRef element, int maxLength) =>
        TryReadTextAsync(element, maxLength, null);

    public async Task<string?> TryReadTextAsync(AtSpiElementRef element, int maxLength, Func<Task<bool>>? beforeGetText)
    {
        var conn = ConnectionOf(element);
        if (conn is null || !element.IsValid || maxLength <= 0)
        {
            return null;
        }

        try
        {
            var characterCount = await GetCharacterCountAsync(conn, element).ConfigureAwait(false);
            return await ReadAfterCountAsync(characterCount, maxLength, beforeGetText,
                end => ReferenceEquals(_connection, conn)
                    ? GetTextAsync(conn, element, 0, end)
                    : Task.FromResult<string?>(null)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Reading the focused field is best-effort: many targets simply don't implement the
            // AT-SPI Text interface (terminals, TUIs, Claude Code), or the accessible disappears
            // between the focus signal and the read. Those surface as benign D-Bus errors and mean
            // "can't learn from this app" — not a TypeWhisper fault — so keep them out of the
            // user-facing error log (Trace only). Genuinely unexpected failures still log once.
            if (IsExpectedUnreadableTarget(ex))
            {
                Trace.WriteLine(
                    $"[AtSpiEventClient] AT-SPI text read skipped (target has no readable text): {ex.Message}"
                );
            }
            else
            {
                LogOnce($"AT-SPI text read failed: {ex.Message}");
            }

            return null;
        }
    }

    // The character count and the text are separate bus calls. A focus or
    // consent verdict from before the first call cannot authorize the second.
    internal static async Task<string?> ReadAfterCountAsync(int count, int maxLength,
        Func<Task<bool>>? beforeGetText, Func<int, Task<string?>> getText)
    {
        switch (count)
        {
            case < 0:
                return null;
            // An emptied chat field is readable and holds no text.
            case 0:
                return "";
        }

        if (beforeGetText is not null && !await beforeGetText().ConfigureAwait(false))
            return null;

        return await getText(Math.Min(count, maxLength)).ConfigureAwait(false);
    }

    public async Task<DictationInsertionContext?> TryReadTextAroundCaretAsync(
        AtSpiElementRef element,
        int contextLength,
        CancellationToken cancellationToken
    )
    {
        var conn = ConnectionOf(element);
        if (conn is null || !element.IsValid || contextLength <= 0)
        {
            return null;
        }

        try
        {
            // Past the caller's deadline the paste has gone ahead; send no further requests.
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsReadableCaretContextRole(await GetRoleAsync(conn, element, cancellationToken).ConfigureAwait(false)))
            {
                return null;
            }

            cancellationToken.ThrowIfCancellationRequested();
            var characterCount = await GetCharacterCountAsync(conn, element).ConfigureAwait(false);
            if (characterCount < 0)
            {
                return null;
            }

            cancellationToken.ThrowIfCancellationRequested();
            // A paste replaces the selection, so the context is the text either side of it.
            var selections = await CallTextAsync(conn, element, "GetNSelections", s_readInt32)
                .ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            int start, end;
            switch (selections)
            {
                case 0:
                    start = end = await GetTextPropertyAsync(conn, element, "CaretOffset").ConfigureAwait(false);
                    break;
                case 1:
                    (start, end) = await GetSelectionAsync(conn, element).ConfigureAwait(false);
                    if (start > end)
                    {
                        (start, end) = (end, start);
                    }

                    break;
                default:
                    return null;
            }

            // A negative caret means the toolkit has none to report (e.g. an unfocused field).
            if (start < 0 || end > characterCount)
            {
                return null;
            }

            cancellationToken.ThrowIfCancellationRequested();
            var before = start == 0
                ? ""
                : await GetTextAsync(conn, element, Math.Max(0, start - contextLength), start).ConfigureAwait(false) ?? "";
            cancellationToken.ThrowIfCancellationRequested();
            var after = end == characterCount
                ? ""
                : await GetTextAsync(conn, element, end, Math.Min(characterCount, end + contextLength)).ConfigureAwait(false) ?? "";
            // Offsets count code points, string lengths UTF-16 units; never pass on more than was asked for.
            if (before.Length > contextLength)
            {
                before = before[^contextLength..];
            }

            if (after.Length > contextLength)
            {
                after = after[..contextLength];
            }

            return new DictationInsertionContext(before, after);
        }
        catch (Exception ex)
        {
            // Best-effort, like TryReadTextAsync: the paste falls back to the plain trailing space.
            Trace.WriteLine($"[AtSpiEventClient] AT-SPI caret context read failed: {ex.GetType().Name}");
            return null;
        }
    }

    public async Task<bool?> IsPasswordFieldAsync(AtSpiElementRef element)
    {
        var conn = ConnectionOf(element);
        if (conn is null || !element.IsValid)
        {
            // Cannot determine the role → indeterminate, not "safe". This is a privacy
            // boundary, so the caller must fail closed rather than proceed to read text.
            return null;
        }

        try
        {
            return PasswordStatus(await GetRoleAsync(conn, element).ConfigureAwait(false));
        }
        catch
        {
            // Role read failed (denied / transient / toolkit without a reliable role). Return
            // indeterminate so the caller skips rather than risk reading a password field.
            return null;
        }
    }

    public Task<bool?> IsElementFocusedAsync(AtSpiElementRef element)
    {
        return ReadStateAsync(element, StateFocusedBit);
    }

    public Task<bool?> IsElementEditableAsync(AtSpiElementRef element)
    {
        return ReadStateAsync(element, StateEditableBit);
    }

    private async Task<bool?> ReadStateAsync(AtSpiElementRef element, int bit)
    {
        var conn = ConnectionOf(element);
        if (conn is null || !element.IsValid)
        {
            return null;
        }

        try
        {
            return HasState(await GetStateWord0Async(conn, element).ConfigureAwait(false), bit);
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[AtSpiEventClient] GetState failed: {ex.Message}");
            return null;
        }
    }

    public async Task<bool> TryGrabFocusAsync(AtSpiElementRef element)
    {
        var conn = ConnectionOf(element);
        if (conn is null || !element.IsValid)
        {
            return false;
        }

        try
        {
            MessageBuffer message;
            using (var writer = conn.GetMessageWriter())
            {
                writer.WriteMethodCallHeader(
                    destination: element.BusName,
                    path: element.ObjectPath,
                    @interface: ComponentInterface,
                    member: "GrabFocus"
                );
                message = writer.CreateMessage();
            }

            return await conn.CallMethodAsync(message, s_readBoolean)
                .WaitOrAbandonAsync(s_callTimeout)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[AtSpiEventClient] GrabFocus failed: {ex.Message}");
            return false;
        }
    }

    public async Task<AtSpiScreenRect?> TryGetScreenExtentsAsync(AtSpiElementRef element)
    {
        var conn = ConnectionOf(element);
        if (conn is null || !element.IsValid)
        {
            return null;
        }

        try
        {
            var screen = await GetExtentsAsync(conn, element, CoordTypeScreen).ConfigureAwait(false);
            if (!WaylandSessionDetector.IsWaylandSession())
            {
                return screen;
            }

            var window = await GetExtentsAsync(conn, element, CoordTypeWindow).ConfigureAwait(false);
            return AreGlobalExtents(screen, window) ? screen : null;
        }
        catch (Exception ex)
        {
            // Extents are only for positioning feedback UI: many targets don't implement the
            // Component interface (or the accessible vanished), and the caller falls back to a
            // fixed on-screen spot — so keep every failure out of the error log (Trace only).
            Trace.WriteLine($"[AtSpiEventClient] GetExtents failed: {ex.Message}");
            return null;
        }
    }

    // On Wayland only XWayland clients know their global position (SCREEN = WINDOW + top-level
    // origin). Native Wayland toolkits report SCREEN == WINDOW (GTK3, Chromium/Electron, Firefox)
    // or shift it by a zero/negative junk offset (GTK4), which sends the toast to the wrong
    // monitor. An XWayland window at exactly 0,0 is rejected too and just gets the fallback spot.
    // GTK4 also clamps that junk to 0, so a negative WINDOW axis reported as SCREEN 0 yields a fake
    // positive origin; treat it as native too.
    internal static bool AreGlobalExtents(AtSpiScreenRect screen, AtSpiScreenRect window)
    {
        if ((screen.X == 0 && window.X < 0) || (screen.Y == 0 && window.Y < 0))
        {
            return false;
        }

        var originX = screen.X - window.X;
        var originY = screen.Y - window.Y;
        return originX >= 0 && originY >= 0 && (originX > 0 || originY > 0);
    }

    private static async Task<AtSpiScreenRect> GetExtentsAsync(
        DBusConnection conn,
        AtSpiElementRef element,
        uint coordType
    )
    {
        MessageBuffer message;
        using (var writer = conn.GetMessageWriter())
        {
            writer.WriteMethodCallHeader(
                destination: element.BusName,
                path: element.ObjectPath,
                @interface: ComponentInterface,
                member: "GetExtents",
                signature: "u"
            );
            writer.WriteUInt32(coordType);
            message = writer.CreateMessage();
        }

        return await conn.CallMethodAsync(message, s_readExtents)
            .WaitOrAbandonAsync(s_callTimeout)
            .ConfigureAwait(false);
    }

    public async Task PokeAccessibilityTreesAsync()
    {
        var conn = _connection;
        if (conn is null)
        {
            return;
        }

        try
        {
            var apps = await GetChildrenAsync(conn, RegistryBusName, RegistryRootPath)
                .ConfigureAwait(false);
            var pokes = new List<Task>();
            foreach (var app in apps)
            {
                Task pokeTask;
                lock (_focusLock)
                {
                    // Bail if a reset swapped the connection out from under this sweep: StopAsync
                    // clears _pokesInFlight under this same lock, so inserting here afterwards
                    // would orphan an entry its connection-guarded finally then refuses to remove,
                    // permanently blocking that app's poke on the fresh connection. This check and
                    // the insert below share one lock acquisition, so they can't straddle a clear.
                    if (!ReferenceEquals(_connection, conn))
                    {
                        break;
                    }

                    if (_pokedApps.Contains(app.BusName))
                    {
                        // Already unlocked on this connection; nothing left to wait for.
                        continue;
                    }

                    // Launched concurrently per app: a hung target must not stall the others'
                    // pokes. The first sweep to reach an app starts its poke; a concurrent sweep
                    // joins that same in-flight task rather than skipping the app, so its WhenAll
                    // can't return before the tree is actually unlocked. On failure the app is
                    // dropped from both sets so a later arm retries it — a transient D-Bus error
                    // must never leave an app permanently skipped with its tree still locked.
                    if (!_pokesInFlight.TryGetValue(app.BusName, out var existing))
                    {
                        existing = PokeAppAndTrackAsync(conn, app);
                        _pokesInFlight[app.BusName] = existing;
                    }

                    pokeTask = existing;
                }

                pokes.Add(pokeTask);
            }

            // Awaited in aggregate (every underlying call is time-bounded) so this task's
            // completion means the sweep is done — including in-flight pokes started by a
            // concurrent sweep — before the cold-start focus bootstrap scans a first-contact
            // app's freshly unlocked tree.
            await Task.WhenAll(pokes).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[AtSpiEventClient] a11y app enumeration for poke failed: {ex.Message}");
        }
    }

    private async Task PokeAppAndTrackAsync(DBusConnection conn, AtSpiElementRef appRoot)
    {
        // Force asynchronous completion so the caller's publish into _pokesInFlight lands
        // BEFORE this task can finish: a poke that failed synchronously (connection
        // disposed right after enumeration) would otherwise be stored already-completed, and
        // later sweeps would join that dead task forever instead of retrying the still-locked
        // tree. The finally then always clears the slot so a failure is retried.
        await Task.Yield();
        var poked = false;
        try
        {
            poked = await PokeAppAsync(conn, appRoot).ConfigureAwait(false);
        }
        finally
        {
            lock (_focusLock)
            {
                // Only touch bookkeeping if this poke's connection is still current: a reset may
                // have swapped connections (StopAsync already cleared both sets) and even
                // re-added the same bus name for a fresh poke — removing or promoting that on the
                // strength of this dead connection's work would let a cold sweep return before
                // the new tree is unlocked.
                if (ReferenceEquals(_connection, conn))
                {
                    // Leave the in-flight set the moment work finishes; promote to _pokedApps
                    // only on success so a failure (transient D-Bus error, app gone) is retried
                    // by a later arm rather than recorded as unlocked.
                    _pokesInFlight.Remove(appRoot.BusName);
                    if (poked)
                    {
                        _pokedApps.Add(appRoot.BusName);
                    }
                }
            }
        }
    }

    public void DiscardStaleFocus(AtSpiElementRef element)
    {
        lock (_focusLock)
        {
            // The poke may already have delivered focus for the new window.
            if (_currentFocused != element)
                return;

            _currentFocused = null;
            _recentFocused.Remove(element);
            _focusEventGeneration++;
            // A scan started before the failed check cannot seed this recovery.
            _focusBootstrapCts?.Cancel();
            _focusBootstrapCts = null;
            _focusBootstrap = null;
        }
    }

    public Task<AtSpiElementRef?> TryBootstrapFocusAsync()
    {
        var conn = _connection;
        if (conn is null)
        {
            return Task.FromResult<AtSpiElementRef?>(null);
        }

        lock (_focusLock)
        {
            if (_currentFocused is { } known)
            {
                // A real focus event has been seen; the event path is authoritative.
                return Task.FromResult<AtSpiElementRef?>(known);
            }

            // Concurrent callers join the in-flight scan rather than each walking the bus.
            if (_focusBootstrap is { } inFlight)
            {
                return inFlight;
            }

            var cts = new CancellationTokenSource(s_bootstrapDeadline);
            var bootstrapGeneration = _focusEventGeneration;
            _focusBootstrapCts = cts;
            return _focusBootstrap = BootstrapFocusAsync(conn, cts, bootstrapGeneration);
        }
    }

    // Background startup seed: poke first, THEN scan. A Chromium/Electron target that is already
    // focused at connect exposes only a toplevel-window stub until poked, so scanning first would
    // seed that stub as authoritative focus and the cold-start arm — seeing non-null focus —
    // would take the warm path and never reveal the real editor. Poking before the walk lets it
    // find the actual field. Fully background: connecting must stay fast, and the poke sweep
    // joins any concurrent first-arm sweep rather than duplicating it.
    private async Task SeedStartupFocusAsync()
    {
        try
        {
            await PokeAccessibilityTreesAsync().ConfigureAwait(false);
            await TryBootstrapFocusAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[AtSpiEventClient] startup focus seed failed: {ex.Message}");
        }
    }

    // Wrapper that guarantees the in-flight-scan slot is cleared once the scan settles. The
    // leading Yield forces asynchronous completion so a synchronously-failing scan can't run
    // its finally BEFORE the caller's slot assignment lands — that would cache a settled task
    // forever and disable every future bootstrap on this connection.
    private async Task<AtSpiElementRef?> BootstrapFocusAsync(
        DBusConnection conn,
        CancellationTokenSource cts,
        long bootstrapGeneration
    )
    {
        await Task.Yield();
        try
        {
            // A real focus event that landed while the walk ran is authoritative — prefer it
            // over the walk's own (possibly empty) result rather than reporting no focus.
            return await ScanForFocusedElementAsync(conn, bootstrapGeneration, cts.Token)
                .ConfigureAwait(false)
                ?? CurrentFocusedElement;
        }
        catch (OperationCanceledException)
        {
            // The deadline tripped or StopAsync tore down the connection mid-scan; hand back any
            // event-sourced focus that arrived meanwhile, else the next dictation retries.
            Trace.WriteLine("[AtSpiEventClient] focus bootstrap cancelled before a FOCUSED element was found.");
            return CurrentFocusedElement;
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[AtSpiEventClient] focus bootstrap failed: {ex.Message}");
            return CurrentFocusedElement;
        }
        finally
        {
            lock (_focusLock)
            {
                // Surrender the slot only if it is still ours: a StopAsync/reset (or a newer
                // scan) may already have installed a different CTS, and clearing that would
                // disable the live scan's dedup.
                if (ReferenceEquals(_focusBootstrapCts, cts))
                {
                    _focusBootstrap = null;
                    _focusBootstrapCts = null;
                }
            }

            // Cancel before disposing: an early return (one app yielded focus while others were
            // still probing) leaves those per-app tasks running, and Dispose alone would drop the
            // deadline timer without signalling them — so they'd keep issuing timeout-bound D-Bus
            // probes detached. Cancelling first lets the token bound them too. No-op if the scan
            // already completed or StopAsync cancelled it.
            await cts.CancelAsync().ConfigureAwait(false);
            cts.Dispose();
        }
    }

    // Locates the element currently holding keyboard focus by walking the a11y tree: find
    // the application window carrying the ACTIVE state, then breadth-first-search its
    // subtree for FOCUSED nodes. Used when no focus signal was received or the last
    // one is stale — AT-SPI has no "who has focus right now?" query. The walk
    // itself also materializes lazily-built trees (Qt/KF6 creates accessibles on demand), so
    // it doubles as the first-contact unlock for those apps. Collection.GetMatches could do
    // this server-side in one call, but toolkit support for Collection is too patchy to rely
    // on; the bounded walk works everywhere.
    private async Task<AtSpiElementRef?> ScanForFocusedElementAsync(
        DBusConnection conn,
        long bootstrapGeneration,
        CancellationToken ct
    )
    {
        var apps = await GetChildrenAsync(conn, RegistryBusName, RegistryRootPath, ct)
            .ConfigureAwait(false);

        // Every app's active-window probe runs concurrently, and each result is walked the
        // moment that app finishes — NOT after a barrier — so one hung bridge that eats the whole
        // deadline can't keep the responsive app that actually holds the focus from being
        // searched. Per-app failures resolve to empty lists (FindActiveWindowsAsync never throws).
        var windowTasks = apps.Select(app => FindActiveWindowsAsync(conn, app, ct)).ToList();
        while (windowTasks.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var done = await Task.WhenAny(windowTasks).ConfigureAwait(false);
            windowTasks.Remove(done);

            foreach (var window in done.Result)
            {
                var focused = await FindFocusedElementsAsync(conn, window, ct)
                    .ConfigureAwait(false);
                if (focused.Count == 0)
                {
                    continue;
                }

                // SeedFocus re-checks cancellation while holding _focusLock — the same lock
                // StopAsync cancels under — so a reset racing this walk can't have its cleared
                // focus repopulated with an element from the torn-down connection.
                return SeedFocus(focused, bootstrapGeneration, ct);
            }
        }

        Trace.WriteLine("[AtSpiEventClient] focus bootstrap found no FOCUSED element.");
        return null;
    }

    // The top-level windows of one application that report the ACTIVE state (the window the
    // compositor currently has activated). Never throws; a failing app yields none.
    private static async Task<List<AtSpiElementRef>> FindActiveWindowsAsync(
        DBusConnection conn,
        AtSpiElementRef appRoot,
        CancellationToken ct
    )
    {
        var active = new List<AtSpiElementRef>();
        List<AtSpiElementRef> windows;
        try
        {
            windows = await GetChildrenAsync(conn, appRoot.BusName, appRoot.ObjectPath, ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Trace.WriteLine(
                $"[AtSpiEventClient] bootstrap window enumeration of {appRoot.BusName} failed: {ex.Message}"
            );
            return active;
        }

        foreach (var window in windows.Take(MaxBootstrapWindowsPerApp))
        {
            if (ct.IsCancellationRequested)
            {
                break;
            }

            try
            {
                var states = await GetStateWord0Async(conn, window, ct).ConfigureAwait(false);
                if (HasState(states, StateActiveBit))
                {
                    active.Add(window);
                }
            }
            catch (Exception ex)
            {
                // One defunct window must not skip its siblings.
                Trace.WriteLine(
                    $"[AtSpiEventClient] bootstrap state read on {appRoot.BusName} failed: {ex.Message}"
                );
            }
        }

        return active;
    }

    // Bounded BFS below an active window collecting elements that carry FOCUSED. Collects up
    // to MaxBootstrapSeeds rather than stopping at the first hit: a shallow hit can be a
    // structural container with no readable text while the widget that matters sits deeper.
    private static async Task<List<AtSpiElementRef>> FindFocusedElementsAsync(
        DBusConnection conn,
        AtSpiElementRef window,
        CancellationToken ct
    )
    {
        var found = new List<AtSpiElementRef>();
        var queue = new Queue<(AtSpiElementRef Node, int Depth)>();
        queue.Enqueue((window, 0));
        var visited = 0;

        while (
            queue.Count > 0
            && visited < MaxBootstrapNodesPerWindow
            && found.Count < MaxBootstrapSeeds
            && !ct.IsCancellationRequested
        )
        {
            var (node, depth) = queue.Dequeue();
            visited++;
            try
            {
                var states = await GetStateWord0Async(conn, node, ct).ConfigureAwait(false);
                if (HasState(states, StateFocusedBit))
                {
                    found.Add(node);
                }

                // Stop descending once the seed cap is hit (or the depth limit): otherwise this
                // node's children fetch still runs before the while-condition re-checks, and a
                // hung leaf there could burn the deadline and make SeedFocus discard the
                // already-complete result as cancelled.
                if (found.Count >= MaxBootstrapSeeds || depth >= MaxBootstrapDepth)
                {
                    continue;
                }

                foreach (
                    var child in await GetChildrenAsync(conn, node.BusName, node.ObjectPath, ct)
                        .ConfigureAwait(false)
                )
                {
                    queue.Enqueue((child, depth + 1));
                }
            }
            catch (Exception ex)
            {
                // A defunct node aborts only its own subtree, not the walk.
                Trace.WriteLine($"[AtSpiEventClient] bootstrap walk step failed: {ex.Message}");
            }
        }

        return found;
    }

    // Installs the bootstrap result exactly as the focus signal handler would have — unless a
    // real event arrived mid-scan (the event is fresher; keep it). The deepest match becomes
    // current (BFS order is shallow-first, and the deepest FOCUSED node is the widget
    // itself); every match lands in the recent history so consumers' candidate fallback can
    // probe the one with readable text. FocusChanged is deliberately NOT raised: this
    // reconstructs state a missed past event should have left behind — focus didn't move now.
    private AtSpiElementRef? SeedFocus(
        List<AtSpiElementRef> found,
        long bootstrapGeneration,
        CancellationToken ct
    )
    {
        lock (_focusLock)
        {
            // Atomic with StopAsync's cancel+clear (both under _focusLock): if a reset already
            // won the lock, bail instead of seeding an element from the dead connection.
            ct.ThrowIfCancellationRequested();

            // Any valid focus event after this scan began makes its observation stale, including
            // a loss that had no current element to clear. Return only the live event-sourced
            // state and leave both focus fields untouched so the next cold arm can retry safely.
            if (bootstrapGeneration != _focusEventGeneration)
            {
                Trace.WriteLine(
                    "[AtSpiEventClient] bootstrap scan rejected: focus changed while scanning (stale generation)."
                );
                return _currentFocused;
            }

            if (_currentFocused is { } raced)
            {
                return raced;
            }

            // A reset cancels ct under this lock, so the scan's connection is still the current one.
            List<AtSpiElementRef> seeds = [.. found.Select(element => element with { ConnectionId = ConnectionId })];
            foreach (var element in seeds)
            {
                _recentFocused.Remove(element);
                _recentFocused.Insert(0, element);
            }

            while (_recentFocused.Count > RecentFocusCapacity)
            {
                _recentFocused.RemoveAt(RecentFocusCapacity);
            }

            _currentFocused = seeds[^1];
            return seeds[^1];
        }
    }

    internal long CaptureFocusGenerationForTest()
    {
        lock (_focusLock)
        {
            return _focusEventGeneration;
        }
    }

    internal AtSpiElementRef? SeedFocusForTest(
        List<AtSpiElementRef> found,
        long capturedGeneration
    )
    {
        return SeedFocus(found, capturedGeneration, CancellationToken.None);
    }

    internal static async Task<uint> GetStateWord0Async(
        DBusConnection conn,
        AtSpiElementRef element,
        CancellationToken ct = default
    )
    {
        MessageBuffer message;
        using (var writer = conn.GetMessageWriter())
        {
            writer.WriteMethodCallHeader(
                destination: element.BusName,
                path: element.ObjectPath,
                @interface: AccessibleInterface,
                member: "GetState"
            );
            message = writer.CreateMessage();
        }

        return await conn.CallMethodAsync(message, s_readStateSetWord0)
            .WaitOrAbandonAsync(s_callTimeout, ct)
            .ConfigureAwait(false);
    }

    internal static bool HasState(uint stateWord0, int bit)
    {
        return (stateWord0 & (1u << bit)) != 0;
    }

    // Chromium/Electron apps join the a11y bus (when org.a11y.Status.IsEnabled was true at
    // their launch) but expose only their application root and toplevel window until an
    // assistive tool calls GetAttributes or GetRelationSet on one of their nodes — that call
    // is Chromium's "a screen reader is actually reading me" signal and switches the web
    // content (editor) tree on. Touch the app root and its first few children; results are
    // discarded, only the calls matter. Harmless no-op for every other toolkit. Each node/call
    // is isolated (see TouchElementAsync), so one unavailable member or defunct child never
    // skips the rest. Returns false only when nothing reached the app at all, so the caller can
    // un-mark it for a later retry; a partial success still counts as poked.
    internal static async Task<bool> PokeAppAsync(DBusConnection conn, AtSpiElementRef appRoot)
    {
        var anyTouched = await TouchElementAsync(conn, appRoot).ConfigureAwait(false);

        List<AtSpiElementRef> children;
        try
        {
            children = await GetChildrenAsync(conn, appRoot.BusName, appRoot.ObjectPath)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // The app may have exited or not expose GetChildren; the root touch above may
            // still have unlocked it, so report whatever it achieved.
            Trace.WriteLine(
                $"[AtSpiEventClient] a11y child enumeration of {appRoot.BusName} failed: {ex.Message}"
            );
            return anyTouched;
        }

        // ReSharper disable once LoopCanBeConvertedToQuery -- the body awaits a D-Bus call per
        // child and OR-accumulates; that isn't a pure query and can't be a LINQ expression.
        foreach (var child in children.Take(MaxPokedChildren))
        {
            anyTouched |= await TouchElementAsync(conn, child).ConfigureAwait(false);
        }

        return anyTouched;
    }

    // Issues both Chromium unlock triggers (GetAttributes, GetRelationSet) on one node,
    // independently: one being unavailable or failing must not skip the other. Returns true if
    // at least one call succeeded.
    private static async Task<bool> TouchElementAsync(DBusConnection conn, AtSpiElementRef element)
    {
        var touched = false;
        foreach (var member in (string[])["GetAttributes", "GetRelationSet"])
        {
            try
            {
                MessageBuffer message;
                using (var writer = conn.GetMessageWriter())
                {
                    writer.WriteMethodCallHeader(
                        destination: element.BusName,
                        path: element.ObjectPath,
                        @interface: AccessibleInterface,
                        member: member
                    );
                    message = writer.CreateMessage();
                }

                await conn.CallMethodAsync(message).WaitOrAbandonAsync(s_callTimeout).ConfigureAwait(false);
                touched = true;
            }
            catch (Exception ex)
            {
                Trace.WriteLine(
                    $"[AtSpiEventClient] a11y {member} on {element.BusName} failed: {ex.Message}"
                );
            }
        }

        return touched;
    }

    internal static async Task<List<AtSpiElementRef>> GetChildrenAsync(
        DBusConnection conn,
        string busName,
        string objectPath,
        CancellationToken ct = default
    )
    {
        MessageBuffer message;
        using (var writer = conn.GetMessageWriter())
        {
            writer.WriteMethodCallHeader(
                destination: busName,
                path: objectPath,
                @interface: AccessibleInterface,
                member: "GetChildren"
            );
            message = writer.CreateMessage();
        }

        return await conn.CallMethodAsync(message, s_readElementRefArray)
            .WaitOrAbandonAsync(s_callTimeout, ct)
            .ConfigureAwait(false);
    }

    private async Task<bool> TryStartAsync()
    {
        try
        {
            var address = _busAddress
                ?? await ResolveA11yBusAddressAsync(LogOnce, () => _serviceSeen = true).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(address))
            {
                LogOnce("AT-SPI event client: a11y bus address unavailable.");
                return false;
            }

            var conn = new DBusConnection(address);
            try
            {
                await conn.ConnectAsync().ConfigureAwait(false);
            }
            catch
            {
                // TearDownConnection below only knows a published connection.
                conn.Dispose();
                throw;
            }

            var connectionId = Interlocked.Increment(ref _connectionId);
            // Before the observers exist, so that an error during the rest of the setup still schedules a reset.
            Interlocked.Exchange(ref _resetScheduled, 0);
            Volatile.Write(ref _connection, conn);

#pragma warning disable CS0618 // Tmds 0.94 obsoleted this overload; it forwards to the Notification<T> one unchanged.
            _stateSubscription = await conn.AddMatchAsync(
                new MatchRule
                {
                    Type = MessageType.Signal,
                    Interface = EventObjectInterface,
                    Member = "StateChanged",
                    // The AT-SPI event detail (focused/showing/visible/checked/…) is the first
                    // body arg, so Arg0="focused" lets the bus daemon filter to focus changes
                    // for us instead of waking us for every state change session-wide. The
                    // in-handler detail/detail1 checks below stay as defense in depth.
                    Arg0 = FocusedStateName,
                },
                s_readSignal,
                HandleStateChanged,
                ObserverFlags.EmitOnConnectionFailed,
                handlerState: connectionId,
                emitOnCapturedContext: false
            ).ConfigureAwait(false);
#pragma warning restore CS0618

            // Our RegisterEvent state lives inside registryd, and registryd can be replaced
            // mid-session (the a11y bus broker force-disconnects it under event-flood quota
            // pressure and D-Bus activation spawns a fresh instance with an empty listener
            // table — observed live). Watch the registry name's owner and re-register with
            // every new incarnation, exactly like GTK's own bridge does.
#pragma warning disable CS0618 // Tmds 0.94 obsoleted this overload; it forwards to the Notification<T> one unchanged.
            _registryOwnerSubscription = await conn.AddMatchAsync(
                new MatchRule
                {
                    Type = MessageType.Signal,
                    Sender = "org.freedesktop.DBus",
                    Interface = "org.freedesktop.DBus",
                    Member = "NameOwnerChanged",
                    Arg0 = RegistryBusName,
                },
                s_readNameOwnerChanged,
                HandleRegistryOwnerChanged,
                ObserverFlags.EmitOnConnectionFailed,
                handlerState: connectionId,
                emitOnCapturedContext: false
            ).ConfigureAwait(false);
#pragma warning restore CS0618

            // Tell registryd which events have listeners so toolkits that gate event emission on
            // demand (GTK) actually broadcast them. focused is permanent (focus tracking must run
            // before any dictation arms). text-changed is registered ONLY when a lease is live: a
            // standing text-changed registration makes every GTK app emit an event per text
            // mutation (terminals: one per output line), which floods the a11y bus — so it is
            // gated on the refcount, which survives reconnects and reflects live holders here.
            await RegisterEventAsync(conn, FocusedEventName).ConfigureAwait(false);

            lock (_lifecycleLock)
            {
                if (_disposed || !ReferenceEquals(conn, _connection))
                {
                    return false;
                }

                _textEventAddress = address;
            }

            await ReconcileTextChangedAsync().ConfigureAwait(false);

            // The listener only observes focus changes from here on — AT-SPI replays
            // nothing — so the field the user is ALREADY in would stay unknown until they
            // refocus something. Seed it in the background; connecting must stay fast, and
            // a cold-start arm additionally awaits its own bootstrap if this hasn't landed.
            Volatile.Write(ref _startupFocusScan, SeedStartupFocusAsync());

            return true;
        }
        catch (Exception ex)
        {
            if (ex is TimeoutException)
            {
                _serviceSeen = true;
            }

            LogOnce($"AT-SPI event client start failed: {ex.Message}");
            // A connection may have been made before AddMatchAsync/RegisterEventAsync threw.
            // Tear down any partial state so we don't leak a live connection/match, and so the
            // next EnsureStartedAsync retries from a clean slate.
            TearDownConnection();
            return false;
        }
    }

    internal void HandleStateChanged(Exception? exception, AtSpiSignal signal, object? readerState, object? handlerState)
    {
        // Only successful reads carry a signal. On error/disconnect the observer is invoked
        // with a non-null exception and a default value; schedule a reconnect rather than
        // acting on an empty AtSpiSignal.
        if (exception is not null)
        {
            OnObserverError(exception, handlerState);
            return;
        }

        if (!string.Equals(signal.Detail, FocusedStateName, StringComparison.Ordinal))
        {
            return;
        }

        var element = new AtSpiElementRef(signal.Sender, signal.Path)
        {
            ConnectionId = handlerState as long? ?? 0,
        };
        if (!element.IsValid)
        {
            return;
        }

        if (signal.Detail1 != StateGained)
        {
            // Focus loss can arrive after a newer gain, so only clear the element that actually
            // lost focus; a stale loss must not clobber the newer focus anchor.
            lock (_focusLock)
            {
                _focusEventGeneration++;
                if (_currentFocused == element)
                {
                    _currentFocused = null;
                }
            }

            return;
        }

        lock (_focusLock)
        {
            _focusEventGeneration++;
            _currentFocused = element;
            _recentFocused.Remove(element);
            _recentFocused.Insert(0, element);
            if (_recentFocused.Count > RecentFocusCapacity)
            {
                _recentFocused.RemoveAt(RecentFocusCapacity);
            }
        }

        // A subscriber throwing here runs on the D-Bus dispatch thread and would fault the
        // connection, killing all future events. Isolate it.
        try
        {
            FocusChanged?.Invoke(element);
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[AtSpiEventClient] FocusChanged subscriber threw: {ex.Message}");
        }
    }

    // Firefox appends ":system" to the detail of changes a page script made.
    internal static AtSpiTextEdit? ToTextEdit(string detail, int offset, string? text)
    {
        if (string.IsNullOrEmpty(text) || offset < 0)
        {
            return null;
        }

        return detail.Split(':')[0] switch
        {
            "insert" => new AtSpiTextEdit(IsInsertion: true, offset, text),
            "delete" => new AtSpiTextEdit(IsInsertion: false, offset, text),
            _ => null,
        };
    }

    private void HandleTextChanged(DBusConnection connection, Notification<AtSpiTextSignal> notification)
    {
        if (!notification.HasValue)
        {
            // A disconnect can also fail an in-flight RegisterEvent. Let setup
            // consume its own retry budget first. If this connection still owns
            // the slot afterwards, setup succeeded and this is a new failure.
            _ = Task.Run(async () =>
            {
                await _textEventReconcileGate.WaitAsync().ConfigureAwait(false);
                try
                {
                    DropTextConnection(connection, nextAttempt: 0);
                }
                finally
                {
                    _textEventReconcileGate.Release();
                }
            });
            return;
        }

        long connectionId;
        lock (_lifecycleLock)
        {
            if (!ReferenceEquals(_textConnection, connection) || _textChangedRefCount == 0 || _disposed)
            {
                return;
            }

            connectionId = ConnectionId;
        }

        var signal = notification.Value;
        var element = new AtSpiElementRef(signal.Sender, signal.Path) { ConnectionId = connectionId };
        if (!element.IsValid)
        {
            return;
        }

        try
        {
            TextChanged?.Invoke(element, signal.Edit);
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[AtSpiEventClient] TextChanged subscriber threw: {ex.Message}");
        }
    }

    private void HandleRegistryOwnerChanged(
        Exception? exception,
        string newOwner,
        object? readerState,
        object? handlerState
    )
    {
        if (exception is not null)
        {
            OnObserverError(exception, handlerState);
            return;
        }

        if (string.IsNullOrEmpty(newOwner))
        {
            // The name is momentarily unowned (old registryd gone); the replacement's
            // takeover fires this signal again with a real owner.
            return;
        }

        var conn = _connection;
        if (conn is null)
        {
            return;
        }

        Trace.WriteLine(
            "[AtSpiEventClient] a11y registry restarted; re-registering event listeners."
        );
        _ = ReRegisterEventsAsync(conn);
    }

    // Instance (not static) so it can read the live lease count: a restarted registryd has an
    // empty listener table, so focused must ALWAYS be re-registered, but text-changed only when a
    // lease is currently held — re-registering it unconditionally would reinstate the flood.
    private async Task ReRegisterEventsAsync(DBusConnection conn)
    {
        try
        {
            await RegisterEventAsync(conn, FocusedEventName).ConfigureAwait(false);

            // Replace any outstanding listener on the old registry.
            await ReconcileTextChangedAsync(restarted: conn).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Trace.WriteLine(
                $"[AtSpiEventClient] re-register after registry restart failed: {ex.Message}"
            );
        }
    }

    // An observer exception is per-connection-fatal (bus daemon restart, socket closed).
    // Without a reset, _started stays true and EnsureStartedAsync returns the dead
    // connection forever — an a11y-bus restart would permanently kill the feature. Reset
    // once; the next EnsureStartedAsync reconnects and re-registers. A late error from an earlier
    // connection must not reset its replacement.
    private void OnObserverError(Exception exception, object? connectionId)
    {
        if (_disposed || (connectionId is long id && id != ConnectionId)
            || Interlocked.Exchange(ref _resetScheduled, 1) == 1)
        {
            return;
        }

        Trace.WriteLine(
            $"[AtSpiEventClient] a11y bus connection lost ({exception.Message}); scheduling reconnect."
        );
        _ = Task.Run(async () =>
        {
            try
            {
                await StopAsync().ConfigureAwait(false);
            }
            catch
            {
                // Resetting a dead connection is best-effort and must not throw.
            }
        });
    }

    // ReSharper disable once InconsistentNaming -- "a11y" is the standard accessibility numeronym mirroring org.a11y.Bus; ReSharper's PascalCase splitter mis-reads "11y".
    internal static async Task<string?> ResolveA11yBusAddressAsync(Action<string> log, Action? onTimeout = null)
    {
        // Standard override honored by libatspi and Qt; takes precedence over the
        // org.a11y.Bus lookup (test rigs, nested/remote sessions).
        var overrideAddress = Environment.GetEnvironmentVariable("AT_SPI_BUS_ADDRESS");
        if (!string.IsNullOrWhiteSpace(overrideAddress))
        {
            return overrideAddress;
        }

        try
        {
            var session = DBusConnection.Session;
            MessageBuffer message;
            using (var writer = session.GetMessageWriter())
            {
                writer.WriteMethodCallHeader(
                    destination: A11yBusName,
                    path: A11yBusPath,
                    @interface: A11yBusInterface,
                    member: "GetAddress"
                );
                message = writer.CreateMessage();
            }

            return await session.CallMethodAsync(message, s_readString)
                .WaitOrAbandonAsync(s_callTimeout)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (ex is TimeoutException)
            {
                onTimeout?.Invoke();
            }

            log($"AT-SPI GetAddress failed: {ex.Message}");
            return null;
        }
    }

    private static async Task RegisterEventAsync(DBusConnection conn, string eventName)
    {
        MessageBuffer message;
        using (var writer = conn.GetMessageWriter())
        {
            writer.WriteMethodCallHeader(
                destination: RegistryBusName,
                path: RegistryPath,
                @interface: RegistryInterface,
                member: "RegisterEvent",
                signature: "s"
            );
            writer.WriteString(eventName);
            message = writer.CreateMessage();
        }

        await conn.CallMethodAsync(message).WaitOrAbandonAsync(s_callTimeout).ConfigureAwait(false);
    }

    // A toolkit can return an explicit unknown role even when GetRole succeeded.
    internal static bool? PasswordStatus(uint role) =>
        role is RoleInvalid or RoleUnknown ? null : role == RolePasswordText;

    internal static bool IsReadableCaretContextRole(uint role) => PasswordStatus(role) == false;

    internal static async Task<uint> GetRoleAsync(DBusConnection conn, AtSpiElementRef element, CancellationToken ct = default)
    {
        MessageBuffer message;
        using (var writer = conn.GetMessageWriter())
        {
            writer.WriteMethodCallHeader(
                destination: element.BusName,
                path: element.ObjectPath,
                @interface: AccessibleInterface,
                member: "GetRole"
            );
            message = writer.CreateMessage();
        }

        return await conn.CallMethodAsync(message, s_readUInt32)
            .WaitOrAbandonAsync(s_callTimeout, ct)
            .ConfigureAwait(false);
    }

    private static Task<int> GetCharacterCountAsync(DBusConnection conn, AtSpiElementRef element)
    {
        return GetTextPropertyAsync(conn, element, "CharacterCount");
    }

    private static async Task<int> GetTextPropertyAsync(DBusConnection conn, AtSpiElementRef element, string property)
    {
        MessageBuffer message;
        using (var writer = conn.GetMessageWriter())
        {
            writer.WriteMethodCallHeader(
                destination: element.BusName,
                path: element.ObjectPath,
                @interface: PropertiesInterface,
                member: "Get",
                signature: "ss"
            );
            writer.WriteString(TextInterface);
            writer.WriteString(property);
            message = writer.CreateMessage();
        }

        return await conn.CallMethodAsync(message, s_readVariantInt32)
            .WaitOrAbandonAsync(s_callTimeout)
            .ConfigureAwait(false);
    }

    private static async Task<T> CallTextAsync<T>(
        DBusConnection conn,
        AtSpiElementRef element,
        string member,
        MessageValueReader<T> reader
    )
    {
        MessageBuffer message;
        using (var writer = conn.GetMessageWriter())
        {
            writer.WriteMethodCallHeader(
                destination: element.BusName,
                path: element.ObjectPath,
                @interface: TextInterface,
                member: member
            );
            message = writer.CreateMessage();
        }

        return await conn.CallMethodAsync(message, reader)
            .WaitOrAbandonAsync(s_callTimeout)
            .ConfigureAwait(false);
    }

    private static async Task<(int Start, int End)> GetSelectionAsync(DBusConnection conn, AtSpiElementRef element)
    {
        MessageBuffer message;
        using (var writer = conn.GetMessageWriter())
        {
            writer.WriteMethodCallHeader(
                destination: element.BusName,
                path: element.ObjectPath,
                @interface: TextInterface,
                member: "GetSelection",
                signature: "i"
            );
            writer.WriteInt32(0);
            message = writer.CreateMessage();
        }

        return await conn.CallMethodAsync(message, s_readOffsetPair)
            .WaitOrAbandonAsync(s_callTimeout)
            .ConfigureAwait(false);
    }

    private static async Task<string?> GetTextAsync(
        DBusConnection conn,
        AtSpiElementRef element,
        int start,
        int end
    )
    {
        MessageBuffer message;
        using (var writer = conn.GetMessageWriter())
        {
            writer.WriteMethodCallHeader(
                destination: element.BusName,
                path: element.ObjectPath,
                @interface: TextInterface,
                member: "GetText",
                signature: "ii"
            );
            writer.WriteInt32(start);
            writer.WriteInt32(end);
            message = writer.CreateMessage();
        }

        return await conn.CallMethodAsync(message, s_readString)
            .WaitOrAbandonAsync(s_callTimeout)
            .ConfigureAwait(false);
    }

    // The D-Bus error name leads the reply exception's message, e.g.
    // "org.freedesktop.DBus.Error.InvalidArgs: No such interface ...". These names are stable
    // wire-protocol constants (not localized), so a prefix match on the guarded exception is safe.
    private static readonly string[] s_benignReadErrorNames =
    [
        "org.freedesktop.DBus.Error.InvalidArgs", // element has no Text interface
        "org.freedesktop.DBus.Error.UnknownObject", // accessible vanished after focus
        "org.freedesktop.DBus.Error.UnknownInterface",
        "org.freedesktop.DBus.Error.UnknownMethod",
        "org.freedesktop.DBus.Error.ServiceUnknown", // app's a11y bridge went away
        "org.freedesktop.DBus.Error.NoReply", // app busy / not responding
        "org.freedesktop.DBus.Error.Disconnected",
    ];

    // at-spi2-core 2.52 (Ubuntu/Mint) answers a property Get for an interface the element does not
    // implement with the *generic* error name and the literal text "Get failed", where 2.60
    // (Fedora) answers InvalidArgs. Same meaning — "no Text interface here" — so match the name and
    // the text together. Never match the bare name: org.freedesktop.DBus.Error.Failed is D-Bus's
    // catch-all, and suppressing all of it would hide real faults.
    private const string GenericErrorName = "org.freedesktop.DBus.Error.Failed";
    private const string PropertyGetFailureText = "Get failed";

    // AT-SPI text reads run against whatever third-party app holds focus, so failure is expected,
    // not exceptional: terminals / TUIs / Claude Code don't implement org.a11y.atspi.Text, and an
    // accessible can vanish between the focus signal and the read. Tmds surfaces these as
    // DBusErrorReplyException; the well-known "not readable / gone / unresponsive" names are benign.
    private static bool IsExpectedUnreadableTarget(Exception ex)
    {
        // A call timeout (WaitAsync) means the target app is hung or too busy to answer —
        // "can't learn from this app right now", not a TypeWhisper fault.
        if (ex is TimeoutException)
        {
            return true;
        }

        return ex is DBusErrorReplyException && IsBenignReadErrorMessage(ex.Message);
    }

    // Split out as a pure string predicate so the classification is unit-testable: Tmds exposes no
    // public way to construct a DBusErrorReplyException with a chosen error name.
    internal static bool IsBenignReadErrorMessage(string message)
    {
        if (
            Array.Exists(
                s_benignReadErrorNames,
                name => message.StartsWith(name, StringComparison.Ordinal)
            )
        )
        {
            return true;
        }

        return message.StartsWith(GenericErrorName, StringComparison.Ordinal)
            && message.Contains(PropertyGetFailureText, StringComparison.Ordinal);
    }

    private void LogOnce(string message)
    {
        Trace.WriteLine($"[AtSpiEventClient] {message}");
        if (_loggedUnavailable)
        {
            return;
        }

        _loggedUnavailable = true;
        _errorLog.AddEntry(message, ErrorCategory.Detection);
    }

    internal readonly record struct AtSpiSignal(string Sender, string Path, string Detail, int Detail1);

    private readonly record struct AtSpiTextSignal(string Sender, string Path, AtSpiTextEdit? Edit);

    // Handle returned by AcquireTextChangedEvents. Idempotent: only the first Dispose releases the
    // underlying lease, so a caller (or a double-dispose from finalization patterns) can't drive
    // the refcount negative or deregister twice. Interlocked keeps that guarantee thread-safe.
    private sealed class TextChangedLease(AtSpiEventClient owner) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                owner.ReleaseTextChangedEvents();
            }
        }
    }
}
