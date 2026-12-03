using System.Collections.Immutable;
using Sidecue.Core.Contracts;

namespace Sidecue.Application.Assistance;

// The lifecycle-bound implementation serializes writes against lifecycle transitions.
internal interface IAnswerProjectionPort
{
    AnswerProjectionSnapshot Snapshot { get; }
    bool IsActiveFence(AnswerFence fence);
    bool CanRetainCitations(ImmutableArray<CitationId> citations);
    bool CanRetainTerminal(AnswerCompleted completed);
    AnswerProjectionResult Apply(AnswerEvent answerEvent);
}
