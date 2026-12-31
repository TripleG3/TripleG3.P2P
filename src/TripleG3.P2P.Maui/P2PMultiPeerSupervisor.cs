namespace TripleG3.P2P.Maui;

/// <summary>
/// Identifies an attempt and lets its owner attest that all resources for it have actually drained.
/// Calling <see cref="MarkCleanupComplete"/> before cleanup finishes violates the ownership contract.
/// </summary>
public sealed class P2PPeerAttempt<TKey> where TKey : notnull
{
    private readonly Action cleanupComplete;

    internal P2PPeerAttempt(TKey key, Action cleanupComplete)
    {
        Key = key;
        this.cleanupComplete = cleanupComplete;
    }

    public TKey Key { get; }

    /// <summary>Attests successful cleanup; it may be called later if cleanup outlives the runner.</summary>
    public void MarkCleanupComplete() => cleanupComplete();
}

/// <summary>
/// Opt-in, keyed orchestration over independent session supervisors. Registration never starts work.
/// The host owns authentication, session use, cancellation, cleanup and any replay policy.
/// A runner must attest cleanup for every acquired attempt, including exceptional and cancelled ones.
/// Unattested attempts retain both their key and capacity until cleanup is attested.
/// Key equality and hash codes must remain stable while keys are registered; registrations are
/// bounded separately from the runner limit. Cancellation tokens for public operations
/// cancel only gate acquisition, not an operation already draining a worker.
/// </summary>
public sealed class P2PMultiPeerSupervisor<TKey> : IAsyncDisposable where TKey : notnull
{
    private readonly object sync = new();
    private readonly Dictionary<TKey, Entry> entries;
    private readonly SemaphoreSlim capacity;
    private bool closing;

    private readonly int maximumPeers;

    public P2PMultiPeerSupervisor(int maximumConcurrentRunners, IEqualityComparer<TKey>? comparer = null)
        : this(maximumConcurrentRunners, 256, comparer) { }

    /// <summary>Creates a bounded registry; registration never starts sessions.</summary>
    public P2PMultiPeerSupervisor(int maximumConcurrentRunners, int maximumPeers, IEqualityComparer<TKey>? comparer = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumConcurrentRunners);
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumPeers, maximumConcurrentRunners);
        this.maximumPeers = maximumPeers;
        capacity = new SemaphoreSlim(maximumConcurrentRunners, maximumConcurrentRunners);
        entries = new Dictionary<TKey, Entry>(comparer);
    }

    /// <summary>Registers a key exactly once; duplicate or retained keys cannot be replaced.</summary>
    public void Register(TKey key, Func<P2PPeerAttempt<TKey>, CancellationToken, Task<P2PSessionResult>> runner,
        bool continueInBackground = false, TimeSpan? initialRetryDelay = null, TimeSpan? maximumRetryDelay = null)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(runner);
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(closing, this);
            if (entries.ContainsKey(key)) throw new InvalidOperationException("The peer key is already registered.");
            if (entries.Count >= maximumPeers) throw new InvalidOperationException("The peer registry capacity is exhausted.");
            var entry = new Entry();
            entry.Supervisor = new P2PSessionSupervisor(token => RunAttemptAsync(entry, key, runner, token),
                continueInBackground, initialRetryDelay, maximumRetryDelay);
            entries.Add(key, entry);
        }
    }

    /// <summary>Gets the independent supervisor's snapshot for a registered key.</summary>
    public P2PSupervisorSnapshot GetSnapshot(TKey key)
    {
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(closing, this);
            return GetEntry(key).Supervisor.Snapshot;
        }
    }

    /// <summary>Explicitly starts or requests a peer. A cleanup-uncertain peer cannot be restarted.</summary>
    public Task StartAsync(TKey key, CancellationToken cancellationToken = default) =>
        WithEntryAsync(key, async entry =>
        {
            if (entry.StopFailure is not null) throw new InvalidOperationException("A previous stop failed; peer ownership is retained.", entry.StopFailure);
            if (entry.HasUncertainAttempt) throw new InvalidOperationException("Peer cleanup has not been confirmed.");
            await entry.Supervisor.StartAsync().ConfigureAwait(false);
        }, cancellationToken);

    /// <summary>Stops a peer and waits for its worker; unattested cleanup is reported and retained.</summary>
    public Task StopAsync(TKey key, CancellationToken cancellationToken = default) =>
        WithEntryAsync(key, async entry =>
        {
            await StopEntryAsync(entry).ConfigureAwait(false);
            entry.ThrowIfOwned();
        }, cancellationToken);

    /// <summary>Removes a peer only after its worker and attested cleanup have drained.</summary>
    public Task RemoveAsync(TKey key, CancellationToken cancellationToken = default) =>
        WithEntryAsync(key, entry => RemoveEntryAsync(key, entry), cancellationToken);

    private async Task WithEntryAsync(TKey key, Func<Entry, Task> action, CancellationToken cancellationToken)
    {
        Entry entry;
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(closing, this);
            entry = GetEntry(key);
        }
        await entry.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            lock (sync)
            {
                ObjectDisposedException.ThrowIf(closing, this);
                if (!entries.TryGetValue(key, out var current) || !ReferenceEquals(current, entry))
                    throw new KeyNotFoundException("The peer is no longer registered.");
            }
            await action(entry).ConfigureAwait(false);
        }
        finally { entry.Gate.Release(); }
    }

    private Entry GetEntry(TKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return entries.TryGetValue(key, out var entry) ? entry : throw new KeyNotFoundException("The peer is not registered.");
    }

    private async Task<P2PSessionResult> RunAttemptAsync(Entry entry, TKey key,
        Func<P2PPeerAttempt<TKey>, CancellationToken, Task<P2PSessionResult>> runner, CancellationToken token)
    {
        await capacity.WaitAsync(token).ConfigureAwait(false);
        try
        {
            token.ThrowIfCancellationRequested();
            if (entry.HasUncertainAttempt) throw new InvalidOperationException("Peer cleanup has not been confirmed.");
        }
        catch
        {
            capacity.Release();
            throw;
        }
        var ownership = new AttemptOwnership(entry, capacity);
        var attempt = new P2PPeerAttempt<TKey>(key, ownership.MarkCleanupComplete);
        try
        {
            var result = await runner(attempt, token).ConfigureAwait(false);
            if (!ownership.CleanupComplete) throw new InvalidOperationException("The runner returned without confirming cleanup.");
            return result;
        }
        finally { ownership.RunnerCompleted(); }
    }

    private static async Task StopEntryAsync(Entry entry)
    {
        if (entry.StopFailure is not null)
            throw new InvalidOperationException("A previous stop failed; peer ownership is retained.", entry.StopFailure);
        try { await entry.Supervisor.StopAsync().ConfigureAwait(false); }
        catch (Exception error)
        {
            entry.StopFailure = error;
            throw;
        }
    }

    private async Task RemoveEntryAsync(TKey key, Entry entry)
    {
        await StopEntryAsync(entry).ConfigureAwait(false);
        entry.ThrowIfOwned();
        try { await entry.Supervisor.DisposeAsync().ConfigureAwait(false); }
        catch (Exception error)
        {
            entry.StopFailure = error;
            throw;
        }
        entry.ThrowIfOwned();
        lock (sync)
        {
            if (entries.TryGetValue(key, out var current) && ReferenceEquals(current, entry)) entries.Remove(key);
        }
    }

    /// <summary>
    /// Stops all peers concurrently. Failed or uncertain peers remain owned; call again after cleanup is confirmed.
    /// A failed stop permanently retains that peer. This operation does not impose a timeout on host cleanup.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        KeyValuePair<TKey, Entry>[] peers;
        lock (sync)
        {
            closing = true;
            peers = entries.ToArray();
        }
        await Task.WhenAll(peers.Select(DisposeEntryAsync)).ConfigureAwait(false);
    }

    private async Task DisposeEntryAsync(KeyValuePair<TKey, Entry> peer)
    {
        await peer.Value.Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            lock (sync)
            {
                if (!entries.TryGetValue(peer.Key, out var current) || !ReferenceEquals(current, peer.Value)) return;
            }
            await RemoveEntryAsync(peer.Key, peer.Value).ConfigureAwait(false);
        }
        finally { peer.Value.Gate.Release(); }
    }

    private sealed class Entry
    {
        private readonly object ownershipSync = new();
        private int owned;
        private int uncertain;
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public P2PSessionSupervisor Supervisor { get; set; } = null!;
        public Exception? StopFailure { get; set; }
        public bool HasUncertainAttempt { get { lock (ownershipSync) return uncertain != 0; } }
        public void Acquired() { lock (ownershipSync) owned++; }
        public void MarkUncertain() { lock (ownershipSync) uncertain++; }
        public void Released(bool wasUncertain)
        {
            lock (ownershipSync) { owned--; if (wasUncertain) uncertain--; }
        }
        public void ThrowIfOwned()
        {
            lock (ownershipSync)
                if (owned != 0) throw new InvalidOperationException("Peer cleanup has not been confirmed; ownership is retained.");
        }
    }

    private sealed class AttemptOwnership
    {
        private readonly object sync = new();
        private readonly Entry entry;
        private readonly SemaphoreSlim capacity;
        private bool cleanupComplete;
        private bool runnerCompleted;
        private bool released;
        private bool uncertain;

        public AttemptOwnership(Entry entry, SemaphoreSlim capacity)
        {
            this.entry = entry;
            this.capacity = capacity;
            entry.Acquired();
        }

        public bool CleanupComplete { get { lock (sync) return cleanupComplete; } }

        public void MarkCleanupComplete()
        {
            lock (sync)
            {
                cleanupComplete = true;
                ReleaseIfDrained();
            }
        }

        public void RunnerCompleted()
        {
            lock (sync)
            {
                runnerCompleted = true;
                if (!cleanupComplete) { uncertain = true; entry.MarkUncertain(); }
                ReleaseIfDrained();
            }
        }

        private void ReleaseIfDrained()
        {
            if (released || !runnerCompleted || !cleanupComplete) return;
            released = true;
            entry.Released(uncertain);
            capacity.Release();
        }
    }
}
