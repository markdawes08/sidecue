using System.Runtime.CompilerServices;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using Sidecue.Application.Actions;
using Sidecue.Application.Context;
using Sidecue.Core.Contracts;
using Sidecue.Infrastructure.Generation;
using Xunit;

namespace Sidecue.Infrastructure.Tests.Generation;

public sealed class OpenAiActionInstructionTests
{
    private const string ProfileBehavior = "Synthetic profile behavior.";
    private const string Question = "synthetic-untrusted-question";
    private const string Partial = "synthetic-untrusted-provisional";
    private const string Schema = """{"type":"object","properties":{"answer":{"type":"string"}},"required":["answer"],"additionalProperties":false}""";

    [Theory]
    [InlineData(AssistAction.AnswerQuestion)]
    [InlineData(AssistAction.SuggestWhatToSay)]
    [InlineData(AssistAction.FollowUpQuestions)]
    [InlineData(AssistAction.Summarize)]
    [InlineData(AssistAction.NextSteps)]
    public async Task CountAndGenerationUseSameVersionedActionInstruction(AssistAction action)
    {
        var (snapshot, profile, generation) = CreateInput(action);
        var transport = new RecordingTransport();
        var provider = new OpenAiGenerationAdapter(profile, new OpenAiModelCapability(generation, false), transport);

        var events = await CollectAsync(provider.GenerateAsync(snapshot, CancellationToken.None));

        Assert.Single(events.OfType<AnswerCompleted>());
        Assert.Equal(1, transport.CountCalls);
        Assert.Equal(1, transport.StreamCalls);
        using var count = JsonDocument.Parse(Assert.IsType<byte[]>(transport.CountBody));
        using var stream = JsonDocument.Parse(Assert.IsType<byte[]>(transport.StreamBody));
        var countRoot = count.RootElement;
        var streamRoot = stream.RootElement;
        Assert.Equal(countRoot.GetProperty("model").GetString(), streamRoot.GetProperty("model").GetString());
        Assert.Equal(countRoot.GetProperty("instructions").GetString(), streamRoot.GetProperty("instructions").GetString());
        Assert.Equal(countRoot.GetProperty("input").GetRawText(), streamRoot.GetProperty("input").GetRawText());
        Assert.True(ActionInstructionCatalog.TryGet(action, snapshot.Request.ActionTemplateVersion, out var expected));
        string instructions = Assert.IsType<string>(countRoot.GetProperty("instructions").GetString());
        Assert.Contains(ProfileBehavior, instructions, StringComparison.Ordinal);
        Assert.Contains(Assert.IsType<string>(expected), instructions, StringComparison.Ordinal);
        Assert.DoesNotContain(Question, instructions, StringComparison.Ordinal);
        Assert.DoesNotContain(Partial, instructions, StringComparison.Ordinal);
        Assert.False(streamRoot.GetProperty("store").GetBoolean());
        Assert.All(events, item => Assert.Equal(snapshot.Fence, item.Header.Fence));
        Assert.DoesNotContain(Question, transport.Payload!.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnknownTemplateVersionFailsBeforeTransport()
    {
        var (snapshot, profile, generation) = CreateInput(AssistAction.AnswerQuestion, version: 42);
        var transport = new RecordingTransport();
        var provider = new OpenAiGenerationAdapter(profile, new OpenAiModelCapability(generation, false), transport);

        var events = await CollectAsync(provider.GenerateAsync(snapshot, CancellationToken.None));

        Assert.Equal(EventErrorCategory.UnsupportedCapability, Assert.Single(events.OfType<AnswerFailed>()).Error);
        Assert.Empty(events.OfType<AnswerCompleted>());
        Assert.Equal(0, transport.CountCalls);
        Assert.Equal(0, transport.StreamCalls);
        Assert.All(events, item => Assert.DoesNotContain(Question, item.ToString(), StringComparison.Ordinal));
    }

    [Fact]
    public async Task UnknownTemplateVersionNeverResolvesCredentialOrSendsHttp()
    {
        var (snapshot, profile, generation) = CreateInput(AssistAction.AnswerQuestion, version: 42);
        int credentialCalls = 0;
        var handler = new RecordingHandler();
        using var transport = new OpenAiHttpResponsesTransport(_ =>
        {
            credentialCalls++;
            return ValueTask.FromResult<string?>("synthetic-credential");
        }, handler);
        var provider = new OpenAiGenerationAdapter(profile, new OpenAiModelCapability(generation, false), transport);

        var events = await CollectAsync(provider.GenerateAsync(snapshot, CancellationToken.None));

        Assert.Equal(EventErrorCategory.UnsupportedCapability, Assert.Single(events.OfType<AnswerFailed>()).Error);
        Assert.Equal(0, credentialCalls);
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task ProvisionalTextAndImageStayInUserInputWithSchemaAndRequestParity()
    {
        var (snapshot, profile, generation) = CreateInput(AssistAction.AnswerQuestion, provisional: true, schema: Schema);
        var transport = new RecordingTransport();
        var provider = new OpenAiGenerationAdapter(profile, new OpenAiModelCapability(generation, true, true), transport);
        using var image = new OpenAiImageInput(new byte[] { 1, 2, 3 }, "image/png");

        var events = await CollectAsync(provider.GenerateWithImageAsync(snapshot, image, CancellationToken.None));

        Assert.Single(events.OfType<AnswerCompleted>());
        using var count = JsonDocument.Parse(Assert.IsType<byte[]>(transport.CountBody));
        using var stream = JsonDocument.Parse(Assert.IsType<byte[]>(transport.StreamBody));
        var countRoot = count.RootElement;
        var streamRoot = stream.RootElement;
        Assert.Equal(countRoot.GetProperty("instructions").GetString(), streamRoot.GetProperty("instructions").GetString());
        Assert.Equal(countRoot.GetProperty("input").GetRawText(), streamRoot.GetProperty("input").GetRawText());
        Assert.Equal(countRoot.GetProperty("text").GetRawText(), streamRoot.GetProperty("text").GetRawText());
        string instructions = Assert.IsType<string>(countRoot.GetProperty("instructions").GetString());
        Assert.DoesNotContain(Question, instructions, StringComparison.Ordinal);
        Assert.DoesNotContain(Partial, instructions, StringComparison.Ordinal);
        JsonElement content = countRoot.GetProperty("input")[0].GetProperty("content");
        Assert.Equal("user", countRoot.GetProperty("input")[0].GetProperty("role").GetString());
        using var userPayload = JsonDocument.Parse(Assert.IsType<string>(content[0].GetProperty("text").GetString()));
        Assert.Equal(Question, userPayload.RootElement.GetProperty("question").GetString());
        Assert.Equal(Partial, userPayload.RootElement.GetProperty("provisional").GetString());
        Assert.Empty(userPayload.RootElement.GetProperty("transcript").EnumerateArray());
        Assert.Equal("input_image", content[1].GetProperty("type").GetString());
        Assert.Equal("json_schema", countRoot.GetProperty("text").GetProperty("format").GetProperty("type").GetString());
        Assert.DoesNotContain(Partial, transport.Payload!.ToString(), StringComparison.Ordinal);
    }

    private static (ContextSnapshot Snapshot, AssistanceProfileVersion Profile, GenerationConfiguration Generation) CreateInput(
        AssistAction action, int version = 1, bool provisional = false, string? schema = null)
    {
        var generation = new GenerationConfiguration(new ProviderConfigurationReference("openai", "synthetic-config"),
            "synthetic-model", "synthetic-capability");
        var budget = new TokenBudget(10_000, 200);
        var model = new AssistanceModelSettings(generation, budget, 10_200, 200);
        var profileId = new ProfileVersionId(Guid.NewGuid());
        var profile = new AssistanceProfileVersion(new AssistanceProfileId(Guid.NewGuid()), profileId, 1,
            new AssistanceProfileSettings(ProfileBehavior, "", "", schema, model, model), DateTimeOffset.UnixEpoch);
        var session = new SessionId(Guid.NewGuid());
        var timeline = new TimelineEpochId(Guid.NewGuid());
        var request = new AssistRequest(ContractVersion.Current,
            new AnswerFence(session, new ContextEpoch(1), new RequestId(Guid.NewGuid())), action, profileId,
            new TranscriptCommitVersion(0), new TimelinePosition(timeline, new SessionOffset(0)),
            AssistOutputProfile.Concise, budget, "en", action == AssistAction.AnswerQuestion ? Question : null,
            actionTemplateVersion: version);
        PartialSegment? partial = null;
        if (provisional)
        {
            var source = new SourceIdentity(session, new SourceId(Guid.NewGuid()), new StreamEpoch(0));
            var header = new TranscriptEventHeader(ContractVersion.Current, source, new EventId(Guid.NewGuid()), new EventSequence(0));
            var interval = new TimelineInterval(new TimelinePosition(timeline, new SessionOffset(10)),
                new TimelinePosition(timeline, new SessionOffset(20)));
            partial = new PartialSegment(header, new SegmentId(Guid.NewGuid()), new SegmentRevision(0), interval, Partial);
        }
        return (new ContextSnapshot(request, generation, [], partial), profile, generation);
    }

    private static async Task<List<AnswerEvent>> CollectAsync(IAsyncEnumerable<AnswerEvent> stream)
    {
        var result = new List<AnswerEvent>();
        await foreach (var item in stream) result.Add(item);
        return result;
    }

    private sealed class RecordingTransport : IOpenAiResponsesTransport
    {
        public int CountCalls { get; private set; }
        public int StreamCalls { get; private set; }
        public byte[]? CountBody { get; private set; }
        public byte[]? StreamBody { get; private set; }
        public OpenAiRequestPayload? Payload { get; private set; }

        public Task<int> CountInputTokensAsync(OpenAiRequestPayload payload, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            CountCalls++;
            Payload = payload;
            CountBody = payload.CountBody.ToArray();
            return Task.FromResult(5);
        }

        public async IAsyncEnumerable<string> StreamAsync(OpenAiRequestPayload payload,
            [EnumeratorCancellation] CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            StreamCalls++;
            StreamBody = payload.StreamBody.ToArray();
            await Task.Yield();
            yield return """{"type":"response.completed","response":{"status":"completed"}}""";
        }
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
    }
}
