using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using TripleG3.P2P.Transfer;

namespace TripleG3.P2P.Hubs;

/// <summary>Host-attested identity of an exclusively owned authenticated v2 link.</summary>
/// <remarks>The host must bind these identities, the current authority epoch and route connection to the
/// authenticated certificate/session and its authoritative membership state, not to peer-provided data.</remarks>
public sealed record ReliablePeerLink(Guid HubId, long Epoch, Guid HostDeviceId, Guid RecipientDeviceId, Guid RouteConnectionId);

/// <summary>Destination-owned durable receipt lookup. Absence is not evidence that an application did not commit.</summary>
public interface IReliablePeerReceiptLookup
{
    Task<ReliableDeliveryReceipt?> QueryAsync(ReliableDeliveryKey key, CancellationToken cancellationToken);
}

/// <summary>Trusted authority and destination fences supplied by the host.</summary>
/// <remarks>Implementations must honor cancellation, bound external work and drain their callbacks. At the
/// destination, ExecuteDestinationAsync must atomically fence current authority, authenticated link, local
/// identity and membership at the receiver's actual durable effect/read point, including across hosts and
/// process restarts. The receiver and lookup must participate in that same fence/transaction. A precheck,
/// in-memory epoch or cancellation alone is not sufficient. The host owns retention and deduplication.
/// ExecuteSendAsync must validate the complete lease and route at the send boundary without disclosing
/// the lease credential to the peer. The supplied callback is invoked at most once and must be awaited.
/// Query fencing must permit an original key from an earlier epoch under the current authenticated host.</remarks>
public interface IReliablePeerFence<TRoute> where TRoute : notnull
{
    Task ExecuteSendAsync(ConnectedDeviceHostLease lease, ConnectedDeviceRoute<TRoute> route, Func<CancellationToken, Task> send, CancellationToken cancellationToken);
    Task<ReliableDeliveryReceipt?> ExecuteDestinationAsync(ReliablePeerLink link, ReliableDeliveryKey key, bool queryOnly,
        Func<CancellationToken, Task<ReliableDeliveryReceipt?>> operation, CancellationToken cancellationToken);
}

internal sealed record ReliablePeerRequest(long Sequence, bool QueryOnly, ReliableDeliveryKey Key, byte[]? Payload);
internal sealed record ReliablePeerResponse(long Sequence, ReliableDeliveryKey Key, ReliableDeliveryReceipt? Receipt);

internal static class ReliablePeerWire
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };
    private static JsonTypeInfo<T> Type<T>() => (JsonTypeInfo<T>)Options.GetTypeInfo(typeof(T));
    internal static ExperimentalPeerMessageRegistration[] Registrations() =>
        [ExperimentalPeerMessageRegistration.Create(1, Type<ReliablePeerRequest>()), ExperimentalPeerMessageRegistration.Create(2, Type<ReliablePeerResponse>())];
    internal static void ValidateKey(ReliableDeliveryKey key)
    {
        if (key is null || key.HubId == Guid.Empty || key.OriginEpoch <= 0 || key.SenderDeviceId == Guid.Empty ||
            key.RecipientDeviceId == Guid.Empty || key.SenderDeviceId == key.RecipientDeviceId || key.DeliveryId == Guid.Empty ||
            string.IsNullOrWhiteSpace(key.Contract) || key.Contract.Length > 128 || key.Sha256 is null || key.Sha256.Length != 64 ||
            key.Sha256.Any(c => !(c is >= '0' and <= '9' or >= 'A' and <= 'F')))
            throw new InvalidDataException("Invalid reliable delivery key.");
    }
    internal static void ValidateLink(ReliablePeerLink link)
    {
        ArgumentNullException.ThrowIfNull(link);
        if (link.HubId == Guid.Empty || link.Epoch <= 0 || link.HostDeviceId == Guid.Empty || link.RecipientDeviceId == Guid.Empty ||
            link.HostDeviceId == link.RecipientDeviceId || link.RouteConnectionId == Guid.Empty)
            throw new ArgumentException("Invalid authenticated link.", nameof(link));
    }
    internal static void ValidateKeyForLink(ReliableDeliveryKey key, ReliablePeerLink link, bool query)
    {
        ValidateKey(key);
        if (key.HubId != link.HubId || key.RecipientDeviceId != link.RecipientDeviceId || key.OriginEpoch > link.Epoch ||
            (!query && (key.OriginEpoch != link.Epoch || key.SenderDeviceId != link.HostDeviceId)) ||
            (key.OriginEpoch == link.Epoch && key.SenderDeviceId != link.HostDeviceId))
            throw new InvalidDataException("Delivery is not authorized for this link.");
    }
    internal static void ValidateReceipt(ReliableDeliveryKey key, ReliableDeliveryReceipt? receipt)
    {
        if (receipt is not null && receipt.Key != key) throw new InvalidDataException("Receipt identity mismatch.");
    }
    internal static TimeSpan ValidateTimeout(TimeSpan value) => value > TimeSpan.Zero && value <= TimeSpan.FromMinutes(2)
        ? value : throw new ArgumentOutOfRangeException(nameof(value));
}

/// <summary>Single-reader, one-outstanding-request authenticated direct delivery client.</summary>
/// <remarks>Takes exclusive ownership of the already authenticated v2 session. No other reader or writer
/// may use it. The host attests the link identities and implements both fences. The client never serializes
/// the lease or credential. An interrupted or uncertain request permanently closes this client; reconnect
/// and query the durable recipient instead of assuming a write or session acknowledgement is a receipt.
/// Disposal has a bounded wait but cannot forcibly terminate a non-cooperative host fence; retain and fence
/// the owner rather than replacing it while callback work remains. No automatic retries are performed.</remarks>
public sealed class ReliablePeerControlTransport<TRoute> : IReliableConnectedDeviceTransport<TRoute>, IAsyncDisposable where TRoute : notnull
{
    private readonly ExperimentalPeerControlSession session;
    private readonly ExperimentalPeerTypedMessaging messages;
    private readonly ReliablePeerLink link;
    private readonly IReliablePeerFence<TRoute> fence;
    private readonly TimeSpan timeout;
    private readonly CancellationTokenSource lifetime = new();
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly object sync = new();
    private readonly Task reader;
    private TaskCompletionSource<ReliablePeerResponse>? pending;
    private long sequence;
    private int callers;
    private bool stopped;

    public ReliablePeerControlTransport(ExperimentalPeerControlSession session, ReliablePeerLink link, IReliablePeerFence<TRoute> fence, TimeSpan timeout)
    {
        this.session = session ?? throw new ArgumentNullException(nameof(session));
        ReliablePeerWire.ValidateLink(link);
        this.link = link;
        this.fence = fence ?? throw new ArgumentNullException(nameof(fence));
        this.timeout = ReliablePeerWire.ValidateTimeout(timeout);
        messages = new(session, ReliablePeerWire.Registrations());
        reader = ReadLoopAsync();
    }

    public Task<ReliableDeliveryReceipt?> SendAsync(ConnectedDeviceHostLease lease, ConnectedDeviceRoute<TRoute> route, ReliableDeliveryEnvelope envelope, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        ReliableConnectedDeviceDelivery<string, string, string>.ValidateEnvelope(envelope);
        var copy = new ReliableDeliveryEnvelope(envelope.Key, envelope.Payload.ToArray());
        ReliableConnectedDeviceDelivery<string, string, string>.ValidateEnvelope(copy);
        return ExchangeAsync(lease, route, copy.Key, copy.Payload, false, cancellationToken);
    }

    public Task<ReliableDeliveryReceipt?> QueryReceiptAsync(ConnectedDeviceHostLease lease, ConnectedDeviceRoute<TRoute> route, ReliableDeliveryKey key, CancellationToken cancellationToken) =>
        ExchangeAsync(lease, route, key, null, true, cancellationToken);

    private async Task<ReliableDeliveryReceipt?> ExchangeAsync(ConnectedDeviceHostLease lease, ConnectedDeviceRoute<TRoute> route, ReliableDeliveryKey key, byte[]? payload, bool query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(lease); ArgumentNullException.ThrowIfNull(route);
        ReliablePeerWire.ValidateKeyForLink(key, link, query);
        if (lease.Host.HubId != link.HubId || lease.Host.DeviceId != link.HostDeviceId || lease.Host.Epoch != link.Epoch ||
            string.IsNullOrEmpty(lease.Credential) || route.HubId != link.HubId || route.DeviceId != link.RecipientDeviceId || route.ConnectionId != link.RouteConnectionId)
            throw new InvalidDataException("Lease or route does not match the authenticated link.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime.Token, lease.RevocationToken, route.RevocationToken);
        deadline.CancelAfter(timeout);
        if (Interlocked.Increment(ref callers) > 64)
        {
            Interlocked.Decrement(ref callers);
            throw new InvalidOperationException("Reliable peer request limit exceeded.");
        }
        try { await gate.WaitAsync(deadline.Token).ConfigureAwait(false); }
        catch { Interlocked.Decrement(ref callers); throw; }
        bool admitted = false;
        Task? fenceWork = null;
        Task? sendWork = null;
        var callbackLock = new object();
        bool callbackClosed = false;
        CancellationToken deadlineToken = deadline.Token;
        try
        {
            var completion = new TaskCompletionSource<ReliablePeerResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
            long number;
            lock (sync)
            {
                if (stopped) throw new InvalidOperationException("The link is closed.");
                number = checked(++sequence);
                pending = completion;
            }
            admitted = true;
            int sendCalls = 0;
            fenceWork = fence.ExecuteSendAsync(lease, route, token =>
            {
                lock (callbackLock)
                {
                    if (callbackClosed || Interlocked.Increment(ref sendCalls) != 1)
                        throw new InvalidOperationException("Fence invoked a closed or repeated send callback.");
                    return sendWork = SendWithFenceTokenAsync(new ReliablePeerRequest(number, query, key, payload), deadlineToken, token);
                }
            }, deadlineToken);
            await fenceWork.WaitAsync(deadline.Token).ConfigureAwait(false);
            if (sendCalls != 1 || sendWork is null || !sendWork.IsCompletedSuccessfully)
            {
                if (sendWork is { IsCompleted: false }) fenceWork = sendWork;
                throw new InvalidOperationException("Fence did not await the completed send.");
            }
            var response = await completion.Task.WaitAsync(deadline.Token).ConfigureAwait(false);
            if (response.Sequence != number || response.Key != key) throw new InvalidDataException("Response correlation mismatch.");
            ReliablePeerWire.ValidateReceipt(key, response.Receipt);
            deadline.Token.ThrowIfCancellationRequested();
            admitted = false;
            return response.Receipt;
        }
        finally
        {
            lock (callbackLock) callbackClosed = true;
            lock (sync) pending = null;
            if (admitted) Stop();
            if (fenceWork is { IsCompleted: false })
                _ = ReleaseAfterFenceAsync(fenceWork, () => sendWork);
            else if (sendWork is { IsCompleted: false })
                _ = ReleaseAfterFenceAsync(sendWork, () => null);
            else
                gate.Release();
            Interlocked.Decrement(ref callers);
        }
    }

    private async Task SendWithFenceTokenAsync(ReliablePeerRequest request, CancellationToken deadlineToken, CancellationToken fenceToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(deadlineToken, fenceToken);
        linked.Token.ThrowIfCancellationRequested();
        await messages.SendAsync(request, linked.Token).ConfigureAwait(false);
    }

    private async Task ReleaseAfterFenceAsync(Task work, Func<Task?> getSendWork)
    {
        try { await work.ConfigureAwait(false); }
        catch (Exception e) when (e is not OutOfMemoryException and not StackOverflowException) { }
        finally
        {
            try
            {
                var sendWork = getSendWork();
                if (sendWork is not null && sendWork != work) await sendWork.ConfigureAwait(false);
            }
            catch (Exception e) when (e is not OutOfMemoryException and not StackOverflowException) { }
            finally { gate.Release(); }
        }
    }

    private async Task ReadLoopAsync()
    {
        try
        {
            while (true)
            {
                var message = await messages.ReadAsync(lifetime.Token).ConfigureAwait(false);
                if (message.Value is not ReliablePeerResponse response) throw new InvalidDataException("Unexpected reliable peer message.");
                lock (sync)
                {
                    if (pending is null || !pending.TrySetResult(response)) throw new InvalidDataException("Unsolicited or duplicate response.");
                }
            }
        }
        catch (Exception e) when (e is not OutOfMemoryException and not StackOverflowException)
        {
            lock (sync) pending?.TrySetException(e);
            Stop();
        }
    }

    private void Stop()
    {
        lock (sync) stopped = true;
        lifetime.Cancel();
    }

    public async ValueTask DisposeAsync()
    {
        Stop();
        await session.DisposeAsync().AsTask().WaitAsync(timeout).ConfigureAwait(false);
        await reader.WaitAsync(timeout).ConfigureAwait(false);
        if (!await gate.WaitAsync(timeout).ConfigureAwait(false)) throw new TimeoutException("Outstanding host callback did not drain; retain the fenced owner.");
        gate.Release();
    }
}

/// <summary>Single-reader destination for a typed durable receiver and exact-key durable receipt lookup.</summary>
/// <remarks>Owns the session. The link and fence are host-supplied, not peer-supplied. Only Apply invokes
/// the receiver; query never applies. The fence and receiver must supply the atomic durability, current
/// authority and membership guarantees described by their contracts. Completion represents all callback
/// work. A callback that ignores cancellation can delay Completion indefinitely; Dispose times out rather
/// than claiming drainage, and the host must keep that owner fenced until Completion actually finishes.
/// Protocol or callback failures close the link.</remarks>
public sealed class ReliablePeerControlRecipient<T, TRoute> : IAsyncDisposable where T : notnull where TRoute : notnull
{
    private readonly ExperimentalPeerControlSession session;
    private readonly ExperimentalPeerTypedMessaging messages;
    private readonly ReliablePeerLink link;
    private readonly IReliablePeerFence<TRoute> fence;
    private readonly IReliableConnectedDeviceReceiver<T> receiver;
    private readonly IReliablePeerReceiptLookup lookup;
    private readonly JsonTypeInfo<T> json;
    private readonly string contract;
    private readonly TimeSpan timeout;
    private readonly CancellationTokenSource lifetime = new();
    public Task Completion { get; }

    public ReliablePeerControlRecipient(ExperimentalPeerControlSession session, ReliablePeerLink link, IReliablePeerFence<TRoute> fence,
        IReliableConnectedDeviceReceiver<T> receiver, IReliablePeerReceiptLookup lookup, string contract, JsonTypeInfo<T> json, TimeSpan timeout)
    {
        this.session = session ?? throw new ArgumentNullException(nameof(session));
        ReliablePeerWire.ValidateLink(link); this.link = link;
        this.fence = fence ?? throw new ArgumentNullException(nameof(fence));
        this.receiver = receiver ?? throw new ArgumentNullException(nameof(receiver));
        this.lookup = lookup ?? throw new ArgumentNullException(nameof(lookup));
        ReliableConnectedDeviceDelivery<string, string, string>.ValidateContract(contract); this.contract = contract;
        this.json = json ?? throw new ArgumentNullException(nameof(json));
        this.timeout = ReliablePeerWire.ValidateTimeout(timeout);
        messages = new(session, ReliablePeerWire.Registrations());
        Completion = RunAsync();
    }

    private async Task RunAsync()
    {
        long sequence = 0;
        try
        {
            while (true)
            {
                var message = await messages.ReadAsync(lifetime.Token).ConfigureAwait(false);
                if (message.Value is not ReliablePeerRequest request || request.Sequence != checked(sequence + 1)) throw new InvalidDataException("Invalid request sequence.");
                sequence = request.Sequence;
                ReliablePeerWire.ValidateKeyForLink(request.Key, link, request.QueryOnly);
                if (request.Key.Contract != contract || (request.QueryOnly ? request.Payload is not null : request.Payload is null))
                    throw new InvalidDataException("Invalid request contract or payload.");
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                deadline.CancelAfter(timeout);
                int operationCalls = 0;
                Task<ReliableDeliveryReceipt?>? operationWork = null;
                var callbackLock = new object();
                bool callbackClosed = false;
                CancellationToken deadlineToken = deadline.Token;
                ReliableDeliveryReceipt? receipt;
                try
                {
                    receipt = await fence.ExecuteDestinationAsync(link, request.Key, request.QueryOnly, token =>
                    {
                        lock (callbackLock)
                        {
                            if (callbackClosed || Interlocked.Increment(ref operationCalls) != 1)
                                throw new InvalidOperationException("Fence invoked a closed or repeated destination callback.");
                            return operationWork = ExecuteWithFenceTokenAsync(request, deadlineToken, token);
                        }
                    }, deadlineToken).ConfigureAwait(false);
                }
                finally
                {
                    lock (callbackLock) callbackClosed = true;
                    if (operationWork is { IsCompleted: false })
                        await operationWork.ConfigureAwait(false);
                }
                if (operationCalls != 1 || operationWork is null || !operationWork.IsCompletedSuccessfully || operationWork.Result != receipt)
                    throw new InvalidDataException("Fence did not return the completed receiver result.");
                deadline.Token.ThrowIfCancellationRequested();
                if (!request.QueryOnly && receipt is null) throw new InvalidDataException("Apply did not return a durable receipt.");
                ReliablePeerWire.ValidateReceipt(request.Key, receipt);
                await messages.SendAsync(new ReliablePeerResponse(sequence, request.Key, receipt), deadline.Token).ConfigureAwait(false);
            }
        }
        finally
        {
            lifetime.Cancel();
            await session.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task<ReliableDeliveryReceipt?> ExecuteWithFenceTokenAsync(ReliablePeerRequest request, CancellationToken deadlineToken, CancellationToken fenceToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(deadlineToken, fenceToken);
        linked.Token.ThrowIfCancellationRequested();
        if (request.QueryOnly) return await lookup.QueryAsync(request.Key, linked.Token).ConfigureAwait(false);
        return await ReliableConnectedDeviceRecipient.ApplyAsync(new(request.Key, request.Payload!), link.HubId, link.Epoch,
            link.HostDeviceId, link.RecipientDeviceId, contract, json, receiver, linked.Token).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        lifetime.Cancel();
        await session.DisposeAsync().AsTask().WaitAsync(timeout).ConfigureAwait(false);
        try { await Completion.WaitAsync(timeout).ConfigureAwait(false); }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
    }
}
