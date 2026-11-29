using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace WhisperStt.Core;

// Hears channel point redemptions on the user's own Twitch channel as they happen, over Twitch's EventSub WebSocket
// (no server needed): connect, subscribe within 10 seconds of the welcome, then receive notifications. Twitch sends
// keepalives; silence longer than the keepalive time means the connection is lost, so it connects again. A
// "reconnect" message moves to a new address and the subscription moves with it. Stops when disposed.
public sealed class TwitchRedemptions : IAsyncDisposable
{
    // Settable so tests can talk to a stand-in instead of Twitch.
    public static string WebSocketUrl { get; set; } = "wss://eventsub.wss.twitch.tv/ws";

    private readonly string _clientId;
    private readonly Func<Task<TwitchSession>> _session;   // the current sign-in, renewed when needed
    private readonly Func<Task<TwitchSession>> _renew;     // a fresh access token after Twitch refused one
    private readonly Action<string, string> _redeemed;     // reward title, viewer name
    private readonly Action<string> _status;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _running;

    public TwitchRedemptions(string clientId, Func<Task<TwitchSession>> session, Func<Task<TwitchSession>> renew,
        Action<string, string> redeemed, Action<string> status)
    {
        _clientId = clientId;
        _session = session;
        _renew = renew;
        _redeemed = redeemed;
        _status = status;
        _running = Task.Run(RunAsync);
    }

    private async Task RunAsync()
    {
        var ct = _stop.Token;
        string? url = null; // a reconnect address from Twitch, whose session already has the subscription
        while (!ct.IsCancellationRequested)
        {
            try
            {
                url = await ConnectionAsync(url, ct).ConfigureAwait(false);
                if (url is null)
                    await Task.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (TwitchException ex)
            {
                // Refused for good (not affiliate, no permission): say so, and try again much later.
                _status(ex.Message);
                url = null;
                await Wait(TimeSpan.FromMinutes(2), ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is WebSocketException or HttpRequestException or IOException or UnauthorizedAccessException or JsonException or TaskCanceledException)
            {
                _status("Lost Twitch for a moment, reconnecting…");
                url = null;
                await Wait(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
            }
        }
    }

    private static async Task Wait(TimeSpan time, CancellationToken ct)
    {
        try
        {
            await Task.Delay(time, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
    }

    // One connection. Returns Twitch's reconnect address when it asks to move, or null when the connection ended.
    private async Task<string?> ConnectionAsync(string? reconnectUrl, CancellationToken ct)
    {
        using var socket = new ClientWebSocket();
        await socket.ConnectAsync(new Uri(reconnectUrl ?? $"{WebSocketUrl}?keepalive_timeout_seconds=30"), ct).ConfigureAwait(false);
        var keepalive = TimeSpan.FromSeconds(30);
        while (!ct.IsCancellationRequested)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(keepalive + TimeSpan.FromSeconds(10));
            string text;
            try
            {
                text = await ReceiveAsync(socket, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return null; // silence: the connection is gone
            }
            if (text.Length == 0)
                return null; // closed by Twitch

            using var message = JsonDocument.Parse(text);
            var root = message.RootElement;
            var type = root.GetProperty("metadata").GetProperty("message_type").GetString();
            var payload = root.TryGetProperty("payload", out var p) ? p : default;
            switch (type)
            {
                case "session_welcome":
                    var session = payload.GetProperty("session");
                    if (session.TryGetProperty("keepalive_timeout_seconds", out var k) && k.TryGetInt32(out var seconds) && seconds > 0)
                        keepalive = TimeSpan.FromSeconds(seconds);
                    if (reconnectUrl is null)
                        await SubscribeAsync(session.GetProperty("id").GetString()!, ct).ConfigureAwait(false);
                    _status("Listening for redemptions");
                    break;
                case "session_reconnect":
                    return payload.GetProperty("session").GetProperty("reconnect_url").GetString();
                case "notification":
                    var e = payload.GetProperty("event");
                    var title = e.TryGetProperty("reward", out var reward) && reward.TryGetProperty("title", out var t) ? t.GetString() ?? "" : "";
                    var viewer = e.TryGetProperty("user_name", out var name) ? name.GetString() ?? "" : "";
                    _redeemed(title, viewer);
                    break;
                case "revocation":
                    throw new TwitchException("Twitch stopped sharing redemptions (the permission was taken back). Connect Twitch again.");
            }
        }
        return null;
    }

    private async Task SubscribeAsync(string sessionId, CancellationToken ct)
    {
        var session = await _session().ConfigureAwait(false);
        try
        {
            await TwitchApi.SubscribeRedemptionsAsync(_clientId, session, sessionId, ct).ConfigureAwait(false);
        }
        catch (UnauthorizedAccessException)
        {
            await TwitchApi.SubscribeRedemptionsAsync(_clientId, await _renew().ConfigureAwait(false), sessionId, ct).ConfigureAwait(false);
        }
    }

    private static async Task<string> ReceiveAsync(ClientWebSocket socket, CancellationToken ct)
    {
        var buffer = new byte[8192];
        using var text = new MemoryStream();
        while (true)
        {
            var result = await socket.ReceiveAsync(buffer, ct).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close)
                return "";
            text.Write(buffer, 0, result.Count);
            if (result.EndOfMessage)
                return Encoding.UTF8.GetString(text.ToArray());
        }
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        try
        {
            await _running.ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
        _stop.Dispose();
    }
}
