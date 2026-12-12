using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Sidecue.Application.Assistance;
using Sidecue.Core.Contracts;

namespace Sidecue.Infrastructure.Generation;

/// <summary>Transport for the Responses input-token and streaming endpoints.</summary>
public interface IOpenAiResponsesTransport
{
    Task<int> CountInputTokensAsync(OpenAiRequestPayload payload, CancellationToken ct);
    IAsyncEnumerable<string> StreamAsync(OpenAiRequestPayload payload, CancellationToken ct);
}

/// <summary>A content-free provider failure.</summary>
public sealed class OpenAiTransportException : Exception
{
    public OpenAiTransportException(EventErrorCategory category, bool? isRetryable = null, TimeSpan? retryAfter = null)
        : base("The generation provider request failed.")
    {
        Category = category;
        IsRetryable = isRetryable ?? category is EventErrorCategory.ProviderRateLimit or
            EventErrorCategory.ProviderUnavailable or EventErrorCategory.ProviderTimeout;
        RetryAfter = retryAfter;
    }

    public EventErrorCategory Category { get; }
    public bool IsRetryable { get; }
    public TimeSpan? RetryAfter { get; }
}

/// <summary>HTTPS Responses transport bound to a configured destination and privately resolved credential.</summary>
public sealed class OpenAiHttpResponsesTransport : IOpenAiResponsesTransport, IDisposable
{
    private const int MaximumEventChars = 1_048_576;
    private static readonly Uri ResponsesEndpoint = new("https://api.openai.com/v1/responses");
    private static readonly Uri CountEndpoint = new("https://api.openai.com/v1/responses/input_tokens");
    private readonly HttpClient client;
    private readonly Func<CancellationToken, ValueTask<string?>> credential;
    private readonly ProviderConfigurationReference? destination;

    internal ProviderConfigurationReference? Destination => destination;

    public OpenAiHttpResponsesTransport(ProviderConfigurationReference destination,
        Func<CancellationToken, ValueTask<string?>> credential)
        : this(credential ?? throw new ArgumentNullException(nameof(credential)), RequireOpenAi(destination),
            new HttpClientHandler { AllowAutoRedirect = false })
    {
    }

    internal OpenAiHttpResponsesTransport(ProviderConfigurationReference destination,
        Func<CancellationToken, ValueTask<string?>> credential, HttpMessageHandler handler)
        : this(credential, RequireOpenAi(destination), handler)
    {
    }

    // Legacy HTTP protocol fixtures use an in-process handler and carry no send authority.
    internal OpenAiHttpResponsesTransport(Func<CancellationToken, ValueTask<string?>> credential, HttpMessageHandler handler)
        : this(credential, null, handler)
    {
    }

    private OpenAiHttpResponsesTransport(Func<CancellationToken, ValueTask<string?>> credential,
        ProviderConfigurationReference? destination, HttpMessageHandler handler)
    {
        this.credential = credential ?? throw new ArgumentNullException(nameof(credential));
        this.destination = destination;
        client = new HttpClient(handler ?? throw new ArgumentNullException(nameof(handler)));
    }

    private static ProviderConfigurationReference RequireOpenAi(ProviderConfigurationReference destination)
    {
        ArgumentNullException.ThrowIfNull(destination);
        if (!string.Equals(destination.ProviderId, "openai", StringComparison.Ordinal))
            throw new OpenAiTransportException(EventErrorCategory.UnsupportedCapability);
        return destination;
    }

    public async Task<int> CountInputTokensAsync(OpenAiRequestPayload payload, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(payload);
        using HttpRequestMessage request = await CreateRequestAsync(CountEndpoint, payload.CountBody, payload.Authorization, ct)
            .ConfigureAwait(false);
        using HttpResponseMessage response = await SendAsync(request, payload.Authorization, payload.CountBody.Length, ct)
            .ConfigureAwait(false);
        await ThrowIfUnsuccessfulAsync(response, ct).ConfigureAwait(false);
        await using Stream stream = await ReadStreamAsync(response, ct).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        string json = await ReadBoundedAsync(reader, ct).ConfigureAwait(false);
        try
        {
            using var document = JsonDocument.Parse(json);
            if (!document.RootElement.TryGetProperty("input_tokens", out JsonElement value) ||
                !value.TryGetInt32(out int count) || count < 0)
                throw new OpenAiTransportException(EventErrorCategory.ProtocolConflict);
            return count;
        }
        catch (JsonException) { throw new OpenAiTransportException(EventErrorCategory.ProtocolConflict); }
        catch (InvalidOperationException) { throw new OpenAiTransportException(EventErrorCategory.ProtocolConflict); }
    }

    public async IAsyncEnumerable<string> StreamAsync(OpenAiRequestPayload payload,
        [EnumeratorCancellation] CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(payload);
        using HttpRequestMessage request = await CreateRequestAsync(ResponsesEndpoint, payload.StreamBody, payload.Authorization, ct)
            .ConfigureAwait(false);
        using HttpResponseMessage response = await SendAsync(request, payload.Authorization, payload.StreamBody.Length, ct)
            .ConfigureAwait(false);
        await ThrowIfUnsuccessfulAsync(response, ct).ConfigureAwait(false);
        await using Stream stream = await ReadStreamAsync(response, ct).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var data = new StringBuilder();
        await foreach (string line in ReadLinesAsync(reader, ct).ConfigureAwait(false))
        {
            if (line.Length == 0)
            {
                if (data.Length == 0) continue;
                string item = data.ToString();
                data.Clear();
                if (item == "[DONE]") yield break;
                yield return item;
            }
            else if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                if (data.Length > 0) data.Append('\n');
                ReadOnlySpan<char> content = line.AsSpan(5);
                if (!content.IsEmpty && content[0] == ' ') content = content[1..];
                data.Append(content);
                if (data.Length > MaximumEventChars)
                    throw new OpenAiTransportException(EventErrorCategory.ProtocolConflict);
            }
        }
        if (data.Length > 0 && data.ToString() != "[DONE]") yield return data.ToString();
    }

    private async Task<HttpRequestMessage> CreateRequestAsync(Uri endpoint, ReadOnlyMemory<byte> body,
        ProviderTransmissionAuthorization? authorization, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (authorization?.Provider != destination || authorization?.IsRevoked == true)
            throw new OpenAiTransportException(EventErrorCategory.PermissionDenied);
        string? value;
        try { value = await credential(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception error) when (IsOperational(error))
        {
            throw new OpenAiTransportException(EventErrorCategory.ProviderAuthentication);
        }
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(value)) throw new OpenAiTransportException(EventErrorCategory.ProviderAuthentication);
        var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
        try
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", value);
            request.Content = new ByteArrayContent(body.ToArray());
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            return request;
        }
        catch (Exception error) when (IsOperational(error))
        {
            request.Dispose();
            throw new OpenAiTransportException(EventErrorCategory.ProviderAuthentication);
        }
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
        ProviderTransmissionAuthorization? authorization, int encodedBytes, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (destination is { } target)
        {
            if (authorization is null) throw new OpenAiTransportException(EventErrorCategory.PermissionDenied);
            // Admission linearizes the local HTTP handoff against revocation and charges the
            // attempt before invoking a handler. Even uncertain submissions keep the charge.
            if (authorization.Admit(target, encodedBytes, ct) is { } denial)
                throw new OpenAiTransportException(denial);
        }
        try { return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) { throw new OpenAiTransportException(EventErrorCategory.ProviderTimeout); }
        catch (Exception error) when (IsOperational(error)) { throw new OpenAiTransportException(EventErrorCategory.ProviderUnavailable); }
    }

    private static async Task<Stream> ReadStreamAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try { return await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception error) when (IsOperational(error)) { throw new OpenAiTransportException(EventErrorCategory.ProviderUnavailable); }
    }

    private static async Task<int> ReadAsync(StreamReader reader, Memory<char> buffer, CancellationToken ct)
    {
        try { return await reader.ReadAsync(buffer, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception error) when (IsOperational(error)) { throw new OpenAiTransportException(EventErrorCategory.ProviderUnavailable); }
    }

    private static bool IsOperational(Exception error) =>
        error is not (OutOfMemoryException or StackOverflowException or AccessViolationException);

    private static async Task ThrowIfUnsuccessfulAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode) return;
        EventErrorCategory category = (int)response.StatusCode switch
        {
            401 or 403 => EventErrorCategory.ProviderAuthentication,
            408 => EventErrorCategory.ProviderTimeout,
            429 => EventErrorCategory.ProviderRateLimit,
            500 or 502 or 503 or 504 or 529 => EventErrorCategory.ProviderUnavailable,
            _ => EventErrorCategory.ProtocolConflict
        };
        TimeSpan? retryAfter = response.Headers.RetryAfter?.Delta;
        if (response.Headers.RetryAfter?.Date is { } retryDate)
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            retryAfter = retryDate > now ? retryDate - now : TimeSpan.Zero;
        }

        // A 429 also represents quota or billing exhaustion. Retry only a known temporary
        // rate-limit code; never retain or report the provider's error body.
        bool? retryable = null;
        if ((int)response.StatusCode == 429)
            retryable = await IsTemporaryRateLimitAsync(response, ct).ConfigureAwait(false);
        throw new OpenAiTransportException(category, retryable, retryAfter);
    }

    private static async Task<bool> IsTemporaryRateLimitAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            await using Stream stream = await ReadStreamAsync(response, ct).ConfigureAwait(false);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var buffer = new char[4096];
            var body = new StringBuilder();
            int read;
            while ((read = await ReadAsync(reader, buffer.AsMemory(), ct).ConfigureAwait(false)) > 0)
            {
                if (body.Length + read > 16_384) return false;
                body.Append(buffer, 0, read);
            }
            using JsonDocument document = JsonDocument.Parse(body.ToString());
            if (!document.RootElement.TryGetProperty("error", out JsonElement error) ||
                error.ValueKind != JsonValueKind.Object ||
                !error.TryGetProperty("type", out JsonElement type) || type.ValueKind != JsonValueKind.String ||
                type.GetString() != "rate_limit_error" ||
                !error.TryGetProperty("code", out JsonElement code) || code.ValueKind != JsonValueKind.String)
                return false;
            return code.GetString() is "rate_limit_exceeded" or "slow_down";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception error) when (IsOperational(error)) { return false; }
    }

    private static async Task<string> ReadBoundedAsync(StreamReader reader, CancellationToken ct)
    {
        var result = new StringBuilder();
        var buffer = new char[4096];
        int read;
        while ((read = await ReadAsync(reader, buffer.AsMemory(), ct).ConfigureAwait(false)) > 0)
        {
            result.Append(buffer, 0, read);
            if (result.Length > MaximumEventChars)
                throw new OpenAiTransportException(EventErrorCategory.ProtocolConflict);
        }
        return result.ToString();
    }

    private static async IAsyncEnumerable<string> ReadLinesAsync(StreamReader reader,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var line = new StringBuilder();
        var buffer = new char[4096];
        bool skipLineFeed = false;
        int read;
        while ((read = await ReadAsync(reader, buffer.AsMemory(), ct).ConfigureAwait(false)) > 0)
        {
            for (int index = 0; index < read; index++)
            {
                char current = buffer[index];
                if (skipLineFeed)
                {
                    skipLineFeed = false;
                    if (current == '\n') continue;
                }
                if (current is '\r' or '\n')
                {
                    skipLineFeed = current == '\r';
                    yield return line.ToString();
                    line.Clear();
                }
                else
                {
                    line.Append(current);
                    if (line.Length > MaximumEventChars)
                        throw new OpenAiTransportException(EventErrorCategory.ProtocolConflict);
                }
            }
        }
        if (line.Length > 0)
            yield return line.ToString();
    }

    public void Dispose() => client.Dispose();
}
