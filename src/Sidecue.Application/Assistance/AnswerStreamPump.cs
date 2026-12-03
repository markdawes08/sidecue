using System.Collections.Immutable;
using Sidecue.Application.Abstractions;
using Sidecue.Core.Contracts;

namespace Sidecue.Application.Assistance;

public enum AnswerStreamPumpOutcome { Completed, Failed, Cancelled, Stale, Busy }

/// <summary>A content-free result of one local stream attempt.</summary>
public sealed record AnswerStreamPumpResult(AnswerStreamPumpOutcome Outcome, EventErrorCategory? Error = null)
{
    public override string ToString() => $"AnswerStreamPumpResult {{ Outcome = {Outcome}, Error = {Error} }}";
}

/// <summary>Feeds one provider enumeration into an already activated local projection.</summary>
/// <remarks>
/// The caller owns lifecycle authority, projection activation and publication. One run or deferred
/// cleanup is admitted per pump. Cancellation does not wait for an uncooperative provider, but the
/// admission remains occupied until its read, disposal and cancellation callbacks have settled.
/// An invalid nonterminal event racing cancellation can resolve as either failure or cancellation.
/// </remarks>
public sealed class AnswerStreamPump
{
    private readonly IAssistanceProvider provider;
    private readonly IAnswerProjectionPort projection;
    private readonly TimeSpan cleanupTimeout;
    private int busy;

    internal AnswerStreamPump(IAssistanceProvider provider, AnswerEventProjection projection, TimeSpan? cleanupTimeout = null)
        : this(provider, new StandaloneProjectionPort(projection), cleanupTimeout)
    {
    }

    internal AnswerStreamPump(IAssistanceProvider provider, IAnswerProjectionPort projection, TimeSpan? cleanupTimeout = null)
    {
        this.provider = provider ?? throw new ArgumentNullException(nameof(provider));
        this.projection = projection ?? throw new ArgumentNullException(nameof(projection));
        this.cleanupTimeout = cleanupTimeout ?? TimeSpan.FromSeconds(2);
        if (this.cleanupTimeout < TimeSpan.FromMilliseconds(10) || this.cleanupTimeout > TimeSpan.FromMinutes(1))
            throw new ArgumentOutOfRangeException(nameof(cleanupTimeout));
    }

    public Task<AnswerStreamPumpResult> RunAsync(ContextSnapshot snapshot, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (Interlocked.CompareExchange(ref busy, 1, 0) != 0)
            return Task.FromResult(new AnswerStreamPumpResult(AnswerStreamPumpOutcome.Busy));
        // Provider entry points can block synchronously. Neither those calls nor projection copies
        // or provider cancellation callbacks run on the invoking dispatcher.
        return Task.Run(() => CoordinateAsync(snapshot, cancellationToken), CancellationToken.None);
    }

    private async Task<AnswerStreamPumpResult> CoordinateAsync(ContextSnapshot snapshot, CancellationToken callerToken)
    {
        var state = new RunState(projection, snapshot.Fence, callerToken);
        var providerCancellation = new CancellationTokenSource();
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancellationSignal = new CancellationSignal(state, cancelled);
        using var registration = callerToken.UnsafeRegister(static value =>
        {
            var signal = (CancellationSignal)value!;
            signal.State.SignalCancellation();
            signal.Completion.TrySetResult();
        }, cancellationSignal);
        Task<WorkerResult> worker = Task.Run(() => RunWorkerAsync(state, snapshot, providerCancellation.Token), CancellationToken.None);
        Task winner = await Task.WhenAny(worker, cancelled.Task).ConfigureAwait(false);
        if (callerToken.IsCancellationRequested || winner == cancelled.Task)
        {
            AnswerStreamPumpResult result = state.StopForCancellation();
            Task cancel = Task.Run(() => CancelProvider(providerCancellation), CancellationToken.None);
            _ = ReleaseAfterAsync(worker, cancel, providerCancellation);
            return result;
        }

        WorkerResult completed;
        try { completed = await worker.ConfigureAwait(false); }
        catch (Exception error) when (IsOperational(error))
        {
            completed = new WorkerResult(state.FinishFailure(EventErrorCategory.ProviderUnavailable), null);
        }
        if (callerToken.IsCancellationRequested)
        {
            AnswerStreamPumpResult result = state.StopForCancellation();
            Task cancel = Task.Run(() => CancelProvider(providerCancellation), CancellationToken.None);
            _ = ReleaseCompletedAfterAsync(completed.DeferredCleanup, cancel, providerCancellation);
            return result;
        }
        if (completed.DeferredCleanup is not null)
            _ = ReleaseCompletedAfterAsync(completed.DeferredCleanup, Task.CompletedTask, providerCancellation);
        else
        {
            providerCancellation.Dispose();
            Interlocked.Exchange(ref busy, 0);
        }
        return completed.Result;
    }

    private async Task<WorkerResult> RunWorkerAsync(RunState state, ContextSnapshot snapshot, CancellationToken providerToken)
    {
        IAsyncEnumerator<AnswerEvent>? enumerator = null;
        AnswerEvent? terminal = null;
        EventErrorCategory? failure = null;
        AnswerStreamPumpResult? interruption = null;
        try
        {
            interruption = state.BeforeProvider();
            if (interruption is null)
            {
                IAsyncEnumerable<AnswerEvent> stream = provider.GenerateAsync(snapshot, providerToken);
                enumerator = stream.GetAsyncEnumerator(providerToken);
                while (true)
                {
                    interruption = state.BeforeProvider();
                    if (interruption is not null) break;
                    bool moved = await enumerator.MoveNextAsync().ConfigureAwait(false);
                    interruption = state.BeforeProvider();
                    if (interruption is not null) break;
                    if (!moved) { failure = EventErrorCategory.ProtocolConflict; break; }
                    AnswerEvent? current = enumerator.Current;
                    CitationValidation validation = ValidateCitations(snapshot, current, state);
                    if (validation == CitationValidation.Interrupted)
                    {
                        interruption = state.BeforeProvider() ?? new AnswerStreamPumpResult(AnswerStreamPumpOutcome.Stale);
                        current = null;
                        break;
                    }
                    if (validation == CitationValidation.Invalid)
                    {
                        interruption = state.FinishFailure(EventErrorCategory.ProtocolConflict);
                        current = null;
                        break;
                    }
                    interruption = state.Accept(current, out bool isTerminal);
                    if (interruption is not null) { current = null; break; }
                    if (isTerminal) { terminal = current; break; }
                }
            }
        }
        catch (Exception error) when (IsOperational(error))
        {
            failure = EventErrorCategory.ProviderUnavailable;
        }

        Task? deferred = null;
        if (enumerator is not null)
        {
            // Dispose can block before it returns a ValueTask. The separate work item also lets a
            // finite deadline cover both synchronous and asynchronous disposal implementations.
            Task disposal = Task.Run(async () => await enumerator.DisposeAsync().ConfigureAwait(false), CancellationToken.None);
            try { await disposal.WaitAsync(cleanupTimeout, CancellationToken.None).ConfigureAwait(false); }
            catch (TimeoutException) { deferred = disposal; failure = EventErrorCategory.ProviderTimeout; }
            catch (Exception error) when (IsOperational(error)) { failure = EventErrorCategory.ProviderUnavailable; }
        }

        AnswerStreamPumpResult result;
        if (state.IsStopped) result = state.StoppedResult();
        else if (interruption is not null) result = interruption;
        else if (failure is { } category) result = state.FinishFailure(category);
        else if (terminal is not null) result = state.FinishTerminal(terminal);
        else result = state.FinishFailure(EventErrorCategory.ProtocolConflict);
        return new WorkerResult(result, deferred);
    }

    // The provider's claimed IDs are untrusted. Only the bounded set of IDs in the
    // event is retained; the transcript is scanned without holding the run-state lock.
    // Membership establishes only that the ID is present in this frozen request snapshot.
    private CitationValidation ValidateCitations(ContextSnapshot snapshot, AnswerEvent? item, RunState state)
    {
        // Let the existing event validator handle foreign/null events without scanning.
        if (item is null || item.Header.Fence != snapshot.Fence) return CitationValidation.Valid;

        ImmutableArray<CitationId> citations;
        if (item is AnswerEvidenceUpdated evidence)
        {
            citations = evidence.CitationIds;
            if (!projection.CanRetainCitations(citations)) return CitationValidation.Invalid;
        }
        else if (item is AnswerCompleted completed)
        {
            if (!projection.CanRetainTerminal(completed)) return CitationValidation.Invalid;
            citations = completed.VerifiedCitationIds;
        }
        else return CitationValidation.Valid;

        if (citations.IsEmpty) return CitationValidation.Valid;
        var pending = new HashSet<string>(StringComparer.Ordinal);
        int maximumLength = 0;
        foreach (CitationId citation in citations)
        {
            string value = citation.Value;
            pending.Add(value);
            maximumLength = Math.Max(maximumLength, value.Length);
        }

        int index = 0;
        foreach (TranscriptContextEntry entry in snapshot.Transcript)
        {
            // Cancellation is observed per entry. The lightweight projection check is
            // periodic so a superseded request does not scan the rest of a long snapshot.
            if (state.CitationValidationInterrupted(checkFence: (index++ & 255) == 0))
                return CitationValidation.Interrupted;
            string value = entry.CitationId.Value;
            if (value.Length <= maximumLength && pending.Remove(value) && pending.Count == 0)
                break;
        }
        if (state.CitationValidationInterrupted(checkFence: true)) return CitationValidation.Interrupted;
        return pending.Count == 0 ? CitationValidation.Valid : CitationValidation.Invalid;
    }

    private static void CancelProvider(CancellationTokenSource source)
    {
        try { source.Cancel(); }
        catch (Exception error) when (IsOperational(error)) { }
    }

    private async Task ReleaseAfterAsync(Task<WorkerResult> worker, Task cancel, CancellationTokenSource source)
    {
        try
        {
            Task? deferred = null;
            try { deferred = (await worker.ConfigureAwait(false)).DeferredCleanup; }
            catch (Exception error) when (IsOperational(error)) { }
            if (deferred is not null)
                try { await deferred.ConfigureAwait(false); } catch (Exception error) when (IsOperational(error)) { }
            try { await cancel.ConfigureAwait(false); } catch (Exception error) when (IsOperational(error)) { }
        }
        finally { source.Dispose(); Interlocked.Exchange(ref busy, 0); }
    }

    private async Task ReleaseCompletedAfterAsync(Task? deferred, Task cancel, CancellationTokenSource source)
    {
        try
        {
            if (deferred is not null)
                try { await deferred.ConfigureAwait(false); } catch (Exception error) when (IsOperational(error)) { }
            try { await cancel.ConfigureAwait(false); } catch (Exception error) when (IsOperational(error)) { }
        }
        finally { source.Dispose(); Interlocked.Exchange(ref busy, 0); }
    }

    private static bool IsOperational(Exception error) => error is not (OutOfMemoryException or StackOverflowException or AccessViolationException);
    private enum CitationValidation { Valid, Invalid, Interrupted }
    private sealed record WorkerResult(AnswerStreamPumpResult Result, Task? DeferredCleanup);
    private sealed record CancellationSignal(RunState State, TaskCompletionSource Completion);

    private sealed class StandaloneProjectionPort : IAnswerProjectionPort
    {
        private readonly AnswerEventProjection projection;

        public StandaloneProjectionPort(AnswerEventProjection projection) =>
            this.projection = projection ?? throw new ArgumentNullException(nameof(projection));

        public AnswerProjectionSnapshot Snapshot => projection.Snapshot;
        public bool IsActiveFence(AnswerFence fence) => projection.IsActiveFence(fence);
        public bool CanRetainCitations(ImmutableArray<CitationId> citations) => projection.CanRetainCitations(citations);
        public bool CanRetainTerminal(AnswerCompleted completed) => projection.CanRetainTerminal(completed);
        public AnswerProjectionResult Apply(AnswerEvent answerEvent) => projection.Apply(answerEvent);
    }

    private sealed class RunState(IAnswerProjectionPort projection, AnswerFence fence, CancellationToken callerToken)
    {
        private readonly object sync = new();
        private bool stopped;
        // 0 is open, 1 is terminal decided, 2 is cancellation decided.
        private int decision;
        private AnswerStreamPumpResult? stoppedResult;
        private AnswerStreamPumpResult? terminalResult;

        public void SignalCancellation() => Interlocked.CompareExchange(ref decision, 2, 0);

        // Does not take RunState.sync, so cancellation never waits on citation scanning.
        public bool CitationValidationInterrupted(bool checkFence) =>
            callerToken.IsCancellationRequested || Volatile.Read(ref decision) == 2 ||
            (checkFence && !projection.IsActiveFence(fence));

        public bool IsStopped { get { lock (sync) return stopped; } }
        public AnswerStreamPumpResult StoppedResult() { lock (sync) return stoppedResult ?? new(AnswerStreamPumpOutcome.Cancelled); }

        public AnswerStreamPumpResult? BeforeProvider()
        {
            lock (sync)
            {
                if (stopped) return stoppedResult;
                if (callerToken.IsCancellationRequested || Volatile.Read(ref decision) == 2) return StopCore();
                AnswerProjectionSnapshot current = projection.Snapshot;
                if (current.Fence != fence) return new(AnswerStreamPumpOutcome.Stale);
                if (current.State is AnswerProjectionState.Completed or AnswerProjectionState.Cancelled or AnswerProjectionState.Failed)
                    return new(AnswerStreamPumpOutcome.Stale);
                return null;
            }
        }

        public AnswerStreamPumpResult? Accept(AnswerEvent? item, out bool terminal)
        {
            lock (sync)
            {
                terminal = false;
                if (stopped) return stoppedResult;
                if (callerToken.IsCancellationRequested || Volatile.Read(ref decision) == 2) return StopCore();
                if (projection.Snapshot.Fence != fence) return new(AnswerStreamPumpOutcome.Stale);
                if (item is null || item.Header.Fence != fence) return FinishFailureCore(EventErrorCategory.ProtocolConflict);
                terminal = item is AnswerCompleted or AnswerCancelled or AnswerFailed;
                if (item is AnswerCompleted completed && !projection.CanRetainTerminal(completed))
                    return FinishFailureCore(EventErrorCategory.ProtocolConflict);
                if (terminal) return null; // Publish only after the enumerator is disposed.
                AnswerProjectionResult applied = projection.Apply(item);
                AnswerStreamPumpResult? result = applied.Outcome switch
                {
                    AnswerProjectionOutcome.Applied => null,
                    AnswerProjectionOutcome.Stale => new(AnswerStreamPumpOutcome.Stale),
                    _ => new(AnswerStreamPumpOutcome.Failed, EventErrorCategory.ProtocolConflict)
                };
                if (result?.Outcome == AnswerStreamPumpOutcome.Failed)
                {
                    Interlocked.CompareExchange(ref decision, 1, 0);
                    terminalResult = result;
                }
                return result;
            }
        }

        public AnswerStreamPumpResult StopForCancellation() { lock (sync) return stopped ? stoppedResult! : StopCore(); }
        private AnswerStreamPumpResult StopCore()
        {
            stopped = true;
            int previous = Interlocked.CompareExchange(ref decision, 2, 0);
            stoppedResult = previous == 1 && terminalResult is not null ? terminalResult : PublishTerminal(null, null, true);
            return stoppedResult;
        }

        public AnswerStreamPumpResult FinishFailure(EventErrorCategory error)
        {
            lock (sync)
            {
                if (stopped) return stoppedResult!;
                return FinishFailureCore(error);
            }
        }

        public AnswerStreamPumpResult FinishTerminal(AnswerEvent terminal)
        {
            lock (sync)
            {
                if (stopped) return stoppedResult!;
                if (callerToken.IsCancellationRequested || Interlocked.CompareExchange(ref decision, 1, 0) == 2) return StopCore();
                terminalResult = PublishTerminal(terminal, null, false);
                return terminalResult;
            }
        }

        private AnswerStreamPumpResult FinishFailureCore(EventErrorCategory error)
        {
            if (callerToken.IsCancellationRequested || Interlocked.CompareExchange(ref decision, 1, 0) == 2) return StopCore();
            terminalResult = PublishTerminal(null, error, false);
            return terminalResult;
        }

        private AnswerStreamPumpResult PublishTerminal(AnswerEvent? terminal, EventErrorCategory? error, bool cancelled)
        {
            AnswerProjectionSnapshot current = projection.Snapshot;
            if (current.Fence != fence) return new(AnswerStreamPumpOutcome.Stale);
            bool reheaderTerminal = false;
            if (current.State == AnswerProjectionState.AwaitingStart)
            {
                // A provider may emit only a terminal at sequence zero. Preserve its semantic
                // payload while adding the projection's required Started event before it.
                if (terminal is not null && terminal.Header.Sequence.Value == 0) reheaderTerminal = true;
                else if (terminal is not null) { terminal = null; error = EventErrorCategory.ProtocolConflict; }
                AnswerProjectionResult started = projection.Apply(new AnswerStarted(Header(current.NextSequence)));
                if (started.Outcome == AnswerProjectionOutcome.Stale) return new(AnswerStreamPumpOutcome.Stale);
                if (started.Outcome != AnswerProjectionOutcome.Applied) return new(AnswerStreamPumpOutcome.Failed, EventErrorCategory.ProtocolConflict);
                current = started.Snapshot;
            }
            if (current.State != AnswerProjectionState.Streaming)
            {
                return terminalResult ?? new(AnswerStreamPumpOutcome.Stale);
            }
            if (reheaderTerminal) terminal = Reheader(terminal!, Header(current.NextSequence));
            AnswerEvent final = cancelled ? new AnswerCancelled(Header(current.NextSequence)) :
                error is { } category ? new AnswerFailed(Header(current.NextSequence), category) : terminal!;
            AnswerProjectionResult applied = projection.Apply(final);
            if (applied.Outcome == AnswerProjectionOutcome.Stale) return new(AnswerStreamPumpOutcome.Stale);
            if (applied.Outcome != AnswerProjectionOutcome.Applied) return new(AnswerStreamPumpOutcome.Failed, EventErrorCategory.ProtocolConflict);
            return applied.Snapshot.State switch
            {
                AnswerProjectionState.Completed => new(AnswerStreamPumpOutcome.Completed),
                AnswerProjectionState.Cancelled => new(AnswerStreamPumpOutcome.Cancelled),
                AnswerProjectionState.Failed => new(AnswerStreamPumpOutcome.Failed, applied.Snapshot.Error),
                _ => new(AnswerStreamPumpOutcome.Failed, EventErrorCategory.ProtocolConflict)
            };
        }

        private AnswerEventHeader Header(long sequence) => new(ContractVersion.Current, fence, new AnswerSequence(sequence));

        private static AnswerEvent Reheader(AnswerEvent terminal, AnswerEventHeader header) => terminal switch
        {
            AnswerCompleted completed => new AnswerCompleted(header, completed.Text, completed.VerifiedCitationIds,
                completed.ProviderId, completed.ModelId, completed.Usage, completed.FinishReason),
            AnswerCancelled => new AnswerCancelled(header),
            AnswerFailed failed => new AnswerFailed(header, failed.Error),
            _ => throw new InvalidOperationException("Unsupported terminal event.")
        };

    }
}
