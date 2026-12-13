using System.Net;
using System.Net.Http;
using System.Net.WebSockets;

namespace MCPanel;

internal sealed partial class ExpressService
{
    internal static async Task BridgeAsync(HttpListenerContext context, HttpRequestMessage message, CancellationToken stop, int timeoutSeconds = 30, Action? connected = null)
    {
        using var upstream = new ClientWebSocket();
        upstream.Options.Proxy = null;
        upstream.Options.KeepAliveInterval = TimeSpan.FromSeconds(25);
        foreach (var header in message.Headers)
        {
            if (WebHeaderCollection.IsRestricted(header.Key) || header.Key.StartsWith("Sec-WebSocket-", StringComparison.OrdinalIgnoreCase)) continue;
            upstream.Options.SetRequestHeader(header.Key, string.Join(", ", header.Value));
        }
        var protocols = context.Request.Headers["Sec-WebSocket-Protocol"];
        if (protocols != null)
            foreach (var protocol in protocols.Split(',')) upstream.Options.AddSubProtocol(protocol.Trim());

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stop);
        using (var handshake = CancellationTokenSource.CreateLinkedTokenSource(stop))
        {
            handshake.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
            await upstream.ConnectAsync(new UriBuilder(message.RequestUri!) { Scheme = "ws" }.Uri, handshake.Token);
        }
        using var downstream = (await context.AcceptWebSocketAsync(upstream.SubProtocol)).WebSocket;
        connected?.Invoke();
        async Task Relay(WebSocket source, WebSocket destination)
        {
            var buffer = new ArraySegment<byte>(new byte[16384]);
            while (true)
            {
                var frame = await source.ReceiveAsync(buffer, lifetime.Token);
                if (frame.MessageType == WebSocketMessageType.Close)
                {
                    if (frame.CloseStatus is { } code && (int)code > 1001)
                        ExpressTelemetry.Socket(context.Request.LocalEndPoint.Port, $"关闭码 {(int)code}");
                    lifetime.CancelAfter(TimeSpan.FromSeconds(5));
                    await destination.CloseOutputAsync(frame.CloseStatus ?? WebSocketCloseStatus.NormalClosure,
                        frame.CloseStatusDescription, lifetime.Token);
                    return;
                }
                await destination.SendAsync(new ArraySegment<byte>(buffer.Array!, 0, frame.Count),
                    frame.MessageType, frame.EndOfMessage, lifetime.Token);
            }
        }
        var upload = Relay(downstream, upstream);
        var download = Relay(upstream, downstream);
        var first = await Task.WhenAny(upload, download);
        if (first.IsFaulted || first.IsCanceled) lifetime.Cancel();
        await Task.WhenAll(upload, download);
    }
}
