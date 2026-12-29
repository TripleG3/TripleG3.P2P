namespace TripleG3.P2P.Hubs;

/// <summary>Timing for host renewal and repeated discovery/election attempts.</summary>
public sealed class ConnectedDeviceHostCoordinatorOptions
{
    public TimeSpan RenewalInterval { get; init; } = TimeSpan.FromSeconds(2);
    public TimeSpan RetryInterval { get; init; } = TimeSpan.FromSeconds(1);
    /// <summary>
    /// Cancellation deadline requested of the authority, not a hard wait limit. The coordinator
    /// awaits release even if cancellation is ignored, preventing overlapping roles or detached
    /// operations. A release completing after the deadline permanently fences this instance.
    /// </summary>
    public TimeSpan ReleaseTimeout { get; init; } = TimeSpan.FromSeconds(2);
}

public enum ConnectedDeviceHostAttemptResult
{
    NoLease,
    HostEnded,
    ClientDisconnected,
    LeaseLost
}

/// <summary>
/// Drives discovery, election, renewal and reconnect for one local device. It never elects a host
/// from a roster: only the external authority can grant an exclusive, fenced lease. Calls are
/// serialized per instance; callers must await shutdown, and a non-draining runtime blocks replacement.
/// </summary>
public sealed class ConnectedDeviceHostCoordinator
{
    private readonly Guid hubId;
    private readonly Guid deviceId;
    private readonly IConnectedDeviceHostAuthority authority;
    private readonly IConnectedDeviceHostRuntime runtime;
    private readonly TimeProvider timeProvider;
    private readonly TimeSpan renewalInterval;
    private readonly TimeSpan retryInterval;
    private readonly TimeSpan releaseTimeout;
    private int running;
    private bool releaseUncertain;
    private bool roleStartUncertain;
    private ConnectedDeviceHost? highestObserved;

    public ConnectedDeviceHostCoordinator(Guid hubId, Guid deviceId, IConnectedDeviceHostAuthority authority,
        IConnectedDeviceHostRuntime runtime, ConnectedDeviceHostCoordinatorOptions? options = null,
        TimeProvider? timeProvider = null)
    {
        if (hubId == Guid.Empty) throw new ArgumentException("Hub ID is required.", nameof(hubId));
        if (deviceId == Guid.Empty) throw new ArgumentException("Device ID is required.", nameof(deviceId));
        ArgumentNullException.ThrowIfNull(authority);
        ArgumentNullException.ThrowIfNull(runtime);
        options ??= new();
        TimeSpan maximumDelay = TimeSpan.FromMilliseconds(uint.MaxValue - 1);
        if (options.RenewalInterval <= TimeSpan.Zero || options.RenewalInterval > maximumDelay ||
            options.RetryInterval <= TimeSpan.Zero || options.RetryInterval > maximumDelay ||
            options.ReleaseTimeout <= TimeSpan.Zero || options.ReleaseTimeout > maximumDelay)
            throw new ArgumentOutOfRangeException(nameof(options));
        this.hubId = hubId;
        this.deviceId = deviceId;
        this.authority = authority;
        this.runtime = runtime;
        this.timeProvider = timeProvider ?? TimeProvider.System;
        renewalInterval = options.RenewalInterval;
        retryInterval = options.RetryInterval;
        releaseTimeout = options.ReleaseTimeout;
    }

    /// <summary>Runs one discovery/election and role lifetime. Exceptions indicate uncertainty; no delivery is inferred.</summary>
    public async Task<ConnectedDeviceHostAttemptResult> RunAttemptAsync(CancellationToken cancellationToken = default)
    {
        Enter();
        try { return await AttemptCoreAsync(cancellationToken).ConfigureAwait(false); }
        finally { Volatile.Write(ref running, 0); }
    }

    /// <summary>
    /// Repeats attempts until cancelled. Transient authority or runtime errors are reported to
    /// onError and retried after backoff. The callback must not throw. Await this task for shutdown.
    /// </summary>
    public async Task RunAsync(Action<Exception>? onError = null, CancellationToken cancellationToken = default)
    {
        Enter();
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try { await AttemptCoreAsync(cancellationToken).ConfigureAwait(false); }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    if (releaseUncertain || roleStartUncertain) throw;
                    onError?.Invoke(ex);
                }
                await Task.Delay(retryInterval, timeProvider, cancellationToken).ConfigureAwait(false);
            }
        }
        finally { Volatile.Write(ref running, 0); }
    }

    private void Enter()
    {
        if (Interlocked.CompareExchange(ref running, 1, 0) != 0)
            throw new InvalidOperationException("The coordinator is already running.");
    }

    private async Task<ConnectedDeviceHostAttemptResult> AttemptCoreAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (releaseUncertain || roleStartUncertain)
            throw new InvalidOperationException("Lease release or role startup was uncertain; this coordinator is permanently fenced.");
        ConnectedDeviceHost? current = await authority.ReadAsync(hubId, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (current is not null)
        {
            Observe(current, false);
            // Even an owner with the same device ID cannot resume without its private credential.
            return await RunClientAsync(current, cancellationToken).ConfigureAwait(false);
        }

        ConnectedDeviceHostLease? lease = await authority.TryAcquireAsync(hubId, deviceId, cancellationToken).ConfigureAwait(false);
        if (lease is null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ConnectedDeviceHostAttemptResult.NoLease;
        }
        try
        {
            if (lease.Host is null || lease.Host.DeviceId != deviceId || string.IsNullOrWhiteSpace(lease.Credential))
                throw new InvalidOperationException("The authority returned an invalid lease.");
            Observe(lease.Host, true);
            cancellationToken.ThrowIfCancellationRequested();
            if (lease.RevocationToken.IsCancellationRequested) return ConnectedDeviceHostAttemptResult.LeaseLost;
            return await RunHostAsync(lease, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            // Exact-credential release is safe after all role work has drained. Failure or timeout
            // leaves ownership uncertain and relies on the authority's expiry, never local promotion.
            if (!roleStartUncertain)
            {
                using var releaseCancellation = new CancellationTokenSource(releaseTimeout);
                try
                {
                    await authority.ReleaseAsync(lease, releaseCancellation.Token).ConfigureAwait(false);
                    releaseCancellation.Token.ThrowIfCancellationRequested();
                }
                catch
                {
                    releaseUncertain = true;
                    throw;
                }
            }
        }
    }

    private async Task<ConnectedDeviceHostAttemptResult> RunClientAsync(ConnectedDeviceHost host, CancellationToken cancellationToken)
    {
        using var roleCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task monitor = MonitorClientAsync(host, roleCancellation.Token);
        bool invoked = false;
        Task<Task> startup = Task.Factory.StartNew(() =>
        {
            roleCancellation.Token.ThrowIfCancellationRequested();
            invoked = true;
            return runtime.RunClientAsync(host, roleCancellation.Token)
                ?? throw new InvalidOperationException("The client runtime returned a null task.");
        }, CancellationToken.None, TaskCreationOptions.DenyChildAttach, TaskScheduler.Default);

        Exception? error = null;
        bool lost = await Task.WhenAny(startup, monitor).ConfigureAwait(false) == monitor;
        if (lost) error = CancelAndCapture(roleCancellation);
        Task? role = null;
        try { role = await startup.ConfigureAwait(false); }
        catch (Exception ex)
        {
            if (invoked) roleStartUncertain = true;
            if (!(ex is OperationCanceledException && roleCancellation.IsCancellationRequested && !invoked)) error ??= ex;
        }
        if (role is not null && !lost)
            lost = await Task.WhenAny(role, monitor).ConfigureAwait(false) == monitor;
        Exception? cancelError = CancelAndCapture(roleCancellation);
        error ??= cancelError;
        if (role is not null)
        {
            try { await role.ConfigureAwait(false); }
            catch (OperationCanceledException) when (roleCancellation.IsCancellationRequested) { }
            catch (Exception ex) { error ??= ex; }
        }
        try { await monitor.ConfigureAwait(false); }
        catch (OperationCanceledException) when (roleCancellation.IsCancellationRequested) { }
        catch (Exception ex) { error ??= ex; }
        if (error is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
        cancellationToken.ThrowIfCancellationRequested();
        return lost ? ConnectedDeviceHostAttemptResult.LeaseLost : ConnectedDeviceHostAttemptResult.ClientDisconnected;
    }

    private async Task MonitorClientAsync(ConnectedDeviceHost host, CancellationToken cancellationToken)
    {
        while (true)
        {
            await Task.Delay(renewalInterval, timeProvider, cancellationToken).ConfigureAwait(false);
            ConnectedDeviceHost? current = await authority.ReadAsync(hubId, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (current is null) return;
            Observe(current, false);
            if (current != host) return;
        }
    }

    private async Task<ConnectedDeviceHostAttemptResult> RunHostAsync(ConnectedDeviceHostLease lease, CancellationToken cancellationToken)
    {
        using var roleCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lease.RevocationToken);
        using var monitorCancellation = CancellationTokenSource.CreateLinkedTokenSource(roleCancellation.Token);
        // Schedule invocation separately: a synchronously blocking runtime must not prevent lease
        // monitoring or block the caller before RunAttemptAsync returns its task.
        Task monitor = MonitorLeaseAsync(lease, monitorCancellation.Token);
        bool invoked = false;
        Task<Task> startup = Task.Factory.StartNew(() =>
        {
            roleCancellation.Token.ThrowIfCancellationRequested();
            invoked = true;
            return runtime.RunHostAsync(lease, roleCancellation.Token)
                ?? throw new InvalidOperationException("The host runtime returned a null task.");
        }, CancellationToken.None, TaskCreationOptions.DenyChildAttach, TaskScheduler.Default);

        Exception? error = null;
        bool lost = await Task.WhenAny(startup, monitor).ConfigureAwait(false) == monitor;
        if (lost) error = CancelAndCapture(roleCancellation);
        Task? role = null;
        try { role = await startup.ConfigureAwait(false); }
        catch (Exception ex)
        {
            if (invoked) roleStartUncertain = true;
            if (!(ex is OperationCanceledException && roleCancellation.IsCancellationRequested && !invoked)) error ??= ex;
        }

        if (role is not null && !lost)
            lost = await Task.WhenAny(role, monitor).ConfigureAwait(false) == monitor;
        lost |= lease.RevocationToken.IsCancellationRequested;
        Exception? roleCancelError = CancelAndCapture(roleCancellation);
        error ??= roleCancelError;
        Exception? monitorCancelError = CancelAndCapture(monitorCancellation);
        error ??= monitorCancelError;
        // Observe and drain startup, role and monitor before release or a new role.
        if (role is not null)
        {
            try { await role.ConfigureAwait(false); }
            catch (OperationCanceledException) when (roleCancellation.IsCancellationRequested) { }
            catch (Exception ex) { error ??= ex; }
        }
        try { await monitor.ConfigureAwait(false); }
        catch (OperationCanceledException) when (monitorCancellation.IsCancellationRequested) { }
        catch (Exception ex) { error ??= ex; }
        if (error is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
        cancellationToken.ThrowIfCancellationRequested();
        return lost ? ConnectedDeviceHostAttemptResult.LeaseLost : ConnectedDeviceHostAttemptResult.HostEnded;
    }

    private async Task MonitorLeaseAsync(ConnectedDeviceHostLease lease, CancellationToken cancellationToken)
    {
        while (true)
        {
            await Task.Delay(renewalInterval, timeProvider, cancellationToken).ConfigureAwait(false);
            if (!await authority.RenewAsync(lease, cancellationToken).ConfigureAwait(false)) return;
        }
    }

    private static Exception? CancelAndCapture(CancellationTokenSource source)
    {
        try { source.Cancel(); return null; }
        catch (Exception ex) { return ex; }
    }

    private void Observe(ConnectedDeviceHost host, bool acquisition)
    {
        if (host.HubId != hubId || host.DeviceId == Guid.Empty || host.Epoch <= 0)
            throw new InvalidOperationException("The authority returned an invalid host.");
        if (highestObserved is not null &&
            (host.Epoch < highestObserved.Epoch ||
             (host.Epoch == highestObserved.Epoch && (acquisition || host.DeviceId != highestObserved.DeviceId))))
            throw new InvalidOperationException("The authority returned a stale or conflicting host epoch.");
        highestObserved = host;
    }
}
