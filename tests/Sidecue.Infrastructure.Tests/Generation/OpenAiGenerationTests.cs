using System.Net;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Sidecue.Application.Context;
using Sidecue.Core.Contracts;
using Sidecue.Infrastructure.Generation;
using Xunit;

namespace Sidecue.Infrastructure.Tests.Generation;

public sealed class OpenAiGenerationTests
{
    private const string SyntheticQuestion = "What should the team do next?";
    private const string SyntheticInstructions = "Answer briefly using the meeting evidence.";
    private const string SyntheticEvidence = "The synthetic milestone is ready.";

    private static readonly SessionId Session = new(Id(1));
    private static readonly TimelineEpochId Timeline = new(Id(2));
    private static readonly ProfileVersionId ProfileId = new(Id(3));
    private static readonly GenerationConfiguration Generation = new(
        new ProviderConfigurationReference("openai", "fixture-configuration"),
        "synthetic-model-2026-01-01", "fixture-capability");

    [Fact]
    public async Task FrozenSnapshotUsesTheSameInputForCountingAndStreaming()
    {
        var (snapshot, profile) = await CreateSnapshotAsync();
        var transport = new SyntheticTransport(
        [
            """{"type":"response.created","response":{"status":"in_progress"}}""",
            """{"type":"response.output_text.delta","delta":"Hello "}""",
            """{"type":"response.reasoning_summary_text.delta","delta":"synthetic-hidden-reasoning"}""",
            """{"type":"response.output_text.delta","delta":"team"}""",
            """{"type":"response.output_text.done","text":"Hello team"}""",
            """{"type":"response.completed","response":{"status":"completed","usage":{"input_tokens":42,"output_tokens":2}}}"""
        ]);
        var provider = CreateProvider(profile, transport);

        var events = await CollectAsync(provider.GenerateAsync(snapshot, CancellationToken.None));

        Assert.Single(events.OfType<AnswerStarted>());
        Assert.Collection(events.OfType<AnswerTextDelta>(),
            item => Assert.Equal("Hello ", item.Text),
            item => Assert.Equal("team", item.Text));
        var completed = Assert.Single(events.OfType<AnswerCompleted>());
        Assert.Equal("Hello team", completed.Text);
        Assert.Equal(42L, completed.Usage?.InputTokens);
        Assert.Equal(2L, completed.Usage?.OutputTokens);
        Assert.Empty(completed.VerifiedCitationIds);
        Assert.All(events, item => Assert.Equal(snapshot.Fence, item.Header.Fence));
        Assert.Equal(Enumerable.Range(0, events.Count).Select(value => (long)value),
            events.Select(item => item.Header.Sequence.Value));
        Assert.Equal(1, transport.CountCalls);
        Assert.Equal(1, transport.StreamCalls);
        Assert.True(transport.StreamDisposed);

        Assert.NotNull(transport.LastPayload);
        using var countBody = JsonDocument.Parse(Assert.IsType<byte[]>(transport.CountedBody));
        using var streamBody = JsonDocument.Parse(Assert.IsType<byte[]>(transport.SentBody));
        Assert.Equal(countBody.RootElement.GetProperty("input").GetRawText(),
            streamBody.RootElement.GetProperty("input").GetRawText());
        Assert.Equal(countBody.RootElement.GetProperty("instructions").GetString(),
            streamBody.RootElement.GetProperty("instructions").GetString());
        Assert.Equal(countBody.RootElement.GetProperty("model").GetString(),
            streamBody.RootElement.GetProperty("model").GetString());
        var serialized = Encoding.UTF8.GetString(Assert.IsType<byte[]>(transport.SentBody));
        Assert.Contains(SyntheticInstructions, serialized, StringComparison.Ordinal);
        Assert.Contains(SyntheticQuestion, serialized, StringComparison.Ordinal);
        Assert.Contains(SyntheticEvidence, serialized, StringComparison.Ordinal);
        Assert.Contains(snapshot.Transcript[0].CitationId.Value, serialized, StringComparison.Ordinal);
        Assert.Contains("gap", serialized, StringComparison.OrdinalIgnoreCase);
        Assert.False(streamBody.RootElement.GetProperty("store").GetBoolean());
        Assert.DoesNotContain(SyntheticQuestion, transport.LastPayload.ToString(), StringComparison.Ordinal);
        Assert.All(events, item =>
        {
            Assert.DoesNotContain(SyntheticQuestion, item.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain("synthetic-hidden-reasoning", item.ToString(), StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task MissingUsageRemainsUnknown()
    {
        var (snapshot, profile) = await CreateSnapshotAsync();
        var transport = new SyntheticTransport(
        [
            """{"type":"response.output_text.delta","delta":"Synthetic answer"}""",
            """{"type":"response.completed","response":{"status":"completed"}}"""
        ]);
        var provider = CreateProvider(profile, transport);

        var events = await CollectAsync(provider.GenerateAsync(snapshot, CancellationToken.None));

        var completed = Assert.Single(events.OfType<AnswerCompleted>());
        Assert.Equal("Synthetic answer", completed.Text);
        Assert.Null(completed.Usage);
        Assert.All(events, item => Assert.Equal(snapshot.Fence, item.Header.Fence));
        Assert.True(transport.StreamDisposed);
    }

    [Fact]
    public async Task OutputLimitIsReportedWithoutDuplicatingFinalText()
    {
        var (snapshot, profile) = await CreateSnapshotAsync();
        var transport = new SyntheticTransport(
        [
            """{"type":"response.output_text.delta","delta":"Partial"}""",
            """{"type":"response.output_text.done","text":"Partial"}""",
            """{"type":"response.incomplete","response":{"status":"incomplete","incomplete_details":{"reason":"max_output_tokens"}}}"""
        ]);
        var provider = CreateProvider(profile, transport);

        var events = await CollectAsync(provider.GenerateAsync(snapshot, CancellationToken.None));

        Assert.Equal("Partial", Assert.Single(events.OfType<AnswerCompleted>()).Text);
        Assert.Equal(AnswerFinishReason.OutputLimit, Assert.Single(events.OfType<AnswerCompleted>()).FinishReason);
        Assert.Single(events.OfType<AnswerTextDelta>());
    }

    [Fact]
    public async Task DoneFrameSuppliesTextWhenTheStreamHasNoDeltas()
    {
        var (snapshot, profile) = await CreateSnapshotAsync();
        var transport = new SyntheticTransport(
        [
            """{"type":"response.output_text.done","text":"Synthetic complete answer"}""",
            """{"type":"response.completed","response":{"status":"completed"}}"""
        ]);
        var provider = CreateProvider(profile, transport);

        var events = await CollectAsync(provider.GenerateAsync(snapshot, CancellationToken.None));

        Assert.Equal("Synthetic complete answer", Assert.Single(events.OfType<AnswerCompleted>()).Text);
        Assert.Empty(events.OfType<AnswerFailed>());
    }

    [Theory]
    [InlineData("""{"type":"response.completed","response":{"status":"failed"}}""")]
    [InlineData("""{"type":"response.completed","response":{}}""")]
    public async Task InvalidTerminalStatusFailsWithoutCompletion(string terminalFrame)
    {
        var (snapshot, profile) = await CreateSnapshotAsync();
        var transport = new SyntheticTransport(
        [
            """{"type":"response.output_text.delta","delta":"Synthetic partial"}""",
            terminalFrame
        ]);
        var provider = CreateProvider(profile, transport);

        var events = await CollectAsync(provider.GenerateAsync(snapshot, CancellationToken.None));

        Assert.Single(events.OfType<AnswerFailed>());
        Assert.Empty(events.OfType<AnswerCompleted>());
    }

    [Theory]
    [InlineData("not-json")]
    [InlineData("""{"type":"response.output_text.delta","delta":7}""")]
    [InlineData("""{"type":"response.failed","response":{"error":{"message":"synthetic-private-provider-payload"}}}""")]
    public async Task MalformedAndFailedFramesProduceSafeFailure(string failureFrame)
    {
        var (snapshot, profile) = await CreateSnapshotAsync();
        var transport = new SyntheticTransport(
        [
            """{"type":"response.output_text.delta","delta":"Synthetic partial"}""",
            failureFrame
        ]);
        var provider = CreateProvider(profile, transport);

        var events = await CollectAsync(provider.GenerateAsync(snapshot, CancellationToken.None));

        Assert.Single(events.OfType<AnswerFailed>());
        Assert.Empty(events.OfType<AnswerCompleted>());
        Assert.All(events, item =>
        {
            Assert.Equal(snapshot.Fence, item.Header.Fence);
            Assert.DoesNotContain("synthetic-private-provider-payload", item.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain(SyntheticQuestion, item.ToString(), StringComparison.Ordinal);
        });
        Assert.True(transport.StreamDisposed);
    }

    [Fact]
    public async Task MidstreamTransportFailureDoesNotExposeItsMessage()
    {
        var (snapshot, profile) = await CreateSnapshotAsync();
        var transport = new SyntheticTransport(
        [
            """{"type":"response.output_text.delta","delta":"Synthetic partial"}"""
        ])
        {
            StreamFailure = new InvalidOperationException("synthetic-private-provider-payload")
        };
        var provider = CreateProvider(profile, transport);

        var events = await CollectAsync(provider.GenerateAsync(snapshot, CancellationToken.None));

        Assert.Single(events.OfType<AnswerFailed>());
        Assert.Empty(events.OfType<AnswerCompleted>());
        Assert.All(events, item => Assert.DoesNotContain("synthetic-private-provider-payload", item.ToString(), StringComparison.Ordinal));
        Assert.True(transport.StreamDisposed);
    }

    [Fact]
    public async Task ExcessiveAccumulatedAnswerFailsWithoutCompletion()
    {
        var (snapshot, profile) = await CreateSnapshotAsync();
        string first = JsonSerializer.Serialize(new
        {
            type = "response.output_text.delta",
            delta = new string('A', 524_289)
        });
        string second = JsonSerializer.Serialize(new
        {
            type = "response.output_text.delta",
            delta = new string('B', 524_289)
        });
        var transport = new SyntheticTransport([first, second]);
        var provider = CreateProvider(profile, transport);

        var events = await CollectAsync(provider.GenerateAsync(snapshot, CancellationToken.None));

        Assert.Single(events.OfType<AnswerFailed>());
        Assert.Empty(events.OfType<AnswerCompleted>());
        Assert.True(transport.StreamDisposed);
    }

    [Fact]
    public async Task StreamDisposalFailureNeverLeaksTransportMessage()
    {
        var (snapshot, profile) = await CreateSnapshotAsync();
        var transport = new SyntheticTransport(
        [
            """{"type":"response.output_text.delta","delta":"Synthetic partial"}""",
            """{"type":"response.failed","response":{"status":"failed"}}"""
        ])
        {
            DisposalFailure = new InvalidOperationException("synthetic-private-disposal-payload")
        };
        var provider = CreateProvider(profile, transport);

        var error = await Record.ExceptionAsync(() => CollectAsync(provider.GenerateAsync(snapshot, CancellationToken.None)));

        if (error is not null)
            Assert.DoesNotContain("synthetic-private-disposal-payload", error.ToString(), StringComparison.Ordinal);
        Assert.True(transport.StreamDisposed);
    }

    [Fact]
    public async Task LateTransportEventsAfterCancellationAreRejectedAndDisposed()
    {
        var (snapshot, profile) = await CreateSnapshotAsync();
        using var cancellation = new CancellationTokenSource();
        var transport = new CancellationIgnoringTransport(cancellation);
        var provider = CreateProvider(profile, transport);

        var events = await CollectAsync(provider.GenerateAsync(snapshot, cancellation.Token));

        Assert.Single(events.OfType<AnswerCancelled>());
        Assert.Empty(events.OfType<AnswerTextDelta>());
        Assert.Empty(events.OfType<AnswerCompleted>());
        Assert.True(transport.StreamDisposed);
    }

    [Fact]
    public async Task OverBudgetRequestNeverStartsGeneration()
    {
        var (snapshot, profile) = await CreateSnapshotAsync();
        var transport = new SyntheticTransport([]) { InputTokenCount = snapshot.Request.Budget.InputTokens + 1 };
        var provider = CreateProvider(profile, transport);

        var events = await CollectAsync(provider.GenerateAsync(snapshot, CancellationToken.None));

        Assert.Equal(1, transport.CountCalls);
        Assert.Equal(0, transport.StreamCalls);
        Assert.Equal(EventErrorCategory.ContextLimitExceeded, Assert.Single(events.OfType<AnswerFailed>()).Error);
        Assert.Empty(events.OfType<AnswerCompleted>());
    }

    [Fact]
    public async Task CancellationDuringCountingTakesPrecedenceOverLateCountResult()
    {
        var (snapshot, profile) = await CreateSnapshotAsync();
        using var cancellation = new CancellationTokenSource();
        var transport = new SyntheticTransport([])
        {
            InputTokenCount = snapshot.Request.Budget.InputTokens + 1,
            CountCallback = cancellation.Cancel
        };
        var provider = CreateProvider(profile, transport);

        var events = await CollectAsync(provider.GenerateAsync(snapshot, cancellation.Token));

        Assert.Single(events.OfType<AnswerCancelled>());
        Assert.Empty(events.OfType<AnswerFailed>());
        Assert.Empty(events.OfType<AnswerCompleted>());
        Assert.Equal(0, transport.StreamCalls);
    }

    [Fact]
    public async Task NegativeTokenCountFailsAsProtocolConflictWithoutStreaming()
    {
        var (snapshot, profile) = await CreateSnapshotAsync();
        var transport = new SyntheticTransport([]) { InputTokenCount = -1 };
        var provider = CreateProvider(profile, transport);

        var events = await CollectAsync(provider.GenerateAsync(snapshot, CancellationToken.None));

        Assert.Equal(1, transport.CountCalls);
        Assert.Equal(0, transport.StreamCalls);
        Assert.Equal(EventErrorCategory.ProtocolConflict, Assert.Single(events.OfType<AnswerFailed>()).Error);
        Assert.Empty(events.OfType<AnswerCompleted>());
    }

    [Fact]
    public async Task UnsupportedOutputSchemaIsRejectedBeforeCountingOrStreaming()
    {
        var (snapshot, profile) = await CreateSnapshotAsync("{\"type\":\"object\"}");
        var transport = new SyntheticTransport([]);
        var provider = CreateProvider(profile, transport);

        var events = await CollectAsync(provider.GenerateAsync(snapshot, CancellationToken.None));

        Assert.Equal(0, transport.CountCalls);
        Assert.Equal(0, transport.StreamCalls);
        Assert.Equal(EventErrorCategory.UnsupportedCapability, Assert.Single(events.OfType<AnswerFailed>()).Error);
    }

    [Fact]
    public async Task UnsupportedImageIsRejectedBeforeCountingOrStreaming()
    {
        var (snapshot, profile) = await CreateSnapshotAsync();
        var transport = new SyntheticTransport([]);
        var provider = CreateProvider(profile, transport);
        using var image = new OpenAiImageInput(Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAusB9Y9ZQmcAAAAASUVORK5CYII="),
            "image/png");

        var events = await CollectAsync(provider.GenerateWithImageAsync(snapshot, image, CancellationToken.None));

        Assert.Equal(0, transport.CountCalls);
        Assert.Equal(0, transport.StreamCalls);
        Assert.Equal(EventErrorCategory.UnsupportedCapability, Assert.Single(events.OfType<AnswerFailed>()).Error);
        Assert.Empty(events.OfType<AnswerCompleted>());
    }

    [Theory]
    [InlineData("other-model-2026-01-01", "fixture-capability")]
    [InlineData("synthetic-model-2026-01-01", "different-capability")]
    public async Task MismatchedImageCapabilityNeverSendsARequest(string model, string capabilityVersion)
    {
        var (snapshot, profile) = await CreateSnapshotAsync();
        var transport = new SyntheticTransport([]);
        var declared = new GenerationConfiguration(
            new ProviderConfigurationReference("openai", "fixture-configuration"), model, capabilityVersion);
        var provider = new OpenAiGenerationAdapter(profile, new OpenAiModelCapability(declared, supportsImages: true), transport);
        using var image = CreateImage();

        var events = await CollectAsync(provider.GenerateWithImageAsync(snapshot, image, CancellationToken.None));

        Assert.Equal(0, transport.CountCalls);
        Assert.Equal(0, transport.StreamCalls);
        Assert.Equal(EventErrorCategory.UnsupportedCapability, Assert.Single(events.OfType<AnswerFailed>()).Error);
        Assert.Empty(events.OfType<AnswerCompleted>());
    }

    [Fact]
    public async Task DeclaredImageCapabilityIncludesTheSameImageInTheCountedAndSentInput()
    {
        var (snapshot, profile) = await CreateSnapshotAsync();
        var transport = new SyntheticTransport(
        [
            """{"type":"response.output_text.delta","delta":"Synthetic answer"}""",
            """{"type":"response.completed","response":{"status":"completed"}}"""
        ]);
        var provider = new OpenAiGenerationAdapter(profile, new OpenAiModelCapability(Generation, supportsImages: true), transport);
        using var image = CreateImage();

        var events = await CollectAsync(provider.GenerateWithImageAsync(snapshot, image, CancellationToken.None));

        Assert.Single(events.OfType<AnswerCompleted>());
        Assert.Equal(1, transport.CountCalls);
        Assert.Equal(1, transport.StreamCalls);
        Assert.NotNull(transport.LastPayload);
        using var countBody = JsonDocument.Parse(Assert.IsType<byte[]>(transport.CountedBody));
        using var streamBody = JsonDocument.Parse(Assert.IsType<byte[]>(transport.SentBody));
        Assert.Equal(countBody.RootElement.GetProperty("input").GetRawText(),
            streamBody.RootElement.GetProperty("input").GetRawText());
        Assert.Contains("input_image", Encoding.UTF8.GetString(Assert.IsType<byte[]>(transport.SentBody)), StringComparison.Ordinal);
        Assert.DoesNotContain("base64", image.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task HttpTransportParsesFragmentedServerSentEventsAndDisposesResponses()
    {
        var (snapshot, profile) = await CreateSnapshotAsync();
        var countStream = new FragmentedStream("""{"object":"response.input_tokens","input_tokens":42}""");
        var generationStream = new FragmentedStream(
            ": synthetic keepalive\n\nevent: response.output_text.delta\n" +
            "data: {\"type\":\"response.output_text.delta\",\n" +
            "data: \"delta\":\"Hello\"}\n\n" +
            "data: {\"type\":\"response.completed\",\"response\":{\"status\":\"completed\"}}\n\n" +
            "data: [DONE]\n\n");
        var handler = new SyntheticHttpHandler(countStream, generationStream);
        using var transport = new OpenAiHttpResponsesTransport(
            _ => ValueTask.FromResult<string?>("synthetic-test-credential"), handler);
        var provider = CreateProvider(profile, transport);

        var events = await CollectAsync(provider.GenerateAsync(snapshot, CancellationToken.None));

        Assert.Equal("Hello", Assert.Single(events.OfType<AnswerTextDelta>()).Text);
        Assert.Equal("Hello", Assert.Single(events.OfType<AnswerCompleted>()).Text);
        Assert.Null(Assert.Single(events.OfType<AnswerCompleted>()).Usage);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal("/v1/responses/input_tokens", handler.Requests[0].PathAndQuery);
        Assert.Equal("/v1/responses", handler.Requests[1].PathAndQuery);
        Assert.All(handler.Requests, uri =>
        {
            Assert.Equal("https", uri.Scheme);
            Assert.Equal("api.openai.com", uri.Host);
            Assert.DoesNotContain("synthetic-test-credential", uri.AbsoluteUri, StringComparison.Ordinal);
        });
        Assert.True(countStream.Disposed);
        Assert.True(generationStream.Disposed);
    }

    [Theory]
    [InlineData("\r")]
    [InlineData("\r\n")]
    public async Task HttpTransportHandlesFragmentedSseLineEndings(string lineEnding)
    {
        var (snapshot, profile) = await CreateSnapshotAsync();
        var countStream = new FragmentedStream("""{"input_tokens":42}""", maxChunk: 1);
        string streamText = string.Join(lineEnding,
        [
            ": synthetic keepalive", "", "event: response.output_text.delta",
            """data: {"type":"response.output_text.delta","delta":"Hello"}""", "",
            """data: {"type":"response.completed","response":{"status":"completed"}}""", "",
            "data: [DONE]", "", ""
        ]);
        var generationStream = new FragmentedStream(streamText, maxChunk: 1);
        var handler = new SyntheticHttpHandler(countStream, generationStream);
        using var transport = new OpenAiHttpResponsesTransport(
            _ => ValueTask.FromResult<string?>("synthetic-test-credential"), handler);
        var provider = CreateProvider(profile, transport);

        var events = await CollectAsync(provider.GenerateAsync(snapshot, CancellationToken.None));

        Assert.Equal("Hello", Assert.Single(events.OfType<AnswerTextDelta>()).Text);
        Assert.Equal("Hello", Assert.Single(events.OfType<AnswerCompleted>()).Text);
        Assert.Empty(events.OfType<AnswerFailed>());
        Assert.True(generationStream.Disposed);
    }

    [Fact]
    public async Task HttpTransportRejectsNegativeTokenCountAsProtocolConflict()
    {
        var (snapshot, profile) = await CreateSnapshotAsync();
        var countStream = new FragmentedStream("""{"input_tokens":-1}""");
        var handler = new SyntheticHttpHandler(countStream, new FragmentedStream(""));
        using var transport = new OpenAiHttpResponsesTransport(
            _ => ValueTask.FromResult<string?>("synthetic-test-credential"), handler);
        var provider = CreateProvider(profile, transport);

        var events = await CollectAsync(provider.GenerateAsync(snapshot, CancellationToken.None));

        Assert.Equal(EventErrorCategory.ProtocolConflict, Assert.Single(events.OfType<AnswerFailed>()).Error);
        Assert.Empty(events.OfType<AnswerCompleted>());
        Assert.Single(handler.Requests);
        Assert.True(countStream.Disposed);
    }

    [Fact]
    public async Task InvalidCredentialProducesSafeFailureBeforeSending()
    {
        var (snapshot, profile) = await CreateSnapshotAsync();
        var handler = new SyntheticHttpHandler(new FragmentedStream("{}"), new FragmentedStream(""));
        const string credential = "synthetic-private-key\r\nsynthetic-private-key";
        using var transport = new OpenAiHttpResponsesTransport(
            _ => ValueTask.FromResult<string?>(credential), handler);
        var provider = CreateProvider(profile, transport);

        var events = await CollectAsync(provider.GenerateAsync(snapshot, CancellationToken.None));

        Assert.Empty(handler.Requests);
        Assert.Single(events.OfType<AnswerFailed>());
        Assert.Empty(events.OfType<AnswerCompleted>());
        Assert.All(events, item =>
        {
            Assert.DoesNotContain("synthetic-private-key", item.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain(SyntheticQuestion, item.ToString(), StringComparison.Ordinal);
        });
        var payload = OpenAiRequestFormatter.Create(snapshot, profile, image: null);
        var error = await Assert.ThrowsAsync<OpenAiTransportException>(
            () => transport.CountInputTokensAsync(payload, CancellationToken.None));
        Assert.DoesNotContain("synthetic-private-key", error.ToString(), StringComparison.Ordinal);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task OversizedServerSentEventProducesSafeFailure()
    {
        var (snapshot, profile) = await CreateSnapshotAsync();
        var countStream = new FragmentedStream("""{"object":"response.input_tokens","input_tokens":42}""");
        var generationStream = new FragmentedStream("data: " + new string('X', 1_048_600), maxChunk: 4_096);
        var handler = new SyntheticHttpHandler(countStream, generationStream);
        using var transport = new OpenAiHttpResponsesTransport(
            _ => ValueTask.FromResult<string?>("synthetic-test-credential"), handler);
        var provider = CreateProvider(profile, transport);

        var events = await CollectAsync(provider.GenerateAsync(snapshot, CancellationToken.None));

        Assert.Single(events.OfType<AnswerFailed>());
        Assert.Empty(events.OfType<AnswerCompleted>());
        Assert.True(generationStream.Disposed);
    }

    private static async Task<List<AnswerEvent>> CollectAsync(IAsyncEnumerable<AnswerEvent> stream)
    {
        var events = new List<AnswerEvent>();
        await foreach (var item in stream) events.Add(item);
        return events;
    }

    private static OpenAiGenerationAdapter CreateProvider(AssistanceProfileVersion profile,
        IOpenAiResponsesTransport transport) =>
        new(profile, new OpenAiModelCapability(Generation, supportsImages: false), transport);

    private static async Task<(ContextSnapshot Snapshot, AssistanceProfileVersion Profile)> CreateSnapshotAsync(string? outputSchema = null)
    {
        var budget = new TokenBudget(10_000, 200);
        var model = new AssistanceModelSettings(Generation, budget, contextLimit: 10_200, outputLimit: 200);
        var settings = new AssistanceProfileSettings(SyntheticInstructions, "", "", outputSchema, model, model);
        var profile = new AssistanceProfileVersion(new AssistanceProfileId(Id(4)), ProfileId, 1,
            settings, DateTimeOffset.UnixEpoch);
        var source = new SourceIdentity(Session, new SourceId(Id(5)), new StreamEpoch(0));
        var interval = new TimelineInterval(Position(10), Position(20));
        var final = new FinalSegment(Header(source, 1), new SegmentId(Id(6)), new SegmentRevision(1),
            [interval], TimingCertainty.Exact, SyntheticEvidence);
        var gap = new TranscriptGap(Header(source, 2),
            new TimelineInterval(Position(21), Position(25)), GapReason.QueueOverflow, TimingCertainty.Unknown);
        var history = new SessionSnapshot(ContractVersion.Current, Session, new TranscriptCommitVersion(2),
        [
            new CommittedTranscriptEntry(new TranscriptCommitVersion(1), new TranscriptWrite(ContractVersion.Current, final)),
            new CommittedTranscriptEntry(new TranscriptCommitVersion(2), new TranscriptWrite(ContractVersion.Current, gap))
        ]);
        var request = new AssistRequest(ContractVersion.Current,
            new AnswerFence(Session, new ContextEpoch(2), new RequestId(Id(7))),
            AssistAction.AnswerQuestion, ProfileId, new TranscriptCommitVersion(2), Position(0),
            AssistOutputProfile.Concise, budget, "en", SyntheticQuestion);
        var assembler = new FrozenTranscriptContextAssembler(history, profile, new SyntheticCounter());
        return (await assembler.BuildAsync(request, CancellationToken.None), profile);
    }

    private static Guid Id(int value) => new(value, 0, 0, new byte[8]);

    private static OpenAiImageInput CreateImage() => new(Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAusB9Y9ZQmcAAAAASUVORK5CYII="),
        "image/png");

    private static TimelinePosition Position(long offset) => new(Timeline, new SessionOffset(offset));

    private static TranscriptEventHeader Header(SourceIdentity source, int id) =>
        new(ContractVersion.Current, source, new EventId(Id(100 + id)), new EventSequence(id));

    private sealed class SyntheticCounter : ITranscriptContextTokenCounter
    {
        public int CountInputTokens(AssistRequest request, AssistanceProfileVersion profile,
            GenerationConfiguration generation, IReadOnlyList<TranscriptContextEntry> transcript,
            PartialSegment? provisional, IReadOnlyList<ContextOmission> omissions, IReadOnlyList<ContextGapEvidence> gaps) => 1;
    }

    private sealed class SyntheticTransport(IReadOnlyList<string> frames) : IOpenAiResponsesTransport
    {
        public int InputTokenCount { get; init; } = 42;
        public Action? CountCallback { get; init; }
        public Exception? StreamFailure { get; init; }
        public Exception? DisposalFailure { get; init; }
        public int CountCalls { get; private set; }
        public int StreamCalls { get; private set; }
        public bool StreamDisposed { get; private set; }
        public OpenAiRequestPayload? LastPayload { get; private set; }
        public byte[]? CountedBody { get; private set; }
        public byte[]? SentBody { get; private set; }

        public Task<int> CountInputTokensAsync(OpenAiRequestPayload payload, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            LastPayload = payload;
            CountedBody = payload.CountBody.ToArray();
            CountCalls++;
            CountCallback?.Invoke();
            return Task.FromResult(InputTokenCount);
        }

        public async IAsyncEnumerable<string> StreamAsync(OpenAiRequestPayload payload,
            [EnumeratorCancellation] CancellationToken ct)
        {
            LastPayload = payload;
            SentBody = payload.StreamBody.ToArray();
            StreamCalls++;
            try
            {
                foreach (string frame in frames)
                {
                    ct.ThrowIfCancellationRequested();
                    await Task.Yield();
                    yield return frame;
                }
                if (StreamFailure is not null) throw StreamFailure;
            }
            finally
            {
                StreamDisposed = true;
#pragma warning disable CA2219 // Simulate a provider that throws while its stream is being disposed.
                if (DisposalFailure is not null) throw DisposalFailure;
#pragma warning restore CA2219
            }
        }
    }

    private sealed class CancellationIgnoringTransport(CancellationTokenSource cancellation) : IOpenAiResponsesTransport
    {
        public bool StreamDisposed { get; private set; }

        public Task<int> CountInputTokensAsync(OpenAiRequestPayload payload, CancellationToken ct) =>
            Task.FromResult(42);

        public async IAsyncEnumerable<string> StreamAsync(OpenAiRequestPayload payload,
            [EnumeratorCancellation] CancellationToken ct)
        {
            try
            {
                await Task.Yield();
                cancellation.Cancel();
                yield return """{"type":"response.output_text.delta","delta":"Late synthetic answer"}""";
                yield return """{"type":"response.completed","response":{"status":"completed"}}""";
            }
            finally
            {
                StreamDisposed = true;
            }
        }
    }

    private sealed class SyntheticHttpHandler(FragmentedStream countStream, FragmentedStream generationStream)
        : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            Assert.Equal("synthetic-test-credential", request.Headers.Authorization?.Parameter);
            Requests.Add(Assert.IsType<Uri>(request.RequestUri));
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(Requests.Count == 1 ? countStream : generationStream)
            };
            return Task.FromResult(response);
        }
    }

    private sealed class FragmentedStream(string value, int maxChunk = 3) : MemoryStream(Encoding.UTF8.GetBytes(value))
    {
        public bool Disposed { get; private set; }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            base.ReadAsync(buffer[..Math.Min(buffer.Length, maxChunk)], cancellationToken);

        protected override void Dispose(bool disposing)
        {
            if (disposing) Disposed = true;
            base.Dispose(disposing);
        }
    }
}
