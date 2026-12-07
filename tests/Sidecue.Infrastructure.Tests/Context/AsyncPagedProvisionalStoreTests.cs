using Microsoft.Data.Sqlite;
using Sidecue.Application.Abstractions;
using Sidecue.Application.Context;
using Sidecue.Core.Contracts;
using Sidecue.Infrastructure.Persistence;
using Sidecue.Infrastructure.Tests.Transcripts;
using Xunit;

namespace Sidecue.Infrastructure.Tests.Context;

public sealed class AsyncPagedProvisionalStoreTests
{
    private const string AppVersion = "0.1.0-paged-provisional-test";
    private static readonly SessionId Session = new(Id(1));
    private static readonly SourceId Source = new(Id(2));
    private static readonly TimelineEpochId Timeline = new(Id(3));
    private static readonly SourceIdentity Capture = new(Session, Source, new StreamEpoch(0));
    private static readonly AssistanceProfileId Profile = new(Id(4));
    private static readonly ProfileVersionId Version = new(Id(5));

    [SqlCipherFact]
    public async Task ExplicitPermissionIncludesOnlyTheCapturedProvisionalRevisionWithoutPersistingIt()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using var database = new EncryptedTestDatabase();
        Initialize(database, ct);
        await using SqliteSessionStore store = await SqliteSessionStore.OpenAsync(database.Store, AppVersion, false, ct);
        await store.SaveVersionAsync(Profile, Version, Settings(), ct);
        var final = new FinalSegment(Header(1), new SegmentId(Id(10)), new SegmentRevision(1),
            [Interval(12, 20)], TimingCertainty.Exact, "synthetic final");
        await store.CommitTranscriptAsync(new TranscriptWrite(ContractVersion.Current, final), ct);
        var provisional = new PartialSegment(Header(2), new SegmentId(Id(11)), new SegmentRevision(4),
            Interval(21, 24), "synthetic partial revision four");
        var later = new PartialSegment(Header(3), provisional.SegmentId, new SegmentRevision(5),
            Interval(21, 25), "synthetic partial revision five");
        var counter = new SyntheticCounter(store);
        var reducer = new TranscriptPageReducer(store, new TranscriptCutoffReadLimits(1, TranscriptCutoffReadLimits.MaximumEncodedBytes));
        var assembler = new AsyncPagedTranscriptContextAssembler(reducer, store, counter);
        var request = Request();

        ContextFitResult denied = await assembler.BuildAsync(request, provisional, false, ct);
        ContextSnapshot deniedSnapshot = Assert.IsType<ContextSnapshot>(denied.Snapshot);
        Assert.Equal(ContextFitOutcome.Fitted, denied.Outcome);
        Assert.Null(deniedSnapshot.Provisional);
        Assert.Equal(1, deniedSnapshot.Omissions.Single(item => item.Reason == ContextOmissionReason.ProvisionalExcluded).Count);

        ContextFitResult permitted = await assembler.BuildAsync(request, provisional, true, ct);
        ContextSnapshot permittedSnapshot = Assert.IsType<ContextSnapshot>(permitted.Snapshot);
        Assert.Equal(ContextFitOutcome.Fitted, permitted.Outcome);
        Assert.Same(provisional, permittedSnapshot.Provisional);
        Assert.Equal(4, permittedSnapshot.Provisional!.Revision.Value);
        Assert.Equal("synthetic partial revision four", permittedSnapshot.Provisional.Text);
        Assert.Equal(5, later.Revision.Value);
        Assert.Equal("synthetic partial revision five", later.Text);
        Assert.DoesNotContain(permittedSnapshot.Transcript, entry => entry.FinalEvent is PartialSegment);
        Assert.Equal(1, Assert.Single(permittedSnapshot.Transcript).CommitVersion.Value);
        Assert.Equal(2, counter.Probes);
        Assert.Null(counter.Seen[0].Provisional);
        Assert.Same(provisional, counter.Seen[1].Provisional);

        ContextFitResult originalApi = await assembler.BuildAsync(request, ct);
        Assert.Null(Assert.IsType<ContextSnapshot>(originalApi.Snapshot).Provisional);
        SessionSnapshot stored = await store.ReadSessionAsync(Session, ct);
        Assert.Equal(1, stored.CommitVersion.Value);
        Assert.Equal("synthetic final", Assert.IsType<FinalSegment>(Assert.Single(stored.Entries).Write.Event).Text);
    }

    private static void Initialize(EncryptedTestDatabase database, CancellationToken ct)
    {
        using SqliteConnection connection = database.Store.CreateNewTranscriptStore(AppVersion, ct);
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO sessions(id, state, started_utc, completeness)
            VALUES ($session, 'starting', 639313344000000000, 'unknown');
            INSERT INTO timeline_epochs(session_id, id, anchor_utc, clock_kind, clock_frequency)
            VALUES ($session, $timeline, 639313344000000000, 'stopwatch', 10000000);
            INSERT INTO audio_streams(session_id, source_id, stream_epoch, timeline_epoch_id, kind, started_offset)
            VALUES ($session, $source, 0, $timeline, 'mic', 0);
            """;
        command.Parameters.AddWithValue("$session", Session.Value.ToByteArray(bigEndian: true));
        command.Parameters.AddWithValue("$timeline", Timeline.Value.ToByteArray(bigEndian: true));
        command.Parameters.AddWithValue("$source", Source.Value.ToByteArray(bigEndian: true));
        command.ExecuteNonQuery();
    }

    private static AssistanceProfileSettings Settings()
    {
        var generation = new GenerationConfiguration(new ProviderConfigurationReference("synthetic", "fixture-1"), "synthetic-model", "capability-1");
        var mode = new AssistanceModelSettings(generation, new TokenBudget(100, 20), contextLimit: 120, outputLimit: 20);
        return new AssistanceProfileSettings("Synthetic profile", "", "", null, mode, mode);
    }

    private static AssistRequest Request() => new(ContractVersion.Current,
        new AnswerFence(Session, new ContextEpoch(0), new RequestId(Id(7))), AssistAction.AnswerQuestion, Version,
        new TranscriptCommitVersion(1), Position(10), AssistOutputProfile.Concise,
        new TokenBudget(100, 20), "en", "Synthetic question");
    private static TranscriptEventHeader Header(int n) => new(ContractVersion.Current, Capture, new EventId(Id(200 + n)), new EventSequence(n));
    private static TimelineInterval Interval(long start, long end) => new(Position(start), Position(end));
    private static TimelinePosition Position(long offset) => new(Timeline, new SessionOffset(offset));
    private static Guid Id(int value) => new(value, 0, 0, new byte[8]);

    private sealed class SyntheticCounter(SqliteSessionStore store) : IAsyncTranscriptContextTokenCounter
    {
        public List<ContextSnapshot> Seen { get; } = [];
        public int Probes { get; private set; }
        public async Task<int> CountInputTokensAsync(ContextSnapshot snapshot, AssistanceProfileVersion profile,
            CancellationToken cancellationToken)
        {
            await using ITranscriptReadSnapshot? probe = await store.OpenTranscriptSnapshotAsync(Session,
                snapshot.TranscriptVersion, TimeSpan.FromSeconds(10), cancellationToken);
            Assert.NotNull(probe);
            Probes++;
            Seen.Add(snapshot);
            return 10;
        }
    }
}
