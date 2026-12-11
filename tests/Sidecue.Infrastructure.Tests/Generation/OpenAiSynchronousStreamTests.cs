using Sidecue.Core.Contracts;
using Sidecue.Infrastructure.Generation;
using Xunit;

namespace Sidecue.Infrastructure.Tests.Generation;

public sealed partial class RetryingOpenAiResponsesTransportTests
{
    private static readonly TimeSpan TestBound = TimeSpan.FromSeconds(5);

    public enum BlockingStreamStage { GetEnumerator, MoveNext, Current, Dispose }

    [Theory]
    [InlineData(BlockingStreamStage.GetEnumerator)]
    [InlineData(BlockingStreamStage.MoveNext)]
    [InlineData(BlockingStreamStage.Current)]
    [InlineData(BlockingStreamStage.Dispose)]
    public async Task CallerReturnsWhileSynchronousStreamStageStillOwnsAdmission(BlockingStreamStage stage)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var clock = new ManualTimeProvider();
        var inner = new SynchronousStreamTransport(stage);
        var wrapper = new RetryingOpenAiResponsesTransport(inner, ImmediatePolicy, clock);
        var delivered = new List<string>();

        // Keep the test itself responsive even if the wrapper regresses to invoking
        // the dependency inline. The gate is released in finally on every path.
        Task attempt = Task.Run(async () =>
        {
            await using var frames = wrapper.StreamAsync(Payload, caller.Token).GetAsyncEnumerator(caller.Token);
            if (await frames.MoveNextAsync()) delivered.Add(frames.Current);
        }, ct);

        try
        {
            await inner.Entered.Task.WaitAsync(TestBound, ct);
            if (stage == BlockingStreamStage.MoveNext)
            {
                await caller.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => attempt.WaitAsync(TestBound, ct));
            }
            else
            {
                clock.Advance(ImmediatePolicy.AttemptTimeout);
                var timedOut = await Assert.ThrowsAsync<OpenAiTransportException>(() => attempt.WaitAsync(TestBound, ct));
                Assert.Equal(EventErrorCategory.ProviderTimeout, timedOut.Category);
            }

            if (stage == BlockingStreamStage.Dispose)
                Assert.Equal("synthetic-frame", Assert.Single(delivered));
            else
                Assert.Empty(delivered);
            Assert.False(inner.Disposed.Task.IsCompleted);

            Task<int> competingCount = wrapper.CountInputTokensAsync(Payload, ct);
            clock.Advance(ImmediatePolicy.AttemptTimeout);
            var busy = await Assert.ThrowsAsync<OpenAiTransportException>(() => competingCount.WaitAsync(TestBound, ct));
            Assert.Equal(EventErrorCategory.ProviderTimeout, busy.Category);
            Assert.Equal(1, inner.StreamCalls);
            Assert.Equal(0, inner.CountCalls);
        }
        finally
        {
            inner.Release.TrySetResult();
        }

        await inner.Disposed.Task.WaitAsync(TestBound, ct);
        Assert.Equal(9, await wrapper.CountInputTokensAsync(Payload, ct).WaitAsync(TestBound, ct));
        Assert.Equal(1, inner.CountCalls);
        Assert.Equal(1, inner.DisposeCalls);
        Assert.Equal(stage == BlockingStreamStage.GetEnumerator ? 0 : 1, inner.MoveCalls);
    }

    private sealed class SynchronousStreamTransport(BlockingStreamStage stage) :
        IOpenAiResponsesTransport, IAsyncEnumerable<string>, IAsyncEnumerator<string>
    {
        private int streams;
        private int counts;
        private int moves;
        private int disposals;

        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Disposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int StreamCalls => Volatile.Read(ref streams);
        public int CountCalls => Volatile.Read(ref counts);
        public int MoveCalls => Volatile.Read(ref moves);
        public int DisposeCalls => Volatile.Read(ref disposals);

        public string Current
        {
            get
            {
                Gate(BlockingStreamStage.Current);
                return "synthetic-frame";
            }
        }

        public Task<int> CountInputTokensAsync(OpenAiRequestPayload payload, CancellationToken ct)
        {
            Interlocked.Increment(ref counts);
            return Task.FromResult(9);
        }

        public IAsyncEnumerable<string> StreamAsync(OpenAiRequestPayload payload, CancellationToken ct)
        {
            Interlocked.Increment(ref streams);
            return this;
        }

        public IAsyncEnumerator<string> GetAsyncEnumerator(CancellationToken cancellationToken = default)
        {
            Gate(BlockingStreamStage.GetEnumerator);
            return this;
        }

        public ValueTask<bool> MoveNextAsync()
        {
            Interlocked.Increment(ref moves);
            Gate(BlockingStreamStage.MoveNext);
            return ValueTask.FromResult(true);
        }

        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref disposals);
            Gate(BlockingStreamStage.Dispose);
            Disposed.TrySetResult();
            return ValueTask.CompletedTask;
        }

        private void Gate(BlockingStreamStage operation)
        {
            if (stage != operation) return;
            Entered.TrySetResult();
            if (!Release.Task.Wait(TimeSpan.FromSeconds(15)))
                throw new TimeoutException("Synthetic stream latch was not released.");
        }
    }
}
