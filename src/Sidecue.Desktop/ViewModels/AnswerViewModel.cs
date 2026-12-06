using System.ComponentModel;
using System.Globalization;
using System.Windows.Input;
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
    private readonly PageCommand previousPageCommand;
    private readonly PageCommand nextPageCommand;
    private int pending;
    private long version = -1;
    private long sequence;
    private AnswerFence? fence;
    private AnswerProjectionState state = AnswerProjectionState.Inactive;
    private string statusText = "No answer";
    private string answerText = string.Empty;
    private string usageText = "Usage unknown";
    private string displayNotice = string.Empty;
    private string fullText = string.Empty;
    private int[] pageStarts = [0];
    private int pageIndex;

    public AnswerViewModel(Dispatcher dispatcher, SessionId session)
    {
        this.dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        if (session.Value == Guid.Empty) throw new ArgumentException("A session identity is required.", nameof(session));
        this.session = session;
        previousPageCommand = new PageCommand(dispatcher, () => pageIndex > 0, () => Navigate(-1));
        nextPageCommand = new PageCommand(dispatcher, () => pageIndex + 1 < pageStarts.Length, () => Navigate(1));
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public string StatusText => statusText;
    public string AnswerText => answerText;
    public string UsageText => usageText;
    public string DisplayNotice => displayNotice;
    public bool HasMultiplePages => pageStarts.Length > 1;
    public ICommand PreviousPageCommand => previousPageCommand;
    public ICommand NextPageCommand => nextPageCommand;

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

        bool resetPage = snapshot.ControlVersion > version || snapshot.Fence != fence;
        version = snapshot.ControlVersion;
        sequence = snapshot.NextSequence;
        fence = snapshot.Fence;
        state = snapshot.State;
        string newStatus = Status(snapshot);
        string newUsage = snapshot.Usage is { } usage
            ? string.Create(CultureInfo.InvariantCulture, $"Input tokens: {usage.InputTokens}; output tokens: {usage.OutputTokens}")
            : "Usage unknown";

        bool statusChanged = statusText != newStatus;
        bool usageChanged = usageText != newUsage;
        statusText = newStatus;
        usageText = newUsage;
        SetText(snapshot.Text, resetPage);
        if (statusChanged) OnPropertyChanged(nameof(StatusText));
        if (usageChanged) OnPropertyChanged(nameof(UsageText));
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

    private void SetText(string value, bool resetPage)
    {
        bool hadMultiplePages = HasMultiplePages;
        bool couldGoBack = pageIndex > 0;
        bool couldGoForward = pageIndex + 1 < pageStarts.Length;
        fullText = value;
        var starts = new List<int> { 0 };
        int offset = 0;
        while (value.Length - offset > MaximumDisplayCharacters)
        {
            int next = offset + MaximumDisplayCharacters;
            if (char.IsHighSurrogate(value[next - 1]) && char.IsLowSurrogate(value[next])) next--;
            starts.Add(next);
            offset = next;
        }
        pageStarts = starts.ToArray();
        pageIndex = resetPage ? 0 : Math.Min(pageIndex, pageStarts.Length - 1);
        UpdatePage();
        if (hadMultiplePages != HasMultiplePages) OnPropertyChanged(nameof(HasMultiplePages));
        if (couldGoBack != (pageIndex > 0)) previousPageCommand.RaiseCanExecuteChanged();
        if (couldGoForward != (pageIndex + 1 < pageStarts.Length)) nextPageCommand.RaiseCanExecuteChanged();
    }

    private void Navigate(int direction)
    {
        bool couldGoBack = pageIndex > 0;
        bool couldGoForward = pageIndex + 1 < pageStarts.Length;
        pageIndex += direction;
        UpdatePage();
        if (couldGoBack != (pageIndex > 0)) previousPageCommand.RaiseCanExecuteChanged();
        if (couldGoForward != (pageIndex + 1 < pageStarts.Length)) nextPageCommand.RaiseCanExecuteChanged();
    }

    private void UpdatePage()
    {
        int start = pageStarts[pageIndex];
        int end = pageIndex + 1 < pageStarts.Length ? pageStarts[pageIndex + 1] : fullText.Length;
        string newText = start == 0 && end == fullText.Length ? fullText : fullText[start..end];
        string newNotice = HasMultiplePages
            ? string.Create(CultureInfo.InvariantCulture, $"Page {pageIndex + 1} of {pageStarts.Length}")
            : string.Empty;
        bool textChanged = answerText != newText;
        bool noticeChanged = displayNotice != newNotice;
        answerText = newText;
        displayNotice = newNotice;
        if (textChanged) OnPropertyChanged(nameof(AnswerText));
        if (noticeChanged) OnPropertyChanged(nameof(DisplayNotice));
    }

    private sealed class PageCommand(Dispatcher dispatcher, Func<bool> canExecute, Action execute) : ICommand
    {
        public event EventHandler? CanExecuteChanged;
        public bool CanExecute(object? parameter)
        {
            dispatcher.VerifyAccess();
            return canExecute();
        }

        public void Execute(object? parameter)
        {
            dispatcher.VerifyAccess();
            if (canExecute()) execute();
        }

        public void RaiseCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnPropertyChanged(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
