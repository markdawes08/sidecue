using System.Runtime.CompilerServices;
using System.Text.Json;
using Sidecue.Application.Actions;
using Sidecue.Application.Context;
using Sidecue.Core.Contracts;
using Sidecue.Infrastructure.Generation;
using Xunit;

namespace Sidecue.Infrastructure.Tests.Generation;

public sealed class OpenAiFittedContextTests
{
    private const string Schema = """{"type":"object","properties":{"answer":{"type":"string"}},"required":["answer"],"additionalProperties":false}""";
    private static readonly SessionId Session = new(Id(1));
    private static readonly TimelineEpochId Timeline = new(Id(2));
    private static readonly ProfileVersionId ProfileId = new(Id(3));
    private static readonly GenerationConfiguration Generation = new(
        new ProviderConfigurationReference("openai", "synthetic-config"), "synthetic-model", "synthetic-capability");
    private static readonly OpenAiRetryPolicy Policy = new(1, TimeSpan.FromSeconds(2), TimeSpan.Zero, TimeSpan.Zero);

    [Fact]
    public async Task FittedCandidateMatchesGenerationCountAndStreamInput()
    {
        var profile = Profile();
        var original = Snapshot(Generation, 4);
        var oldSource = new SourceIdentity(Session, new SourceId(Id(6)), new StreamEpoch(0));
        var recentSource = new SourceIdentity(Session, new SourceId(Id(555)), new StreamEpoch(0));
        var gap = new ContextGapEvidence(new TranscriptCommitVersion(5), oldSource,
            new TimelineInterval(Position(20), Position(30)), GapReason.DeviceUnavailable, TimingCertainty.Estimated, false);
        var input = new ContextSnapshot(original.Request, original.Generation,
            [Entry(1), Entry(2), EntryForSource(3, recentSource), EntryForSource(4, recentSource)], null,
            [new ContextOmission(ContextOmissionReason.TranscriptGap, 2)], [gap]);
        var transport = new SyntheticTransport(CountByTranscript);
        var configured = Provider(profile, transport, supportsSchema: true);

        ContextFitResult fit = await new AsyncFrozenContextFitter(configured.ContextCounter)
            .FitAsync(input, profile, TestContext.Current.CancellationToken);

        Assert.Equal(ContextFitOutcome.Fitted, fit.Outcome);
        var fitted = Assert.IsType<ContextSnapshot>(fit.Snapshot);
        Assert.Equal(input.Fence, fitted.Fence);
        Assert.Equal(input.TranscriptVersion, fitted.TranscriptVersion);
        Assert.Equal(input.Request.ProfileVersionId, fitted.Request.ProfileVersionId);
        Assert.Equal(["t-3", "t-4"], fitted.Transcript.Select(item => item.CitationId.Value));
        Assert.Equal(2, Assert.Single(fitted.Omissions, item => item.Reason == ContextOmissionReason.TokenBudget).Count);
        Assert.Equal(4, input.Transcript.Length);
        Assert.Equal(gap, Assert.Single(fitted.Gaps));
        Assert.Equal(1, fitted.GapDetailsOmitted);

        var events = await CollectAsync(configured.Adapter.GenerateAsync(fitted, TestContext.Current.CancellationToken));
        Assert.Single(events.OfType<AnswerCompleted>());
        Assert.Empty(events.OfType<AnswerFailed>());
        Assert.All(events, item => Assert.Equal(input.Fence, item.Header.Fence));
        Assert.Equal(3, transport.CountCalls); // Two fitting counts, then generation's own count.
        Assert.Equal(1, transport.StreamCalls);
        byte[][] counts = transport.CountBodies;
        using (var firstCount = JsonDocument.Parse(counts[0]))
        using (var firstUser = UserPayload(firstCount.RootElement))
        {
            Assert.Equal("source-1", firstUser.RootElement.GetProperty("transcript")[0].GetProperty("source").GetString());
            Assert.Equal("source-2", firstUser.RootElement.GetProperty("transcript")[2].GetProperty("source").GetString());
            Assert.Equal("source-1", firstUser.RootElement.GetProperty("gap_details")[0].GetProperty("source").GetString());
        }
        Assert.Equal(counts[1], counts[2]);
        using var counted = JsonDocument.Parse(counts[1]);
        using var streamed = JsonDocument.Parse(Assert.IsType<byte[]>(transport.StreamBody));
        foreach (string key in new[] { "model", "instructions", "input", "text" })
            Assert.Equal(counted.RootElement.GetProperty(key).GetRawText(), streamed.RootElement.GetProperty(key).GetRawText());
        Assert.True(ActionInstructionCatalog.TryGet(input.Request.Action, input.Request.ActionTemplateVersion, out string? action));
        Assert.Contains(Assert.IsType<string>(action), counted.RootElement.GetProperty("instructions").GetString(), StringComparison.Ordinal);
        Assert.Equal("json_schema", counted.RootElement.GetProperty("text").GetProperty("format").GetProperty("type").GetString());
        Assert.False(streamed.RootElement.GetProperty("store").GetBoolean());
        using var user = UserPayload(counted.RootElement);
        Assert.Equal(["t-3", "t-4"], user.RootElement.GetProperty("transcript").EnumerateArray().Select(item => item.GetProperty("citation").GetString()));
        Assert.Contains(user.RootElement.GetProperty("omissions").EnumerateArray(), item =>
            item.GetProperty("reason").GetString() == "TokenBudget" && item.GetProperty("count").GetInt32() == 2);
        Assert.All(user.RootElement.GetProperty("transcript").EnumerateArray(), item =>
            Assert.Equal("source-1", item.GetProperty("source").GetString()));
        Assert.Equal("source-2", user.RootElement.GetProperty("gap_details")[0].GetProperty("source").GetString());
        Assert.Equal(1, user.RootElement.GetProperty("gap_details_omitted").GetInt64());
        Assert.DoesNotContain("Synthetic transcript", fit.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void GapDetailsUseScopedTimesAndRequestLocalSourcesInCountAndStream()
    {
        var original = Snapshot(Generation, 1);
        var request = new AssistRequest(ContractVersion.Current, original.Fence, original.Request.Action, ProfileId,
            new TranscriptCommitVersion(10), Position(10), AssistOutputProfile.Concise, new TokenBudget(40, 20), "en", "Synthetic question");
        var sourceA = new SourceIdentity(Session, new SourceId(Id(555)), new StreamEpoch(0));
        var sourceAReconnected = new SourceIdentity(Session, sourceA.SourceId, new StreamEpoch(1));
        var sourceB = new SourceIdentity(Session, new SourceId(Id(556)), new StreamEpoch(0));
        var gaps = new[]
        {
            new ContextGapEvidence(new TranscriptCommitVersion(2), sourceA, new TimelineInterval(Position(10), Position(15)), GapReason.QueueOverflow, TimingCertainty.Estimated, true),
            new ContextGapEvidence(new TranscriptCommitVersion(3), sourceAReconnected, new TimelineInterval(Position(15), Position(20)), GapReason.DeviceUnavailable, TimingCertainty.Unknown, false),
            new ContextGapEvidence(new TranscriptCommitVersion(4), sourceB, new TimelineInterval(Position(25), Position(30)), GapReason.CaptureFailure, TimingCertainty.Exact, false)
        };
        var omissions = new[] { new ContextOmission(ContextOmissionReason.TranscriptGap, 5) };
        var snapshot = new ContextSnapshot(request, original.Generation, original.Transcript, null, omissions, gaps);
        var payload = OpenAiRequestFormatter.Create(snapshot, Profile(), image: null);
        using var counted = JsonDocument.Parse(payload.CountBody);
        using var streamed = JsonDocument.Parse(payload.StreamBody);
        Assert.Equal(counted.RootElement.GetProperty("input").GetRawText(), streamed.RootElement.GetProperty("input").GetRawText());
        using var user = UserPayload(counted.RootElement);
        var details = user.RootElement.GetProperty("gap_details");
        Assert.Equal(3, details.GetArrayLength());
        Assert.Equal("source-2", details[0].GetProperty("source").GetString());
        Assert.Equal("source-2", details[1].GetProperty("source").GetString());
        Assert.Equal("source-3", details[2].GetProperty("source").GetString());
        Assert.Equal(0, details[0].GetProperty("start_offset_from_context_us").GetInt64());
        Assert.Equal(5, details[0].GetProperty("end_offset_from_context_us").GetInt64());
        Assert.Equal("QueueOverflow", details[0].GetProperty("reason").GetString());
        Assert.Equal("Estimated", details[0].GetProperty("certainty").GetString());
        Assert.True(details[0].GetProperty("start_clipped").GetBoolean());
        Assert.Equal(15, details[2].GetProperty("start_offset_from_context_us").GetInt64());
        Assert.Equal(2, user.RootElement.GetProperty("gap_details_omitted").GetInt64());
        Assert.Contains(user.RootElement.GetProperty("omissions").EnumerateArray(), item =>
            item.GetProperty("reason").GetString() == "TranscriptGap" && item.GetProperty("count").GetInt32() == 5);
        string serialized = System.Text.Encoding.UTF8.GetString(payload.CountBody.Span);
        Assert.DoesNotContain(sourceA.SourceId.Value.ToString(), serialized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(sourceB.SourceId.Value.ToString(), serialized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Session.Value.ToString(), serialized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Timeline.Value.ToString(), serialized, StringComparison.OrdinalIgnoreCase);

        var countOnly = new ContextSnapshot(request, original.Generation, original.Transcript, null, omissions);
        using var countRequest = JsonDocument.Parse(OpenAiRequestFormatter.Create(countOnly, Profile(), image: null).CountBody);
        using var countUser = UserPayload(countRequest.RootElement);
        Assert.False(countUser.RootElement.TryGetProperty("gap_details", out _));
        Assert.Equal(5, countUser.RootElement.GetProperty("gap_details_omitted").GetInt64());
    }

    [Fact]
    public void TranscriptProvisionalAndGapSourcesShareRequestLocalLabels()
    {
        var baseSnapshot = Snapshot(Generation, 0);
        var sourceA = new SourceIdentity(Session, new SourceId(Id(555)), new StreamEpoch(0));
        var sourceAReconnected = new SourceIdentity(Session, sourceA.SourceId, new StreamEpoch(2));
        var sourceB = new SourceIdentity(Session, new SourceId(Id(556)), new StreamEpoch(0));
        var gapOnlySource = new SourceIdentity(Session, new SourceId(Id(557)), new StreamEpoch(0));
        var eventA = new EventId(Id(700));
        var eventB = new EventId(Id(701));
        var headerA = new TranscriptEventHeader(ContractVersion.Current, sourceA, eventA, new EventSequence(1));
        var headerB = new TranscriptEventHeader(ContractVersion.Current, sourceB, eventB, new EventSequence(2));
        var speaker = new SpeakerKey(sourceA.SourceId, sourceA.StreamEpoch, "synthetic-private-speaker-id");
        var finalA = new FinalSegment(headerA, new SegmentId(Id(801)), new SegmentRevision(1),
            [new TimelineInterval(Position(1), Position(5))], TimingCertainty.Exact, "Synthetic final", speaker);
        var amendmentB = new FinalAmendment(headerB, new SegmentId(Id(802)), new SegmentRevision(2),
            new SegmentRevision(1), [new TimelineInterval(Position(5), Position(10))], TimingCertainty.Exact, "Synthetic amendment");
        var provisionalHeader = new TranscriptEventHeader(ContractVersion.Current, sourceAReconnected, new EventId(Id(702)), new EventSequence(3));
        var provisional = new PartialSegment(provisionalHeader, new SegmentId(Id(803)), new SegmentRevision(1),
            new TimelineInterval(Position(10), Position(15)), "Synthetic provisional");
        var transcript = new[]
        {
            new TranscriptContextEntry(new CitationId("t-1"), new TranscriptCommitVersion(1), finalA),
            new TranscriptContextEntry(new CitationId("t-2"), new TranscriptCommitVersion(2), amendmentB)
        };
        var gaps = new[]
        {
            new ContextGapEvidence(new TranscriptCommitVersion(3), sourceAReconnected,
                new TimelineInterval(Position(15), Position(20)), GapReason.DeviceUnavailable, TimingCertainty.Estimated, false),
            new ContextGapEvidence(new TranscriptCommitVersion(4), gapOnlySource,
                new TimelineInterval(Position(20), Position(25)), GapReason.QueueOverflow, TimingCertainty.Unknown, false)
        };
        var snapshot = new ContextSnapshot(baseSnapshot.Request, Generation, transcript, provisional,
            [new ContextOmission(ContextOmissionReason.TranscriptGap, 2)], gaps);
        var payload = OpenAiRequestFormatter.Create(snapshot, Profile(), image: null);
        using var counted = JsonDocument.Parse(payload.CountBody);
        using var streamed = JsonDocument.Parse(payload.StreamBody);
        Assert.Equal(counted.RootElement.GetProperty("input").GetRawText(), streamed.RootElement.GetProperty("input").GetRawText());
        using var user = UserPayload(counted.RootElement);
        var entries = user.RootElement.GetProperty("transcript");
        Assert.Equal("source-1", entries[0].GetProperty("source").GetString());
        Assert.Equal("source-2", entries[1].GetProperty("source").GetString());
        Assert.Equal("Synthetic provisional", user.RootElement.GetProperty("provisional").GetString());
        Assert.Equal("source-1", user.RootElement.GetProperty("provisional_source").GetString());
        Assert.Equal("source-1", user.RootElement.GetProperty("gap_details")[0].GetProperty("source").GetString());
        Assert.Equal("source-3", user.RootElement.GetProperty("gap_details")[1].GetProperty("source").GetString());
        string serialized = System.Text.Encoding.UTF8.GetString(payload.CountBody.Span);
        foreach (var id in new[] { sourceA.SourceId.Value, sourceB.SourceId.Value, gapOnlySource.SourceId.Value,
            Session.Value, Timeline.Value, eventA.Value, eventB.Value })
            Assert.DoesNotContain(id.ToString(), serialized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("synthetic-private-speaker-id", serialized, StringComparison.Ordinal);
        Assert.DoesNotContain("speaker", user.RootElement.GetProperty("transcript")[0].GetRawText(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SourceLabelOverheadCanExhaustTheInputBudget()
    {
        var snapshot = Snapshot(Generation, 1);
        var transport = new SyntheticTransport((_, payload, _) =>
        {
            using var document = JsonDocument.Parse(payload.CountBody);
            using var user = UserPayload(document.RootElement);
            return Task.FromResult(user.RootElement.GetProperty("transcript")[0].TryGetProperty("source", out _) ? 41 : 1);
        });
        var configured = Provider(Profile(), transport, supportsSchema: true);
        var result = await new AsyncFrozenContextFitter(configured.ContextCounter, maxAttempts: 1)
            .FitAsync(snapshot, Profile(), TestContext.Current.CancellationToken);
        Assert.Equal(ContextFitOutcome.Exhausted, result.Outcome);
        Assert.Null(result.Snapshot);
        Assert.Equal(1, transport.CountCalls);
        Assert.Equal(0, transport.StreamCalls);
    }

    [Fact]
    public async Task GapDetailsAloneCanExhaustBudgetWithoutBeingDropped()
    {
        var original = Snapshot(Generation, 0);
        var gap = new ContextGapEvidence(new TranscriptCommitVersion(1),
            new SourceIdentity(Session, new SourceId(Id(555)), new StreamEpoch(0)),
            new TimelineInterval(Position(20), Position(30)), GapReason.DeviceUnavailable, TimingCertainty.Estimated, false);
        var snapshot = new ContextSnapshot(original.Request, original.Generation, original.Transcript, null,
            [new ContextOmission(ContextOmissionReason.TranscriptGap, 1)], [gap]);
        var transport = new SyntheticTransport((_, payload, _) =>
        {
            using var document = JsonDocument.Parse(payload.CountBody);
            using var user = UserPayload(document.RootElement);
            return Task.FromResult(user.RootElement.TryGetProperty("gap_details", out _) ? 100 : 20);
        });
        var configured = Provider(Profile(), transport, supportsSchema: true);
        var result = await new AsyncFrozenContextFitter(configured.ContextCounter)
            .FitAsync(snapshot, Profile(), TestContext.Current.CancellationToken);
        Assert.Equal(ContextFitOutcome.Exhausted, result.Outcome);
        Assert.Null(result.Snapshot);
        Assert.Equal(1, transport.CountCalls);
        Assert.Equal(0, transport.StreamCalls);
    }

    [Fact]
    public async Task DisabledOrMismatchedConfigurationCannotUseTransport()
    {
        var transport = new SyntheticTransport((_, _, _) => Task.FromResult(1));
        var profile = Profile();
        Assert.Throws<OpenAiTransportException>(() => new OpenAiConfiguredProvider(profile,
            new OpenAiProviderConfiguration(false, new OpenAiModelCapability(Generation, false, true), Policy), transport));
        var otherProvider = GenerationFor("other-provider", "synthetic-model");
        Assert.Throws<OpenAiTransportException>(() => new OpenAiConfiguredProvider(profile,
            new OpenAiProviderConfiguration(true, new OpenAiModelCapability(otherProvider, false, true), Policy), transport));

        var configured = Provider(profile, transport, supportsSchema: true);
        var snapshot = Snapshot(Generation, 1);
        var altered = Profile(behavior: "Different synthetic behavior"); // Same ID and model, different actual instructions.
        await Assert.ThrowsAsync<ContextTokenCountException>(() =>
            configured.ContextCounter.CountInputTokensAsync(snapshot, altered, TestContext.Current.CancellationToken));
        var otherModel = GenerationFor("openai", "other-model");
        await Assert.ThrowsAsync<ContextTokenCountException>(() =>
            configured.ContextCounter.CountInputTokensAsync(Snapshot(otherModel, 1), profile, TestContext.Current.CancellationToken));
        var withoutSchemaCapability = Provider(profile, transport, supportsSchema: false);
        await Assert.ThrowsAsync<ContextTokenCountException>(() =>
            withoutSchemaCapability.ContextCounter.CountInputTokensAsync(snapshot, profile, TestContext.Current.CancellationToken));
        Assert.Equal(0, transport.CountCalls);
        Assert.Equal(0, transport.StreamCalls);
    }

    [Fact]
    public async Task UnsupportedTemplateOrMalformedSchemaFailsBeforeTransport()
    {
        var transport = new SyntheticTransport((_, _, _) => Task.FromResult(1));
        var profile = Profile();
        var configured = Provider(profile, transport, supportsSchema: true);
        await Assert.ThrowsAsync<ContextTokenCountException>(() =>
            configured.ContextCounter.CountInputTokensAsync(Snapshot(Generation, 0, templateVersion: 999), profile,
                TestContext.Current.CancellationToken));
        var invalidProfile = Profile(schema: "synthetic-invalid-schema");
        var invalidProvider = Provider(invalidProfile, transport, supportsSchema: true);
        await Assert.ThrowsAsync<ContextTokenCountException>(() =>
            invalidProvider.ContextCounter.CountInputTokensAsync(Snapshot(Generation, 0), invalidProfile,
                TestContext.Current.CancellationToken));
        Assert.Equal(0, transport.CountCalls);
        Assert.Equal(0, transport.StreamCalls);
    }

    [Fact]
    public async Task CounterFailuresStayContentFreeAndCancellationPropagates()
    {
        var profile = Profile();
        var snapshot = Snapshot(Generation, 0);
        var transport = new SyntheticTransport((_, _, _) =>
            Task.FromException<int>(new InvalidOperationException("synthetic-private-content")));
        var configured = Provider(profile, transport, supportsSchema: true);
        ContextFitResult result = await new AsyncFrozenContextFitter(configured.ContextCounter)
            .FitAsync(snapshot, profile, TestContext.Current.CancellationToken);
        Assert.Equal(ContextFitOutcome.CounterFailed, result.Outcome);
        Assert.Equal(EventErrorCategory.ProviderUnavailable, result.Error);
        Assert.Null(result.Snapshot);
        Assert.DoesNotContain("synthetic-private-content", result.ToString(), StringComparison.Ordinal);
        var error = await Assert.ThrowsAsync<ContextTokenCountException>(() =>
            configured.ContextCounter.CountInputTokensAsync(snapshot, profile, TestContext.Current.CancellationToken));
        Assert.Equal(EventErrorCategory.ProviderUnavailable, error.Category);
        Assert.Null(error.InnerException);
        Assert.DoesNotContain("synthetic-private-content", error.ToString(), StringComparison.Ordinal);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        int priorCalls = transport.CountCalls;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            configured.ContextCounter.CountInputTokensAsync(snapshot, profile, cancelled.Token));
        Assert.Equal(priorCalls, transport.CountCalls);
        Assert.Equal(0, transport.StreamCalls);
    }

    [Theory]
    [InlineData(EventErrorCategory.ProviderAuthentication)]
    [InlineData(EventErrorCategory.ProviderRateLimit)]
    [InlineData(EventErrorCategory.ProviderTimeout)]
    [InlineData(EventErrorCategory.ProviderUnavailable)]
    [InlineData(EventErrorCategory.ProtocolConflict)]
    [InlineData(EventErrorCategory.UnsupportedCapability)]
    [InlineData(EventErrorCategory.ContextLimitExceeded)]
    public async Task TypedTransportFailuresSurviveCountingAndFitting(EventErrorCategory category)
    {
        var profile = Profile();
        var snapshot = Snapshot(Generation, 1);
        var transport = new SyntheticTransport((_, _, _) =>
            Task.FromException<int>(new OpenAiTransportException(category)));
        var configured = Provider(profile, transport, supportsSchema: true);

        var directError = await Assert.ThrowsAsync<ContextTokenCountException>(() =>
            configured.ContextCounter.CountInputTokensAsync(snapshot, profile, TestContext.Current.CancellationToken));
        Assert.Equal(category, directError.Category);
        Assert.Null(directError.InnerException);
        Assert.DoesNotContain("Synthetic transcript", directError.ToString(), StringComparison.Ordinal);

        ContextFitResult result = await new AsyncFrozenContextFitter(configured.ContextCounter)
            .FitAsync(snapshot, profile, TestContext.Current.CancellationToken);
        Assert.Equal(ContextFitOutcome.CounterFailed, result.Outcome);
        Assert.Equal(category, result.Error);
        Assert.Null(result.Snapshot);
        Assert.DoesNotContain("Synthetic transcript", result.ToString(), StringComparison.Ordinal);
        Assert.Equal(2, transport.CountCalls);
        Assert.Equal(0, transport.StreamCalls);
    }

    [Fact]
    public async Task NegativeTransportCountIsProtocolConflict()
    {
        var profile = Profile();
        var transport = new SyntheticTransport((_, _, _) => Task.FromResult(-1));
        var configured = Provider(profile, transport, supportsSchema: true);
        ContextFitResult result = await new AsyncFrozenContextFitter(configured.ContextCounter)
            .FitAsync(Snapshot(Generation, 0), profile, TestContext.Current.CancellationToken);
        Assert.Equal(ContextFitOutcome.CounterFailed, result.Outcome);
        Assert.Equal(EventErrorCategory.ProtocolConflict, result.Error);
        Assert.Null(result.Snapshot);
    }

    [Fact]
    public async Task CounterAndGenerationShareOneTransportAdmissionThroughCancellation()
    {
        var profile = Profile();
        var snapshot = Snapshot(Generation, 0);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var transport = new SyntheticTransport((call, _, _) =>
        {
            if (call != 1) return Task.FromResult(1);
            entered.TrySetResult();
            return pending.Task; // Deliberately ignores cancellation.
        });
        var configured = Provider(profile, transport, supportsSchema: true);
        using var firstCancellation = new CancellationTokenSource();
        Task<int> first = configured.ContextCounter.CountInputTokensAsync(snapshot, profile, firstCancellation.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        try
        {
            using var generationCancellation = new CancellationTokenSource();
            await using var stream = configured.Adapter.GenerateAsync(snapshot, generationCancellation.Token)
                .GetAsyncEnumerator(TestContext.Current.CancellationToken);
            Assert.True(await stream.MoveNextAsync());
            Assert.IsType<AnswerStarted>(stream.Current);
            Task<bool> waiting = stream.MoveNextAsync().AsTask();
            generationCancellation.Cancel();
            Assert.True(await waiting.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            Assert.IsType<AnswerCancelled>(stream.Current);
            Assert.Equal(1, transport.CountCalls);
            Assert.Equal(0, transport.StreamCalls);

            firstCancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
            using var blocked = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                configured.ContextCounter.CountInputTokensAsync(snapshot, profile, blocked.Token));
            Assert.Equal(1, transport.CountCalls);
        }
        finally { pending.TrySetResult(1); }
        Assert.Equal(1, await configured.ContextCounter.CountInputTokensAsync(snapshot, profile, TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        Assert.Equal(2, transport.CountCalls);
    }

    private static int TranscriptCount(OpenAiRequestPayload payload)
    {
        using var request = JsonDocument.Parse(payload.CountBody);
        using var user = UserPayload(request.RootElement);
        return user.RootElement.GetProperty("transcript").GetArrayLength();
    }
    private static Task<int> CountByTranscript(int _, OpenAiRequestPayload payload, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var request = JsonDocument.Parse(payload.CountBody);
        using var user = UserPayload(request.RootElement);
        var transcript = user.RootElement.GetProperty("transcript");
        // Deterministic synthetic counter charges for every formatted source label.
        return Task.FromResult(TranscriptCount(payload) * 10 +
            transcript.EnumerateArray().Sum(item => item.GetProperty("source").GetString()!.Length + 1));
    }
    private static JsonDocument UserPayload(JsonElement root) => JsonDocument.Parse(
        Assert.IsType<string>(root.GetProperty("input")[0].GetProperty("content")[0].GetProperty("text").GetString()));
    private static OpenAiConfiguredProvider Provider(AssistanceProfileVersion profile, IOpenAiResponsesTransport transport, bool supportsSchema) =>
        new(profile, new OpenAiProviderConfiguration(true, new OpenAiModelCapability(Generation, false, supportsSchema), Policy), transport);
    private static GenerationConfiguration GenerationFor(string provider, string model) =>
        new(new ProviderConfigurationReference(provider, "synthetic-config"), model, "synthetic-capability");
    private static AssistanceProfileVersion Profile(string behavior = "Synthetic profile behavior", string? schema = Schema)
    {
        var budget = new TokenBudget(40, 20);
        var model = new AssistanceModelSettings(Generation, budget, 60, 20);
        return new AssistanceProfileVersion(new AssistanceProfileId(Id(4)), ProfileId, 1,
            new AssistanceProfileSettings(behavior, "", "", schema, model, model), DateTimeOffset.UnixEpoch);
    }
    private static ContextSnapshot Snapshot(GenerationConfiguration generation, int count, int templateVersion = 1)
    {
        var request = new AssistRequest(ContractVersion.Current,
            new AnswerFence(Session, new ContextEpoch(2), new RequestId(Id(5))), AssistAction.AnswerQuestion, ProfileId,
            new TranscriptCommitVersion(10), Position(0), AssistOutputProfile.Concise, new TokenBudget(40, 20), "en",
            "Synthetic question", templateVersion);
        return new ContextSnapshot(request, generation, Enumerable.Range(1, count).Select(Entry));
    }
    private static TranscriptContextEntry Entry(int value) =>
        EntryForSource(value, new SourceIdentity(Session, new SourceId(Id(6)), new StreamEpoch(0)));
    private static TranscriptContextEntry EntryForSource(int value, SourceIdentity source)
    {
        var header = new TranscriptEventHeader(ContractVersion.Current, source, new EventId(Id(100 + value)), new EventSequence(value));
        var interval = new TimelineInterval(Position(value * 10), Position(value * 10 + 5));
        var final = new FinalSegment(header, new SegmentId(Id(200 + value)), new SegmentRevision(1), [interval], TimingCertainty.Exact, "Synthetic transcript");
        return new TranscriptContextEntry(new CitationId($"t-{value}"), new TranscriptCommitVersion(value), final);
    }
    private static TimelinePosition Position(long value) => new(Timeline, new SessionOffset(value));
    private static Guid Id(int value) => new(value, 0, 0, new byte[8]);
    private static async Task<List<AnswerEvent>> CollectAsync(IAsyncEnumerable<AnswerEvent> stream)
    {
        var result = new List<AnswerEvent>();
        await foreach (AnswerEvent item in stream) result.Add(item);
        return result;
    }

    private sealed class SyntheticTransport(Func<int, OpenAiRequestPayload, CancellationToken, Task<int>> count) : IOpenAiResponsesTransport
    {
        private readonly object sync = new();
        private readonly List<byte[]> countBodies = [];
        private byte[]? streamBody;
        private int countCalls;
        private int streamCalls;
        public int CountCalls => Volatile.Read(ref countCalls);
        public int StreamCalls => Volatile.Read(ref streamCalls);
        public byte[][] CountBodies { get { lock (sync) return countBodies.ToArray(); } }
        public byte[]? StreamBody { get { lock (sync) return streamBody; } }
        public Task<int> CountInputTokensAsync(OpenAiRequestPayload payload, CancellationToken ct)
        {
            int call = Interlocked.Increment(ref countCalls);
            lock (sync) countBodies.Add(payload.CountBody.ToArray());
            return count(call, payload, ct);
        }
        public async IAsyncEnumerable<string> StreamAsync(OpenAiRequestPayload payload, [EnumeratorCancellation] CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Interlocked.Increment(ref streamCalls);
            lock (sync) streamBody = payload.StreamBody.ToArray();
            await Task.Yield();
            yield return """{"type":"response.completed","response":{"status":"completed"}}""";
        }
    }
}
