using System.Runtime.CompilerServices;
using Sidecue.Core.Contracts;

namespace Sidecue.Infrastructure.Generation;

/// <summary>Bounds transport attempts, per-attempt time and retry delays.</summary>
public sealed record OpenAiRetryPolicy
{
    public OpenAiRetryPolicy(int maximumAttempts, TimeSpan attemptTimeout, TimeSpan baseDelay, TimeSpan maximumDelay)
    {
        if (maximumAttempts is < 1 or > 5) throw new ArgumentOutOfRangeException(nameof(maximumAttempts));
        if (attemptTimeout < TimeSpan.FromMilliseconds(10) || attemptTimeout > TimeSpan.FromMinutes(5))
            throw new ArgumentOutOfRangeException(nameof(attemptTimeout));
        if (baseDelay < TimeSpan.Zero || baseDelay > TimeSpan.FromSeconds(10))
            throw new ArgumentOutOfRangeException(nameof(baseDelay));
        if (maximumDelay < baseDelay || maximumDelay > TimeSpan.FromSeconds(30))
            throw new ArgumentOutOfRangeException(nameof(maximumDelay));
        MaximumAttempts = maximumAttempts;
        AttemptTimeout = attemptTimeout;
        BaseDelay = baseDelay;
        MaximumDelay = maximumDelay;
    }

    public int MaximumAttempts { get; }
    public TimeSpan AttemptTimeout { get; }
    public TimeSpan BaseDelay { get; }
    public TimeSpan MaximumDelay { get; }

    public static OpenAiRetryPolicy Default { get; } = new(3, TimeSpan.FromSeconds(30),
        TimeSpan.FromMilliseconds(250), TimeSpan.FromSeconds(2));
}

/// <summary>
/// Adds bounded retries and deadlines to one configured transport. No other provider is contacted.
/// Callers own the wrapped transport. A single outstanding operation is admitted at a time.
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable",
    Justification = "The semaphore uses no wait handle; pending uncooperative operations may still release it after return.")]
public sealed class RetryingOpenAiResponsesTransport : IOpenAiResponsesTransport
{
    private readonly IOpenAiResponsesTransport inner;
    private readonly OpenAiRetryPolicy policy;
    private readonly TimeProvider time;
    private readonly SemaphoreSlim admission = new(1, 1);

    public RetryingOpenAiResponsesTransport(IOpenAiResponsesTransport inner, OpenAiRetryPolicy policy,
        TimeProvider? timeProvider = null)
    {
        this.inner = inner ?? throw new ArgumentNullException(nameof(inner));
        this.policy = policy ?? throw new ArgumentNullException(nameof(policy));
        time = timeProvider ?? TimeProvider.System;
    }

    public async Task<int> CountInputTokensAsync(OpenAiRequestPayload payload, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(payload);
        await EnterAsync(ct).ConfigureAwait(false);
        bool release = true;
        try
        {
            for (int attempt = 1; ; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                var timeout = new CancellationTokenSource(policy.AttemptTimeout, time);
                var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
                Task<int>? pending = null;
                OpenAiTransportException? failure = null;
                try
                {
                    // Obtain a task before invoking dependencies that can block synchronously.
                    pending = Task.Run(() => inner.CountInputTokensAsync(payload, linked.Token), linked.Token);
                    int result = await pending.WaitAsync(linked.Token).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    if (timeout.IsCancellationRequested) throw new OperationCanceledException(linked.Token);
                    return result;
                }
                catch (Exception error) when (IsOperational(error))
                {
                    if (pending is not null && !pending.IsCompleted)
                    {
                        release = false;
                        _ = ReleaseAfterAsync(pending, linked, timeout);
                    }
                    else _ = pending?.Exception;
                    ct.ThrowIfCancellationRequested();
                    failure = Map(error, timeout.IsCancellationRequested);
                }
                finally
                {
                    if (release) { linked.Dispose(); timeout.Dispose(); }
                }
                if (!release || attempt >= policy.MaximumAttempts || !Retryable(failure!)) throw failure!;
                await DelayAsync(attempt, failure!, ct).ConfigureAwait(false);
            }
        }
        finally { if (release) admission.Release(); }
    }

    public async IAsyncEnumerable<string> StreamAsync(OpenAiRequestPayload payload,
        [EnumeratorCancellation] CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(payload);
        await EnterAsync(ct).ConfigureAwait(false);
        bool release = true;
        try
        {
            for (int attempt = 1; ; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                var timeout = new CancellationTokenSource(policy.AttemptTimeout, time);
                var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
                IAsyncEnumerator<string>? enumerator = null;
                bool emitted = false;
                bool cleanupFailed = false;
                OpenAiTransportException? failure = null;
                try
                {
                    Task<IAsyncEnumerator<string>> opening = Task.Run(() => OpenStream(payload, linked.Token), linked.Token);
                    try { enumerator = await opening.WaitAsync(linked.Token).ConfigureAwait(false); }
                    catch (Exception error) when (IsOperational(error))
                    {
                        if (!opening.IsCompleted)
                        {
                            release = false;
                            _ = ReleaseAfterAsync(DisposeAfterOpeningAsync(opening), linked, timeout);
                        }
                        // Cancellation can win the wait even when opening has already produced an enumerator.
                        else if (opening.IsCompletedSuccessfully) enumerator = await opening.ConfigureAwait(false);
                        else _ = opening.Exception;
                        ct.ThrowIfCancellationRequested();
                        failure = Map(error, timeout.IsCancellationRequested);
                    }
                    while (failure is null)
                    {
                        bool hasNext = false;
                        string? frame = null;
                        Task<(bool, string?)> pending =
                            Task.Run(() => ReadFrameAsync(enumerator!, linked.Token), linked.Token);
                        try
                        {
                            (hasNext, frame) = await pending.WaitAsync(linked.Token).ConfigureAwait(false);
                            ct.ThrowIfCancellationRequested();
                            if (timeout.IsCancellationRequested) throw new OperationCanceledException(linked.Token);
                        }
                        catch (Exception error) when (IsOperational(error))
                        {
                            if (!pending.IsCompleted)
                            {
                                release = false;
                                _ = ReleaseAfterAsync(DisposeAfterReadAsync(pending, enumerator!), linked, timeout);
                            }
                            else _ = pending.Exception;
                            ct.ThrowIfCancellationRequested();
                            failure = Map(error, timeout.IsCancellationRequested);
                        }
                        if (failure is not null || !hasNext) break;
                        emitted = true;
                        yield return frame!;
                    }
                }
                finally
                {
                    if (release)
                    {
                        OpenAiTransportException? disposalFailure = null;
                        if (enumerator is not null)
                        {
                            Task disposal = DisposeOnWorkerAsync(enumerator);
                            try
                            {
                                await disposal.WaitAsync(linked.Token).ConfigureAwait(false);
                                if (timeout.IsCancellationRequested)
                                {
                                    cleanupFailed = true;
                                    if (failure is null)
                                        disposalFailure = new OpenAiTransportException(EventErrorCategory.ProviderTimeout);
                                }
                            }
                            catch (Exception error) when (IsOperational(error))
                            {
                                cleanupFailed = true;
                                if (!disposal.IsCompleted)
                                {
                                    release = false;
                                    _ = ReleaseAfterAsync(disposal, linked, timeout);
                                }
                                else _ = disposal.Exception;
                                if (!ct.IsCancellationRequested && failure is null)
                                    disposalFailure = Map(error, timeout.IsCancellationRequested);
                            }
                        }
                        if (release) { linked.Dispose(); timeout.Dispose(); }
                        // A consumer may dispose immediately after a terminal frame, bypassing
                        // code after this finally block. Surface safe disposal errors here.
                        if (disposalFailure is not null && !ct.IsCancellationRequested)
                        {
#pragma warning disable CA2219
                            throw disposalFailure;
#pragma warning restore CA2219
                        }
                    }
                }
                ct.ThrowIfCancellationRequested();
                if (failure is null) yield break;
                if (!release || cleanupFailed || emitted || attempt >= policy.MaximumAttempts || !Retryable(failure)) throw failure;
                await DelayAsync(attempt, failure!, ct).ConfigureAwait(false);
            }
        }
        finally { if (release) admission.Release(); }
    }

    private async Task EnterAsync(CancellationToken ct)
    {
        using var timeout = new CancellationTokenSource(policy.AttemptTimeout, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        try { await admission.WaitAsync(linked.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new OpenAiTransportException(EventErrorCategory.ProviderTimeout);
        }
    }

    private async Task DelayAsync(int attempt, OpenAiTransportException failure, CancellationToken ct)
    {
        double capMs = Math.Min(policy.MaximumDelay.TotalMilliseconds,
            policy.BaseDelay.TotalMilliseconds * Math.Pow(2, attempt - 1));
        // Full-range bounded jitter reduces simultaneous retries while retaining a nonzero minimum.
        var duration = TimeSpan.FromMilliseconds(capMs * (0.5 + (Random.Shared.NextDouble() * 0.5)));
        if (failure.RetryAfter is { } hint && hint > duration) duration = hint;
        await Task.Delay(duration, time, ct).ConfigureAwait(false);
    }

    private IAsyncEnumerator<string> OpenStream(OpenAiRequestPayload payload, CancellationToken ct)
    {
        var stream = inner.StreamAsync(payload, ct);
        ct.ThrowIfCancellationRequested();
        return stream.GetAsyncEnumerator(ct);
    }

    private static async Task<(bool, string?)> ReadFrameAsync(IAsyncEnumerator<string> enumerator, CancellationToken ct)
    {
        if (!await enumerator.MoveNextAsync().ConfigureAwait(false)) return (false, null);
        ct.ThrowIfCancellationRequested();
        return (true, enumerator.Current);
    }

    private static Task DisposeOnWorkerAsync(IAsyncEnumerator<string> enumerator) =>
        Task.Run(() => enumerator.DisposeAsync().AsTask(), CancellationToken.None);

    private static async Task DisposeAfterOpeningAsync(Task<IAsyncEnumerator<string>> opening)
    {
        // Opening may return an enumerator after the caller has stopped waiting.
        var enumerator = await opening.ConfigureAwait(false);
        await DisposeOnWorkerAsync(enumerator).ConfigureAwait(false);
    }

    private static async Task DisposeAfterReadAsync(Task pending, IAsyncEnumerator<string> enumerator)
    {
        try { await pending.ConfigureAwait(false); }
        catch (Exception error) when (IsOperational(error)) { }
        await DisposeOnWorkerAsync(enumerator).ConfigureAwait(false);
    }

    private async Task ReleaseAfterAsync(Task pending, CancellationTokenSource linked, CancellationTokenSource timeout)
    {
        try { await pending.ConfigureAwait(false); }
        catch (Exception error) when (IsOperational(error)) { }
        finally { linked.Dispose(); timeout.Dispose(); admission.Release(); }
    }

    private static OpenAiTransportException Map(Exception error, bool timedOut) =>
        timedOut ? new OpenAiTransportException(EventErrorCategory.ProviderTimeout) :
        error is OpenAiTransportException provider ? new OpenAiTransportException(provider.Category, provider.IsRetryable, provider.RetryAfter) :
        new OpenAiTransportException(EventErrorCategory.ProviderUnavailable, isRetryable: false);

    private bool Retryable(OpenAiTransportException error) => error.IsRetryable &&
        (error.Category is EventErrorCategory.ProviderUnavailable or EventErrorCategory.ProviderRateLimit or EventErrorCategory.ProviderTimeout) &&
        (error.RetryAfter is null || error.RetryAfter <= policy.MaximumDelay);

    private static bool IsOperational(Exception error) =>
        error is not (OutOfMemoryException or StackOverflowException or AccessViolationException);
}
