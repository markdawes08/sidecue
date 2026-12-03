using System.Diagnostics.CodeAnalysis;
using System.Text;
using Sidecue.Core.Contracts;

namespace Sidecue.Application.Actions;

/// <summary>Resolves the immutable built-in instruction for a request's action and version.</summary>
public static class ActionInstructionCatalog
{
    public const int CurrentVersion = 1;
    private static readonly Lazy<Dictionary<AssistAction, string>> VersionOne = new(LoadVersionOne);

    /// <summary>Returns false when the exact action or version is not supported.</summary>
    /// <remarks>Missing embedded resources are an application error, not a fallback instruction.</remarks>
    public static bool TryGet(AssistAction action, int version, [NotNullWhen(true)] out string? instruction)
    {
        instruction = null;
        return version == 1 && VersionOne.Value.TryGetValue(action, out instruction);
    }

    private static Dictionary<AssistAction, string> LoadVersionOne() =>
        new Dictionary<AssistAction, string>
        {
            [AssistAction.AnswerQuestion] = Read("ask"),
            [AssistAction.Summarize] = Read("recap"),
            [AssistAction.NextSteps] = Read("next-steps"),
            [AssistAction.SuggestWhatToSay] = Read("suggest"),
            [AssistAction.FollowUpQuestions] = Read("follow-up-questions")
        };

    private static string Read(string name)
    {
        using Stream stream = typeof(ActionInstructionCatalog).Assembly.GetManifestResourceStream($"Sidecue.Actions.v1.{name}.txt")
            ?? throw new InvalidOperationException("A built-in action instruction is unavailable.");
        using var reader = new StreamReader(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true),
            detectEncodingFromByteOrderMarks: false);
        string content = reader.ReadToEnd().Trim();
        if (string.IsNullOrWhiteSpace(content)) throw new InvalidOperationException("A built-in action instruction is unavailable.");
        return content;
    }
}
