using System.Net;
using Sidecue.Core.Contracts;
using Sidecue.Infrastructure.Generation;
using Xunit;

namespace Sidecue.Infrastructure.Tests.Generation;

public sealed class OpenAiSynchronousCredentialTests
{
    private static readonly OpenAiRequestPayload Payload = new("{}"u8.ToArray(), "{}"u8.ToArray());
    private static readonly TimeSpan TestDeadline = TimeSpan.FromSeconds(5);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SynchronousCredentialKeepsAdmissionUntilItSettlesWithoutSending(bool cancelCaller)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var credentialEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCredential = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int credentialCalls = 0;
        var handler = new CountingHandler();
        using var http = new OpenAiHttpResponsesTransport(ResolveCredential, handler);
        var policy = new OpenAiRetryPolicy(3, TimeSpan.FromSeconds(1), TimeSpan.Zero, TimeSpan.Zero);
        var wrapper = new RetryingOpenAiResponsesTransport(http, policy);

        // Keep the fixture releasable if a regression blocks before returning a task.
        Task<int> first = Task.Run(() => wrapper.CountInputTokensAsync(Payload, caller.Token), ct);
        try
        {
            await credentialEntered.Task.WaitAsync(TestDeadline, ct);
            if (cancelCaller)
            {
                await caller.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.WaitAsync(TestDeadline, ct));
            }
            else
            {
                var error = await Assert.ThrowsAsync<OpenAiTransportException>(() => first.WaitAsync(TestDeadline, ct));
                Assert.Equal(EventErrorCategory.ProviderTimeout, error.Category);
            }

            var busy = await Assert.ThrowsAsync<OpenAiTransportException>(() =>
                wrapper.CountInputTokensAsync(Payload, ct).WaitAsync(TestDeadline, ct));
            Assert.Equal(EventErrorCategory.ProviderTimeout, busy.Category);
            Assert.Equal(1, Volatile.Read(ref credentialCalls));
            Assert.Equal(0, handler.SendCount);
        }
        finally
        {
            releaseCredential.TrySetResult();
        }

        int count = await wrapper.CountInputTokensAsync(Payload, ct).WaitAsync(TestDeadline, ct);
        Assert.Equal(17, count);
        Assert.Equal(2, Volatile.Read(ref credentialCalls));
        Assert.Equal(1, handler.SendCount);

        ValueTask<string?> ResolveCredential(CancellationToken _)
        {
            if (Interlocked.Increment(ref credentialCalls) == 1)
            {
                credentialEntered.TrySetResult();
                releaseCredential.Task.GetAwaiter().GetResult();
            }
            return ValueTask.FromResult<string?>("synthetic-test-only");
        }
    }

    private sealed class CountingHandler : HttpMessageHandler
    {
        private int sendCount;
        public int SendCount => Volatile.Read(ref sendCount);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref sendCount);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"input_tokens\":17}")
            });
        }
    }
}
