using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Sidecue.Application.Abstractions;
using Sidecue.Application.Assistance;
using Sidecue.Application.Context;
using Sidecue.Core.Contracts;

namespace Sidecue.Infrastructure.Generation;

/// <summary>Evaluated capabilities tied to one immutable model configuration.</summary>
public sealed record OpenAiModelCapability
{
    public OpenAiModelCapability(GenerationConfiguration generation, bool supportsImages, bool supportsStructuredOutput = false)
    {
        Generation = generation ?? throw new ArgumentNullException(nameof(generation));
        SupportsImages = supportsImages;
        SupportsStructuredOutput = supportsStructuredOutput;
    }

    public GenerationConfiguration Generation { get; }
    public bool SupportsImages { get; }
    public bool SupportsStructuredOutput { get; }
}

/// <summary>Normalizes OpenAI Responses streams into Sidecue's application events.</summary>
public sealed class OpenAiGenerationAdapter : IAssistanceProvider
{
    private const int MaximumAnswerCharacters = 1_048_576;
    private const int MaximumParts = 4096;
    private readonly AssistanceProfileVersion profile;
    private readonly OpenAiModelCapability capability;
    private readonly IOpenAiResponsesTransport transport;
    private readonly ProviderTransmissionAuthorization? authorization;

    internal OpenAiGenerationAdapter(AssistanceProfileVersion profile, OpenAiModelCapability capability,
        IOpenAiResponsesTransport transport, ProviderTransmissionAuthorization? authorization = null)
    {
        this.profile = profile ?? throw new ArgumentNullException(nameof(profile));
        this.capability = capability ?? throw new ArgumentNullException(nameof(capability));
        this.transport = transport ?? throw new ArgumentNullException(nameof(transport));
        this.authorization = authorization;
    }

    public IAsyncEnumerable<AnswerEvent> GenerateAsync(ContextSnapshot snapshot, CancellationToken cancellationToken) =>
        GenerateCoreAsync(snapshot, null, cancellationToken);

    /// <summary>Generates with an image explicitly supplied for this request.</summary>
    public IAsyncEnumerable<AnswerEvent> GenerateWithImageAsync(ContextSnapshot snapshot, OpenAiImageInput image,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(image);
        return GenerateCoreAsync(snapshot, image, cancellationToken);
    }

    private async IAsyncEnumerable<AnswerEvent> GenerateCoreAsync(ContextSnapshot snapshot, OpenAiImageInput? image,
        [EnumeratorCancellation] CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        long sequence = 0;
        AnswerEventHeader Next() => new(ContractVersion.Current, snapshot.Fence, new AnswerSequence(sequence++));
        yield return new AnswerStarted(Next());

        if (ct.IsCancellationRequested)
        {
            yield return new AnswerCancelled(Next());
            yield break;
        }
        if (image is not null && !capability.SupportsImages)
        {
            yield return new AnswerFailed(Next(), EventErrorCategory.UnsupportedCapability);
            yield break;
        }

        OpenAiRequestPayload? payload = null;
        Exception? failure = null;
        try
        {
            ValidateSnapshot(snapshot, profile, capability);
            payload = await Task.Run(() => OpenAiRequestFormatter.Create(snapshot, profile, image, authorization), ct).ConfigureAwait(false);
        }
        catch (Exception error) when (IsOperational(error)) { failure = error; }
        if (ct.IsCancellationRequested)
        {
            yield return new AnswerCancelled(Next());
            yield break;
        }
        if (failure is not null)
        {
            if (failure is OperationCanceledException && ct.IsCancellationRequested) yield return new AnswerCancelled(Next());
            else yield return new AnswerFailed(Next(), Category(failure));
            yield break;
        }

        int inputTokens = 0;
        try { inputTokens = await transport.CountInputTokensAsync(payload!, ct).ConfigureAwait(false); }
        catch (Exception error) when (IsOperational(error)) { failure = error; }
        if (ct.IsCancellationRequested)
        {
            yield return new AnswerCancelled(Next());
            yield break;
        }
        if (failure is not null)
        {
            if (failure is OperationCanceledException && ct.IsCancellationRequested) yield return new AnswerCancelled(Next());
            else yield return new AnswerFailed(Next(), Category(failure));
            yield break;
        }
        if (inputTokens < 0)
        {
            yield return new AnswerFailed(Next(), EventErrorCategory.ProtocolConflict);
            yield break;
        }
        if (inputTokens > snapshot.Request.Budget.InputTokens)
        {
            yield return new AnswerFailed(Next(), EventErrorCategory.ContextLimitExceeded);
            yield break;
        }

        IAsyncEnumerator<string>? stream = null;
        try { stream = transport.StreamAsync(payload!, ct).GetAsyncEnumerator(ct); }
        catch (Exception error) when (IsOperational(error)) { failure = error; }
        if (failure is not null)
        {
            if (failure is OperationCanceledException && ct.IsCancellationRequested) yield return new AnswerCancelled(Next());
            else yield return new AnswerFailed(Next(), Category(failure));
            yield break;
        }

        var text = new StringBuilder();
        var parts = new Dictionary<string, StringBuilder>();
        var completedParts = new HashSet<string>();
        bool terminal = false;
        bool refused = false;
        AnswerCompleted? completed = null;
        Exception? disposalFailure = null;
        try
        {
            while (!terminal)
            {
                bool moved = false;
                try { moved = await stream!.MoveNextAsync().ConfigureAwait(false); }
                catch (Exception error) when (IsOperational(error)) { failure = error; }
                if (failure is not null)
                {
                    if (failure is OperationCanceledException && ct.IsCancellationRequested) yield return new AnswerCancelled(Next());
                    else yield return new AnswerFailed(Next(), Category(failure));
                    yield break;
                }
                if (ct.IsCancellationRequested)
                {
                    yield return new AnswerCancelled(Next());
                    yield break;
                }
                if (!moved)
                {
                    yield return new AnswerFailed(Next(), EventErrorCategory.ProtocolConflict);
                    yield break;
                }

                Frame? frame = null;
                try { frame = Parse(stream!.Current); }
                catch (Exception error) when (IsOperational(error)) { failure = error; }
                if (failure is not null)
                {
                    yield return new AnswerFailed(Next(), Category(failure));
                    yield break;
                }
                if (frame!.Delta is { } delta)
                {
                    if (!parts.TryGetValue(frame.PartKey, out var part))
                    {
                        if (parts.Count >= MaximumParts)
                        {
                            yield return new AnswerFailed(Next(), EventErrorCategory.ProtocolConflict);
                            yield break;
                        }
                        part = new StringBuilder();
                        parts.Add(frame.PartKey, part);
                    }
                    if (!frame.Done && completedParts.Contains(frame.PartKey))
                    {
                        yield return new AnswerFailed(Next(), EventErrorCategory.ProtocolConflict);
                        yield break;
                    }
                    if (frame.Done && part.Length > 0)
                    {
                        if (!string.Equals(part.ToString(), delta, StringComparison.Ordinal))
                        {
                            yield return new AnswerFailed(Next(), EventErrorCategory.ProtocolConflict);
                            yield break;
                        }
                    }
                    else if (delta.Length > MaximumAnswerCharacters - text.Length)
                    {
                        yield return new AnswerFailed(Next(), EventErrorCategory.ProtocolConflict);
                        yield break;
                    }
                    else
                    {
                        part.Append(delta);
                        text.Append(delta);
                        refused |= frame.Refusal;
                        if (delta.Length > 0) yield return new AnswerTextDelta(Next(), delta);
                    }
                    if (frame.Done) completedParts.Add(frame.PartKey);
                }
                if (frame.Failed)
                {
                    yield return new AnswerFailed(Next(), EventErrorCategory.ProviderUnavailable);
                    yield break;
                }
                if (frame.Finish is { } finish)
                {
                    terminal = true;
                    completed = new AnswerCompleted(Next(), text.ToString(), [],
                        snapshot.Generation.Provider.ProviderId, snapshot.Generation.ModelId, frame.Usage,
                        refused ? AnswerFinishReason.ContentFiltered : finish);
                }
            }
        }
        finally
        {
            if (stream is not null)
            {
                try { await stream.DisposeAsync().ConfigureAwait(false); }
                catch (Exception error) when (IsOperational(error)) { disposalFailure = error; }
            }
        }
        if (ct.IsCancellationRequested) yield return new AnswerCancelled(Next());
        else if (disposalFailure is not null) yield return new AnswerFailed(Next(), Category(disposalFailure));
        else if (completed is not null) yield return completed;
    }

    // Shared with the transcript counter so counting and generation reject the same configuration.
    internal static void ValidateSnapshot(ContextSnapshot snapshot, AssistanceProfileVersion profile,
        OpenAiModelCapability capability)
    {
        AssistanceModelSettings settings = snapshot.Request.OutputProfile == AssistOutputProfile.Concise
            ? profile.Settings.Live : profile.Settings.Detailed;
        if (snapshot.Request.ProfileVersionId != profile.Id ||
            snapshot.Generation != settings.Generation ||
            snapshot.Generation != capability.Generation ||
            (profile.Settings.OutputSchema is not null && !capability.SupportsStructuredOutput) ||
            !string.Equals(snapshot.Generation.Provider.ProviderId, "openai", StringComparison.Ordinal) ||
            snapshot.Request.Budget.InputTokens > settings.Budget.InputTokens ||
            snapshot.Request.Budget.OutputTokens > settings.Budget.OutputTokens ||
            (long)snapshot.Request.Budget.InputTokens + snapshot.Request.Budget.OutputTokens > settings.ContextLimit)
            throw new OpenAiTransportException(EventErrorCategory.UnsupportedCapability);
    }

    private static Frame Parse(string json)
    {
        if (json.Length > 1_048_576) throw new OpenAiTransportException(EventErrorCategory.ProtocolConflict);
        try
        {
            using JsonDocument document = JsonDocument.Parse(json);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("type", out JsonElement type) ||
                type.ValueKind != JsonValueKind.String)
                throw new OpenAiTransportException(EventErrorCategory.ProtocolConflict);
            switch (type.GetString())
            {
                case "response.output_text.delta":
                case "response.refusal.delta":
                    if (!root.TryGetProperty("delta", out JsonElement delta) || delta.ValueKind != JsonValueKind.String)
                        throw new OpenAiTransportException(EventErrorCategory.ProtocolConflict);
                    return new Frame(delta.GetString(), PartKey(root), false,
                        type.GetString() == "response.refusal.delta", false, null, null);
                case "response.output_text.done":
                case "response.refusal.done":
                    bool refusal = type.GetString() == "response.refusal.done";
                    if (!root.TryGetProperty(refusal ? "refusal" : "text", out JsonElement completeText) ||
                        completeText.ValueKind != JsonValueKind.String)
                        throw new OpenAiTransportException(EventErrorCategory.ProtocolConflict);
                    return new Frame(completeText.GetString(), PartKey(root), true, refusal, false, null, null);
                case "response.completed":
                    return Terminal(root, AnswerFinishReason.Stop);
                case "response.incomplete":
                    return Terminal(root, IncompleteReason(root));
                case "response.failed":
                case "error":
                    return new Frame(null, "", false, false, true, null, null);
                default:
                    return new Frame(null, "", false, false, false, null, null);
            }
        }
        catch (JsonException) { throw new OpenAiTransportException(EventErrorCategory.ProtocolConflict); }
        catch (InvalidOperationException) { throw new OpenAiTransportException(EventErrorCategory.ProtocolConflict); }
    }

    private static string PartKey(JsonElement root)
    {
        string item = "";
        if (root.TryGetProperty("item_id", out JsonElement id))
        {
            if (id.ValueKind != JsonValueKind.String || id.GetString() is not { Length: <= 256 } value)
                throw new OpenAiTransportException(EventErrorCategory.ProtocolConflict);
            item = value;
        }
        int output = ReadIndex(root, "output_index");
        int content = ReadIndex(root, "content_index");
        return $"{item}/{output}/{content}";
    }

    private static int ReadIndex(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out JsonElement value)) return 0;
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out int result) || result < 0)
            throw new OpenAiTransportException(EventErrorCategory.ProtocolConflict);
        return result;
    }

    private static Frame Terminal(JsonElement root, AnswerFinishReason reason)
    {
        if (!root.TryGetProperty("response", out JsonElement response) || response.ValueKind != JsonValueKind.Object)
            throw new OpenAiTransportException(EventErrorCategory.ProtocolConflict);
        if (!response.TryGetProperty("status", out JsonElement status) ||
            status.ValueKind != JsonValueKind.String ||
            status.GetString() != (root.GetProperty("type").GetString() == "response.completed" ? "completed" : "incomplete"))
            throw new OpenAiTransportException(EventErrorCategory.ProtocolConflict);
        TokenUsage? usage = null;
        if (response.TryGetProperty("usage", out JsonElement value) && value.ValueKind != JsonValueKind.Null)
        {
            if (value.ValueKind != JsonValueKind.Object ||
                !value.TryGetProperty("input_tokens", out JsonElement input) ||
                !value.TryGetProperty("output_tokens", out JsonElement output) ||
                !input.TryGetInt64(out long inputTokens) || !output.TryGetInt64(out long outputTokens) ||
                inputTokens < 0 || outputTokens < 0)
                throw new OpenAiTransportException(EventErrorCategory.ProtocolConflict);
            usage = new TokenUsage(inputTokens, outputTokens);
        }
        return new Frame(null, "", false, false, false, reason, usage);
    }

    private static AnswerFinishReason IncompleteReason(JsonElement root)
    {
        if (!root.TryGetProperty("response", out JsonElement response) ||
            response.ValueKind != JsonValueKind.Object ||
            !response.TryGetProperty("incomplete_details", out JsonElement details) ||
            details.ValueKind != JsonValueKind.Object ||
            !details.TryGetProperty("reason", out JsonElement reason) || reason.ValueKind != JsonValueKind.String)
            return AnswerFinishReason.Unknown;
        return reason.GetString() switch
        {
            "max_output_tokens" => AnswerFinishReason.OutputLimit,
            "content_filter" => AnswerFinishReason.ContentFiltered,
            _ => AnswerFinishReason.Unknown
        };
    }

    private static bool IsOperational(Exception error) =>
        error is not (OutOfMemoryException or StackOverflowException or AccessViolationException);
    private static EventErrorCategory Category(Exception error) => error is OpenAiTransportException transportError
        ? transportError.Category : EventErrorCategory.ProviderUnavailable;
    private sealed record Frame(string? Delta, string PartKey, bool Done, bool Refusal, bool Failed,
        AnswerFinishReason? Finish, TokenUsage? Usage);
}
