using System.Runtime.CompilerServices;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using Sidecue.Application.Context;
using Sidecue.Core.Contracts;
using Sidecue.Infrastructure.Generation;
using Xunit;

namespace Sidecue.Infrastructure.Tests.Generation;

public sealed class OpenAiProviderConfigurationTests
{
    private static readonly GenerationConfiguration Generation = new(
        new ProviderConfigurationReference("openai", "synthetic-config-v1"),
        "synthetic-model-v1", "synthetic-capability-v1");

    [Fact]
    public void DisabledProviderIsRejectedBeforeAnyTransportUse()
    {
        var transport = new CountingTransport();
        var config = Config(Generation, enabled: false);

        var error = Assert.Throws<OpenAiTransportException>(() =>
            new OpenAiConfiguredProvider(Profile(Generation), config, transport));

        Assert.Equal(EventErrorCategory.UnsupportedCapability, error.Category);
        Assert.Equal(0, transport.CountCalls);
        Assert.Equal(0, transport.StreamCalls);
    }

    [Fact]
    public void AnotherProviderIsRejectedWithoutFallback()
    {
        var foreign = NewGeneration("other-provider", "synthetic-config-v1", "synthetic-model-v1", "synthetic-capability-v1");
        var transport = new CountingTransport();
        var config = Config(foreign);

        var error = Assert.Throws<OpenAiTransportException>(() =>
            new OpenAiConfiguredProvider(Profile(foreign), config, transport));

        Assert.Equal(EventErrorCategory.UnsupportedCapability, error.Category);
        Assert.Equal(0, transport.CountCalls);
        Assert.Equal(0, transport.StreamCalls);
    }

    [Theory]
    [InlineData("openai", "synthetic-config-v1", "other-model", "synthetic-capability-v1")]
    [InlineData("openai", "other-config", "synthetic-model-v1", "synthetic-capability-v1")]
    [InlineData("openai", "synthetic-config-v1", "synthetic-model-v1", "other-capability")]
    [InlineData("other-provider", "synthetic-config-v1", "synthetic-model-v1", "synthetic-capability-v1")]
    public async Task MismatchedFrozenProviderConfigurationFailsWithoutSending(
        string provider, string configuration, string model, string capability)
    {
        var requested = NewGeneration(provider, configuration, model, capability);
        var transport = new CountingTransport();
        var configured = new OpenAiConfiguredProvider(Profile(requested), Config(Generation), transport);
        var snapshot = Snapshot(requested);

        var events = await CollectAsync(configured.Adapter.GenerateAsync(snapshot, CancellationToken.None));

        Assert.Equal(EventErrorCategory.UnsupportedCapability, Assert.Single(events.OfType<AnswerFailed>()).Error);
        Assert.Empty(events.OfType<AnswerCompleted>());
        Assert.All(events, item => Assert.Equal(snapshot.Fence, item.Header.Fence));
        Assert.Equal(0, transport.CountCalls);
        Assert.Equal(0, transport.StreamCalls);
    }

    [Fact]
    public async Task EnabledMatchingConfigurationUsesTheConfiguredTransport()
    {
        var transport = new CountingTransport();
        var configured = new OpenAiConfiguredProvider(Profile(Generation), Config(Generation), transport);
        var snapshot = Snapshot(Generation);

        var events = await CollectAsync(configured.Adapter.GenerateAsync(snapshot, CancellationToken.None));

        var answer = Assert.Single(events.OfType<AnswerCompleted>());
        Assert.Equal("openai", answer.ProviderId);
        Assert.Equal(Generation.ModelId, answer.ModelId);
        Assert.All(events, item => Assert.Equal(snapshot.Fence, item.Header.Fence));
        Assert.Equal(1, transport.CountCalls);
        Assert.Equal(1, transport.StreamCalls);
    }

    [Theory]
    [InlineData(400, EventErrorCategory.ProtocolConflict)]
    [InlineData(401, EventErrorCategory.ProviderAuthentication)]
    [InlineData(403, EventErrorCategory.ProviderAuthentication)]
    [InlineData(408, EventErrorCategory.ProviderTimeout)]
    [InlineData(429, EventErrorCategory.ProviderRateLimit)]
    [InlineData(500, EventErrorCategory.ProviderUnavailable)]
    [InlineData(503, EventErrorCategory.ProviderUnavailable)]
    [InlineData(501, EventErrorCategory.ProtocolConflict)]
    public async Task HttpFailureStatusIsTypedWithoutExposingProviderBody(int status, EventErrorCategory expected)
    {
        var handler = new StatusHandler((HttpStatusCode)status);
        using var transport = new OpenAiHttpResponsesTransport(
            _ => ValueTask.FromResult<string?>("synthetic-credential"), handler);
        var payload = new OpenAiRequestPayload("{}"u8.ToArray(), "{}"u8.ToArray());

        var error = await Assert.ThrowsAsync<OpenAiTransportException>(() =>
            transport.CountInputTokensAsync(payload, CancellationToken.None));

        Assert.Equal(expected, error.Category);
        Assert.DoesNotContain("synthetic-private-body", error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("synthetic-credential", error.ToString(), StringComparison.Ordinal);
        Assert.Equal(1, handler.Calls);
    }

    [Theory]
    [InlineData("""{"error":{"type":"rate_limit_error","code":"rate_limit_exceeded","message":"synthetic-private-body"}}""", true)]
    [InlineData("""{"error":{"type":"invalid_request_error","code":"rate_limit_exceeded","message":"synthetic-private-body"}}""", false)]
    [InlineData("""{"error":{"type":"insufficient_quota","code":"insufficient_quota","message":"synthetic-private-body"}}""", false)]
    [InlineData("""{"error":{"type":"rate_limit_error","code":"unknown","message":"synthetic-private-body"}}""", false)]
    [InlineData("synthetic-private-body", false)]
    public async Task OnlyKnownTemporaryRateLimitResponsesAreRetryable(string body, bool retryable)
    {
        var handler = new StatusHandler(HttpStatusCode.TooManyRequests, body, TimeSpan.FromSeconds(12));
        using var transport = new OpenAiHttpResponsesTransport(
            _ => ValueTask.FromResult<string?>("synthetic-credential"), handler);
        var payload = new OpenAiRequestPayload("{}"u8.ToArray(), "{}"u8.ToArray());

        var error = await Assert.ThrowsAsync<OpenAiTransportException>(() =>
            transport.CountInputTokensAsync(payload, CancellationToken.None));

        Assert.Equal(EventErrorCategory.ProviderRateLimit, error.Category);
        Assert.Equal(retryable, error.IsRetryable);
        if (retryable) Assert.Equal(TimeSpan.FromSeconds(12), error.RetryAfter);
        Assert.DoesNotContain("synthetic-private-body", error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("synthetic-credential", error.ToString(), StringComparison.Ordinal);
        Assert.Equal(1, handler.Calls);
    }

    private static OpenAiProviderConfiguration Config(GenerationConfiguration generation, bool enabled = true) =>
        new(enabled, new OpenAiModelCapability(generation, supportsImages: false), OpenAiRetryPolicy.Default);

    private static GenerationConfiguration NewGeneration(string provider, string configuration, string model, string capability) =>
        new(new ProviderConfigurationReference(provider, configuration), model, capability);

    private static AssistanceProfileVersion Profile(GenerationConfiguration generation)
    {
        var budget = new TokenBudget(1000, 100);
        var model = new AssistanceModelSettings(generation, budget, contextLimit: 1100, outputLimit: 100);
        var settings = new AssistanceProfileSettings("Use the synthetic input.", "", "", null, model, model);
        return new AssistanceProfileVersion(new AssistanceProfileId(Id(1)), new ProfileVersionId(Id(2)), 1,
            settings, DateTimeOffset.UnixEpoch);
    }

    private static ContextSnapshot Snapshot(GenerationConfiguration generation)
    {
        var request = new AssistRequest(ContractVersion.Current,
            new AnswerFence(new SessionId(Id(3)), new ContextEpoch(2), new RequestId(Id(4))),
            AssistAction.AnswerQuestion, new ProfileVersionId(Id(2)), new TranscriptCommitVersion(0),
            new TimelinePosition(new TimelineEpochId(Id(5)), new SessionOffset(0)),
            AssistOutputProfile.Concise, new TokenBudget(1000, 100), "en", "Synthetic question?");
        return new ContextSnapshot(request, generation, []);
    }

    private static Guid Id(int value) => new(value, 0, 0, new byte[8]);

    private static async Task<List<AnswerEvent>> CollectAsync(IAsyncEnumerable<AnswerEvent> stream)
    {
        var events = new List<AnswerEvent>();
        await foreach (var item in stream) events.Add(item);
        return events;
    }

    private sealed class StatusHandler(HttpStatusCode status, string body = "synthetic-private-body", TimeSpan? retryAfter = null) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            var response = new HttpResponseMessage(status)
            {
                Content = new StringContent(body)
            };
            if (retryAfter.HasValue) response.Headers.RetryAfter = new RetryConditionHeaderValue(retryAfter.Value);
            return Task.FromResult(response);
        }
    }

    private sealed class CountingTransport : IOpenAiResponsesTransport
    {
        public int CountCalls { get; private set; }
        public int StreamCalls { get; private set; }

        public Task<int> CountInputTokensAsync(OpenAiRequestPayload payload, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            CountCalls++;
            return Task.FromResult(5);
        }

        public async IAsyncEnumerable<string> StreamAsync(OpenAiRequestPayload payload,
            [EnumeratorCancellation] CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            StreamCalls++;
            await Task.Yield();
            yield return """{"type":"response.output_text.delta","delta":"Synthetic answer"}""";
            yield return """{"type":"response.completed","response":{"status":"completed"}}""";
        }
    }
}
