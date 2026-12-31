namespace TripleG3.P2P.Maui;

/// <summary>Optional supervision policy. The host remains responsible for authentication and safe retry decisions.</summary>
public sealed class P2PSupervisorOptions
{
    /// <summary>Continue while application windows are hidden; this does not grant platform background execution.</summary>
    public bool ContinueInBackground { get; init; }
    public TimeSpan InitialRetryDelay { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan MaximumRetryDelay { get; init; } = TimeSpan.FromSeconds(30);
    /// <summary>Maximum wait for cancellation callbacks and the owned runner. Null means wait without a deadline.</summary>
    public TimeSpan? StopTimeout { get; init; }
    /// <summary>Controls retry delay after the host returns Retry; argument is the one-based retry count and default delay.</summary>
    public Func<int, TimeSpan, TimeSpan>? RetryDelay { get; init; }
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;
}

/// <summary>Signals that a host's session cleanup failed, including a cancellation-shaped cleanup failure.</summary>
public sealed class P2PCleanupException : IOException
{
    public P2PCleanupException(string message, Exception innerException) : base(message, innerException) { }
}

/// <summary>Safe lifecycle stage; no peer identity, payload, credentials or raw exception is included.</summary>
public enum P2PDiagnosticStage { AttemptStarted, RetryScheduled, AttemptCompleted, AttemptFailed, StopTimedOut }

/// <summary>Privacy-safe diagnostic metadata for one attempt or a stop timeout.</summary>
public sealed record P2PDiagnosticEvent(Guid AttemptId, P2PDiagnosticStage Stage, TimeSpan Duration);
