using TripleG3.P2P.Hubs;
using Xunit;

namespace TripleG3.P2P.UnitTests;

public sealed class ConnectedDeviceHostCoordinatorTests
{
    private static readonly ConnectedDeviceHostCoordinatorOptions Fast = new()
    {
        RenewalInterval = TimeSpan.FromMilliseconds(10), RetryInterval = TimeSpan.FromMilliseconds(10),
        ReleaseTimeout = TimeSpan.FromSeconds(1)
    };

    [Fact]
    public async Task Concurrent_candidates_use_one_authority_and_clients_reconnect_after_failure()
    {
        var authority = new Authority();
        Guid hub = Guid.NewGuid();
        var started = new TaskCompletionSource<ConnectedDeviceHostLease>(TaskCreationOptions.RunContinuationsAsynchronously);
        var runtimes = Enumerable.Range(0, 35).Select(_ => new Runtime
        {
            Host = async (lease, token) => { started.TrySetResult(lease); await Task.Delay(Timeout.Infinite, token); },
            Client = (_, _) => Task.CompletedTask
        }).ToArray();
        var coordinators = runtimes.Select(r => new ConnectedDeviceHostCoordinator(hub, Guid.NewGuid(), authority, r, Fast)).ToArray();
        using var stop = new CancellationTokenSource();
        Task[] attempts = coordinators.Select(c => c.RunAttemptAsync(stop.Token)).ToArray();
        ConnectedDeviceHostLease first = await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(1, runtimes.Sum(r => r.HostCalls));
        Assert.All(authority.Granted, lease => Assert.Equal(first.Host, lease.Host));
        stop.Cancel();
        foreach (Task attempt in attempts) { try { await attempt; } catch (OperationCanceledException) { } }
        Assert.Null(await authority.ReadAsync(hub, CancellationToken.None));

        var nextRuntime = new Runtime();
        var next = new ConnectedDeviceHostCoordinator(hub, Guid.NewGuid(), authority, nextRuntime, Fast);
        Assert.Equal(ConnectedDeviceHostAttemptResult.HostEnded, await next.RunAttemptAsync());
        Assert.True(authority.Granted[^1].Host.Epoch > first.Host.Epoch);
    }

    [Fact]
    public async Task Revocation_cancels_and_drains_host_before_release()
    {
        var authority = new Authority();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var drain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runtime = new Runtime { Host = async (_, token) =>
        {
            entered.SetResult();
            try { await Task.Delay(Timeout.Infinite, token); } catch (OperationCanceledException) { }
            await drain.Task;
        }};
        var coordinator = New(authority, runtime);
        Task<ConnectedDeviceHostAttemptResult> attempt = coordinator.RunAttemptAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        authority.Revoke();
        await Assert.ThrowsAsync<InvalidOperationException>(() => coordinator.RunAttemptAsync());
        Assert.False(attempt.IsCompleted);
        Assert.Equal(0, authority.ReleaseCalls);
        drain.SetResult();
        Assert.Equal(ConnectedDeviceHostAttemptResult.LeaseLost, await attempt.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal(1, authority.ReleaseCalls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Failed_or_uncertain_renewal_stops_host(bool throws)
    {
        using var entered = new ManualResetEventSlim();
        var authority = new Authority { Renew = _ =>
        {
            if (!entered.Wait(TimeSpan.FromSeconds(3))) throw new TimeoutException("Host startup did not begin.");
            return throws ? throw new InvalidOperationException("uncertain") : false;
        }};
        var exited = false;
        var runtime = new Runtime { Host = async (_, token) =>
        {
            entered.Set();
            try { await Task.Delay(Timeout.Infinite, token); }
            finally { exited = true; }
        }};
        var coordinator = New(authority, runtime);
        if (throws) await Assert.ThrowsAsync<InvalidOperationException>(() => coordinator.RunAttemptAsync());
        else Assert.Equal(ConnectedDeviceHostAttemptResult.LeaseLost, await coordinator.RunAttemptAsync());
        Assert.True(exited);
        Assert.Equal(1, authority.ReleaseCalls);
    }

    [Fact]
    public async Task Stale_and_conflicting_epochs_are_rejected_before_connection()
    {
        Guid hub = Guid.NewGuid();
        Guid owner = Guid.NewGuid();
        var authority = new Authority { OverrideRead = new ConnectedDeviceHost(hub, owner, 8) };
        var runtime = new Runtime();
        var coordinator = new ConnectedDeviceHostCoordinator(hub, Guid.NewGuid(), authority, runtime, Fast);
        Assert.Equal(ConnectedDeviceHostAttemptResult.ClientDisconnected, await coordinator.RunAttemptAsync());
        authority.OverrideRead = new ConnectedDeviceHost(hub, owner, 7);
        await Assert.ThrowsAsync<InvalidOperationException>(() => coordinator.RunAttemptAsync());
        authority.OverrideRead = new ConnectedDeviceHost(hub, Guid.NewGuid(), 8);
        await Assert.ThrowsAsync<InvalidOperationException>(() => coordinator.RunAttemptAsync());
        Assert.Equal(1, runtime.ClientCalls);
    }

    [Fact]
    public async Task Acquisition_uncertainty_never_starts_host_and_later_attempt_can_follow_authority()
    {
        var authority = new Authority { ThrowAfterAcquire = true };
        var runtime = new Runtime();
        var coordinator = New(authority, runtime);
        await Assert.ThrowsAsync<InvalidOperationException>(() => coordinator.RunAttemptAsync());
        Assert.Equal(0, runtime.HostCalls);
        Assert.Equal(ConnectedDeviceHostAttemptResult.ClientDisconnected, await coordinator.RunAttemptAsync());
        Assert.Equal(1, runtime.ClientCalls);
    }

    [Fact]
    public async Task Cancellation_drains_host_then_releases_and_propagates()
    {
        var authority = new Authority();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runtime = new Runtime { Host = async (_, token) => { entered.SetResult(); await Task.Delay(Timeout.Infinite, token); } };
        var coordinator = New(authority, runtime);
        using var stop = new CancellationTokenSource();
        Task task = coordinator.RunAttemptAsync(stop.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        Assert.Equal(1, authority.ReleaseCalls);
    }

    [Fact]
    public async Task Uncertain_release_permanently_fences_the_coordinator()
    {
        var authority = new Authority { ThrowOnRelease = true };
        var runtime = new Runtime();
        var coordinator = New(authority, runtime);
        await Assert.ThrowsAsync<InvalidOperationException>(() => coordinator.RunAttemptAsync());
        authority.ThrowOnRelease = false;
        await Assert.ThrowsAsync<InvalidOperationException>(() => coordinator.RunAttemptAsync());
        Assert.Equal(1, runtime.HostCalls);
        Assert.Equal(0, runtime.ClientCalls);
    }

    [Fact]
    public async Task Client_is_drained_when_authority_reports_a_new_epoch()
    {
        Guid hub = Guid.NewGuid();
        var authority = new Authority { OverrideRead = new ConnectedDeviceHost(hub, Guid.NewGuid(), 1) };
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var drained = false;
        var runtime = new Runtime { Client = async (_, token) =>
        {
            entered.SetResult();
            try { await Task.Delay(Timeout.Infinite, token); }
            finally { drained = true; }
        }};
        var coordinator = new ConnectedDeviceHostCoordinator(hub, Guid.NewGuid(), authority, runtime, Fast);
        Task<ConnectedDeviceHostAttemptResult> attempt = coordinator.RunAttemptAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        authority.OverrideRead = new ConnectedDeviceHost(hub, Guid.NewGuid(), 2);
        Assert.Equal(ConnectedDeviceHostAttemptResult.LeaseLost, await attempt.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.True(drained);
    }

    [Fact]
    public async Task Acquired_role_can_manage_a_hub_with_more_than_thirty_devices()
    {
        var authority = new Authority();
        Guid hubId = Guid.NewGuid();
        using var hub = new ConnectedDeviceHub<string, string, string>(hubId);
        var runtime = new Runtime { Host = (lease, _) =>
        {
            Assert.Equal(hub.Snapshot.HubId, lease.Host.HubId);
            for (int i = 0; i < 35; i++)
                hub.Connect(new DeviceConnection(Guid.NewGuid(), Guid.NewGuid()), $"device-{i}", $"route-{i}");
            return Task.CompletedTask;
        }};
        var coordinator = new ConnectedDeviceHostCoordinator(hubId, Guid.NewGuid(), authority, runtime, Fast);
        Assert.Equal(ConnectedDeviceHostAttemptResult.HostEnded, await coordinator.RunAttemptAsync());
        Assert.Equal(35, hub.Snapshot.ConnectedDeviceCount);
    }

    [Fact]
    public async Task Cancelled_acquisition_reply_with_a_lease_releases_without_starting_host()
    {
        using var stop = new CancellationTokenSource();
        var authority = new Authority { AfterAcquire = stop.Cancel };
        var runtime = new Runtime();
        var coordinator = New(authority, runtime);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => coordinator.RunAttemptAsync(stop.Token));
        Assert.Equal(0, runtime.HostCalls);
        Assert.Equal(1, authority.ReleaseCalls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Blocking_startup_is_monitored_and_drained_after_renewal_failure(bool failStartup)
    {
        using var releaseStartup = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var renewed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var roleExited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var authority = new Authority { Renew = _ =>
        {
            if (!entered.Task.IsCompleted) return true;
            renewed.TrySetResult();
            return false;
        } };
        var runtime = new Runtime { Host = (_, token) =>
        {
            entered.TrySetResult();
            releaseStartup.Wait();
            if (failStartup) throw new InvalidOperationException("startup failure");
            return Drain(token);
        }};
        async Task Drain(CancellationToken token)
        {
            try { await Task.Delay(Timeout.Infinite, token); }
            finally { roleExited.TrySetResult(); }
        }
        var coordinator = New(authority, runtime);
        Task<ConnectedDeviceHostAttemptResult> attempt = coordinator.RunAttemptAsync();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await renewed.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.False(attempt.IsCompleted);
            Assert.Equal(0, authority.ReleaseCalls);
            await Assert.ThrowsAsync<InvalidOperationException>(() => coordinator.RunAttemptAsync());
        }
        finally { releaseStartup.Set(); }
        if (failStartup)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => attempt.WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.Equal(0, authority.ReleaseCalls);
            await Assert.ThrowsAsync<InvalidOperationException>(() => coordinator.RunAttemptAsync());
        }
        else
        {
            Assert.Equal(ConnectedDeviceHostAttemptResult.LeaseLost, await attempt.WaitAsync(TimeSpan.FromSeconds(3)));
            await roleExited.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(1, authority.ReleaseCalls);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Blocking_client_startup_detects_host_change_and_drains_or_fences(bool failStartup)
    {
        using var releaseStartup = new ManualResetEventSlim();
        var entered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var roleExited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Guid hub = Guid.NewGuid();
        var authority = new Authority { OverrideRead = new ConnectedDeviceHost(hub, Guid.NewGuid(), 1) };
        var runtime = new Runtime { Client = (_, token) =>
        {
            entered.TrySetResult(token);
            releaseStartup.Wait();
            if (failStartup) throw new InvalidOperationException("startup failure");
            return Drain(token);
        }};
        async Task Drain(CancellationToken token)
        {
            try { await Task.Delay(Timeout.Infinite, token); }
            finally { roleExited.TrySetResult(); }
        }
        var coordinator = new ConnectedDeviceHostCoordinator(hub, Guid.NewGuid(), authority, runtime, Fast);
        Task<ConnectedDeviceHostAttemptResult> attempt = coordinator.RunAttemptAsync();
        try
        {
            CancellationToken roleToken = await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            authority.OverrideRead = new ConnectedDeviceHost(hub, Guid.NewGuid(), 2);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await Task.Delay(Timeout.Infinite, roleToken).ContinueWith(_ => { }, deadline.Token);
            Assert.True(roleToken.IsCancellationRequested);
            Assert.False(attempt.IsCompleted);
            await Assert.ThrowsAsync<InvalidOperationException>(() => coordinator.RunAttemptAsync());
        }
        finally { releaseStartup.Set(); }
        if (failStartup)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => attempt.WaitAsync(TimeSpan.FromSeconds(3)));
            await Assert.ThrowsAsync<InvalidOperationException>(() => coordinator.RunAttemptAsync());
        }
        else
        {
            Assert.Equal(ConnectedDeviceHostAttemptResult.LeaseLost, await attempt.WaitAsync(TimeSpan.FromSeconds(3)));
            await roleExited.Task.WaitAsync(TimeSpan.FromSeconds(3));
        }
        Assert.Equal(1, runtime.ClientCalls);
        Assert.Equal(0, authority.ReleaseCalls);
    }

    [Fact]
    public async Task Cancellation_during_blocking_startup_waits_for_role_drain_before_release()
    {
        using var releaseStartup = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var roleExited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var authority = new Authority();
        var runtime = new Runtime { Host = (_, token) =>
        {
            entered.TrySetResult();
            releaseStartup.Wait();
            return Drain(token);
        }};
        async Task Drain(CancellationToken token)
        {
            try { await Task.Delay(Timeout.Infinite, token); }
            finally { roleExited.TrySetResult(); }
        }
        var coordinator = New(authority, runtime);
        using var stop = new CancellationTokenSource();
        Task attempt = coordinator.RunAttemptAsync(stop.Token);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            stop.Cancel();
            Assert.False(attempt.IsCompleted);
            Assert.Equal(0, authority.ReleaseCalls);
            await Assert.ThrowsAsync<InvalidOperationException>(() => coordinator.RunAttemptAsync());
        }
        finally { releaseStartup.Set(); }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => attempt.WaitAsync(TimeSpan.FromSeconds(3)));
        await roleExited.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(1, authority.ReleaseCalls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Out_of_range_delays_are_rejected(bool renewal)
    {
        TimeSpan tooLong = TimeSpan.FromMilliseconds(uint.MaxValue);
        var options = new ConnectedDeviceHostCoordinatorOptions
        {
            RenewalInterval = renewal ? tooLong : TimeSpan.FromSeconds(1),
            RetryInterval = renewal ? TimeSpan.FromSeconds(1) : tooLong
        };
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new ConnectedDeviceHostCoordinator(Guid.NewGuid(), Guid.NewGuid(), new Authority(), new Runtime(), options));
    }

    [Fact]
    public void Lease_string_never_contains_credential()
    {
        const string credential = "private-test-credential";
        var lease = new ConnectedDeviceHostLease(new(Guid.NewGuid(), Guid.NewGuid(), 1), credential, CancellationToken.None);
        Assert.DoesNotContain(credential, lease.ToString());
        Assert.Contains("REDACTED", lease.ToString());
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task Invalid_synchronous_role_start_fences_without_releasing(bool host, bool throws)
    {
        var authority = new Authority();
        if (!host) authority.OverrideRead = new ConnectedDeviceHost(Guid.NewGuid(), Guid.NewGuid(), 1);
        Guid hub = authority.OverrideRead?.HubId ?? Guid.NewGuid();
        Task Invalid() => throws ? throw new InvalidOperationException("startup") : null!;
        var runtime = new Runtime { Host = (_, _) => Invalid(), Client = (_, _) => Invalid() };
        var coordinator = new ConnectedDeviceHostCoordinator(hub, Guid.NewGuid(), authority, runtime, Fast);
        await Assert.ThrowsAsync<InvalidOperationException>(() => coordinator.RunAttemptAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => coordinator.RunAttemptAsync());
        Assert.Equal(host ? 1 : 0, runtime.HostCalls);
        Assert.Equal(host ? 0 : 1, runtime.ClientCalls);
        Assert.Equal(0, authority.ReleaseCalls);
    }

    [Fact]
    public async Task Uncooperative_release_blocks_replacement_and_fences_after_deadline()
    {
        var entered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var complete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var authority = new Authority { Release = async token => { entered.SetResult(token); await complete.Task; } };
        var runtime = new Runtime();
        var options = new ConnectedDeviceHostCoordinatorOptions { ReleaseTimeout = TimeSpan.FromMilliseconds(20) };
        var coordinator = new ConnectedDeviceHostCoordinator(Guid.NewGuid(), Guid.NewGuid(), authority, runtime, options);
        Task attempt = coordinator.RunAttemptAsync();
        CancellationToken deadline = await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        using var deadlineReached = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        await Task.Delay(Timeout.Infinite, deadline).ContinueWith(_ => { }, deadlineReached.Token);
        Assert.False(attempt.IsCompleted);
        await Assert.ThrowsAsync<InvalidOperationException>(() => coordinator.RunAttemptAsync());
        complete.SetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => attempt.WaitAsync(TimeSpan.FromSeconds(3)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => coordinator.RunAttemptAsync());
        Assert.Equal(1, runtime.HostCalls);
    }

    [Fact]
    public async Task Driver_retries_disconnected_clients_and_reports_failures()
    {
        Guid hub = Guid.NewGuid();
        var authority = new Authority { OverrideRead = new ConnectedDeviceHost(hub, Guid.NewGuid(), 1) };
        var seen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runtime = new Runtime { Client = (_, _) => Task.FromException(new InvalidOperationException("disconnected")) };
        var coordinator = new ConnectedDeviceHostCoordinator(hub, Guid.NewGuid(), authority, runtime, Fast);
        using var stop = new CancellationTokenSource();
        int errors = 0;
        Task run = coordinator.RunAsync(_ => { if (Interlocked.Increment(ref errors) == 2) seen.TrySetResult(); }, stop.Token);
        await seen.Task.WaitAsync(TimeSpan.FromSeconds(3));
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.True(runtime.ClientCalls >= 2);
        Assert.Equal(0, runtime.HostCalls);
    }

    private static ConnectedDeviceHostCoordinator New(Authority authority, Runtime runtime) =>
        new(Guid.NewGuid(), Guid.NewGuid(), authority, runtime, Fast);

    private sealed class Runtime : IConnectedDeviceHostRuntime
    {
        public Func<ConnectedDeviceHostLease, CancellationToken, Task> Host { get; init; } = (_, _) => Task.CompletedTask;
        public Func<ConnectedDeviceHost, CancellationToken, Task> Client { get; init; } = (_, _) => Task.CompletedTask;
        public int HostCalls;
        public int ClientCalls;
        public Task RunHostAsync(ConnectedDeviceHostLease lease, CancellationToken cancellationToken)
        { Interlocked.Increment(ref HostCalls); return Host(lease, cancellationToken); }
        public Task RunClientAsync(ConnectedDeviceHost host, CancellationToken cancellationToken)
        { Interlocked.Increment(ref ClientCalls); return Client(host, cancellationToken); }
    }

    private sealed class Authority : IConnectedDeviceHostAuthority
    {
        private readonly object gate = new();
        private ConnectedDeviceHostLease? current;
        private CancellationTokenSource? revocation;
        private long epoch;
        public List<ConnectedDeviceHostLease> Granted { get; } = [];
        public ConnectedDeviceHost? OverrideRead { get; set; }
        public bool ThrowAfterAcquire { get; set; }
        public bool ThrowOnRelease { get; set; }
        public Action? AfterAcquire { get; set; }
        public Func<CancellationToken, Task>? Release { get; set; }
        public Func<ConnectedDeviceHostLease, bool> Renew { get; set; } = _ => true;
        public int ReleaseCalls;
        public Task<ConnectedDeviceHost?> ReadAsync(Guid hubId, CancellationToken token)
        { lock (gate) return Task.FromResult(OverrideRead ?? current?.Host); }
        public Task<ConnectedDeviceHostLease?> TryAcquireAsync(Guid hubId, Guid deviceId, CancellationToken token)
        {
            lock (gate)
            {
                if (current is not null) return Task.FromResult<ConnectedDeviceHostLease?>(null);
                revocation = new CancellationTokenSource();
                current = new ConnectedDeviceHostLease(new(hubId, deviceId, ++epoch), Guid.NewGuid().ToString(), revocation.Token);
                Granted.Add(current);
                AfterAcquire?.Invoke();
                if (ThrowAfterAcquire) { ThrowAfterAcquire = false; throw new InvalidOperationException("lost reply"); }
                return Task.FromResult<ConnectedDeviceHostLease?>(current);
            }
        }
        public Task<bool> RenewAsync(ConnectedDeviceHostLease lease, CancellationToken token) => Task.FromResult(Renew(lease));
        public Task ReleaseAsync(ConnectedDeviceHostLease lease, CancellationToken token)
        {
            lock (gate) { ReleaseCalls++; if (ThrowOnRelease) throw new InvalidOperationException("uncertain release"); if (Release is null && current == lease) current = null; }
            return Release?.Invoke(token) ?? Task.CompletedTask;
        }
        public void Revoke() { lock (gate) revocation?.Cancel(); }
    }
}
