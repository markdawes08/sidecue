using Sidecue.Core.Contracts;

namespace Sidecue.Application.Sessions;

/// <summary>Orders a session owner's recovery fence against the writer's final commit admission.</summary>
/// <remarks>
/// The writer requests admission immediately before committing. Recovery can fence queued and
/// preparing writes without taking a database lock or waiting for a callback. A commit that has
/// already won admission can still settle. The owner must reconcile its durable outcome.
/// </remarks>
public sealed class SessionFinalizationFence
{
    private const int Open = 0;
    private const int Committing = 1;
    private const int Fenced = 2;
    private int state;

    public SessionFinalizationFence(SessionId sessionId)
    {
        if (sessionId.Value == Guid.Empty)
            throw new ArgumentException("A session identity is required.", nameof(sessionId));
        SessionId = sessionId;
    }

    public SessionId SessionId { get; }
    public bool IsFenced => Volatile.Read(ref state) == Fenced;

    /// <summary>Close commit admission permanently for this session owner.</summary>
    public void FenceRecovery() => Interlocked.Exchange(ref state, Fenced);

    /// <summary>Called by the writer at the commit boundary.</summary>
    public bool TryBeginCommit() => Interlocked.CompareExchange(ref state, Committing, Open) == Open;

    /// <summary>Release a successfully admitted commit after it settles, including on failure.</summary>
    public void FinishCommit() => Interlocked.CompareExchange(ref state, Open, Committing);
}
