using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using Sidecue.Application.Assistance;
using Sidecue.Application.Context;
using Sidecue.Core.Contracts;
using Sidecue.Infrastructure.Generation;
using Xunit;

namespace Sidecue.Infrastructure.Tests.Generation;

public sealed partial class RetryingOpenAiResponsesTransportTests
{
    private const string CountEndpointPath = "/v1/responses/input_tokens";
    private const string StreamEndpointPath = "/v1/responses";
    private static readonly TimeSpan HandoffDeadline = TimeSpan.FromSeconds(5);
    private static readonly GenerationConfiguration HandoffGeneration = new(
        new ProviderConfigurationReference("openai", "synthetic-handoff-config"), "synthetic-model", "synthetic-capability");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FittingGenerationAndRetrySpendOneTransmissionAllowance(bool limitBytes)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var (approved, profile) = HandoffInput();
        var expectedFit = new ContextSnapshot(approved.Request, approved.Generation, approved.Transcript.Skip(2),
            omissions: [new ContextOmission(ContextOmissionReason.TokenBudget, 2)]);
        var fullPayload = OpenAiRequestFormatter.Create(approved, profile, image: null);
        var fittedPayload = OpenAiRequestFormatter.Create(expectedFit, profile, image: null);
        long expectedBytes = 2L * fullPayload.CountBody.Length + 2L * fittedPayload.CountBody.Length +
            fittedPayload.StreamBody.Length;
        var authority = new ProviderTransmissionAuthorization(approved, profile, limitBytes ? 6 : 5,
            limitBytes ? expectedBytes : expectedBytes + fittedPayload.CountBody.Length);
        var handler = new HandoffHandler((call, _) => Task.FromResult(call switch
        {
            1 => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
            2 => TokenCount(80),
            3 or 4 => TokenCount(20),
            _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "data: {\"type\":\"response.completed\",\"response\":{\"status\":\"completed\"}}\n\n")
            }
        }));
        using var http = new OpenAiHttpResponsesTransport(HandoffGeneration.Provider, HandoffCredential, handler);
        var configured = new OpenAiConfiguredProvider(profile, HandoffConfiguration(), http).ForRequest(authority);

        var fit = await new AsyncFrozenContextFitter(configured.ContextCounter).FitAsync(approved, profile, ct);
        Assert.Equal(ContextFitOutcome.Fitted, fit.Outcome);
        var fitted = Assert.IsType<ContextSnapshot>(fit.Snapshot);
        Assert.Equal<TranscriptContextEntry>(expectedFit.Transcript, fitted.Transcript);
        var answer = new List<AnswerEvent>();
        await foreach (var item in configured.Adapter.GenerateAsync(fitted, ct)) answer.Add(item);
        Assert.Single(answer.OfType<AnswerCompleted>());
        Assert.Empty(answer.OfType<AnswerFailed>());

        var observed = handler.Submissions;
        Assert.Equal<string>([CountEndpointPath, CountEndpointPath, CountEndpointPath, CountEndpointPath, StreamEndpointPath],
            observed.Select(item => item.Path));
        Assert.Equal<byte>(fullPayload.CountBody.ToArray(), observed[0].Body);
        Assert.Equal<byte>(observed[0].Body, observed[1].Body);
        Assert.Equal<byte>(fittedPayload.CountBody.ToArray(), observed[2].Body);
        Assert.Equal<byte>(observed[2].Body, observed[3].Body);
        Assert.Equal<byte>(fittedPayload.StreamBody.ToArray(), observed[4].Body);
        Assert.Equal((observed.Length, observed.Sum(item => (long)item.Body.Length)), authority.Usage);
        Assert.Equal((5, expectedBytes), authority.Usage);

        var exhausted = await Assert.ThrowsAsync<ContextTokenCountException>(() =>
            configured.ContextCounter.CountInputTokensAsync(fitted, profile, ct));
        Assert.Equal(EventErrorCategory.ContextLimitExceeded, exhausted.Category);
        Assert.Equal((5, expectedBytes), authority.Usage);
        Assert.Equal(5, handler.Submissions.Length);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task RevocationOrdersAgainstCredentialAndHttpHandoff(bool admitted, bool uncertain)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var (approved, profile) = HandoffInput();
        var authority = new ProviderTransmissionAuthorization(approved, profile, 5, 65_536);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new HandoffHandler(async (_, token) =>
        {
            if (admitted)
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(token).ConfigureAwait(false);
                if (uncertain) throw new HttpRequestException("Synthetic connection loss after submission.");
            }
            return TokenCount(20);
        });
        using var http = new OpenAiHttpResponsesTransport(HandoffGeneration.Provider, Credential, handler);
        var configured = new OpenAiConfiguredProvider(profile, HandoffConfiguration(), http).ForRequest(authority);

        Task<int> pending = configured.ContextCounter.CountInputTokensAsync(approved, profile, ct);
        try
        {
            await entered.Task.WaitAsync(HandoffDeadline, ct);
            Assert.Equal(admitted ? 1 : 0, authority.Usage.Attempts);
            Assert.Equal(admitted ? 1 : 0, handler.Submissions.Length);
            authority.Revoke();
        }
        finally { release.TrySetResult(); }

        if (admitted && !uncertain)
            Assert.Equal(20, await pending.WaitAsync(HandoffDeadline, ct));
        else
        {
            var rejected = await Assert.ThrowsAsync<ContextTokenCountException>(() => pending.WaitAsync(HandoffDeadline, ct));
            Assert.Equal(EventErrorCategory.PermissionDenied, rejected.Category);
        }
        var later = await Assert.ThrowsAsync<ContextTokenCountException>(() =>
            configured.ContextCounter.CountInputTokensAsync(approved, profile, ct));
        Assert.Equal(EventErrorCategory.PermissionDenied, later.Category);
        Assert.Equal(admitted ? 1 : 0, handler.Submissions.Length);
        Assert.Equal((handler.Submissions.Length, handler.Submissions.Sum(item => (long)item.Body.Length)), authority.Usage);

        async ValueTask<string?> Credential(CancellationToken token)
        {
            if (!admitted)
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(token).ConfigureAwait(false);
            }
            return await HandoffCredential(token).ConfigureAwait(false);
        }
    }

    [Fact]
    public async Task RevocationDuringRetryBackoffPreventsTheNextSubmission()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var (approved, profile) = HandoffInput();
        var authority = new ProviderTransmissionAuthorization(approved, profile, 5, 65_536);
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        TimeSpan backoff = TimeSpan.FromSeconds(3);
        var time = new ManualTimeProvider(due => { if (due == backoff) waiting.TrySetResult(); });
        var handler = new HandoffHandler((_, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            response.Headers.RetryAfter = new RetryConditionHeaderValue(backoff);
            return Task.FromResult(response);
        });
        using var http = new OpenAiHttpResponsesTransport(HandoffGeneration.Provider, HandoffCredential, handler);
        var configured = new OpenAiConfiguredProvider(profile, HandoffConfiguration(backoff), http, time).ForRequest(authority);

        Task<int> pending = configured.ContextCounter.CountInputTokensAsync(approved, profile, ct);
        try
        {
            await waiting.Task.WaitAsync(HandoffDeadline, ct);
            authority.Revoke();
        }
        finally { time.Advance(backoff); }

        var rejected = await Assert.ThrowsAsync<ContextTokenCountException>(() => pending.WaitAsync(HandoffDeadline, ct));
        Assert.Equal(EventErrorCategory.PermissionDenied, rejected.Category);
        Assert.Equal((1, (long)Assert.Single(handler.Submissions).Body.Length), authority.Usage);
    }

    [Fact]
    public async Task MissingAuthorityAndChangedEvidenceCannotReachCredentialsOrHttp()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var (approved, profile) = HandoffInput();
        var authority = new ProviderTransmissionAuthorization(approved, profile, 5, 65_536);
        var handler = new HandoffHandler((_, _) => Task.FromResult(TokenCount(20)));
        int credentialCalls = 0;
        using var http = new OpenAiHttpResponsesTransport(HandoffGeneration.Provider, token =>
        {
            Interlocked.Increment(ref credentialCalls);
            return HandoffCredential(token);
        }, handler);
        var scoped = new OpenAiConfiguredProvider(profile, HandoffConfiguration(), http).ForRequest(authority);

        var unbound = OpenAiRequestFormatter.Create(approved, profile, image: null);
        var missing = await Assert.ThrowsAsync<OpenAiTransportException>(() => http.CountInputTokensAsync(unbound, ct));
        Assert.Equal(EventErrorCategory.PermissionDenied, missing.Category);

        var entry = approved.Transcript[0];
        var original = Assert.IsType<FinalSegment>(entry.FinalEvent);
        var altered = new FinalSegment(original.Header, original.SegmentId, original.Revision, original.Intervals,
            original.Certainty, "Unapproved replacement content");
        var candidate = new ContextSnapshot(approved.Request, approved.Generation,
            approved.Transcript.SetItem(0, new TranscriptContextEntry(entry.CitationId, entry.CommitVersion, altered)));
        var rejected = await Assert.ThrowsAsync<ContextTokenCountException>(() =>
            scoped.ContextCounter.CountInputTokensAsync(candidate, profile, ct));
        Assert.Equal(EventErrorCategory.PermissionDenied, rejected.Category);
        Assert.Equal(0, Volatile.Read(ref credentialCalls));
        Assert.Empty(handler.Submissions);
        Assert.Equal((0, 0L), authority.Usage);
    }

    private static OpenAiProviderConfiguration HandoffConfiguration(TimeSpan maximumDelay = default) =>
        new(true, new OpenAiModelCapability(HandoffGeneration, false),
            new OpenAiRetryPolicy(2, TimeSpan.FromSeconds(10), TimeSpan.Zero, maximumDelay));

    private static ValueTask<string?> HandoffCredential(CancellationToken _) =>
        ValueTask.FromResult<string?>("synthetic-handoff-credential");

    private static HttpResponseMessage TokenCount(int count) =>
        new(HttpStatusCode.OK) { Content = new StringContent(FormattableString.Invariant($"{{\"input_tokens\":{count}}}")) };

    private static (ContextSnapshot Approved, AssistanceProfileVersion Profile) HandoffInput()
    {
        var session = new SessionId(Guid.NewGuid());
        var source = new SourceIdentity(session, new SourceId(Guid.NewGuid()), new StreamEpoch(0));
        var epoch = new TimelineEpochId(Guid.NewGuid());
        var version = new ProfileVersionId(Guid.NewGuid());
        var budget = new TokenBudget(40, 20);
        var model = new AssistanceModelSettings(HandoffGeneration, budget, 60, 20);
        var profile = new AssistanceProfileVersion(new AssistanceProfileId(Guid.NewGuid()), version, 1,
            new AssistanceProfileSettings("Synthetic behavior", "", "", null, model, model), DateTimeOffset.UnixEpoch);
        var request = new AssistRequest(ContractVersion.Current,
            new AnswerFence(session, new ContextEpoch(0), new RequestId(Guid.NewGuid())),
            AssistAction.Summarize, version, new TranscriptCommitVersion(4), Position(0), AssistOutputProfile.Concise, budget, "en");
        return (new ContextSnapshot(request, HandoffGeneration, Enumerable.Range(1, 4).Select(Entry)), profile);

        TimelinePosition Position(int offset) => new(epoch, new SessionOffset(offset));

        TranscriptContextEntry Entry(int number)
        {
            var header = new TranscriptEventHeader(ContractVersion.Current, source, new EventId(Guid.NewGuid()), new EventSequence(number));
            var interval = new TimelineInterval(Position(number * 10), Position(number * 10 + 5));
            var final = new FinalSegment(header, new SegmentId(Guid.NewGuid()), new SegmentRevision(1), [interval],
                TimingCertainty.Exact, $"Synthetic transcript {number}");
            return new TranscriptContextEntry(new CitationId($"t-{number}"), new TranscriptCommitVersion(number), final);
        }
    }

    private sealed class HandoffHandler(Func<int, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        private readonly ConcurrentQueue<HandoffSubmission> submissions = new();
        private int calls;

        public HandoffSubmission[] Submissions => submissions.ToArray();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = await Assert.IsAssignableFrom<HttpContent>(request.Content).ReadAsByteArrayAsync(cancellationToken)
                .ConfigureAwait(false);
            submissions.Enqueue(new HandoffSubmission(Assert.IsType<Uri>(request.RequestUri).AbsolutePath, body));
            return await respond(Interlocked.Increment(ref calls), cancellationToken).ConfigureAwait(false);
        }
    }

    private sealed record HandoffSubmission(string Path, byte[] Body);
}
