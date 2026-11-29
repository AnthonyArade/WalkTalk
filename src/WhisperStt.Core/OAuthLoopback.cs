using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace WhisperStt.Core;

// The browser half of an OAuth sign-in for a desktop app (Kick): the user approves the app on the
// service's page in their browser, which is then sent back to a small listener on this PC with the approval code.
// PKCE protects the code: only this app knows the verifier the service checks it against.
public static class OAuthLoopback
{
    public sealed record Pkce(string Verifier, string Challenge, string State);

    public static Pkce NewPkce()
    {
        var verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
        return new Pkce(verifier, Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))), Base64Url(RandomNumberGenerator.GetBytes(16)));
    }

    // Listens on prefix (e.g. "http://localhost:53134/kick/"), opens the approval page and waits for the browser to
    // come back to path with the code. Answers that don't carry this sign-in's state are refused and ignored.
    // fail turns a message into the service's own exception type.
    public static async Task<string> WaitForCodeAsync(string prefix, string path, string state, string approvalUrl,
        Action<string> openBrowser, string service, Func<string, Exception> fail, CancellationToken ct)
    {
        using var listener = new HttpListener();
        listener.Prefixes.Add(prefix);
        try
        {
            listener.Start();
        }
        catch (HttpListenerException ex)
        {
            throw fail($"Couldn't wait for {service}'s answer on {new Uri(prefix).Port} ({ex.Message.TrimEnd('.')}). Close the app using that port and try again.");
        }
        using var stop = ct.Register(listener.Stop);
        openBrowser(approvalUrl);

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
            if (context.Request.Url?.AbsolutePath != path)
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
                throw fail(error == "access_denied"
                    ? $"The sign-in was cancelled on {service}."
                    : $"{service} didn't complete the sign-in: {query["error_description"] ?? error}");
            }
            if (query["code"] is not { Length: > 0 } code)
            {
                Answer(context, 400, $"{service} sent no approval. Go back to WalkTalk and press Connect again.");
                continue;
            }
            Answer(context, 200, $"WalkTalk is connected to {service}. You can close this tab and go back to WalkTalk.");
            return code;
        }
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
