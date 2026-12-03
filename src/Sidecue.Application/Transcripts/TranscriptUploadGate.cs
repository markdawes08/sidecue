using System.Collections.Immutable;
using Sidecue.Core.Contracts;

namespace Sidecue.Application.Transcripts;

/// <summary>Cooperating capture and speech adapters use this gate at acquisition and upload boundaries.</summary>
public sealed class TranscriptUploadGate
{
    private GateState state = new(false, false, false, false, 0, null, [], [], []);
    private const int MaximumIntervals = 4096;

    /// <summary>True only while acquisition is permitted for this capture epoch.</summary>
    public bool IsCapturing => Volatile.Read(ref state).Active;
    internal bool IsSealed => Volatile.Read(ref state).Sealed;

    // The gate has a separate structural bound on interval and admission metadata.
    internal int ManagedBytesEstimate
    {
        get
        {
            var value = Volatile.Read(ref state);
            return checked(512 + value.Sources.Length * 128 +
                value.Pending.Length * 256 + value.Confirmed.Length * 256);
        }
    }

    internal void BindSources(IEnumerable<SourceIdentity> sources) =>
        Update(value => value with { Sources = sources.ToImmutableArray() });

    internal void Activate() => Update(value => value with { Active = true });

    internal void Fence(TimelinePosition cutoff)
    {
        ArgumentNullException.ThrowIfNull(cutoff);
        Update(value => value with { Active = false, Cutoff = value.Cutoff ?? cutoff });
    }

    internal void Seal(bool recovery = false) =>
        Update(value => value with { Active = false, Sealed = true, RecoverySealed = value.RecoverySealed || recovery });
    internal bool HasUnconfirmedWrite => Volatile.Read(ref state).Writing;
    internal bool HasActiveStages => Volatile.Read(ref state).Staging > 0;

    // Admission covers eligibility through registration in the recovery buffer.
    internal bool TryBeginStaging(TranscriptEvent value)
    {
        while (true)
        {
            var current = Volatile.Read(ref state);
            if (!Accept(value, current, current.RecoverySealed)) return false;
            var next = current with { Staging = checked(current.Staging + 1) };
            if (ReferenceEquals(Interlocked.CompareExchange(ref state, next, current), current)) return true;
        }
    }

    internal void EndStaging() => Update(value => value with { Staging = checked(value.Staging - 1) });

    internal bool TryBeginWrite(TranscriptEvent value)
    {
        while (true)
        {
            var current = Volatile.Read(ref state);
            if (current.Writing || !Accept(value, current)) return false;
            var next = current with { Writing = true };
            if (ReferenceEquals(Interlocked.CompareExchange(ref state, next, current), current)) return true;
        }
    }

    internal void ConfirmWrite() => Update(value => value with { Writing = false });

    /// <summary>Atomically admits an upload at the transport's actual send boundary.</summary>
    /// <remarks>
    /// The transport must call this immediately as it starts its send, confirm only a completed
    /// send, and abandon a send that cannot be confirmed. The caller must account for the
    /// unsent or uncertain interval as a gap; abandoning a ticket does not emit one.
    /// </remarks>
    public bool TryBeginUpload(AudioFrameMetadata frame, out TranscriptUploadAdmission? admission)
    {
        ArgumentNullException.ThrowIfNull(frame);
        while (true)
        {
            var current = Volatile.Read(ref state);
            if (!current.Active || current.Sealed || !current.Sources.Contains(frame.Source) ||
                current.Pending.Length >= MaximumIntervals)
            {
                admission = null;
                return false;
            }
            var ticket = new TranscriptUploadAdmission(this, frame.Source, frame.Interval);
            var next = current with { Pending = current.Pending.Add(ticket) };
            if (ReferenceEquals(Interlocked.CompareExchange(ref state, next, current), current))
            {
                admission = ticket;
                return true;
            }
        }
    }

    internal void Confirm(TranscriptUploadAdmission admission)
    {
        while (true)
        {
            var current = Volatile.Read(ref state);
            if (!current.Pending.Contains(admission)) return;
            int previous = -1;
            for (int index = current.Confirmed.Length - 1; index >= 0; index--)
            {
                if (current.Confirmed[index].Source == admission.Source) { previous = index; break; }
            }
            var confirmed = current.Confirmed;
            if (previous >= 0 && confirmed[previous].Interval.TimelineEpoch == admission.Interval.TimelineEpoch &&
                confirmed[previous].Interval.End.Offset == admission.Interval.Start.Offset)
            {
                confirmed = confirmed.SetItem(previous, new ConfirmedUpload(admission.Source,
                    new TimelineInterval(confirmed[previous].Interval.Start, admission.Interval.End)));
            }
            else
            {
                if (confirmed.Length >= MaximumIntervals)
                    throw new InvalidOperationException("The confirmed upload interval limit was reached.");
                confirmed = confirmed.Add(new ConfirmedUpload(admission.Source, admission.Interval));
            }
            var next = current with
            {
                Pending = current.Pending.Remove(admission),
                Confirmed = confirmed
            };
            if (ReferenceEquals(Interlocked.CompareExchange(ref state, next, current), current)) return;
        }
    }

    internal bool TryAbandon(TranscriptUploadAdmission admission)
    {
        while (true)
        {
            var current = Volatile.Read(ref state);
            if (!current.Pending.Contains(admission)) return false;
            var next = current with { Pending = current.Pending.Remove(admission) };
            if (ReferenceEquals(Interlocked.CompareExchange(ref state, next, current), current)) return true;
        }
    }

    internal bool Accept(TranscriptEvent value) => Accept(value, Volatile.Read(ref state));

    // Recovery still validates the original cutoff and confirmed sends after the live gate is sealed.
    internal bool AcceptForRecovery(TranscriptEvent value) => Accept(value, Volatile.Read(ref state), true);

    private static bool Accept(TranscriptEvent value, GateState current, bool allowSealed = false)
    {
        if ((!allowSealed && current.Sealed) || !current.Sources.Contains(value.Header.Source)) return false;
        IEnumerable<TimelineInterval> intervals = value switch
        {
            FinalSegment final => final.Intervals,
            FinalAmendment amendment => amendment.Intervals,
            PartialSegment partial => [partial.Interval],
            _ => []
        };
        foreach (var interval in intervals)
        {
            // A point at the cutoff is outside the pre-cutoff interval; a positive
            // interval may still end exactly there.
            if (current.Cutoff is { } cutoff &&
                (interval.TimelineEpoch != cutoff.TimelineEpoch || interval.End.Offset.Value > cutoff.Offset.Value ||
                 (interval.DurationMicroseconds == 0 && interval.Start.Offset.Value == cutoff.Offset.Value)))
                return false;
            if (interval.DurationMicroseconds == 0)
            {
                // Intervals are half-open: a point at a sent interval's end is not covered.
                long point = interval.Start.Offset.Value;
                if (!current.Confirmed.Any(item => item.Source == value.Header.Source &&
                        item.Interval.TimelineEpoch == interval.TimelineEpoch &&
                        item.Interval.Start.Offset.Value <= point && point < item.Interval.End.Offset.Value))
                    return false;
                continue;
            }
            long supportedUntil = interval.Start.Offset.Value;
            foreach (var sent in current.Confirmed.Where(item => item.Source == value.Header.Source &&
                         item.Interval.TimelineEpoch == interval.TimelineEpoch)
                         .OrderBy(item => item.Interval.Start.Offset.Value))
            {
                if (sent.Interval.Start.Offset.Value > supportedUntil) break;
                supportedUntil = Math.Max(supportedUntil, sent.Interval.End.Offset.Value);
                if (supportedUntil >= interval.End.Offset.Value) break;
            }
            if (supportedUntil < interval.End.Offset.Value) return false;
        }
        return true;
    }

    private void Update(Func<GateState, GateState> update)
    {
        while (true)
        {
            var current = Volatile.Read(ref state);
            var next = update(current);
            if (ReferenceEquals(Interlocked.CompareExchange(ref state, next, current), current)) return;
        }
    }

    private sealed record ConfirmedUpload(SourceIdentity Source, TimelineInterval Interval);
    private sealed record GateState(bool Active, bool Sealed, bool RecoverySealed, bool Writing, int Staging, TimelinePosition? Cutoff,
        ImmutableArray<SourceIdentity> Sources, ImmutableArray<TranscriptUploadAdmission> Pending,
        ImmutableArray<ConfirmedUpload> Confirmed);
}

/// <summary>A send admitted before a fence. Confirm only after the transport reports a successful send.</summary>
/// <remarks>
/// On a definite failure or uncertain send outcome, the caller that successfully abandons the
/// admission must record the appropriate gap using its source and interval. An uncertain send
/// must not be treated as confirmed or resent. These transitions release gate metadata but do
/// not emit gaps. A false abandonment result leaves outcome ownership with the prior resolver.
/// </remarks>
public sealed class TranscriptUploadAdmission
{
    private readonly TranscriptUploadGate gate;
    internal TranscriptUploadAdmission(TranscriptUploadGate gate, SourceIdentity source, TimelineInterval interval)
    {
        this.gate = gate;
        Source = source;
        Interval = interval;
    }
    /// <summary>The source whose attempted upload must be accounted for.</summary>
    public SourceIdentity Source { get; }
    /// <summary>The attempted upload interval.</summary>
    public TimelineInterval Interval { get; }
    /// <summary>Confirm a successfully completed send, unless this admission was already abandoned.</summary>
    public void Confirm() => gate.Confirm(this);

    /// <summary>Abandon an unconfirmed send and release its pending admission.</summary>
    /// <returns>
    /// True when this call removed the pending admission. False when it was already confirmed
    /// or abandoned. Confirmation after a successful abandonment has no effect.
    /// </returns>
    public bool TryAbandon() => gate.TryAbandon(this);
}
