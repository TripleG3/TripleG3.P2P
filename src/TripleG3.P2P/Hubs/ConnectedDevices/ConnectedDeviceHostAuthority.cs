namespace TripleG3.P2P.Hubs;

/// <summary>A host identity and its authority-issued, monotonically increasing fencing epoch.</summary>
public sealed record ConnectedDeviceHost(Guid HubId, Guid DeviceId, long Epoch);

/// <summary>
/// An exclusive authority-issued claim. The credential is private to the claimant and must not be
/// sent to peers. Revocation is an early notification, not a substitute for fencing writes.
/// </summary>
public sealed record ConnectedDeviceHostLease(
    ConnectedDeviceHost Host,
    string Credential,
    CancellationToken RevocationToken)
{
    public override string ToString() => $"{nameof(ConnectedDeviceHostLease)} {{ Host = {Host}, Credential = [REDACTED] }}";
}

/// <summary>
/// External, durable authority for one hub. Implementations must linearize acquisition, renewal,
/// release and reads across all participants, persist strictly increasing epochs across restarts,
/// and expire abandoned leases. A read must return the current authoritative owner, never a cache.
/// Release must compare the entire credential and epoch atomically and never release another lease.
/// Operations must respect cancellation and have their own bounded network timeouts.
/// A null acquisition means no claim was granted; an exception or cancellation is uncertain.
/// </summary>
/// <remarks>
/// Each protected mutation and externally visible side effect must be atomically fenced by the
/// authority's current lease/epoch at its actual commit point. Checking a lease before a later
/// unfenced write, connection, or send is not sufficient. The coordinator cannot enforce this on
/// injected transports or stores. The authority must authenticate device identities and credentials.
/// </remarks>
public interface IConnectedDeviceHostAuthority
{
    Task<ConnectedDeviceHost?> ReadAsync(Guid hubId, CancellationToken cancellationToken);
    Task<ConnectedDeviceHostLease?> TryAcquireAsync(Guid hubId, Guid deviceId, CancellationToken cancellationToken);
    Task<bool> RenewAsync(ConnectedDeviceHostLease lease, CancellationToken cancellationToken);
    Task ReleaseAsync(ConnectedDeviceHostLease lease, CancellationToken cancellationToken);
}

/// <summary>
/// Host-provided authenticated discovery and transport. Each method runs for the lifetime of the
/// role, returns on disconnect, and must stop and drain its work on cancellation. The host must
/// fence every protected effect at its destination using the supplied lease. A client must authenticate
/// the remote host and reject messages whose hub, owner or epoch are not current at the destination.
/// The returned task must represent all role work, including startup and cleanup; implementations
/// must not start detached work or throw synchronously after starting any work. Host and client startup
/// are invoked on the thread pool and must not require a caller synchronization context. Returning null or
/// throwing synchronously leaves startup uncertain and permanently fences the coordinator.
/// Returning from a role does not imply any message was delivered.
/// </summary>
public interface IConnectedDeviceHostRuntime
{
    Task RunHostAsync(ConnectedDeviceHostLease lease, CancellationToken cancellationToken);
    Task RunClientAsync(ConnectedDeviceHost host, CancellationToken cancellationToken);
}
