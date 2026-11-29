using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace WhisperStt.Core;

// A signed-in Kick user. The refresh token gets a new access token without asking the user again.
public sealed record KickSession(string AccessToken, string RefreshToken, DateTime ExpiresAt, long UserId, string Name);

// A problem Kick reported, in words that can be shown to the user.
public sealed class KickException(string message, bool signInLost = false) : Exception(message)
{
    // True when the user has to connect again (the sign-in was revoked or expired for good).
    public bool SignInLost { get; } = signInLost;
}

// Kick sign-in (OAuth 2.1 authorization code with PKCE, approved in the user's browser and sent back to a small
// listener on this PC) and the public API: the user, their channel, whether it is live, and chat messages.
// Kick asks for the app's client secret when the sign-in is completed and renewed, so WalkTalk's Kick app ID and
// secret are built into WalkTalk (from kick-app.props, which isn't in the public repository).
public static class KickApi
{
    public const string Scopes = "user:read channel:read chat:write";
    public const int MaxMessageLength = 500;

    // Where Kick sends the browser back after the approval. It must be registered exactly so in the Kick app.
    public const int RedirectPort = 53134;
    public const string RedirectPath = "/kick/callback";
    public static string RedirectUri => $"http://localhost:{RedirectPort}{RedirectPath}";

    // Settable so tests can talk to a stand-in instead of Kick.
    public static string AuthBase { get; set; } = "https://id.kick.com";
    public static string ApiBase { get; set; } = "https://api.kick.com/public/v1";
    public static string ClientId { get; set; } = BuiltIn("KickClientId");
    public static string ClientSecret { get; set; } = BuiltIn("KickClientSecret");

    // False in a build made without kick-app.props: the Kick card then says so instead of failing at Kick.
    public static bool IsAvailable => ClientId.Length > 0 && ClientSecret.Length > 0;

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };

    private static string BuiltIn(string key) =>
        typeof(KickApi).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == key)?.Value?.Trim() ?? "";

    // Opens Kick's approval page (through openBrowser, with the address) and waits for the browser to come back
    // with the approval, then completes the sign-in. Cancel the token to give up.
    public static async Task<KickSession> SignInAsync(Action<string> openBrowser, CancellationToken ct = default)
    {
        if (!IsAvailable)
            throw new KickException("This build of WalkTalk has no Kick app set up.");
        var verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
        var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var state = Base64Url(RandomNumberGenerator.GetBytes(16));
        var url = $"{AuthBase}/oauth/authorize?response_type=code&client_id={Uri.EscapeDataString(ClientId)}" +
                  $"&redirect_uri={Uri.EscapeDataString(RedirectUri)}&scope={Uri.EscapeDataString(Scopes)}" +
                  $"&code_challenge={challenge}&code_challenge_method=S256&state={state}";

        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://localhost:{RedirectPort}/kick/");
        try
        {
            listener.Start();
        }
        catch (HttpListenerException ex)
        {
            throw new KickException($"Couldn't wait for Kick's answer on port {RedirectPort} ({ex.Message.TrimEnd('.')}). Close the app using it and try again.");
        }
        using var stop = ct.Register(listener.Stop);
        openBrowser(url);

        string code;
        while (true)
        {
            HttpListenerContext context;
            try
            {
                context = await listener.GetContextAsync().ConfigureAwait(false);
            }
            catch (Exception) when (ct.IsCancellationRequested)
            {
                throw new OperationCanceledException(ct);
            }
            var query = context.Request.QueryString;
            if (context.Request.Url?.AbsolutePath != RedirectPath)
            {
                Answer(context, 404, "Not found.");
                continue;
            }
            if (query["state"] != state)
            {
                Answer(context, 400, "This sign-in isn't the one WalkTalk started. Go back to WalkTalk and press Connect again.");
                continue; // keep waiting for the real one
            }
            if (query["error"] is { Length: > 0 } error)
            {
                Answer(context, 200, "WalkTalk wasn't allowed. You can close this tab.");
                throw new KickException(error == "access_denied"
                    ? "The sign-in was cancelled on Kick."
                    : $"Kick didn't complete the sign-in: {query["error_description"] ?? error}");
            }
            if (query["code"] is not { Length: > 0 } got)
            {
                Answer(context, 400, "Kick sent no approval. Go back to WalkTalk and press Connect again.");
                continue;
            }
            Answer(context, 200, "WalkTalk is connected to Kick. You can close this tab and go back to WalkTalk.");
            code = got;
            break;
        }

        using var response = await PostFormAsync($"{AuthBase}/oauth/token", ct, ("grant_type", "authorization_code"), ("code", code),
            ("client_id", ClientId), ("client_secret", ClientSecret), ("redirect_uri", RedirectUri), ("code_verifier", verifier)).ConfigureAwait(false);
        var json = await ReadAsync(response, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new KickException($"Kick didn't complete the sign-in: {Message(json)}");
        return await SessionFromAsync(json, null, ct).ConfigureAwait(false);
    }

    public static async Task<KickSession> RefreshAsync(KickSession session, CancellationToken ct = default)
    {
        using var response = await PostFormAsync($"{AuthBase}/oauth/token", ct, ("grant_type", "refresh_token"),
            ("refresh_token", session.RefreshToken), ("client_id", ClientId), ("client_secret", ClientSecret)).ConfigureAwait(false);
        var json = await ReadAsync(response, ct).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized)
            throw new KickException("Your Kick sign-in is no longer valid. Connect again.", signInLost: true);
        if (!response.IsSuccessStatusCode)
            throw new KickException($"Kick couldn't renew the sign-in: {Message(json)}");
        return await SessionFromAsync(json, session, ct).ConfigureAwait(false);
    }

    // The numeric ID of a channel, from the name in its address (kick.com/<name>).
    public static async Task<long> FindChannelAsync(KickSession session, string slug, CancellationToken ct = default)
    {
        var channel = await ChannelAsync(session, $"slug={Uri.EscapeDataString(slug.ToLowerInvariant())}", ct).ConfigureAwait(false)
            ?? throw new KickException($"There is no Kick channel called \"{slug}\".");
        return channel.TryGetProperty("broadcaster_user_id", out var id) && id.TryGetInt64(out var value)
            ? value
            : throw new KickException($"Kick didn't say which channel \"{slug}\" is.");
    }

    // Whether a channel is live right now.
    public static async Task<bool> IsLiveAsync(KickSession session, long broadcasterId, CancellationToken ct = default)
    {
        var channel = await ChannelAsync(session, $"broadcaster_user_id={broadcasterId}", ct).ConfigureAwait(false);
        return channel is { } c && c.TryGetProperty("stream", out var stream) && stream.ValueKind == JsonValueKind.Object &&
               stream.TryGetProperty("is_live", out var live) && live.ValueKind == JsonValueKind.True;
    }

    public static async Task SendMessageAsync(KickSession session, long broadcasterId, string message, CancellationToken ct = default)
    {
        message = Shorten(message);
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{ApiBase}/chat")
        {
            Content = JsonContent.Create(new { type = "user", broadcaster_user_id = broadcasterId, content = message })
        };
        using var response = await SendAsync(request, session, ct).ConfigureAwait(false);
        var json = await ReadAsync(response, ct).ConfigureAwait(false);
        Check(response, json);
        if (json.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object &&
            data.TryGetProperty("is_sent", out var sent) && sent.ValueKind == JsonValueKind.False)
            throw new KickException("Kick didn't post it (slow mode, followers-only chat, or a filtered word).");
    }

    // Tells Kick to forget the sign-in. Best effort: the local copy is deleted either way.
    public static async Task SignOutAsync(KickSession session)
    {
        try
        {
            using var _ = await Http.PostAsync($"{AuthBase}/oauth/revoke?token={Uri.EscapeDataString(session.RefreshToken)}&token_hint_type=refresh_token", null).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
        }
    }

    // Kick allows 500 characters as people see them (an emoji is one), and 2048 bytes.
    public static string Shorten(string message)
    {
        var info = new StringInfo(message);
        if (info.LengthInTextElements > MaxMessageLength)
            message = info.SubstringByTextElements(0, MaxMessageLength - 1) + "…";
        while (Encoding.UTF8.GetByteCount(message) > 2048)
        {
            var shorter = new StringInfo(message.TrimEnd('…'));
            message = shorter.SubstringByTextElements(0, shorter.LengthInTextElements - 1) + "…";
        }
        return message;
    }

    // The token says nothing about who signed in; the users endpoint does (the user the token belongs to).
    private static async Task<KickSession> SessionFromAsync(JsonElement token, KickSession? previous, CancellationToken ct)
    {
        var access = token.GetProperty("access_token").GetString()!;
        // A refresh can leave the refresh token as it was; keep the old one then.
        var refresh = token.TryGetProperty("refresh_token", out var r) && r.GetString() is { Length: > 0 } newRefresh ? newRefresh : previous?.RefreshToken ?? "";
        var expires = DateTime.UtcNow.AddSeconds(token.TryGetProperty("expires_in", out var e) && e.TryGetInt32(out var s) ? s : 3600);
        if (previous is not null)
            return previous with { AccessToken = access, RefreshToken = refresh, ExpiresAt = expires };

        var signedIn = new KickSession(access, refresh, expires, 0, "");
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{ApiBase}/users");
        using var response = await SendAsync(request, signedIn, ct).ConfigureAwait(false);
        var json = await ReadAsync(response, ct).ConfigureAwait(false);
        Check(response, json);
        if (!json.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array || data.GetArrayLength() == 0)
            throw new KickException("Kick signed in but wouldn't say who.");
        var user = data[0];
        return signedIn with
        {
            UserId = user.TryGetProperty("user_id", out var id) && id.TryGetInt64(out var userId) ? userId : 0,
            Name = user.TryGetProperty("name", out var name) ? name.GetString() ?? "" : ""
        };
    }

    private static async Task<JsonElement?> ChannelAsync(KickSession session, string query, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{ApiBase}/channels?{query}");
        using var response = await SendAsync(request, session, ct).ConfigureAwait(false);
        var json = await ReadAsync(response, ct).ConfigureAwait(false);
        Check(response, json);
        return json.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array && data.GetArrayLength() > 0 ? data[0] : null;
    }

    private static Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, KickSession session, CancellationToken ct)
    {
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return Http.SendAsync(request, ct);
    }

    private static Task<HttpResponseMessage> PostFormAsync(string url, CancellationToken ct, params (string Key, string Value)[] fields) =>
        Http.PostAsync(url, new FormUrlEncodedContent(fields.Select(f => new KeyValuePair<string, string>(f.Key, f.Value))), ct);

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        try
        {
            using var document = JsonDocument.Parse(text.Length == 0 ? "{}" : text);
            return document.RootElement.ValueKind == JsonValueKind.Object ? document.RootElement.Clone() : Empty();
        }
        catch (JsonException)
        {
            return Empty(); // an error page instead of JSON
        }
    }

    private static JsonElement Empty()
    {
        using var empty = JsonDocument.Parse("{}");
        return empty.RootElement.Clone();
    }

    private static string Message(JsonElement json)
    {
        foreach (var key in new[] { "message", "error_description", "error" })
            if (json.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text)
                return text;
        return "no details given";
    }

    private static void Check(HttpResponseMessage response, JsonElement json)
    {
        if (response.IsSuccessStatusCode)
            return;
        throw response.StatusCode switch
        {
            // 401 is the caller's cue to renew the access token and try once more.
            HttpStatusCode.Unauthorized => new UnauthorizedAccessException(Message(json)),
            HttpStatusCode.Forbidden => new KickException("You aren't allowed to write in that channel's chat (banned, timed out, or the chat is restricted)."),
            HttpStatusCode.TooManyRequests => new KickException("Kick is limiting how fast you can post. Wait a few seconds."),
            HttpStatusCode.NotFound => new KickException("Kick couldn't find that channel."),
            _ => new KickException($"Kick refused it: {Message(json)}")
        };
    }

    private static void Answer(HttpListenerContext context, int status, string text)
    {
        try
        {
            var page = Encoding.UTF8.GetBytes(
                $"<!doctype html><meta charset=\"utf-8\"><title>WalkTalk</title><body style=\"font-family:Segoe UI,sans-serif;background:#1f1f1f;color:#eee;display:grid;place-items:center;height:90vh\"><p style=\"font-size:18px\">{WebUtility.HtmlEncode(text)}</p></body>");
            context.Response.StatusCode = status;
            context.Response.ContentType = "text/html; charset=utf-8";
            context.Response.ContentLength64 = page.Length;
            context.Response.OutputStream.Write(page);
            context.Response.Close();
        }
        catch (Exception ex) when (ex is HttpListenerException or IOException or ObjectDisposedException)
        {
        }
    }

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
