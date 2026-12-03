using System.Runtime.CompilerServices;
using System.Text.Json;
using Sidecue.Application.Context;
using Sidecue.Core.Contracts;
using Sidecue.Infrastructure.Generation;
using Xunit;

namespace Sidecue.Infrastructure.Tests.Generation;

public sealed class OpenAiStructuredOutputTests
{
    private const string Schema = """
        {"type":"object","properties":{
          "answer":{"type":"string","description":"Synthetic answer"},
          "priority":{"type":["string","null"],"enum":["high","low",null]},
          "items":{"type":"array","items":{"type":"object","properties":{
            "count":{"type":"integer"}},"required":["count"],"additionalProperties":false}}
        },"required":["answer","priority","items"],"additionalProperties":false}
        """;

    [Fact]
    public async Task SupportedSchemaIsIdenticalInCountAndStreamRequests()
    {
        var (snapshot, profile, generation) = CreateInput(Schema);
        var transport = new RecordingTransport();
        var provider = new OpenAiGenerationAdapter(profile, new OpenAiModelCapability(generation, false, true), transport);

        List<AnswerEvent> events = await Collect(provider.GenerateAsync(snapshot, CancellationToken.None));

        Assert.Single(events.OfType<AnswerCompleted>());
        Assert.Equal(1, transport.CountCalls);
        Assert.Equal(1, transport.StreamCalls);
        using var count = JsonDocument.Parse(transport.Counted!);
        using var stream = JsonDocument.Parse(transport.Streamed!);
        JsonElement countFormat = count.RootElement.GetProperty("text").GetProperty("format");
        JsonElement streamFormat = stream.RootElement.GetProperty("text").GetProperty("format");
        Assert.Equal(countFormat.GetRawText(), streamFormat.GetRawText());
        Assert.Equal("json_schema", countFormat.GetProperty("type").GetString());
        Assert.Equal("sidecue_response", countFormat.GetProperty("name").GetString());
        Assert.True(countFormat.GetProperty("strict").GetBoolean());
        Assert.Equal("object", countFormat.GetProperty("schema").GetProperty("type").GetString());
        Assert.All(events, item => Assert.Equal(snapshot.Fence, item.Header.Fence));
    }

    [Fact]
    public async Task SchemaMustBeEnabledForTheExactPinnedCapability()
    {
        var (snapshot, profile, generation) = CreateInput(Schema);
        var transport = new RecordingTransport();
        var provider = new OpenAiGenerationAdapter(profile, new OpenAiModelCapability(generation, false), transport);

        List<AnswerEvent> events = await Collect(provider.GenerateAsync(snapshot, CancellationToken.None));

        Assert.Equal(EventErrorCategory.UnsupportedCapability, Assert.Single(events.OfType<AnswerFailed>()).Error);
        Assert.Equal(0, transport.CountCalls);
        Assert.Equal(0, transport.StreamCalls);
    }

    [Theory]
    [InlineData("not-json")]
    [InlineData("[]")]
    [InlineData("{\"type\":\"object\",\"properties\":{\"a\":{\"type\":\"string\"}},\"required\":[],\"additionalProperties\":false}")]
    [InlineData("{\"type\":\"object\",\"properties\":{\"a\":{\"type\":\"string\"}},\"required\":[\"a\"],\"additionalProperties\":true}")]
    [InlineData("{\"type\":\"object\",\"type\":\"object\",\"properties\":{\"a\":{\"type\":\"string\"}},\"required\":[\"a\"],\"additionalProperties\":false}")]
    [InlineData("{\"type\":\"object\",\"properties\":{\"a\":{\"type\":\"array\"}},\"required\":[\"a\"],\"additionalProperties\":false}")]
    [InlineData("{\"type\":\"object\",\"properties\":{\"a\":{\"type\":\"string\",\"pattern\":\"secret\"}},\"required\":[\"a\"],\"additionalProperties\":false}")]
    [InlineData("{\"type\":\"object\",\"properties\":{\"a\":{\"type\":\"string\",\"enum\":[\"same\",\"same\"]}},\"required\":[\"a\"],\"additionalProperties\":false}")]
    public async Task InvalidOrUnsupportedSchemaFailsBeforeTransportWithoutExposingContent(string schema)
    {
        var (snapshot, profile, generation) = CreateInput(schema);
        var transport = new RecordingTransport();
        var provider = new OpenAiGenerationAdapter(profile, new OpenAiModelCapability(generation, false, true), transport);

        List<AnswerEvent> events = await Collect(provider.GenerateAsync(snapshot, CancellationToken.None));

        var failure = Assert.Single(events.OfType<AnswerFailed>());
        Assert.Equal(EventErrorCategory.ProtocolConflict, failure.Error);
        Assert.DoesNotContain(schema, failure.ToString(), StringComparison.Ordinal);
        Assert.Equal(0, transport.CountCalls);
        Assert.Equal(0, transport.StreamCalls);
    }

    [Fact]
    public async Task OversizedSchemaFailsBeforeTransport()
    {
        var (snapshot, profile, generation) = CreateInput(new string('x', 32_769));
        var transport = new RecordingTransport();
        var provider = new OpenAiGenerationAdapter(profile, new OpenAiModelCapability(generation, false, true), transport);
        List<AnswerEvent> events = await Collect(provider.GenerateAsync(snapshot, CancellationToken.None));
        Assert.Equal(EventErrorCategory.ProtocolConflict, Assert.Single(events.OfType<AnswerFailed>()).Error);
        Assert.Equal(0, transport.CountCalls);
    }

    private static (ContextSnapshot, AssistanceProfileVersion, GenerationConfiguration) CreateInput(string schema)
    {
        var generation = new GenerationConfiguration(new ProviderConfigurationReference("openai", "fixture-config"),
            "fixture-model", "fixture-capability");
        var budget = new TokenBudget(10_000, 200);
        var model = new AssistanceModelSettings(generation, budget, 10_200, 200);
        var profileId = new ProfileVersionId(Guid.NewGuid());
        var profile = new AssistanceProfileVersion(new AssistanceProfileId(Guid.NewGuid()), profileId, 1,
            new AssistanceProfileSettings("Synthetic behavior", "", "", schema, model, model), DateTimeOffset.UnixEpoch);
        var request = new AssistRequest(ContractVersion.Current,
            new AnswerFence(new SessionId(Guid.NewGuid()), new ContextEpoch(1), new RequestId(Guid.NewGuid())),
            AssistAction.AnswerQuestion, profileId, new TranscriptCommitVersion(0),
            new TimelinePosition(new TimelineEpochId(Guid.NewGuid()), new SessionOffset(0)),
            AssistOutputProfile.Concise, budget, "en", "Synthetic question?");
        return (new ContextSnapshot(request, generation, []), profile, generation);
    }

    private static async Task<List<AnswerEvent>> Collect(IAsyncEnumerable<AnswerEvent> stream)
    {
        var events = new List<AnswerEvent>();
        await foreach (var item in stream) events.Add(item);
        return events;
    }

    private sealed class RecordingTransport : IOpenAiResponsesTransport
    {
        public int CountCalls { get; private set; }
        public int StreamCalls { get; private set; }
        public byte[]? Counted { get; private set; }
        public byte[]? Streamed { get; private set; }

        public Task<int> CountInputTokensAsync(OpenAiRequestPayload payload, CancellationToken ct)
        {
            CountCalls++;
            Counted = payload.CountBody.ToArray();
            return Task.FromResult(1);
        }

        public async IAsyncEnumerable<string> StreamAsync(OpenAiRequestPayload payload,
            [EnumeratorCancellation] CancellationToken ct)
        {
            StreamCalls++;
            Streamed = payload.StreamBody.ToArray();
            await Task.Yield();
            ct.ThrowIfCancellationRequested();
            yield return """{"type":"response.completed","response":{"status":"completed"}}""";
        }
    }
}
