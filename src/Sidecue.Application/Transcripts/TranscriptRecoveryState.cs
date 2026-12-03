using System.Collections.Immutable;
using System.Text.Json;
using Sidecue.Core.Contracts;

namespace Sidecue.Application.Transcripts;

/// <summary>A content-bearing recovery view held only in process memory.</summary>
public sealed record TranscriptRecoverySnapshot(
    bool RecoveryRequired,
    TranscriptCommitVersion LastConfirmedCommitVersion,
    ImmutableArray<TranscriptEvent> Unsaved,
    int RetainedBytes,
    int ManagedBytesEstimate,
    bool CoverageIncomplete,
    int LostItems,
    bool LastConfirmedVersionKnown,
    ImmutableArray<CaptureStatusEvent> ShutdownStatuses)
{
    public override string ToString() =>
        $"TranscriptRecoverySnapshot {{ RecoveryRequired = {RecoveryRequired}, UnsavedCount = {Unsaved.Length}, CoverageIncomplete = {CoverageIncomplete} }}";
}

/// <summary>Tracks bounded pending durable records independently of the failing store.</summary>
internal sealed class TranscriptRecoveryState
{
    private readonly object sync = new();
    private readonly List<Entry> entries = [];
    private readonly List<StatusEntry> statuses = [];
    private readonly int maximumBytes;
    private readonly int maximumItems;
    private readonly int reserveBytes;
    private readonly int reserveItems;
    private int bytes;
    private int managedBytes;
    private int lostItems;
    private bool recovering;
    private bool coverageIncomplete;
    private bool confirmedVersionKnown;
    private long confirmedVersion;
    private TaskCompletionSource changed = NewSignal();
    private int waiting;

    public TranscriptRecoveryState(int maximumBytes, int maximumItems, int reserveBytes, int reserveItems)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumItems);
        ArgumentOutOfRangeException.ThrowIfNegative(reserveBytes);
        ArgumentOutOfRangeException.ThrowIfNegative(reserveItems);
        if (reserveBytes >= maximumBytes || reserveItems >= maximumItems)
            throw new ArgumentException("The shutdown reserve must be smaller than the recovery buffer.");
        this.maximumBytes = maximumBytes;
        this.maximumItems = maximumItems;
        this.reserveBytes = reserveBytes;
        this.reserveItems = reserveItems;
    }

    public async ValueTask<bool> TrackAsync(TranscriptEvent item, TranscriptUploadGate gate, CancellationToken cancellationToken)
    {
        // The serialized UTF-8 size includes both text and metadata. The event-size
        // limit on the pipeline is enforced before it reaches this method.
        int encodedBytes = JsonSerializer.SerializeToUtf8Bytes(item, item.GetType()).Length;
        int estimatedManagedBytes = checked(encodedBytes * 2 + 512);
        while (true)
        {
            Task wait;
            lock (sync)
            {
                if (recovering)
                {
                    if (encodedBytes > maximumBytes - bytes || entries.Count + statuses.Count >= maximumItems)
                    {
                        lostItems++;
                        coverageIncomplete = true;
                        return false;
                    }
                    Add();
                    return true;
                }
                if (encodedBytes > maximumBytes - reserveBytes)
                {
                    if (encodedBytes <= maximumBytes - bytes && entries.Count + statuses.Count < maximumItems)
                    {
                        Add();
                    }
                    else
                    {
                        lostItems++;
                        coverageIncomplete = true;
                    }
                    return false;
                }
                if (encodedBytes <= maximumBytes - reserveBytes - bytes &&
                    entries.Count + statuses.Count < maximumItems - reserveItems)
                {
                    Add();
                    return true;
                }
                wait = changed.Task;
                waiting++;
            }
            try { await wait.WaitAsync(cancellationToken).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                lock (sync) { if (!recovering) throw; }
            }
            finally { lock (sync) { waiting--; } }
        }

        void Add()
        {
            entries.Add(new Entry(item, gate, encodedBytes, estimatedManagedBytes));
            bytes += encodedBytes;
            managedBytes = checked(managedBytes + estimatedManagedBytes);
        }
    }

    public void Confirm(TranscriptEvent item, CommitReceipt receipt)
    {
        lock (sync)
        {
            confirmedVersion = Math.Max(confirmedVersion, receipt.CommitVersion.Value);
            confirmedVersionKnown = true;
            int index = entries.FindIndex(entry => ReferenceEquals(entry.Event, item));
            if (index >= 0)
            {
                var entry = entries[index];
                entries.RemoveAt(index);
                bytes -= entry.EncodedBytes;
                managedBytes -= entry.ManagedBytes;
                Pulse();
            }
        }
    }

    public void ObserveSnapshot(SessionSnapshot snapshot)
    {
        ObserveVersion(snapshot.CommitVersion);
    }

    public void ObserveVersion(TranscriptCommitVersion version)
    {
        lock (sync)
        {
            confirmedVersion = Math.Max(confirmedVersion, version.Value);
            confirmedVersionKnown = true;
        }
    }

    public void Discard(TranscriptEvent item)
    {
        lock (sync)
        {
            if (recovering) return;
            int index = entries.FindIndex(entry => ReferenceEquals(entry.Event, item));
            if (index < 0) return;
            var entry = entries[index];
            // A deadline/recovery seal may race the lifecycle's recovery report.
            // Keep the evidence until that report decides how to reconcile it.
            if (entry.Gate.IsSealed) return;
            entries.RemoveAt(index);
            bytes -= entry.EncodedBytes;
            managedBytes -= entry.ManagedBytes;
            Pulse();
        }
    }

    public bool MarkRecovery()
    {
        lock (sync)
        {
            bool first = !recovering;
            recovering = true;
            Pulse();
            return first;
        }
    }

    public void MarkIncomplete(bool lostItem)
    {
        lock (sync)
        {
            coverageIncomplete = true;
            if (lostItem) lostItems++;
        }
    }

    public void TrackStatus(CaptureStatusEvent status)
    {
        int encodedBytes = JsonSerializer.SerializeToUtf8Bytes(status).Length;
        int estimatedManagedBytes = checked(encodedBytes * 2 + 512);
        lock (sync)
        {
            if (!recovering || statuses.Any(entry => entry.Status == status)) return;
            if (encodedBytes > maximumBytes - bytes || entries.Count + statuses.Count >= maximumItems)
            {
                coverageIncomplete = true;
                lostItems++;
                return;
            }
            statuses.Add(new StatusEntry(status, encodedBytes, estimatedManagedBytes));
            bytes += encodedBytes;
            managedBytes = checked(managedBytes + estimatedManagedBytes);
        }
    }

    public TranscriptRecoverySnapshot Snapshot()
    {
        lock (sync)
        {
            int gates = entries.Select(entry => entry.Gate).Distinct()
                .Sum(gate => gate.ManagedBytesEstimate);
            return new TranscriptRecoverySnapshot(recovering, new TranscriptCommitVersion(confirmedVersion),
                recovering ? entries.Select(entry => entry.Event).ToImmutableArray() : [],
                bytes, checked(managedBytes + gates), coverageIncomplete, lostItems, confirmedVersionKnown,
                statuses.Select(entry => entry.Status).ToImmutableArray());
        }
    }

    public (TranscriptEvent Event, TranscriptUploadGate Gate)[] PendingEntries()
    {
        lock (sync) { return entries.Select(entry => (entry.Event, entry.Gate)).ToArray(); }
    }

    public bool HasPendingOrWaiting
    {
        get { lock (sync) return entries.Count > 0 || waiting > 0; }
    }

    public bool IsRecovering
    {
        get { lock (sync) return recovering; }
    }

    private sealed record Entry(TranscriptEvent Event, TranscriptUploadGate Gate, int EncodedBytes, int ManagedBytes);
    private sealed record StatusEntry(CaptureStatusEvent Status, int EncodedBytes, int ManagedBytes);

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private void Pulse()
    {
        var old = changed;
        changed = NewSignal();
        old.TrySetResult();
    }
}
