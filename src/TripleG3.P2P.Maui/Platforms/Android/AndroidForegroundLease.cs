#if ANDROID
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Microsoft.Maui.ApplicationModel;

namespace TripleG3.P2P.Maui.Platforms.Android;

/// <summary>
/// An opt-in, process-local lease for one user-visible Android foreground service.
/// The caller must stop its own work when <see cref="Stopped"/> completes.
/// </summary>
public sealed class AndroidForegroundLease : IAsyncDisposable
{
    private readonly ForegroundRequest _request;

    internal AndroidForegroundLease(ForegroundRequest request) => _request = request;

    /// <summary>Completes when the service is stopped in this process. Process death cannot complete a task.</summary>
    public Task Stopped => _request.Stopped.Task;

    /// <summary>
    /// Starts from a focused, visible MAUI activity. No permissions are requested and no networking is performed.
    /// Only one lease or pending start is allowed per process.
    /// </summary>
    public static async Task<AndroidForegroundLease> StartAsync(
        string notificationTitle, string notificationText, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(notificationTitle)) throw new ArgumentException("A notification title is required.", nameof(notificationTitle));
        if (string.IsNullOrWhiteSpace(notificationText)) throw new ArgumentException("Notification text is required.", nameof(notificationText));
        cancellationToken.ThrowIfCancellationRequested();

        var request = new ForegroundRequest(notificationTitle, notificationText);
        ForegroundServiceBridge.Post(() => ForegroundServiceBridge.Start(request, cancellationToken));
        try
        {
            // A missing service declaration or a failed OS delivery must not leave a caller waiting forever.
            var lease = await request.Started.Task.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken).ConfigureAwait(false);
            if (cancellationToken.IsCancellationRequested)
            {
                await lease.DisposeAsync().ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
            }
            return lease;
        }
        catch
        {
            ForegroundServiceBridge.Post(() => ForegroundServiceBridge.Stop(request));
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        ForegroundServiceBridge.Post(() => ForegroundServiceBridge.Stop(_request));
        await Stopped.ConfigureAwait(false);
    }
}

internal sealed class ForegroundRequest(string title, string text)
{
    internal readonly string Id = Guid.NewGuid().ToString("N");
    internal readonly string Title = title;
    internal readonly string Text = text;
    internal readonly TaskCompletionSource<AndroidForegroundLease> Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal readonly TaskCompletionSource<bool> Stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal bool StartIssued;
    internal bool Promoted;
    internal bool StopRequested;
    internal P2PForegroundService? Service;
}

// All request and service transitions are serialized on Android's main looper.
internal static class ForegroundServiceBridge
{
    internal const string RequestId = "TripleG3.P2P.Maui.ForegroundRequestId";
    private static readonly Handler MainHandler = new(Looper.MainLooper!);
    private static ForegroundRequest? current;

    internal static void Post(Action action)
    {
        if (!MainHandler.Post(action)) throw new InvalidOperationException("Android's main looper is unavailable.");
    }

    internal static void Start(ForegroundRequest request, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            request.Started.TrySetCanceled(cancellationToken);
            request.Stopped.TrySetResult(true);
            return;
        }
        if (current is not null)
        {
            request.Started.TrySetException(new InvalidOperationException("A foreground lease is already active or starting."));
            request.Stopped.TrySetResult(true);
            return;
        }

        // This is intentionally more conservative than Android's background-start exemptions.
        var activity = Platform.CurrentActivity;
        if (activity is null || activity.IsFinishing || activity.IsDestroyed || !activity.HasWindowFocus)
        {
            request.Started.TrySetException(new InvalidOperationException("Start requires a focused, visible MAUI activity."));
            request.Stopped.TrySetResult(true);
            return;
        }

        current = request;
        try
        {
            using var intent = new Intent(activity, typeof(P2PForegroundService));
            intent.PutExtra(RequestId, request.Id);
            var component = OperatingSystem.IsAndroidVersionAtLeast(26)
                ? activity.StartForegroundService(intent)
                : activity.StartService(intent);
            if (component is null) throw new InvalidOperationException("Android did not start the foreground service.");
            request.StartIssued = true;
        }
        catch (Exception error)
        {
            Fail(request, error);
        }
    }

    internal static ForegroundRequest? Find(string? id) => current is { } request && request.Id == id ? request : null;
    internal static bool HasCurrent => current is not null;

    internal static void Attach(P2PForegroundService service)
    {
        if (current is { StartIssued: true } request)
        {
            request.Service = service;
            service.Attach(request);
        }
    }

    internal static void Promoted(ForegroundRequest request, P2PForegroundService service)
    {
        if (!ReferenceEquals(current, request)) return;
        request.Service = service;
        request.Started.TrySetResult(new AndroidForegroundLease(request));
    }

    internal static void Fail(ForegroundRequest request, Exception error)
    {
        request.Started.TrySetException(error);
        // When promotion fails, OnStartCommand itself stops the service.
        if (request.Service is null) Stop(request);
    }

    internal static void Stop(ForegroundRequest request)
    {
        if (!ReferenceEquals(current, request))
        {
            request.Stopped.TrySetResult(true);
            return;
        }

        request.Started.TrySetCanceled();
        if (request.StopRequested) return;
        request.StopRequested = true;
        // A startForegroundService call must be promoted before bringing the service down.
        // OnStartCommand observes StopRequested and stops it immediately after promotion.
        if (request.StartIssued && request.Service is null) return;
        if (request.StartIssued && !request.Promoted) return;
        if (request.StartIssued)
        {
            try
            {
                using var intent = new Intent(global::Android.App.Application.Context, typeof(P2PForegroundService));
                global::Android.App.Application.Context.StopService(intent);
            }
            catch (Exception error)
            {
                // Do not claim the service stopped if Android rejected the stop request.
                request.Stopped.TrySetException(error);
                return;
            }
        }

        // An issued start retains ownership until OnDestroy, including before OnStartCommand.
        // If delivery never occurs, reject further starts rather than overlap service generations.
        if (!request.StartIssued)
        {
            current = null;
            request.Stopped.TrySetResult(true);
        }
    }

    internal static void Destroyed(ForegroundRequest? request)
    {
        if (request is null) return;
        if (ReferenceEquals(current, request)) current = null;
        request.Started.TrySetException(new InvalidOperationException("The foreground service stopped before startup completed."));
        request.Stopped.TrySetResult(true);
    }
}

/// <summary>Android-created service; not an entry point for starting application work.</summary>
[Service(Exported = false, ForegroundServiceType = ForegroundService.TypeConnectedDevice)]
public sealed class P2PForegroundService : Service
{
    private const string ChannelId = "tripleg3_p2p_connection";
    private const int NotificationId = 21731;
    private ForegroundRequest? owner;

    internal void Attach(ForegroundRequest request) => owner = request;

    public override void OnCreate()
    {
        base.OnCreate();
        ForegroundServiceBridge.Attach(this);
    }

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        var request = ForegroundServiceBridge.Find(intent?.GetStringExtra(ForegroundServiceBridge.RequestId));
        try
        {
            // Even an obsolete delivered startForegroundService request must be promoted promptly.
            using var notification = CreateNotification(request?.Title ?? "Connection stopped", request?.Text ?? "The connection is no longer active.");
            if (OperatingSystem.IsAndroidVersionAtLeast(29))
                StartForeground(NotificationId, notification, ForegroundService.TypeConnectedDevice);
            else
                StartForeground(NotificationId, notification);
            if (request is not null) request.Promoted = true;

            if (request is null)
            {
                // A later request may already be queued; never tear it down for this stale ID.
                if (!ForegroundServiceBridge.HasCurrent) StopSelfResult(startId);
            }
            else if (request.StopRequested)
            {
                StopSelfResult(startId);
            }
            else
            {
                owner = request;
                ForegroundServiceBridge.Promoted(request, this);
            }
        }
        catch (Exception error)
        {
            if (request is not null) ForegroundServiceBridge.Fail(request, error);
            // If promotion failed, Android may terminate the process for the unmet foreground
            // deadline; stopping an unpromoted service early cannot make that failure safe.
            if (request?.Promoted == true) StopSelfResult(startId);
        }
        return StartCommandResult.NotSticky;
    }

    public override IBinder? OnBind(Intent? intent) => null;

    public override void OnDestroy()
    {
        ForegroundServiceBridge.Destroyed(owner);
        owner = null;
        base.OnDestroy();
    }

    private Notification CreateNotification(string title, string text)
    {
        var manager = (NotificationManager?)GetSystemService(NotificationService)
            ?? throw new InvalidOperationException("Android notification service is unavailable.");
        if (OperatingSystem.IsAndroidVersionAtLeast(26))
        {
            using var channel = new NotificationChannel(ChannelId, "P2P connection", NotificationImportance.Low)
            {
                Description = "Shows an active peer connection."
            };
            manager.CreateNotificationChannel(channel);
        }

        using var builder = OperatingSystem.IsAndroidVersionAtLeast(26)
            ? new Notification.Builder(this, ChannelId)
            : new Notification.Builder(this);
        builder.SetContentTitle(title)
            .SetContentText(text)
            .SetSmallIcon(global::Android.Resource.Drawable.StatNotifySync)
            .SetOngoing(true);
        if (!OperatingSystem.IsAndroidVersionAtLeast(26))
            builder.SetPriority((int)NotificationPriority.Low);
        return builder.Build() ?? throw new InvalidOperationException("Android could not create the foreground notification.");
    }
}
#endif
