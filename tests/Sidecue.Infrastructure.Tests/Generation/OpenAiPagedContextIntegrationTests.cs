using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Sidecue.Application.Abstractions;
using Sidecue.Application.Context;
using Sidecue.Core.Contracts;
using Sidecue.Infrastructure.Generation;
using Sidecue.Infrastructure.Persistence;
using Sidecue.Infrastructure.Tests.Transcripts;
using Xunit;

namespace Sidecue.Infrastructure.Tests.Generation;

public sealed class OpenAiPagedContextIntegrationTests
{
    private static readonly string[] ExpectedCitations = ["t-3", "t-4"];
    private const string AppVersion = "0.1.0-paged-formatted-context-test";
    private const string Schema = """{"type":"object","properties":{"answer":{"type":"string"}},"required":["answer"],"additionalProperties":false}""";
    private static readonly SessionId Session = new(Id(1));
    private static readonly SourceId Source = new(Id(2));
    private static readonly TimelineEpochId Timeline = new(Id(3));
    private static readonly SourceIdentity Capture = new(Session, Source, new StreamEpoch(0));
    private static readonly AssistanceProfileId ProfileId = new(Id(4));
    private static readonly ProfileVersionId Original = new(Id(5));
    private static readonly ProfileVersionId Edited = new(Id(6));
    private static readonly GenerationConfiguration Generation = new(new ProviderConfigurationReference("openai", "synthetic-config"), "synthetic-model", "synthetic-capability");
    private static readonly OpenAiRetryPolicy Policy = new(1, TimeSpan.FromSeconds(2), TimeSpan.Zero, TimeSpan.Zero);

    [SqlCipherFact]
    public async Task PagedStoredContextUsesExactlyTheFittedFormattedInputForGeneration()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using var database = new EncryptedTestDatabase();
        Initialize(database, ct);
        await using SqliteSessionStore store = await SqliteSessionStore.OpenAsync(database.Store, AppVersion, false, ct);
        await store.SaveVersionAsync(ProfileId, Original, Settings("Synthetic pinned profile"), ct);
        await store.SaveVersionAsync(ProfileId, Edited, Settings("Synthetic later profile"), ct);
        await store.SelectProfileAsync(ProfileId, ct);
        Assert.Equal(Edited, (await store.ReadSelectedAsync(ct))!.Id);
        AssistanceProfileVersion pinned = Assert.IsType<AssistanceProfileVersion>(await store.ReadVersionAsync(Original, ct));
        var segments = new[] { Final(1), Final(2), Final(3), Final(4) };
        foreach (FinalSegment segment in segments) await Commit(store, segment, ct);
        await Commit(store, new TranscriptGap(Header(5), Interval(5, 15), GapReason.QueueOverflow, TimingCertainty.Estimated), ct);
        await Commit(store, new FinalAmendment(Header(6), segments[2].SegmentId, new SegmentRevision(2), new SegmentRevision(1),
            segments[2].Intervals, TimingCertainty.Exact, "Synthetic later amendment"), ct);

        var transport = new FixtureTransport(store);
        var provider = Provider(pinned, transport);
        var reducer = new TranscriptPageReducer(store, new TranscriptCutoffReadLimits(1, TranscriptCutoffReadLimits.MaximumEncodedBytes));
        var assembler = new AsyncPagedTranscriptContextAssembler(reducer, store, provider.ContextCounter);
        AssistRequest request = Request(5);
        ContextFitResult fit = await assembler.BuildAsync(request, ct);

        Assert.Equal(ContextFitOutcome.Fitted, fit.Outcome);
        ContextSnapshot fitted = Assert.IsType<ContextSnapshot>(fit.Snapshot);
        Assert.Equal(request.Fence, fitted.Fence);
        Assert.Equal(Original, fitted.Request.ProfileVersionId);
        Assert.Equal(5, fitted.TranscriptVersion.Value);
        Assert.Equal(ExpectedCitations, fitted.Transcript.Select(x => x.CitationId.Value));
        Assert.Equal(2, fitted.Omissions.Single(x => x.Reason == ContextOmissionReason.TokenBudget).Count);
        Assert.Equal(1, fitted.Omissions.Single(x => x.Reason == ContextOmissionReason.TranscriptGap).Count);
        ContextGapEvidence gap = Assert.Single(fitted.Gaps);
        Assert.Equal(10, gap.Interval.Start.Offset.Value);
        Assert.Equal(15, gap.Interval.End.Offset.Value);
        Assert.True(gap.IsStartClipped);
        Assert.Equal(2, transport.CountBodies.Count);
        using (JsonDocument first = JsonDocument.Parse(transport.CountBodies[0]))
        using (JsonDocument firstInput = UserPayload(first.RootElement))
            Assert.Equal(4, firstInput.RootElement.GetProperty("transcript").GetArrayLength());
        using (JsonDocument last = JsonDocument.Parse(transport.CountBodies[1]))
        using (JsonDocument lastInput = UserPayload(last.RootElement))
            Assert.Equal(2, lastInput.RootElement.GetProperty("transcript").GetArrayLength());

        var events = new List<AnswerEvent>();
        await foreach (AnswerEvent item in provider.Adapter.GenerateAsync(fitted, ct)) events.Add(item);
        Assert.Single(events.OfType<AnswerCompleted>());
        Assert.Empty(events.OfType<AnswerFailed>());
        Assert.Equal(3, transport.CountBodies.Count);
        Assert.Equal(transport.CountBodies[1], transport.CountBodies[2]);
        using var counted = JsonDocument.Parse(transport.CountBodies[1]);
        using var streamed = JsonDocument.Parse(Assert.IsType<byte[]>(transport.StreamBody));
        foreach (string field in new[] { "model", "instructions", "input", "text" })
            Assert.Equal(counted.RootElement.GetProperty(field).GetRawText(), streamed.RootElement.GetProperty(field).GetRawText());
        Assert.Equal("json_schema", counted.RootElement.GetProperty("text").GetProperty("format").GetProperty("type").GetString());
        Assert.False(streamed.RootElement.GetProperty("store").GetBoolean());
        using var user = UserPayload(counted.RootElement);
        Assert.Equal(ExpectedCitations, user.RootElement.GetProperty("transcript").EnumerateArray().Select(x => x.GetProperty("citation").GetString()));
        Assert.Contains(user.RootElement.GetProperty("omissions").EnumerateArray(), x => x.GetProperty("reason").GetString() == "TokenBudget" && x.GetProperty("count").GetInt32() == 2);
        Assert.Contains(user.RootElement.GetProperty("omissions").EnumerateArray(), x => x.GetProperty("reason").GetString() == "TranscriptGap" && x.GetProperty("count").GetInt32() == 1);
        Assert.Equal(1, user.RootElement.GetProperty("gap_details").GetArrayLength());
        JsonElement formattedGap = user.RootElement.GetProperty("gap_details")[0];
        Assert.Equal("QueueOverflow", formattedGap.GetProperty("reason").GetString());
        Assert.Equal("source-1", formattedGap.GetProperty("source").GetString());
        Assert.True(formattedGap.GetProperty("start_clipped").GetBoolean());
        Assert.Equal(0, formattedGap.GetProperty("start_offset_from_context_us").GetInt64());
        Assert.Equal(3, transport.SnapshotProbes);
        SessionSnapshot history = await store.ReadSessionAsync(Session, ct);
        Assert.Equal(new long[] { 1, 2, 3, 4, 5, 6 }, history.Entries.Select(x => x.CommitVersion.Value));
        Assert.Equal("Synthetic later amendment", Assert.IsType<FinalAmendment>(history.Entries[5].Write.Event).Text);
        Assert.Equal("Synthetic segment 3", Assert.IsType<FinalSegment>(history.Entries[2].Write.Event).Text);
    }

    [SqlCipherFact]
    public async Task DisabledMismatchedAndFailedCounterCannotProduceFittedOutput()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using var database = new EncryptedTestDatabase();
        Initialize(database, ct);
        await using SqliteSessionStore store = await SqliteSessionStore.OpenAsync(database.Store, AppVersion, false, ct);
        await store.SaveVersionAsync(ProfileId, Original, Settings("Synthetic pinned profile"), ct);
        AssistanceProfileVersion pinned = Assert.IsType<AssistanceProfileVersion>(await store.ReadVersionAsync(Original, ct));
        await Commit(store, Final(1), ct);
        var transport = new FixtureTransport(store);
        var capability = new OpenAiModelCapability(Generation, false, true);
        Assert.Throws<OpenAiTransportException>(() => new OpenAiConfiguredProvider(pinned, new OpenAiProviderConfiguration(false, capability, Policy), transport));
        Assert.Empty(transport.CountBodies);

        var differentProfile = new AssistanceProfileVersion(pinned.ProfileId, pinned.Id, pinned.Number,
            Settings("Synthetic altered profile"), pinned.CreatedUtc);
        var mismatched = Provider(differentProfile, transport);
        var reducer = new TranscriptPageReducer(store, new TranscriptCutoffReadLimits(1, TranscriptCutoffReadLimits.MaximumEncodedBytes));
        ContextFitResult rejected = await new AsyncPagedTranscriptContextAssembler(reducer, store, mismatched.ContextCounter).BuildAsync(Request(1), ct);
        Assert.Equal(ContextFitOutcome.CounterFailed, rejected.Outcome);
        Assert.Equal(EventErrorCategory.UnsupportedCapability, rejected.Error);
        Assert.Null(rejected.Snapshot);
        Assert.Empty(transport.CountBodies);
        Assert.Null(transport.StreamBody);

        transport.Failure = EventErrorCategory.ProviderAuthentication;
        var failedProvider = Provider(pinned, transport);
        ContextFitResult failed = await new AsyncPagedTranscriptContextAssembler(reducer, store, failedProvider.ContextCounter).BuildAsync(Request(1), ct);
        Assert.Equal(ContextFitOutcome.CounterFailed, failed.Outcome);
        Assert.Equal(EventErrorCategory.ProviderAuthentication, failed.Error);
        Assert.Null(failed.Snapshot);
        Assert.Single(transport.CountBodies);
        Assert.Null(transport.StreamBody);
    }

    private static OpenAiConfiguredProvider Provider(AssistanceProfileVersion profile, IOpenAiResponsesTransport transport) =>
        new(profile, new OpenAiProviderConfiguration(true, new OpenAiModelCapability(Generation, false, true), Policy), transport);

    private static void Initialize(EncryptedTestDatabase database, CancellationToken ct)
    {
        using SqliteConnection connection = database.Store.CreateNewTranscriptStore(AppVersion, ct);
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO sessions(id, state, started_utc, completeness) VALUES ($session, 'starting', 639313344000000000, 'unknown');
            INSERT INTO timeline_epochs(session_id, id, anchor_utc, clock_kind, clock_frequency) VALUES ($session, $timeline, 639313344000000000, 'stopwatch', 10000000);
            INSERT INTO audio_streams(session_id, source_id, stream_epoch, timeline_epoch_id, kind, started_offset) VALUES ($session, $source, 0, $timeline, 'mic', 0);
            """;
        command.Parameters.AddWithValue("$session", Session.Value.ToByteArray(bigEndian: true));
        command.Parameters.AddWithValue("$timeline", Timeline.Value.ToByteArray(bigEndian: true));
        command.Parameters.AddWithValue("$source", Source.Value.ToByteArray(bigEndian: true));
        command.ExecuteNonQuery();
    }

    private static AssistanceProfileSettings Settings(string behavior)
    {
        var model = new AssistanceModelSettings(Generation, new TokenBudget(40, 20), 60, 20);
        return new AssistanceProfileSettings(behavior, "", "", Schema, model, model);
    }
    private static AssistRequest Request(long cutoff) => new(ContractVersion.Current,
        new AnswerFence(Session, new ContextEpoch(2), new RequestId(Id(7))), AssistAction.AnswerQuestion, Original,
        new TranscriptCommitVersion(cutoff), Position(10), AssistOutputProfile.Concise, new TokenBudget(40, 20), "en", "Synthetic question");
    private static Task<CommitReceipt> Commit(SqliteSessionStore store, TranscriptEvent item, CancellationToken ct) => store.CommitTranscriptAsync(new TranscriptWrite(ContractVersion.Current, item), ct);
    private static FinalSegment Final(int n) => new(Header(n), new SegmentId(Id(100 + n)), new SegmentRevision(1),
        [Interval(10 * n + 10, 10 * n + 15)], TimingCertainty.Exact, $"Synthetic segment {n}");
    private static TranscriptEventHeader Header(int n) => new(ContractVersion.Current, Capture, new EventId(Id(200 + n)), new EventSequence(n));
    private static TimelineInterval Interval(long start, long end) => new(Position(start), Position(end));
    private static TimelinePosition Position(long offset) => new(Timeline, new SessionOffset(offset));
    private static Guid Id(int value) => new(value, 0, 0, new byte[8]);
    private static JsonDocument UserPayload(JsonElement root) => JsonDocument.Parse(
        Assert.IsType<string>(root.GetProperty("input")[0].GetProperty("content")[0].GetProperty("text").GetString()));

    private sealed class FixtureTransport(SqliteSessionStore store) : IOpenAiResponsesTransport
    {
        public List<byte[]> CountBodies { get; } = [];
        public byte[]? StreamBody { get; private set; }
        public int SnapshotProbes { get; private set; }
        public EventErrorCategory? Failure { get; set; }

        public async Task<int> CountInputTokensAsync(OpenAiRequestPayload payload, CancellationToken ct)
        {
            await using ITranscriptReadSnapshot? probe = await store.OpenTranscriptSnapshotAsync(Session, new TranscriptCommitVersion(0), TimeSpan.FromSeconds(10), ct);
            Assert.NotNull(probe);
            SnapshotProbes++;
            CountBodies.Add(payload.CountBody.ToArray());
            if (Failure is { } error) throw new OpenAiTransportException(error);
            using var document = JsonDocument.Parse(payload.CountBody);
            using var input = UserPayload(document.RootElement);
            return 20 * input.RootElement.GetProperty("transcript").GetArrayLength();
        }

        public async IAsyncEnumerable<string> StreamAsync(OpenAiRequestPayload payload, [EnumeratorCancellation] CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            StreamBody = payload.StreamBody.ToArray();
            await Task.Yield();
            yield return """{"type":"response.completed","response":{"status":"completed"}}""";
        }
    }
}



