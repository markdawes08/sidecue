using System.Net.WebSockets;
using System.Text;
using Sidecue.Core.Contracts;
using Sidecue.Infrastructure.Transcription;
using Xunit;

namespace Sidecue.Infrastructure.Tests.Transcription;

public sealed class DeepgramResponseReaderTests
{
    private const int ResponseByteLimit = 256 * 1024;
    private const string SyntheticText = "synthetic fragment";
    private const string CloseReason = "synthetic close";

    [Theory]
    [InlineData(SyntheticText, WebSocketCloseStatus.NormalClosure, EventErrorCategory.ProviderUnavailable, true)]
    [InlineData("", WebSocketCloseStatus.NormalClosure, EventErrorCategory.ProviderUnavailable, true)]
    [InlineData(SyntheticText, WebSocketCloseStatus.PolicyViolation, EventErrorCategory.UnsupportedCapability, false)]
    public async Task PeerCloseDuringUnfinishedTextReportsSafeFailure(string fragment, WebSocketCloseStatus close,
        EventErrorCategory expected, bool retryable)
    {
        var ct = TestContext.Current.CancellationToken;
        using var socket = await CreateResponseAsync(false, close, ct, Encoding.UTF8.GetBytes(fragment));
        var error = await Assert.ThrowsAsync<DeepgramTransportException>(async () =>
            await DeepgramWebSocketConnectionFactory.ReadResponseAsync(socket, ct));

        Assert.Equal(expected, error.Category);
        Assert.Equal(retryable, error.Retryable);
        Assert.DoesNotContain(SyntheticText, error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(CloseReason, error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReturnsCompleteMultibyteTextBeforeNormalClose()
    {
        var ct = TestContext.Current.CancellationToken;
        byte[] text = "café"u8.ToArray();
        using var socket = await CreateResponseAsync(true, WebSocketCloseStatus.NormalClosure, ct,
            text[..^1], text[^1..]);

        Assert.Equal("café", await DeepgramWebSocketConnectionFactory.ReadResponseAsync(socket, ct));
        Assert.Null(await DeepgramWebSocketConnectionFactory.ReadResponseAsync(socket, ct));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task AppliesByteLimitAcrossFinalContinuation(int additionalBytes)
    {
        var ct = TestContext.Current.CancellationToken;
        using var socket = await CreateResponseAsync(true, WebSocketCloseStatus.NormalClosure, ct,
            new byte[ResponseByteLimit], new byte[additionalBytes]);

        if (additionalBytes == 0)
        {
            string? response = await DeepgramWebSocketConnectionFactory.ReadResponseAsync(socket, ct);
            Assert.NotNull(response);
            Assert.Equal(ResponseByteLimit, response.Length);
        }
        else
        {
            var error = await Assert.ThrowsAsync<DeepgramTransportException>(async () =>
                await DeepgramWebSocketConnectionFactory.ReadResponseAsync(socket, ct));
            Assert.Equal(EventErrorCategory.ProtocolConflict, error.Category);
            Assert.False(error.Retryable);
        }
    }

    // Generate real unmasked server frames, then play those bytes back to a client without a network.
    private static async Task<WebSocket> CreateResponseAsync(bool finishMessage, WebSocketCloseStatus close,
        CancellationToken ct, params byte[][] fragments)
    {
        using var frames = new MemoryStream();
        using var server = WebSocket.CreateFromStream(frames, isServer: true, subProtocol: null, Timeout.InfiniteTimeSpan);
        for (int i = 0; i < fragments.Length; i++)
        {
            bool endOfMessage = finishMessage && i == fragments.Length - 1;
            await server.SendAsync(fragments[i].AsMemory(), WebSocketMessageType.Text, endOfMessage, ct);
        }
        await server.CloseOutputAsync(close, CloseReason, ct);
        return WebSocket.CreateFromStream(new MemoryStream(frames.ToArray()), isServer: false, subProtocol: null,
            Timeout.InfiniteTimeSpan);
    }
}
