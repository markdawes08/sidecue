using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows.Threading;
using Sidecue.Application.Transcripts;
using Sidecue.Core.Contracts;

namespace Sidecue.Desktop.ViewModels;

/// <summary>A display row for one provisional segment, committed revision or gap.</summary>
public sealed class TranscriptRowViewModel
{
    internal TranscriptRowViewModel(SourceIdentity source, Guid identity, long startOffset,
        string sourceLabel, string stateLabel, string text, bool isGap)
    {
        Source = source;
        Identity = identity;
        StartOffset = startOffset;
        SourceLabel = sourceLabel;
        StateLabel = stateLabel;
        Text = text;
        IsGap = isGap;
        long seconds = startOffset / 1_000_000;
        TimeLabel = string.Create(CultureInfo.InvariantCulture,
            $"{seconds / 3600:00}:{seconds / 60 % 60:00}:{seconds % 60:00}");
    }

    public string SourceLabel { get; }
    public string StateLabel { get; }
    public string Text { get; }
    public string TimeLabel { get; }
    public bool IsGap { get; }
    internal SourceIdentity Source { get; }
    internal Guid Identity { get; }
    internal long StartOffset { get; }

    public override string ToString() => $"Transcript row {{ State = {StateLabel}, IsGap = {IsGap} }}";
}

/// <summary>Projects a serialized pipeline feed into dispatcher-owned transcript rows.</summary>
/// <remarks>
/// Await <see cref="ApplyAsync"/> for each pipeline update. Dispatcher work is then
/// limited by the pipeline's existing bounded queue rather than a separate UI queue.
/// A view model represents one session timeline and never reads the store or provider.
/// </remarks>
public sealed class TranscriptDashboardViewModel
{
    private readonly Dispatcher dispatcher;
    private readonly SessionId session;
    private readonly TimelineEpochId timeline;
    private readonly Dictionary<SourceId, CaptureSourceKind> sources;
    private readonly ObservableCollection<TranscriptRowViewModel> rows = [];
    private readonly Dictionary<(SourceIdentity Source, SegmentId Segment), SegmentState> segments = [];
    private readonly Dictionary<long, TranscriptRowViewModel> gaps = [];

    public TranscriptDashboardViewModel(Dispatcher dispatcher, SessionId session, TimelineEpochId timeline,
        IReadOnlyDictionary<SourceId, CaptureSourceKind> sources)
    {
        this.dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        if (session.Value == Guid.Empty) throw new ArgumentException("A session identity is required.", nameof(session));
        if (timeline.Value == Guid.Empty) throw new ArgumentException("A timeline identity is required.", nameof(timeline));
        ArgumentNullException.ThrowIfNull(sources);
        if (sources.Any(pair => pair.Key.Value == Guid.Empty || !Enum.IsDefined(pair.Value)))
            throw new ArgumentException("Source identities and kinds must be valid.", nameof(sources));
        this.session = session;
        this.timeline = timeline;
        this.sources = new Dictionary<SourceId, CaptureSourceKind>(sources);
        Rows = new ReadOnlyObservableCollection<TranscriptRowViewModel>(rows);
    }

    public ReadOnlyObservableCollection<TranscriptRowViewModel> Rows { get; }

    public ValueTask ApplyAsync(TranscriptPipelineUpdate update, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(update);
        ArgumentNullException.ThrowIfNull(update.Event);
        cancellationToken.ThrowIfCancellationRequested();
        if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
            throw new InvalidOperationException("The transcript dispatcher is shutting down.");
        if (dispatcher.CheckAccess())
        {
            Apply(update);
            return ValueTask.CompletedTask;
        }
        return new ValueTask(dispatcher.InvokeAsync(() => Apply(update), DispatcherPriority.DataBind, cancellationToken).Task);
    }

    private void Apply(TranscriptPipelineUpdate update)
    {
        TranscriptEvent item = update.Event;
        if (item.Header.Source.SessionId != session)
            throw new ArgumentException("The transcript event belongs to another session.", nameof(update));

        switch (update.Kind)
        {
            case TranscriptPipelineUpdateKind.Partial when item is PartialSegment partial:
                RequireTimeline(partial.Interval);
                ApplyPartial(partial);
                break;
            case TranscriptPipelineUpdateKind.Retraction when item is PartialSegmentRetraction retraction:
                ApplyRetraction(retraction);
                break;
            case TranscriptPipelineUpdateKind.Committed or TranscriptPipelineUpdateKind.AlreadyCommitted:
                RequireReceipt(update);
                ApplyCommitted(item, update.Receipt!);
                break;
            case TranscriptPipelineUpdateKind.Pending:
            case TranscriptPipelineUpdateKind.Status:
            case TranscriptPipelineUpdateKind.Boundary:
                break;
            default:
                throw new ArgumentException("The transcript update does not match its event.", nameof(update));
        }
    }

    private void ApplyPartial(PartialSegment item)
    {
        var state = GetSegment(item.Header.Source, item.SegmentId);
        long revision = item.Revision.Value;
        if (state.CommittedRevision is not null ||
            (state.PartialRevision is { } current && revision <= current) ||
            (state.RetractedRevision is { } retracted && revision <= retracted)) return;

        state.PartialRevision = revision;
        Replace(state, NewRow(item.Header.Source, item.SegmentId.Value, item.Interval.Start.Offset.Value,
            "Provisional", item.Text, false));
    }

    private void ApplyRetraction(PartialSegmentRetraction item)
    {
        var state = GetSegment(item.Header.Source, item.SegmentId);
        long revision = item.Revision.Value;
        if (state.RetractedRevision is not { } previous || revision > previous)
            state.RetractedRevision = revision;
        if (state.CommittedRevision is null && state.PartialRevision is { } current && current <= revision)
        {
            if (state.Row is not null) rows.Remove(state.Row);
            state.Row = null;
            state.PartialRevision = null;
        }
    }

    private void ApplyCommitted(TranscriptEvent item, CommitReceipt receipt)
    {
        switch (item)
        {
            case FinalSegment final:
                RequireTimeline(final.Intervals[0]);
                SetFinal(final.Header.Source, final.SegmentId, final.Revision, final.Intervals[0], final.Text);
                break;
            case FinalAmendment amendment:
                RequireTimeline(amendment.Intervals[0]);
                SetFinal(amendment.Header.Source, amendment.SegmentId, amendment.Revision, amendment.Intervals[0], amendment.Text);
                break;
            case TranscriptGap gap:
                RequireTimeline(gap.Interval);
                if (!gaps.ContainsKey(receipt.CommitVersion.Value))
                {
                    var row = NewRow(gap.Header.Source, gap.Header.EventId.Value, gap.Interval.Start.Offset.Value,
                        gap.Certainty == TimingCertainty.Unknown ? "Possible gap" : "Gap", GapText(gap.Reason), true);
                    gaps.Add(receipt.CommitVersion.Value, row);
                    Insert(row);
                }
                break;
            default:
                throw new ArgumentException("Only finals, amendments and gaps can be committed.", nameof(item));
        }
    }

    private void SetFinal(SourceIdentity source, SegmentId segment, SegmentRevision revision, TimelineInterval interval, string text)
    {
        var state = GetSegment(source, segment);
        if (state.CommittedRevision is { } current && revision.Value <= current) return;
        state.CommittedRevision = revision.Value;
        state.PartialRevision = null;
        Replace(state, NewRow(source, segment.Value, interval.Start.Offset.Value, "Saved", text, false));
    }

    private SegmentState GetSegment(SourceIdentity source, SegmentId segment)
    {
        var key = (source, segment);
        if (!segments.TryGetValue(key, out var state))
        {
            state = new SegmentState();
            segments.Add(key, state);
        }
        return state;
    }

    private void Replace(SegmentState state, TranscriptRowViewModel row)
    {
        if (state.Row is not null) rows.Remove(state.Row);
        state.Row = row;
        Insert(row);
    }

    private void Insert(TranscriptRowViewModel row)
    {
        int low = 0;
        int high = rows.Count;
        while (low < high)
        {
            int middle = low + (high - low) / 2;
            if (Compare(rows[middle], row) <= 0) low = middle + 1;
            else high = middle;
        }
        rows.Insert(low, row);
    }

    private static int Compare(TranscriptRowViewModel left, TranscriptRowViewModel right)
    {
        int result = left.StartOffset.CompareTo(right.StartOffset);
        if (result != 0) return result;
        result = left.Source.SourceId.Value.CompareTo(right.Source.SourceId.Value);
        if (result != 0) return result;
        result = left.Identity.CompareTo(right.Identity);
        if (result != 0) return result;
        result = left.Source.StreamEpoch.Value.CompareTo(right.Source.StreamEpoch.Value);
        return result != 0 ? result : left.IsGap.CompareTo(right.IsGap);
    }

    private TranscriptRowViewModel NewRow(SourceIdentity source, Guid identity, long offset,
        string state, string text, bool isGap) =>
        new(source, identity, offset, SourceLabel(source.SourceId), state, text, isGap);

    private string SourceLabel(SourceId source) =>
        sources.TryGetValue(source, out var kind) ? kind switch
        {
            CaptureSourceKind.Microphone => "Microphone",
            CaptureSourceKind.RemotePlayback => "Remote audio",
            _ => "Unknown source"
        } : "Unknown source";

    private static string GapText(GapReason reason) => reason switch
    {
        GapReason.QueueOverflow => "Audio may be missing because the queue was full.",
        GapReason.DeviceUnavailable => "Audio may be missing because the device was unavailable.",
        GapReason.TransportDisconnected => "Audio may be missing after a connection interruption.",
        GapReason.UnknownSendCompletion => "Audio delivery could not be confirmed.",
        GapReason.CaptureFailure => "Audio capture encountered an error.",
        GapReason.CaptureDiscontinuity => "Audio capture was interrupted.",
        _ => "Audio may be missing."
    };

    private void RequireTimeline(TimelineInterval interval)
    {
        if (interval.TimelineEpoch != timeline)
            throw new ArgumentException("The transcript event belongs to another timeline.", nameof(interval));
    }

    private static void RequireReceipt(TranscriptPipelineUpdate update)
    {
        var receipt = update.Receipt;
        var expected = update.Kind == TranscriptPipelineUpdateKind.Committed
            ? TranscriptCommitDisposition.Applied : TranscriptCommitDisposition.NoOp;
        if (receipt is null || receipt.Source != update.Event.Header.Source ||
            receipt.EventId != update.Event.Header.EventId || receipt.Disposition != expected)
            throw new ArgumentException("The transcript update requires a matching commit receipt.", nameof(update));
    }

    private sealed class SegmentState
    {
        public long? PartialRevision { get; set; }
        public long? RetractedRevision { get; set; }
        public long? CommittedRevision { get; set; }
        public TranscriptRowViewModel? Row { get; set; }
    }
}
