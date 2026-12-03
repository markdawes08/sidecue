using Sidecue.Core.Contracts;

namespace Sidecue.Application.Tests.Pipeline;

// Small in-memory test model, not a production lookup or durability claim.
internal static class SyntheticFinalizedLookup
{
    internal static FinalizedSegmentLookup FromWrites(SourceIdentity source, SegmentId segmentId,
        IEnumerable<TranscriptWrite> writes)
    {
        TranscriptWrite[] session = writes.Where(write => write.Event.Header.Source.SessionId == source.SessionId).ToArray();
        bool finalized = session.Any(write => write.Event.Header.Source == source && write.Event switch
        {
            FinalSegment final => final.SegmentId == segmentId,
            FinalAmendment amendment => amendment.SegmentId == segmentId,
            _ => false
        });
        return new FinalizedSegmentLookup(ContractVersion.Current, source, segmentId, finalized,
            new TranscriptCommitVersion(session.Length));
    }
}
