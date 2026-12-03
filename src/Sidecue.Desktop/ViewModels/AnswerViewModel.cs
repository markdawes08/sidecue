using System.ComponentModel;
using System.Globalization;
using System.Windows.Threading;
using Sidecue.Application.Assistance;
using Sidecue.Core.Contracts;

namespace Sidecue.Desktop.ViewModels;

/// <summary>Displays a serialized feed of answer snapshots for one session.</summary>
/// <remarks>
/// This local ordering guard does not synchronize lifecycle changes with UI publication.
/// The caller must await each update and own the real publication fence. At most one
/// dispatcher update can be pending, so snapshots cannot accumulate in a UI queue.
/// </remarks>
public sealed class AnswerViewModel : INotifyPropertyChanged
{
    private const int MaximumDisplayCharacters = 16_000;
    private readonly Dispatcher dispatcher;
    private readonly SessionId session;
    private int pending;
    private long version = -1;
    private long sequence;
    private AnswerFence? fence;
    private AnswerProjectionState state = AnswerProjectionState.Inactive;
    private string statusText = "No answer";
    private string answerText = string.Empty;
    private string usageText = "Usage unknown";
    private string displayNotice = string.Empty;

    public AnswerViewModel(Dispatcher dispatcher, SessionId session)
    {
        this.dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        if (session.Value == Guid.Empty) throw new ArgumentException("A session identity is required.", nameof(session));
        this.session = session;
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public string StatusText => statusText;
    public string AnswerText => answerText;
    public string UsageText => usageText;
    public string DisplayNotice => displayNotice;

    public async ValueTask ApplyAsync(SessionId sourceSession, AnswerProjectionSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (sourceSession != session || (snapshot.Fence is { } incoming && incoming.SessionId != session))
            throw new ArgumentException("The answer belongs to another session.", nameof(sourceSession));
        cancellationToken.ThrowIfCancellationRequested();
        if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
            throw new InvalidOperationException("The answer dispatcher is shutting down.");
        if (Interlocked.CompareExchange(ref pending, 1, 0) != 0)
            throw new InvalidOperationException("An answer update is already pending.");
        try
        {
            if (dispatcher.CheckAccess()) Apply(snapshot);
            else await dispatcher.InvokeAsync(() => Apply(snapshot), DispatcherPriority.DataBind, cancellationToken).Task.ConfigureAwait(false);
        }
        finally { Volatile.Write(ref pending, 0); }
    }

    private void Apply(AnswerProjectionSnapshot snapshot)
    {
        if (snapshot.ControlVersion < version) return;
        if (snapshot.ControlVersion == version)
        {
            if (snapshot.Fence != fence || snapshot.NextSequence < sequence || IsTerminal(state)) return;
            if (snapshot.NextSequence == sequence && snapshot.State != AnswerProjectionState.Failed) return;
        }

        version = snapshot.ControlVersion;
        sequence = snapshot.NextSequence;
        fence = snapshot.Fence;
        state = snapshot.State;
        string newStatus = Status(snapshot);
        string newText = LimitText(snapshot.Text, out bool shortened);
        string newNotice = shortened ? "Showing only part of this answer." : string.Empty;
        string newUsage = snapshot.Usage is { } usage
            ? string.Create(CultureInfo.InvariantCulture, $"Input tokens: {usage.InputTokens}; output tokens: {usage.OutputTokens}")
            : "Usage unknown";

        bool statusChanged = statusText != newStatus;
        bool textChanged = answerText != newText;
        bool usageChanged = usageText != newUsage;
        bool noticeChanged = displayNotice != newNotice;
        statusText = newStatus;
        answerText = newText;
        usageText = newUsage;
        displayNotice = newNotice;
        if (statusChanged) OnPropertyChanged(nameof(StatusText));
        if (textChanged) OnPropertyChanged(nameof(AnswerText));
        if (usageChanged) OnPropertyChanged(nameof(UsageText));
        if (noticeChanged) OnPropertyChanged(nameof(DisplayNotice));
    }

    private static string Status(AnswerProjectionSnapshot snapshot) => snapshot.State switch
    {
        AnswerProjectionState.Inactive => "No answer",
        AnswerProjectionState.AwaitingStart => "Preparing answer",
        AnswerProjectionState.Streaming => "Generating answer",
        AnswerProjectionState.Cancelled => snapshot.Text.Length == 0 ? "Answer cancelled" : "Answer cancelled (partial)",
        AnswerProjectionState.Failed => snapshot.Text.Length == 0 ? "Answer failed" : "Answer failed (partial)",
        AnswerProjectionState.Completed => snapshot.FinishReason switch
        {
            AnswerFinishReason.Stop => "Answer complete",
            AnswerFinishReason.OutputLimit => "Answer incomplete (output limit)",
            AnswerFinishReason.ContentFiltered => "Answer filtered",
            _ => "Answer finish unknown"
        },
        _ => "Answer unavailable"
    };

    private static bool IsTerminal(AnswerProjectionState value) => value is
        AnswerProjectionState.Completed or AnswerProjectionState.Cancelled or AnswerProjectionState.Failed;

    private static string LimitText(string value, out bool shortened)
    {
        shortened = value.Length > MaximumDisplayCharacters;
        if (!shortened) return value;
        int length = MaximumDisplayCharacters;
        if (char.IsHighSurrogate(value[length - 1]) && char.IsLowSurrogate(value[length])) length--;
        return value[..length];
    }

    private void OnPropertyChanged(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
