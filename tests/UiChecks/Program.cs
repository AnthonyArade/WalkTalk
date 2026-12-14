using System.IO;
using System.Net;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using WhisperStt.Core;
using WhisperStt.Core.Training;
using WhisperStt.Desktop;
using WhisperStt.Desktop.Services;
using WhisperStt.Desktop.ViewModels;

// Drives the real window, off-screen, on a sandbox copy of the recordings and the voice model, and saves
// screenshots. It never reads or writes the user's own settings, sign-in, recordings or voice model.
//
// Usage: UiChecks <sandbox folder> <folder with a copy of the recordings> <screenshot folder> [mode]
//   <sandbox folder>\models must hold a copy of ggml-voice.bin and ggml-voice.json for every mode but "train".
//   (no mode)  the sentence share, Review in the transcript, the list of corrections
//   learn      the same, then teaches the corrections to the voice model (about 2 min)
//   dialogs    opens every dialog, closes them with a click outside, and opens the microphone for a moment
//   train      a full training (about 10 min)
//   worc       says the hardest sentence again, reviews it and teaches it (needs a "…orcestershire…" recording)
//   readme     takes the README's screenshots (dark theme, example words)
//   twitchrenew  the Twitch sign-in: renewed by itself, renewed once when several parts of WalkTalk need it at the
//              same moment (Twitch's renewal keys work once), and only lost when Twitch really refuses it
//   kickrenew  the same for the Kick sign-in
//   myvoice    "Only my voice": the switch, the download, and speech of the user and of others (args[4]: a folder with
//              WAV files of other voices) sent through the live path in place of the microphone
//   censor     "Censor slurs" in the word replacements: the words, the innocent phrases, languages, saving, the dialog
//   import     imports a Curses template (args[4]: the .cursestmp file), adds an avatar and plays it in the preview
public static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        // Never work on the user's own settings, sign-in, recordings or voice model.
        var sandbox = args[0];
        var voice = Path.Combine(sandbox, "voice", "en");
        if (Directory.Exists(voice))
            Directory.Delete(voice, recursive: true);
        Directory.CreateDirectory(voice);
        foreach (var file in Directory.GetFiles(args[1]))
            File.Copy(file, Path.Combine(voice, Path.GetFileName(file)));
        StateStore.FilePath = Path.Combine(sandbox, "desktop-state.json");
        TwitchTokenStore.FilePath = Path.Combine(sandbox, "twitch-sign-in.bin");
        KickTokenStore.FilePath = Path.Combine(sandbox, "kick-sign-in.bin");
        ErrorLog.FilePath = Path.Combine(sandbox, "walktalk.log");
        File.Delete(ErrorLog.FilePath);
        KickApi.AuthBase = "http://127.0.0.1:9/kick";
        KickApi.ApiBase = "http://127.0.0.1:9/kick/public/v1";
        VoiceDataset.Root = Path.Combine(sandbox, "voice");
        PersonalModel.Directory = Path.Combine(sandbox, "models");
        ModelCatalog.SpeakerModelPath = Path.Combine(sandbox, "models", "speaker.onnx");
        WhisperStt.Core.Obs.GoogleFonts.Directory = Path.Combine(sandbox, "fonts");
        WhisperStt.Core.Obs.OverlayImages.Directory = Path.Combine(sandbox, "overlay-images");
        ObsViewModel.PreviewDataFolder = Path.Combine(sandbox, "webview");
        VrChatChatbox.Endpoint = new IPEndPoint(IPAddress.Loopback, 9123);
        // The README shows VRChat's real port; the card stays off, so nothing is sent.
        if (args.Length > 3 && args[3] == "readme")
            VrChatChatbox.Endpoint = new IPEndPoint(IPAddress.Loopback, 9000);
        TwitchApi.AuthBase = "http://127.0.0.1:9/oauth2";
        TwitchApi.ApiBase = "http://127.0.0.1:9/helix";
        File.Delete(StateStore.FilePath);
        // The OBS check runs on its own port, so a WalkTalk already serving the overlay on 7480 is left alone.
        if (args.Length > 3 && args[3] is "obs" or "picker")
            File.WriteAllText(StateStore.FilePath, "{ \"ObsPort\": 7491 }");
        if (args.Length > 3 && args[3] == "import")
            File.WriteAllText(StateStore.FilePath, "{ \"ObsPort\": 7493 }");
        File.Delete(PersonalModel.CandidatePath);
        // The stream check: a stand-in for Twitch's API that says live or offline, a made-up sign-in, and an
        // OBS text template switched on (on its own port).
        var streamCheck = args.Length > 3 && args[3] == "stream";
        var streamLive = false;
        var streamAsks = 0;
        var streamBroken = false;
        if (streamCheck)
        {
            File.WriteAllText(StateStore.FilePath, "{ \"ObsPort\": 7492, \"ObsCanvases\": [ { \"Id\": \"s1\", \"IsOn\": true } ] }");
            TwitchTokenStore.Save(new TwitchSession("access", "refresh", DateTime.UtcNow.AddHours(4), "4242", "tester"));
            TwitchApi.ApiBase = "http://127.0.0.1:9131/helix";
            var fake = new HttpListener();
            fake.Prefixes.Add("http://127.0.0.1:9131/helix/");
            fake.Start();
            _ = Task.Run(async () =>
            {
                while (fake.IsListening)
                {
                    var context = await fake.GetContextAsync();
                    streamAsks++;
                    var ok = context.Request.Url!.AbsolutePath == "/helix/streams" && context.Request.QueryString["user_id"] == "4242" &&
                             context.Request.Headers["Authorization"] == "Bearer access";
                    var body = System.Text.Encoding.UTF8.GetBytes(!ok ? "{\"message\":\"wrong request\"}"
                        : streamLive ? "{\"data\":[{\"id\":\"1\",\"user_id\":\"4242\",\"type\":\"live\"}]}" : "{\"data\":[]}");
                    if (streamBroken) { ok = false; body = System.Text.Encoding.UTF8.GetBytes("{\"message\":\"server error\"}"); }
                    context.Response.StatusCode = streamBroken ? 500 : ok ? 200 : 400;
                    context.Response.ContentType = "application/json";
                    await context.Response.OutputStream.WriteAsync(body);
                    context.Response.Close();
                }
            });
        }
        // The Twitch sign-in check: a stand-in for Twitch that, like the real one, accepts each renewal key only once.
        var renewCheck = args.Length > 3 && args[3] == "twitchrenew";
        var validRefresh = new HashSet<string> { "r0" };
        var validAccess = new HashSet<string>();
        int renewals = 0, refused = 0, posted = 0, renewNumber = 0;
        var tokenDown = false;
        if (renewCheck)
        {
            TwitchTokenStore.Save(new TwitchSession("a0", "r0", DateTime.UtcNow.AddHours(-30), "4242", "tester"));
            TwitchApi.AuthBase = "http://127.0.0.1:9151/oauth2";
            TwitchApi.ApiBase = "http://127.0.0.1:9151/helix";
            var fake = new HttpListener();
            fake.Prefixes.Add("http://127.0.0.1:9151/");
            fake.Start();
            _ = Task.Run(async () =>
            {
                while (fake.IsListening)
                {
                    var context = await fake.GetContextAsync();
                    _ = Task.Run(async () =>
                    {
                        var request = context.Request;
                        var path = request.Url!.AbsolutePath;
                        var body = await new StreamReader(request.InputStream).ReadToEndAsync();
                        var form = System.Web.HttpUtility.ParseQueryString(body);
                        var token = (request.Headers["Authorization"] ?? "").Split(' ').Last();
                        int status = 200;
                        string reply;
                        if (path == "/oauth2/token" && tokenDown)
                        {
                            status = 500;
                            reply = "{\"message\":\"server error\"}";
                        }
                        else                         if (path == "/oauth2/token" && form["grant_type"] == "refresh_token")
                        {
                            bool ok;
                            string n = "";
                            lock (validRefresh)
                            {
                                ok = validRefresh.Remove(form["refresh_token"] ?? "");
                                if (ok) { n = (++renewNumber).ToString(); validRefresh.Add("r" + n); validAccess.Add("a" + n); renewals++; }
                                else refused++;
                            }
                            await Task.Delay(300);   // the network: another part of WalkTalk can ask meanwhile
                            if (ok) reply = $"{{\"access_token\":\"a{n}\",\"refresh_token\":\"r{n}\",\"expires_in\":14400}}";
                            else { status = 400; reply = "{\"status\":400,\"message\":\"Invalid refresh token\"}"; }
                        }
                        else if (path == "/oauth2/validate")
                            reply = "{\"user_id\":\"4242\",\"login\":\"tester\"}";
                        else if (!validAccess.Contains(token))
                        {
                            status = 401;
                            reply = "{\"message\":\"Invalid OAuth token\"}";
                        }
                        else if (path == "/helix/chat/messages")
                        {
                            Interlocked.Increment(ref posted);
                            reply = "{\"data\":[{\"message_id\":\"m\",\"is_sent\":true}]}";
                        }
                        else
                            reply = "{\"data\":[]}";
                        var bytes = System.Text.Encoding.UTF8.GetBytes(reply);
                        context.Response.StatusCode = status;
                        context.Response.ContentType = "application/json";
                        await context.Response.OutputStream.WriteAsync(bytes);
                        context.Response.Close();
                    });
                }
            });
        }
        // The Kick sign-in check: a stand-in for Kick that, like Twitch, accepts each renewal key only once.
        var kickRenewCheck = args.Length > 3 && args[3] == "kickrenew";
        var k_validRefresh = new HashSet<string> { "r0" };
        var k_validAccess = new HashSet<string>();
        int k_renewals = 0, k_refused = 0, k_posted = 0, k_renewNumber = 0;
        var k_tokenDown = false;
        if (kickRenewCheck)
        {
            KickTokenStore.Save(new KickSession("a0", "r0", DateTime.UtcNow.AddHours(-30), 4242, "tester"));
            KickApi.ClientId = "test-id";
            KickApi.ClientSecret = "test-secret";
            KickApi.AuthBase = "http://127.0.0.1:9161";
            KickApi.ApiBase = "http://127.0.0.1:9161/public/v1";
            var fake = new HttpListener();
            fake.Prefixes.Add("http://127.0.0.1:9161/");
            fake.Start();
            _ = Task.Run(async () =>
            {
                while (fake.IsListening)
                {
                    var context = await fake.GetContextAsync();
                    _ = Task.Run(async () =>
                    {
                        var request = context.Request;
                        var path = request.Url!.AbsolutePath;
                        var body = await new StreamReader(request.InputStream).ReadToEndAsync();
                        var form = System.Web.HttpUtility.ParseQueryString(body);
                        var token = (request.Headers["Authorization"] ?? "").Split(' ').Last();
                        int status = 200;
                        string reply;
                        if (path == "/oauth/token" && k_tokenDown)
                        {
                            status = 500;
                            reply = "{\"message\":\"server error\"}";
                        }
                        else                         if (path == "/oauth/token" && form["grant_type"] == "refresh_token")
                        {
                            bool ok;
                            string n = "";
                            lock (k_validRefresh)
                            {
                                ok = k_validRefresh.Remove(form["refresh_token"] ?? "");
                                if (ok) { n = (++k_renewNumber).ToString(); k_validRefresh.Add("r" + n); k_validAccess.Add("a" + n); k_renewals++; }
                                else k_refused++;
                            }
                            await Task.Delay(300);   // the network: another part of WalkTalk can ask meanwhile
                            if (ok) reply = $"{{\"access_token\":\"a{n}\",\"refresh_token\":\"r{n}\",\"expires_in\":14400}}";
                            else { status = 400; reply = "{\"status\":400,\"message\":\"Invalid refresh token\"}"; }
                        }
                                                else if (!k_validAccess.Contains(token))
                        {
                            status = 401;
                            reply = "{\"message\":\"Invalid OAuth token\"}";
                        }
                        else if (path == "/public/v1/chat")
                        {
                            Interlocked.Increment(ref k_posted);
                            reply = "{\"data\":{\"is_sent\":true}}";
                        }
                        else
                            reply = "{\"data\":[{\"broadcaster_user_id\":4242,\"slug\":\"tester\",\"stream\":{\"is_live\":false}}]}";
                        var bytes = System.Text.Encoding.UTF8.GetBytes(reply);
                        context.Response.StatusCode = status;
                        context.Response.ContentType = "application/json";
                        await context.Response.OutputStream.WriteAsync(bytes);
                        context.Response.Close();
                    });
                }
            });
        }
        // The Kick check: a stand-in for Kick's sign-in and API that checks what a real one would (the client
        // secret, the PKCE proof, the token), a made-up Kick app, and an OBS text template on (on its own port).
        var kickCheck = args.Length > 3 && args[3] == "kick";
        var kickLive = false;
        var kickNotSent = false;
        var kickExpireOnce = false;
        string kickChallenge = "";
        var kickChat = new List<string>();
        var kickLog = new List<string>();
        if (kickCheck)
        {
            File.WriteAllText(StateStore.FilePath, "{ \"ObsPort\": 7494, \"ObsCanvases\": [ { \"Id\": \"k1\", \"IsOn\": true } ] }");
            KickApi.AuthBase = "http://127.0.0.1:9141";
            KickApi.ApiBase = "http://127.0.0.1:9141/public/v1";
            KickApi.ClientId = "test-id";
            KickApi.ClientSecret = "test-secret";
            var fake = new HttpListener();
            fake.Prefixes.Add("http://127.0.0.1:9141/");
            fake.Start();
            var access = "kick-access";
            _ = Task.Run(async () =>
            {
                while (fake.IsListening)
                {
                    var context = await fake.GetContextAsync();
                    var request = context.Request;
                    var path = request.Url!.AbsolutePath;
                    var body = await new StreamReader(request.InputStream).ReadToEndAsync();
                    var form = System.Web.HttpUtility.ParseQueryString(request.ContentType?.StartsWith("application/x-www-form-urlencoded") == true ? body : "");
                    var bearer = request.Headers["Authorization"];
                    int status = 200;
                    string reply;
                    lock (kickLog) kickLog.Add($"{request.HttpMethod} {path}{request.Url.Query}");
                    if (path == "/oauth/token" && form["grant_type"] == "authorization_code")
                    {
                        var proof = Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(form["code_verifier"] ?? "")))
                            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
                        var ok = form["client_id"] == "test-id" && form["client_secret"] == "test-secret" && form["code"] == "the-code" &&
                                 proof == kickChallenge && form["redirect_uri"] == KickApi.RedirectUri;
                        status = ok ? 200 : 400;
                        reply = ok ? "{\"access_token\":\"kick-access\",\"refresh_token\":\"kick-refresh\",\"expires_in\":3600,\"token_type\":\"Bearer\",\"scope\":\"user:read channel:read chat:write\"}"
                                   : "{\"message\":\"bad code exchange\"}";
                    }
                    else if (path == "/oauth/token" && form["grant_type"] == "refresh_token")
                    {
                        var ok = form["refresh_token"] == "kick-refresh" && form["client_secret"] == "test-secret";
                        if (ok) access = "kick-access-2";
                        status = ok ? 200 : 400;
                        reply = ok ? "{\"access_token\":\"kick-access-2\",\"expires_in\":3600,\"token_type\":\"Bearer\"}" : "{\"message\":\"bad refresh\"}";
                    }
                    else if (path == "/oauth/revoke") reply = "OK";
                    else if (bearer != $"Bearer {access}" || (kickExpireOnce && path == "/public/v1/chat"))
                    {
                        kickExpireOnce = false;
                        status = 401;
                        reply = "{\"message\":\"Unauthorized\"}";
                    }
                    else if (path == "/public/v1/users") reply = "{\"data\":[{\"user_id\":777,\"name\":\"tester\",\"email\":\"\"}],\"message\":\"OK\"}";
                    else if (path == "/public/v1/channels" && request.QueryString["slug"] == "other") reply = "{\"data\":[{\"broadcaster_user_id\":888,\"slug\":\"other\"}]}";
                    else if (path == "/public/v1/channels" && request.QueryString["slug"] is not null) reply = "{\"data\":[]}";
                    else if (path == "/public/v1/channels" && request.QueryString["broadcaster_user_id"] == "777")
                        reply = $"{{\"data\":[{{\"broadcaster_user_id\":777,\"slug\":\"tester\",\"stream\":{{\"is_live\":{(kickLive ? "true" : "false")},\"key\":\"secret-key\"}}}}]}}";
                    else if (path == "/public/v1/chat" && request.HttpMethod == "POST")
                    {
                        lock (kickChat) kickChat.Add(body);
                        reply = $"{{\"data\":{{\"is_sent\":{(kickNotSent ? "false" : "true")},\"message_id\":\"00000000-0000-0000-0000-000000000001\"}},\"message\":\"OK\"}}";
                    }
                    else { status = 404; reply = "{\"message\":\"not found\"}"; }
                    var bytes = System.Text.Encoding.UTF8.GetBytes(reply);
                    context.Response.StatusCode = status;
                    context.Response.ContentType = "application/json";
                    await context.Response.OutputStream.WriteAsync(bytes);
                    context.Response.Close();
                }
            });
            // The "browser": a wrong answer first (another sign-in's state), then Kick's real answer.
            KickViewModel.OpenBrowser = url => _ = Task.Run(async () =>
            {
                var query = System.Web.HttpUtility.ParseQueryString(new Uri(url).Query);
                kickChallenge = query["code_challenge"] ?? "";
                lock (kickLog) kickLog.Add($"browser opened: scope=\"{query["scope"]}\" method={query["code_challenge_method"]} redirect={query["redirect_uri"]}");
                using var browser = new System.Net.Http.HttpClient();
                var wrong = await browser.GetAsync($"{query["redirect_uri"]}?code=stolen&state=not-the-one");
                lock (kickLog) kickLog.Add($"wrong state answered {(int)wrong.StatusCode}");
                var page = await browser.GetStringAsync($"{query["redirect_uri"]}?code=the-code&state={query["state"]}");
                lock (kickLog) kickLog.Add($"browser shows: {System.Text.RegularExpressions.Regex.Match(page, "<p[^>]*>(.*?)</p>").Groups[1].Value}");
            });
        }
        // The Funny check: stand-ins for Twitch's EventSub WebSocket (and its subscription call) and Kick's redemption
        // list, with made-up sign-ins for both.
        var funnyCheck = args.Length > 3 && args[3] == "funny";
        var funnyLog = new List<string>();
        var eventSockets = new List<System.Net.WebSockets.WebSocket>();
        var kickRedemptions = new List<string>(); // JSON redemption objects shown as pending
        if (funnyCheck)
        {
            File.WriteAllText(StateStore.FilePath, "{ \"ObsPort\": 7497 }");
            TwitchTokenStore.Save(new TwitchSession("access", "refresh", DateTime.UtcNow.AddHours(4), "4242", "tester"));
            KickTokenStore.Save(new KickSession("kick-access", "kick-refresh", DateTime.UtcNow.AddHours(4), 777, "tester"));
            TwitchApi.ApiBase = "http://127.0.0.1:9161/helix";
            TwitchRedemptions.WebSocketUrl = "ws://127.0.0.1:9161/ws";
            KickApi.ApiBase = "http://127.0.0.1:9161/public/v1";
            KickViewModel.RedemptionCheckInterval = TimeSpan.FromMilliseconds(300);
            var fake = new HttpListener();
            fake.Prefixes.Add("http://127.0.0.1:9161/");
            fake.Start();
            _ = Task.Run(async () =>
            {
                while (fake.IsListening)
                {
                    var context = await fake.GetContextAsync();
                    var request = context.Request;
                    var path = request.Url!.AbsolutePath;
                    if (request.IsWebSocketRequest)
                    {
                        var ws = (await context.AcceptWebSocketAsync(null)).WebSocket;
                        lock (eventSockets) eventSockets.Add(ws);
                        lock (funnyLog) funnyLog.Add($"websocket connected at {path}{request.Url.Query}");
                        var welcome = $"{{\"metadata\":{{\"message_id\":\"w\",\"message_type\":\"session_welcome\"}},\"payload\":{{\"session\":{{\"id\":\"session-{path.Trim('/')}\",\"keepalive_timeout_seconds\":30}}}}}}";
                        await ws.SendAsync(System.Text.Encoding.UTF8.GetBytes(welcome), System.Net.WebSockets.WebSocketMessageType.Text, true, default);
                        _ = Task.Run(async () => { var b = new byte[1024]; try { while (ws.State == System.Net.WebSockets.WebSocketState.Open) await ws.ReceiveAsync(b, default); } catch { } });
                        continue;
                    }
                    var body = await new StreamReader(request.InputStream).ReadToEndAsync();
                    int status = 200;
                    string reply = "{}";
                    if (path == "/helix/eventsub/subscriptions")
                    {
                        lock (funnyLog) funnyLog.Add($"subscribe: {body}");
                        status = request.Headers["Authorization"] == "Bearer access" ? 202 : 401;
                    }
                    else if (path == "/public/v1/channels/rewards/redemptions")
                    {
                        var wanted = request.QueryString["status"];
                        lock (kickRedemptions)
                            reply = wanted == "pending"
                                ? $"{{\"data\":[{{\"reward\":{{\"id\":\"r\",\"title\":\"UwU mode\",\"cost\":100}},\"redemptions\":[{string.Join(",", kickRedemptions)}]}}],\"message\":\"OK\"}}"
                                : "{\"data\":[],\"message\":\"OK\"}";
                    }
                    else if (path == "/public/v1/users") reply = $"{{\"data\":[{{\"user_id\":{request.QueryString["id"]},\"name\":\"kickfan\"}}]}}";
                    else status = 404;
                    var bytes = System.Text.Encoding.UTF8.GetBytes(reply);
                    context.Response.StatusCode = status;
                    context.Response.ContentType = "application/json";
                    await context.Response.OutputStream.WriteAsync(bytes);
                    context.Response.Close();
                }
            });
        }
        Directory.CreateDirectory(args[2]);
        var learn = args.Length > 3 && args[3] == "learn";
        Console.WriteLine($"voice model in the sandbox: {PersonalModel.Exists}, info: {PersonalModel.Info is not null}, files known: {PersonalModel.Info?.Files?.Count}");

        var app = new App();
        app.InitializeComponent();
        ThemeManager.Apply(AppTheme.Dark);
        var window = new MainWindow { Left = -20000, Top = -20000, ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual };
        var vm = (MainViewModel)window.DataContext;
        var vt = vm.VoiceTraining;
        window.Show();

        window.Dispatcher.InvokeAsync(async () =>
        {
            try
            {
                string Shot(string name) { Capture(window, Path.Combine(args[2], name)); return name; }
                if (renewCheck)
                {
                    var tw = vm.Twitch;
                    async Task Until(Func<bool> done, int seconds = 10) { for (int i = 0; i < seconds * 10 && !done(); i++) await Task.Delay(100); }
                    await Task.Delay(1500);
                    Console.WriteLine($"started with a sign-in last renewed 30 h ago -> renewed by itself {renewals} time(s), {tw.State}");
                    for (int round = 1; round <= 4; round++)
                    {
                        lock (validRefresh) validAccess.Clear();   // Twitch refuses the current access pass
                        var start = (renewals, refused, posted);
                        var live = tw.IsLiveAsync();            // the stream check...
                        tw.TestCommand.Execute(null);           // ...and a sentence, at the same moment
                        tw.TestCommand.Execute(null);
                        var (isLive, problem) = await live;
                        await Until(() => posted - start.posted >= 2 || tw.State != TwitchState.Connected);
                        await Task.Delay(500);
                        Console.WriteLine($"round {round}: renewals {renewals - start.renewals}, refused {refused - start.refused}, sentences posted {posted - start.posted}/2, " +
                            $"stream check {(isLive is null ? "failed: " + problem : "ok")} -> {tw.State} \"{tw.StatusText}\"");
                        if (tw.State != TwitchState.Connected)
                            break;
                    }
                    var kept = TwitchTokenStore.Load();
                    Console.WriteLine($"saved sign-in: {(kept is null ? "none" : $"key {kept.RefreshToken}, valid at Twitch {validRefresh.Contains(kept.RefreshToken)}")}");

                    var store = typeof(TwitchViewModel);
                    async Task<bool> SendOne()
                    {
                        // done when the sentence is posted, or when nothing is under way any more (no renewal, no sending)
                        var p = posted;
                        bool Busy() => store.GetField("_renewing", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(tw) is not null ||
                                       !((Task)store.GetField("_sending", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(tw)!).IsCompleted;
                        tw.TestCommand.Execute(null);
                        await Task.Delay(100);
                        await Until(() => posted > p || !Busy());
                        await Task.Delay(200);
                        return posted > p;
                    }
                    bool SavedIsValid() { var s = TwitchTokenStore.Load(); lock (validRefresh) return s is not null && validRefresh.Contains(s.RefreshToken); }
                    List<string> LogSince(int from) => (File.Exists(ErrorLog.FilePath) ? File.ReadAllLines(ErrorLog.FilePath) : []).Skip(from).Where(l => l.Contains("Twitch") || l.Contains("WalkTalk ")).Select(l => l[(l.IndexOf(']') + 2)..]).ToList();
                    int LogLength() => File.Exists(ErrorLog.FilePath) ? File.ReadAllLines(ErrorLog.FilePath).Length : 0;

                    if (tw.State == TwitchState.Connected)
                    {
                        // Twitch down while the access pass is refused: the sign-in is kept, and works once Twitch is back
                        lock (validRefresh) validAccess.Clear();
                        tokenDown = true;
                        var ok = await SendOne();
                        Console.WriteLine($"Twitch down -> sent {ok}, {tw.State} \"{tw.StatusText}\", saved key still valid {SavedIsValid()}");
                        tokenDown = false;
                        ok = await SendOne();
                        Console.WriteLine($"Twitch back -> sent {ok}, {tw.State}, saved key valid {SavedIsValid()}");

                        // the file is locked by another program while the sign-in is renewed
                        var mark = LogLength();
                        lock (validRefresh) validAccess.Clear();
                        bool savedAfterLock;
                        using (var locked = new FileStream(TwitchTokenStore.FilePath, FileMode.Open, FileAccess.Read, FileShare.None))
                        {
                            ok = await SendOne();
                            await Task.Delay(1500);
                            savedAfterLock = SavedIsValid();
                        }
                        Console.WriteLine($"file locked -> sent {ok}, {tw.State}, saved key valid while locked {savedAfterLock}");
                        await (Task)store.GetMethod("KeepAliveAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(tw, null)!;
                        Console.WriteLine($"   an hour later (unlocked) -> saved key valid {SavedIsValid()}");
                        foreach (var l in LogSince(mark)) Console.WriteLine($"   log: {(l.Length > 150 ? l[..150] + "…" : l)}");

                        // another copy of WalkTalk renewed the sign-in and saved it: the key in memory is used up
                        mark = LogLength();
                        var onDisk = TwitchTokenStore.Load()!;
                        lock (validRefresh)
                        {
                            validRefresh.Remove(onDisk.RefreshToken);
                            validRefresh.Add("other1");
                            validAccess.Clear();
                        }
                        TwitchTokenStore.Save(onDisk with { AccessToken = "otherA", RefreshToken = "other1" });
                        ok = await SendOne();
                        Console.WriteLine($"other copy renewed first -> sent {ok}, {tw.State}, saved key valid {SavedIsValid()}");
                        foreach (var l in LogSince(mark)) Console.WriteLine($"   log: {l}");

                        // the PC lost power after the new key was written but before it replaced the old file
                        if (TwitchTokenStore.Load() is null) TwitchTokenStore.Save(onDisk);
                        var now = TwitchTokenStore.Load()!;
                        var temp = TwitchTokenStore.FilePath + ".keep";
                        File.Copy(TwitchTokenStore.FilePath, temp, true);
                        TwitchTokenStore.Save(now with { RefreshToken = "older" });
                        File.Move(temp, TwitchTokenStore.FilePath + ".new", true);
                        var back = TwitchTokenStore.Load();
                        Console.WriteLine($"power cut before the swap -> reads the new key {back?.RefreshToken == now.RefreshToken}, leftover file gone {!File.Exists(TwitchTokenStore.FilePath + ".new")}");

                        // closing: no renewal is started
                        var renewedBefore = renewals;
                        tw.Shutdown();
                        lock (validRefresh) validAccess.Clear();
                        ok = await SendOne();
                        Console.WriteLine($"closing -> renewals {renewals - renewedBefore}, sent {ok}, \"{tw.StatusText}\", saved key valid {SavedIsValid()}");
                        store.GetField("_closing", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(tw, false);
                    }

                    if (tw.State == TwitchState.Connected)
                    {
                        // Twitch really took the sign-in back (password changed, app removed in Twitch's settings)
                        lock (validRefresh) { validAccess.Clear(); validRefresh.Clear(); }
                        tw.TestCommand.Execute(null);
                        await Until(() => tw.State != TwitchState.Connected);
                        await Task.Delay(300);
                        Console.WriteLine($"sign-in revoked at Twitch -> {tw.State} \"{tw.StatusText}\", saved sign-in left: {TwitchTokenStore.Load() is not null}");
                    }
                    Console.WriteLine("log, whole run:");
                    foreach (var l in LogSince(0)) Console.WriteLine($"   {(l.Length > 150 ? l[..150] + "…" : l)}");
                    window.Closed += (_, _) => app.Shutdown();
                    window.Close();
                    return;
                }
                if (kickRenewCheck)
                {
                    var tw = vm.Kick;
                    async Task Until(Func<bool> done, int seconds = 10) { for (int i = 0; i < seconds * 10 && !done(); i++) await Task.Delay(100); }
                    await Task.Delay(1500);
                    Console.WriteLine($"started with a sign-in last renewed 30 h ago -> renewed by itself {k_renewals} time(s), {tw.State}");
                    for (int round = 1; round <= 4; round++)
                    {
                        lock (k_validRefresh) k_validAccess.Clear();   // Twitch refuses the current access pass
                        var start = (k_renewals, k_refused, k_posted);
                        var live = tw.IsLiveAsync();            // the stream check...
                        tw.TestCommand.Execute(null);           // ...and a sentence, at the same moment
                        tw.TestCommand.Execute(null);
                        var (isLive, problem) = await live;
                        await Until(() => k_posted - start.k_posted >= 2 || tw.State != TwitchState.Connected);
                        await Task.Delay(500);
                        Console.WriteLine($"round {round}: renewals {k_renewals - start.k_renewals}, refused {k_refused - start.k_refused}, sentences posted {k_posted - start.k_posted}/2, " +
                            $"stream check {(isLive is null ? "failed: " + problem : "ok")} -> {tw.State} \"{tw.StatusText}\"");
                        if (tw.State != TwitchState.Connected)
                            break;
                    }
                    var kept = KickTokenStore.Load();
                    Console.WriteLine($"saved sign-in: {(kept is null ? "none" : $"key {kept.RefreshToken}, valid at Kick {k_validRefresh.Contains(kept.RefreshToken)}")}");

                    var store = typeof(KickViewModel);
                    async Task<bool> SendOne()
                    {
                        // done when the sentence is posted, or when nothing is under way any more (no renewal, no sending)
                        var p = k_posted;
                        bool Busy() => store.GetField("_renewing", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(tw) is not null ||
                                       !((Task)store.GetField("_sending", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(tw)!).IsCompleted;
                        tw.TestCommand.Execute(null);
                        await Task.Delay(100);
                        await Until(() => k_posted > p || !Busy());
                        await Task.Delay(200);
                        return k_posted > p;
                    }
                    bool SavedIsValid() { var s = KickTokenStore.Load(); lock (k_validRefresh) return s is not null && k_validRefresh.Contains(s.RefreshToken); }
                    List<string> LogSince(int from) => (File.Exists(ErrorLog.FilePath) ? File.ReadAllLines(ErrorLog.FilePath) : []).Skip(from).Where(l => l.Contains("Kick") || l.Contains("WalkTalk ")).Select(l => l[(l.IndexOf(']') + 2)..]).ToList();
                    int LogLength() => File.Exists(ErrorLog.FilePath) ? File.ReadAllLines(ErrorLog.FilePath).Length : 0;

                    if (tw.State == TwitchState.Connected)
                    {
                        // Twitch down while the access pass is k_refused: the sign-in is kept, and works once Twitch is back
                        lock (k_validRefresh) k_validAccess.Clear();
                        k_tokenDown = true;
                        var ok = await SendOne();
                        Console.WriteLine($"Kick down -> sent {ok}, {tw.State} \"{tw.StatusText}\", saved key still valid {SavedIsValid()}");
                        k_tokenDown = false;
                        ok = await SendOne();
                        Console.WriteLine($"Kick back -> sent {ok}, {tw.State}, saved key valid {SavedIsValid()}");

                        // the file is locked by another program while the sign-in is renewed
                        var mark = LogLength();
                        lock (k_validRefresh) k_validAccess.Clear();
                        bool savedAfterLock;
                        using (var locked = new FileStream(KickTokenStore.FilePath, FileMode.Open, FileAccess.Read, FileShare.None))
                        {
                            ok = await SendOne();
                            await Task.Delay(1500);
                            savedAfterLock = SavedIsValid();
                        }
                        Console.WriteLine($"file locked -> sent {ok}, {tw.State}, saved key valid while locked {savedAfterLock}");
                        await (Task)store.GetMethod("KeepAliveAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(tw, null)!;
                        Console.WriteLine($"   an hour later (unlocked) -> saved key valid {SavedIsValid()}");
                        foreach (var l in LogSince(mark)) Console.WriteLine($"   log: {(l.Length > 150 ? l[..150] + "…" : l)}");

                        // another copy of WalkTalk renewed the sign-in and saved it: the key in memory is used up
                        mark = LogLength();
                        var onDisk = KickTokenStore.Load()!;
                        lock (k_validRefresh)
                        {
                            k_validRefresh.Remove(onDisk.RefreshToken);
                            k_validRefresh.Add("other1");
                            k_validAccess.Clear();
                        }
                        KickTokenStore.Save(onDisk with { AccessToken = "otherA", RefreshToken = "other1" });
                        ok = await SendOne();
                        Console.WriteLine($"other copy renewed first -> sent {ok}, {tw.State}, saved key valid {SavedIsValid()}");
                        foreach (var l in LogSince(mark)) Console.WriteLine($"   log: {l}");

                        // the PC lost power after the new key was written but before it replaced the old file
                        if (KickTokenStore.Load() is null) KickTokenStore.Save(onDisk);
                        var now = KickTokenStore.Load()!;
                        var temp = KickTokenStore.FilePath + ".keep";
                        File.Copy(KickTokenStore.FilePath, temp, true);
                        KickTokenStore.Save(now with { RefreshToken = "older" });
                        File.Move(temp, KickTokenStore.FilePath + ".new", true);
                        var back = KickTokenStore.Load();
                        Console.WriteLine($"power cut before the swap -> reads the new key {back?.RefreshToken == now.RefreshToken}, leftover file gone {!File.Exists(KickTokenStore.FilePath + ".new")}");

                        // closing: no renewal is started
                        var renewedBefore = k_renewals;
                        tw.Shutdown();
                        lock (k_validRefresh) k_validAccess.Clear();
                        ok = await SendOne();
                        Console.WriteLine($"closing -> renewals {k_renewals - renewedBefore}, sent {ok}, \"{tw.StatusText}\", saved key valid {SavedIsValid()}");
                        store.GetField("_closing", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(tw, false);
                    }

                    if (tw.State == TwitchState.Connected)
                    {
                        // Kick really took the sign-in back (password changed, app removed in Twitch's settings)
                        lock (k_validRefresh) { k_validAccess.Clear(); k_validRefresh.Clear(); }
                        tw.TestCommand.Execute(null);
                        await Until(() => tw.State != TwitchState.Connected);
                        await Task.Delay(300);
                        Console.WriteLine($"sign-in revoked at Kick -> {tw.State} \"{tw.StatusText}\", saved sign-in left: {KickTokenStore.Load() is not null}");
                    }
                    Console.WriteLine("log, whole run:");
                    foreach (var l in LogSince(0)) Console.WriteLine($"   {(l.Length > 150 ? l[..150] + "…" : l)}");
                    window.Closed += (_, _) => app.Shutdown();
                    window.Close();
                    return;
                }
                if (streamCheck)
                {
                    var tw = vm.Twitch;
                    Console.WriteLine($"twitch: {tw.State}, obs on {tw.ObsOn}, option {tw.StopOnStreamEnd}, watches {tw.WatchesStream}");
                    tw.StopOnStreamEnd = true;
                    Console.WriteLine($"option on -> watches {tw.WatchesStream} | {tw.StreamEndHint}");
                    await Task.Delay(500);
                    Shot("s1-twitch-on.png");

                    // As if listening: the stream check runs on its own (the microphone and model aren't needed here).
                    var listening = typeof(MainViewModel).GetProperty(nameof(MainViewModel.IsListening))!;
                    var check = typeof(MainViewModel).GetMethod("CheckStreamAsync", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
                    listening.SetValue(vm, true);
                    typeof(MainViewModel).GetProperty(nameof(MainViewModel.StatusText))!.SetValue(vm, "listening");
                    foreach (var (live, label) in new[] { (false, "not live yet"), (true, "live"), (false, "offline 1"), (true, "back live"), (false, "offline 1"), (false, "offline 2") })
                    {
                        streamLive = live;
                        await (Task)check.Invoke(vm, null)!;
                        Console.WriteLine($"stream {label,-12} -> status \"{vm.StatusText}\" | card \"{tw.StreamStatus}\"");
                    }
                    Console.WriteLine($"Twitch was asked {streamAsks} times");
                    listening.SetValue(vm, true);
                    streamBroken = true;
                    await (Task)check.Invoke(vm, null)!;
                    Console.WriteLine($"Twitch answers an error -> card \"{tw.StreamStatus}\"");
                    streamBroken = false;
                    await Task.Delay(300);
                    Shot("s1b-twitch-status.png");

                    typeof(MainViewModel).GetProperty(nameof(MainViewModel.StatusText))!.SetValue(vm, "listening");
                    var asked = streamAsks;
                    vm.Obs.Canvases[0].IsOn = false;
                    Console.WriteLine($"OBS off -> obs on {tw.ObsOn}, watches {tw.WatchesStream}, switch shows {tw.StreamSwitch}, choice kept {tw.StopOnStreamEnd} | {tw.StreamEndHint}");
                    streamLive = false;
                    await (Task)check.Invoke(vm, null)!;
                    Console.WriteLine($"check with OBS off: Twitch asked {streamAsks - asked} more times, status \"{vm.StatusText}\"");
                    await Task.Delay(400);
                    Shot("s2-twitch-obs-off.png");
                    vm.Obs.Canvases[0].IsOn = true;
                    Console.WriteLine($"OBS back on -> switch shows {tw.StreamSwitch}, watches {tw.WatchesStream}");
                    listening.SetValue(vm, false);
                    window.Closed += (_, _) => app.Shutdown();
                    window.Close();
                    return;
                }
                if (args.Length > 3 && args[3] == "picker")
                {
                    // ---- the color picker: the swatch shows the color; the picker follows the color; dragging works
                    var field = new WhisperStt.Desktop.Controls.ColorField { Width = 260, Color = "#CC9146FF" };
                    var host = new Window
                    {
                        Content = new Border { Padding = new Thickness(16), Child = field, Background = (Brush)app.FindResource("DialogBrush") },
                        SizeToContent = SizeToContent.WidthAndHeight, Left = -20000, Top = -20000, ShowActivated = false, ShowInTaskbar = false,
                        WindowStartupLocation = WindowStartupLocation.Manual
                    };
                    host.Show();
                    await Task.Delay(400);
                    var swatch = (System.Windows.Controls.Primitives.ToggleButton)field.FindName("SwatchButton");
                    swatch.IsChecked = true;
                    await Task.Delay(500);
                    var popup = (System.Windows.Controls.Primitives.Popup)field.FindName("Picker");
                    void Render(Visual visual, double w, double h, string name)
                    {
                        var dpi = VisualTreeHelper.GetDpi(visual);
                        var bmp = new RenderTargetBitmap((int)(w * dpi.DpiScaleX), (int)(h * dpi.DpiScaleY), dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
                        bmp.Render(visual);
                        var enc = new PngBitmapEncoder();
                        enc.Frames.Add(BitmapFrame.Create(bmp));
                        using var file = File.Create(Path.Combine(args[2], name));
                        enc.Save(file);
                    }
                    var swatchColor = ((SolidColorBrush)field.SwatchBrush).Color;
                    Console.WriteLine($"popup open {popup.IsOpen} | swatch brush {swatchColor} for {field.Color}");
                    var child = (FrameworkElement)popup.Child;
                    Render(host.Content as Visual ?? host, ((FrameworkElement)host.Content).ActualWidth, ((FrameworkElement)host.Content).ActualHeight, "p1-field.png");
                    Render(child, child.ActualWidth, child.ActualHeight, "p2-picker.png");
                    field.Color = "#FF0000";
                    await Task.Delay(200);
                    Console.WriteLine($"set red -> boxes {((TextBox)field.FindName("RedBox")).Text},{((TextBox)field.FindName("GreenBox")).Text},{((TextBox)field.FindName("BlueBox")).Text},{((TextBox)field.FindName("AlphaBox")).Text}");
                    ((TextBox)field.FindName("AlphaBox")).Text = "0.5";
                    await Task.Delay(200);
                    Console.WriteLine($"opacity box 0.5 -> {field.Color}");
                    field.Color = "#FFE45C";
                    await Task.Delay(300);
                    Render(child, child.ActualWidth, child.ActualHeight, "p3-picker-yellow.png");
                    Render(host.Content as Visual ?? host, ((FrameworkElement)host.Content).ActualWidth, ((FrameworkElement)host.Content).ActualHeight, "p4-field-yellow.png");

                    // ---- a font from a file
                    var obsVm = vm.Obs;
                    obsVm.OpenCommand.Execute(null);
                    obsVm.AddCommand.Execute(null);
                    var source = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts), "comic.ttf");
                    var family = obsVm.AddFontFile(source);
                    Console.WriteLine($"font file {Path.GetFileName(source)} -> family \"{family}\", canvas font \"{obsVm.Editing?.FontFamily}\", first in list: {obsVm.Families.FirstOrDefault()} | {obsVm.SearchStatus}");
                    using var http = new System.Net.Http.HttpClient();
                    var css = await http.GetStringAsync($"http://127.0.0.1:{obsVm.PortText}/fonts.css");
                    var cssLine = css.Split('\n').FirstOrDefault(l => l.Contains(family ?? "?")) ?? "(missing)";
                    Console.WriteLine($"fonts.css: {cssLine.Trim()}");
                    var url = System.Text.RegularExpressions.Regex.Match(cssLine, @"url\(([^)]+)\)").Groups[1].Value;
                    var served = await http.GetAsync($"http://127.0.0.1:{obsVm.PortText}{url}");
                    Console.WriteLine($"font file served: {served.StatusCode} {served.Content.Headers.ContentType} {served.Content.Headers.ContentLength} bytes");
                    host.Close();
                    obsVm.IsOpen = false;
                    window.Closed += (_, _) => app.Shutdown();
                    window.Close();
                    return;
                }
                if (args.Length > 3 && args[3] == "myvoice")
                {
                    async Task Until(Func<bool> done, int seconds = 120) { for (int i = 0; i < seconds * 10 && !done(); i++) await Task.Delay(100); }
                    string LogTail(int n) => !File.Exists(ErrorLog.FilePath) ? "(no log)" : string.Join("\n", File.ReadAllLines(ErrorLog.FilePath).Where(l => l.Contains("Heard ")).TakeLast(n).Select(l => "      log: " + l));
                    var realRoot = VoiceDataset.Root;
                    var files = VoiceDataset.ReadAloudFiles();
                    var mine = files.Take(files.Count - 20).Select(f => AudioFiles.ReadSamples(File.ReadAllBytes(f))).ToList();   // not the ones it learns from
                    var others = Directory.GetFiles(args[4], "*.wav").Select(f => AudioFiles.ReadSamples(AudioFiles.LoadAsWhisperWav(f).ToArray())).ToList();
                    Console.WriteLine($"{files.Count} read-aloud recordings, {others.Count} clips of other voices, switch starts {vm.OnlyMyVoice}");

                    // ---- no recordings yet: the switch says what to do and goes back off
                    VoiceDataset.Root = Path.Combine(sandbox, "no-voice");
                    vm.OnlyMyVoice = true;
                    await Until(() => vm.HasStartProblem, 10);
                    Console.WriteLine($"no recordings -> switch {vm.OnlyMyVoice}, \"{vm.StartProblem}\"");
                    Shot("v1-no-recordings.png");
                    vm.DismissStartProblemCommand.Execute(null);

                    // ---- first use: downloads the model, learns the voice
                    VoiceDataset.Root = realRoot;
                    var had = File.Exists(ModelCatalog.SpeakerModelPath);
                    var said = new List<string>();
                    vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(MainViewModel.StatusText)) said.Add(vm.StatusText); };
                    var clock = System.Diagnostics.Stopwatch.StartNew();
                    vm.OnlyMyVoice = true;
                    await Until(() => vm.StatusText.StartsWith("Writing only") || vm.HasStartProblem);
                    Console.WriteLine($"first use (model already there: {had}) -> switch {vm.OnlyMyVoice} after {clock.Elapsed.TotalSeconds:0.0} s, problem \"{vm.StartProblem}\"");
                    foreach (var t in said.Where((_, i) => i == 0 || i >= said.Count - 3 || i == said.Count / 2)) Console.WriteLine($"   status: {t}");
                    Console.WriteLine($"   saved: {File.ReadAllText(StateStore.FilePath).Split('\n').FirstOrDefault(l => l.Contains("OnlyMyVoice"))?.Trim()}");
                    Shot("v2-on.png");

                    // ---- listening, with the sound coming from files instead of the microphone
                    vm.SelectedModel = "turbo";
                    async Task<LiveTranscriber> Start()
                    {
                        vm.ToggleListeningCommand.Execute(null);
                        await Task.Delay(200);
                        await Until(() => !vm.IsLoading);
                        var live = (LiveTranscriber)typeof(MainViewModel).GetField("_transcriber", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(vm)!;
                        var mic = (MicCapture)typeof(LiveTranscriber).GetField("_microphone", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(live)!;
                        await Task.Run(mic.Stop);
                        Console.WriteLine($"listening {vm.IsListening}, problem \"{vm.StartProblem}\", filter on {live.OnlyVoice is not null}");
                        return live;
                    }
                    async Task Play(LiveTranscriber live, string what, params float[][] parts)
                    {
                        vm.Transcript.Clear();
                        var before = File.ReadAllLines(ErrorLog.FilePath).Count(l => l.Contains("Heard "));
                        var all = parts.SelectMany(p => p).Concat(new float[16000]).Select(x => (short)Math.Clamp(x * 32767, short.MinValue, short.MaxValue)).ToArray();
                        await Task.Run(() => { for (int i = 0; i < all.Length; i += 800) live.PushAudio(System.Runtime.InteropServices.MemoryMarshal.AsBytes(all.AsSpan(i, Math.Min(800, all.Length - i)))); });
                        await Task.Delay(300);
                        await Until(() => !vm.IsBusy, 60);
                        await Task.Delay(300);
                        Console.WriteLine($"   {what}: {(vm.Transcript.Count == 0 ? "(nothing written)" : string.Join(" / ", vm.Transcript.Select(l => l.Text)))}");
                        var lines = File.ReadAllLines(ErrorLog.FilePath).Count(l => l.Contains("Heard ")) - before;
                        if (lines > 0) Console.WriteLine(LogTail(lines));
                    }
                    float[] Same(float[] s, float[] like) { double R(float[] x) => Math.Sqrt(x.Average(v => (double)v * v)); var g = R(like) / R(s); return s.Select(v => (float)(v * g)).ToArray(); }
                    var gap = new float[16000];
                    var shortGap = new float[1600];
                    File.AppendAllText(ErrorLog.FilePath, "");
                    var t1 = await Start();
                    await Play(t1, "me", mine[3]);
                    await Play(t1, "someone else", others[2]);
                    await Play(t1, "someone else, me, someone else, with pauses", others[5], gap, mine[8], gap, others[9]);
                    await Play(t1, "me in the middle of a video that never stops", Same(others[12], mine[15]), shortGap, mine[15], shortGap, Same(others[20], mine[15]));
                    Shot("v3-listening.png");
                    Console.WriteLine("switched off while listening");
                    vm.OnlyMyVoice = false;
                    await Task.Delay(300);
                    await Play(t1, "someone else", others[2]);
                    Console.WriteLine("switched on while listening");
                    vm.OnlyMyVoice = true;
                    await Until(() => t1.OnlyVoice is not null, 20);
                    await Play(t1, "someone else", others[2]);
                    await Play(t1, "me", mine[20]);
                    vm.ToggleListeningCommand.Execute(null);
                    await Until(() => !vm.IsListening);

                    // ---- the voice can't be learned when listening starts: it listens to everyone and says so
                    VoiceDataset.Root = Path.Combine(sandbox, "no-voice");
                    var t2 = await Start();
                    await Play(t2, "me", mine[3]);
                    Shot("v4-start-without.png");
                    vm.ToggleListeningCommand.Execute(null);
                    await Until(() => !vm.IsListening);
                    window.Width = 900;
                    await Task.Delay(600);
                    Shot("v5-narrow.png");
                    window.Closed += (_, _) => app.Shutdown();
                    window.Close();
                    return;
                }
                if (args.Length > 3 && args[3] == "startfail")
                {
                    // ---- listening that can't start says why, in plain sight, and logs the details
                    var field = (string name) => typeof(MainViewModel).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;
                    var savedMic = vm.SelectedMicrophone;
                    field("_selectedMicrophone").SetValue(vm, null);
                    vm.ToggleListeningCommand.Execute(null);
                    await Task.Delay(500);
                    Console.WriteLine($"no microphone chosen -> shown {vm.HasStartProblem}: \"{vm.StartProblem}\" | listening {vm.IsListening}, button \"{vm.StartButtonText}\"");
                    field("_selectedMicrophone").SetValue(vm, savedMic);
                    field("_selectedModel").SetValue(vm, "no-such-model");
                    vm.ToggleListeningCommand.Execute(null);
                    for (int i = 0; i < 50 && vm.IsLoading; i++) await Task.Delay(100);
                    await Task.Delay(300);
                    Console.WriteLine($"model can't load -> shown {vm.HasStartProblem}: \"{vm.StartProblem}\" | button \"{vm.StartButtonText}\", can click again {vm.ToggleListeningCommand.CanExecute(null)}");
                    Shot("e1-start-problem.png");
                    var log = File.Exists(ErrorLog.FilePath) ? File.ReadAllText(ErrorLog.FilePath) : "(no log)";
                    Console.WriteLine($"log has {log.Split("Couldn't start listening").Length - 1} entries; first lines:");
                    foreach (var l in log.Split('\n').Where(l => l.Trim().Length > 0).Take(4)) Console.WriteLine($"   {l.Trim()}");
                    vm.DismissStartProblemCommand.Execute(null);
                    Console.WriteLine($"after close -> shown {vm.HasStartProblem}");
                    window.Closed += (_, _) => app.Shutdown();
                    window.Close();
                    return;
                }
                if (args.Length > 3 && args[3] == "readme")
                {
                    await Task.Delay(1500);
                    Shot("main.png");

                    vm.Funny.Uwu.IsOn = true;
                    vm.Funny.OpenCommand.Execute(null);
                    await Task.Delay(1200);
                    Shot("funny-mode.png");
                    vm.Funny.IsOpen = false;
                    vm.Funny.Uwu.IsOn = false;

                    vm.NewHint = "WalkTalk, Deltarune, VRChat, Twitch";
                    vm.AddHintCommand.Execute(null);
                    vm.OpenHintsCommand.Execute(null);
                    await Task.Delay(1200);
                    Shot("word-hints-window.png");
                    vm.CloseHintsCommand.Execute(null);

                    var words = vm.Replacements;
                    foreach (var (from, to) in new[] { ("see you later", "cya"), ("thank you", "ty"), ("be right back", "brb"), ("good game", "gg"), ("I don't know", "idk"), ("by the way", "btw") })
                    {
                        words.Query = from;
                        words.Custom = to;
                        words.AddCommand.Execute(null);
                    }
                    words.OpenCommand.Execute(null);
                    await Task.Delay(2500);
                    Shot("word-replacements.png");
                    words.CensorSlurs = true;
                    words.CensorSettingsCommand.Execute(null);
                    await Task.Delay(1200);
                    Shot("censor-slurs.png");
                    window.Closed += (_, _) => app.Shutdown();
                    window.Close();
                    return;
                }
                if (args.Length > 3 && args[3] == "censor")
                {
                    // ---- word replacements: "Censor slurs"
                    var rep = vm.Replacements;
                    var wrong = 0;
                    void Expect(string what, string got, string expected)
                    {
                        if (got != expected) wrong++;
                        Console.WriteLine($"{(got == expected ? "ok   " : "WRONG")} {what}: \"{got}\"{(got == expected ? "" : $" instead of \"{expected}\"")}");
                    }
                    void Own(string from, string to) { rep.Query = from; rep.Custom = to; rep.AddCommand.Execute(null); }
                    vm.SelectedLanguage = vm.Languages.First(l => l.Code == "en");
                    Own("by the way", "btw");
                    Expect("off leaves it", rep.Apply("You retard, by the way."), "You retard, btw.");
                    Expect("summary off", rep.Summary, " (1)");
                    rep.CensorSlurs = true;
                    Console.WriteLine($"on -> {rep.Categories.SelectMany(c => c.Words).Count()} words, summary \"{rep.Summary}\"");
                    Expect("on", rep.Apply("You retard, by the way."), "You ******, btw.");
                    Expect("plural, capitals", rep.Apply("Retards! RETARDED."), "*******! ********.");
                    Expect("possessive", rep.Apply("That midget's hat"), "That ******'s hat");
                    Expect("inside a hyphenated word", rep.Apply("a retard-level play"), "a ******-level play");
                    Expect("phrase", rep.Apply("Porch monkeys, porch-monkey, porchmonkey"), "***** *******, *****-******, ***********");
                    Expect("joined or not", rep.Apply("raghead rag head, towelhead towel heads, zipperhead zipper head, jewboy jew boy, ladyboy lady boy"),
                        "******* *** ****, ********* ***** *****, ********** ****** ****, ****** *** ***, ******* **** ***");
                    // Every word of the list, as it is listed, is hidden whole: none is lost to another entry or to a kept phrase.
                    Expect("words that get through", string.Join(", ", rep.Categories.SelectMany(c => c.Words).Where(w => rep.Apply(w.From) != w.To).Select(w => w.From)), "");
                    Expect("accents", rep.Apply("Maricón and maricon"), "******* and *******");
                    foreach (var innocent in new[]
                    {
                        "The Nigerian raccoon was in custody, snickering about Scunthorpe.", "My Maine Coon is cute.", "A chink in the armor.",
                        "Homo sapiens evolved.", "Dick Van Dyke, the honky-tonk and doo-wop singer.", "Spick-and-span.", "Niger and Montenegro.",
                        "Is she male or female?", "Shit, what the fuck, damn.", "This is a spicy crack in the dike, let's go OK.", "I read Uncle Tom's Cabin.", "Therapists grape bass class pass.",
                        "He was late, the mustard and custard were cold.", "Queer and gay people and lesbians are welcome." })
                        Expect("innocent", rep.Apply(innocent), innocent);

                    // The user's own words win, and come back under the censor when removed.
                    var censoredCount = rep.Categories.SelectMany(c => c.Words).Count();
                    Own("midget", "short king");
                    Expect("own word first", rep.Apply("a midget"), "a short king");
                    Expect("taken off the censored ones", $"{censoredCount - rep.Categories.SelectMany(c => c.Words).Count()}", "1");
                    rep.RemoveCommand.Execute(rep.Items[0]);
                    Expect("own word removed", rep.Apply("a midget"), "a ******");
                    rep.AllowCommand.Execute(rep.Categories.SelectMany(c => c.Words).First(w => w.From == "midget"));
                    Expect("allowed", rep.Apply("a midget, a retard"), "a midget, a ******");

                    // The list: the user's words, the heading, the censored ones. It matches after every kind of change.
                    List<object> Wanted()
                    {
                        List<object> rows = [.. rep.Items];
                        foreach (var c in rep.Categories) if (c.Words.Count > 0) rows.AddRange([c, .. c.Words]);
                        return rows;
                    }
                    void Rows(string what) => Expect($"rows {what}", $"{rep.Rows.SequenceEqual(Wanted())}", "True");
                    Rows("with the censor on");
                    Own("gg", "good game"); Rows("after adding");
                    Own("by the way", "BTW"); Rows("after changing one");
                    rep.RemoveCommand.Execute(rep.Items.First(r => r.From == "gg")); Rows("after removing");

                    // Saved, without the built-in words.
                    var savedState = StateStore.Load();
                    Expect("saved", $"{savedState.CensorSlurs} {savedState.Replacements.Count} {string.Join(",", savedState.CensorExceptions)}", "True 1 midget");
                    var again = new MainViewModel().Replacements;
                    Expect("after a restart", $"{again.CensorSlurs} {again.Categories.SelectMany(c => c.Words).Count() == rep.Categories.SelectMany(c => c.Words).Count()} {again.Apply("a midget, a retard")}", "True True a midget, a ******");

                    // Languages
                    string In(string code, string text) { vm.SelectedLanguage = vm.Languages.First(l => l.Code == code); return rep.Apply(text); }
                    Expect("French", In("fr", "Je suis en retard, plus tard le négro et le bougnoule, les abos."), "Je suis en retard, plus tard le ***** et le *********, les abos.");
                    Expect("Spanish", In("es", "Kike tiene un gato negro, sudaca, maricones."), "Kike tiene un gato negro, ******, *********.");
                    Expect("German", In("de", "Das Abo und das Kraut, du Kümmeltürke, Schwuchtel."), "Das Abo und das Kraut, du ***********, **********.");
                    Expect("auto", In("auto", "You retard. Je suis en retard, sudaca, gato negro."), "You ******. Je suis en retard, ******, gato negro.");
                    foreach (var l in vm.Languages) { vm.SelectedLanguage = l; Rows(l.Name); Console.WriteLine($"  {l.Name}: {rep.Categories.SelectMany(c => c.Words).Count()} words"); }
                    vm.SelectedLanguage = vm.Languages.First(l => l.Code == "en");

                    // The whole way: a sentence said, with the funny effects over it, and the voice.
                    var say = typeof(MainViewModel).GetMethod("OnTranscribed", BindingFlags.Instance | BindingFlags.NonPublic)!;
                    void Said(string text) => say.Invoke(vm, [new TranscriptSegment(TimeSpan.Zero, TimeSpan.FromSeconds(1), text, 0.9f)]);
                    Said("You faggots.");
                    Expect("transcript", vm.Transcript.Last().Text, "You *******.");
                    Said("Retard");
                    Expect("only a slur", vm.Transcript.Last().Text, "******");
                    vm.Funny.Uwu.IsOn = vm.Funny.Drunk.IsOn = vm.Funny.Pirate.IsOn = true;
                    foreach (var sentence in new[] { "You faggots.", "Retard", "That retard really is the best friend of the chat." })
                    {
                        Said(sentence);
                        Console.WriteLine($"  with every effect: {vm.Transcript.Last().Text}");
                    }
                    vm.Funny.Uwu.IsOn = vm.Funny.Drunk.IsOn = vm.Funny.Pirate.IsOn = false;
                    Expect("read aloud", WordCensor.ForSpeech("You *******, ***** ****** *hic*"), "You bleep, bleep bleep *hic*");

                    var clock = System.Diagnostics.Stopwatch.StartNew();
                    for (var n = 0; n < 1000; n++) rep.Apply("That retard really is the best friend of the whole chat, by the way, and it goes on for a while.");
                    Console.WriteLine($"a sentence takes {clock.Elapsed.TotalMicroseconds / 1000:0} µs");
                    clock.Restart();
                    rep.OpenCommand.Execute(null);
                    await window.Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);
                    Console.WriteLine($"the dialog opens in {clock.ElapsedMilliseconds} ms");
                    await Task.Delay(1500);
                    Shot("censor1-on.png");
                    rep.Categories[0].ToggleShownCommand.Execute(null);
                    await Task.Delay(300);
                    Shot("censor2-shown.png");
                    rep.Query = "good";
                    await Task.Delay(300);
                    Shot("censor3-typing.png");
                    rep.Query = "";
                    rep.CensorSlurs = false;
                    await Task.Delay(300);
                    Expect("off again", $"{rep.Categories.SelectMany(c => c.Words).Count()} {rep.Items.Count} {rep.Apply("a retard")}", "0 1 a retard");
                    Rows("off");
                    Shot("censor4-off.png");
                    rep.CensorSlurs = true;
                    Expect("on again brings every word back", $"{rep.Categories.SelectMany(c => c.Words).Count() == censoredCount} {rep.Apply("a midget")}", "True a ******");
                    ThemeManager.Apply(AppTheme.Light);
                    await Task.Delay(300);
                    Shot("censor5-light.png");
                    // ---- the settings: each category hides its own words, and only those
                    var parts = rep.Categories.ToDictionary(c => c.Category);
                    Expect("on by default", string.Join(" ", rep.Categories.Where(c => c.IsOn).Select(c => c.Category)), "ethnicity gender disability women threats");
                    void Only(params string[] on) { foreach (var c in rep.Categories) c.IsOn = on.Contains(c.Category); Rows("only " + string.Join("+", on)); }
                    const string Mix = "paki, tranny, retard, slut, shit, porn, kill yourself";
                    foreach (var (category, expected) in new[]
                    {
                        ("ethnicity", "****, tranny, retard, slut, shit, porn, kill yourself"), ("gender", "paki, ******, retard, slut, shit, porn, kill yourself"),
                        ("disability", "paki, tranny, ******, slut, shit, porn, kill yourself"), ("women", "paki, tranny, retard, ****, shit, porn, kill yourself"),
                        ("swearing", "paki, tranny, retard, slut, ****, porn, kill yourself"), ("sexual", "paki, tranny, retard, slut, shit, ****, kill yourself"),
                        ("threats", "paki, tranny, retard, slut, shit, porn, **** ********") })
                    {
                        Only(category);
                        Expect(category, rep.Apply(Mix), expected);
                        Expect($"{category} words that get through ({parts[category].Words.Count})", string.Join(", ", parts[category].Words.Where(w => rep.Apply(w.From) != w.To).Select(w => w.From)), "");
                    }
                    Only();
                    Expect("none on", rep.Apply(Mix) + rep.Summary, Mix + " (1)");
                    Only("swearing", "sexual");
                    Expect("in two categories, listed once", $"{rep.Categories.SelectMany(c => c.Words).Count(w => w.From == "dick")}", "1");
                    parts["swearing"].IsOn = false;
                    Expect("in two categories, one off", rep.Apply("a dick"), "a ****");
                    rep.AllowCommand.Execute(parts["sexual"].Words.First(w => w.From == "sex")); Rows("one allowed");
                    parts["women"].IsOn = true;
                    Expect("allowed stays when another category is switched", rep.Apply("sex slut"), "sex ****");
                    var kept = new MainViewModel().Replacements;
                    Expect("categories after a restart", $"{string.Join(" ", kept.Categories.Where(c => c.IsOn).Select(c => c.Category))} {kept.Apply(Mix + ", sex")}", "women sexual paki, tranny, retard, ****, shit, ****, kill yourself, sex");
                    parts["sexual"].IsOn = false; parts["sexual"].IsOn = true;
                    Expect("category on again brings it back", rep.Apply("sex"), "***");

                    foreach (var c in rep.Categories) c.IsOn = true;
                    Rows("everything");
                    Expect("everything", rep.Apply("What the fuck, bullshit! You bitches, asshole's ass. KYS."), "What the ****, ********! You *******, *******'s ***. ***.");
                    foreach (var innocent in new[]
                    {
                        "The class assessed a massive passage in Scunthorpe.", "Dick Van Dyke read Moby Dick.", "A cocktail with the shiitake and a peacock.", "Damn, what the hell, crap.",
                        "I'll kill you, I killed the boss myself.", "Hit it, sit, let's go, die another day.", "My pussy cat and my shih tzu.", "Bite the pickles in Dickens.",
                        "Analysis of a sperm whale, the document, circumstances, Essex and Sussex.", "A same-sex couple.", "Don't be so hard on me.", "My Maine Coon is cute." })
                        Expect("innocent", rep.Apply(innocent), innocent);
                    Expect("French", In("fr", "Putain, quel con, la bite, sous la douche."), "******, quel ***, la ****, sous la douche.");
                    Expect("Spanish", In("es", "Café con leche, coño."), "Café con leche, ****.");
                    Expect("German", In("de", "Das Buch ist dick, scheiße."), "Das Buch ist dick, *******.");
                    Expect("auto", In("auto", "Café con leche, take a bite, LUL, scheiße."), "Café con leche, take a bite, LUL, *******.");
                    vm.SelectedLanguage = vm.Languages.First(l => l.Code == "en");

                    rep.IsOpen = false;
                    rep.OpenCommand.Execute(null);
                    await Task.Delay(400);
                    Shot("censor6-closed.png");
                    rep.CensorSettingsCommand.Execute(null);
                    parts["swearing"].IsOn = parts["sexual"].IsOn = false;
                    await Task.Delay(400);
                    Shot("censor7-settings.png");
                    rep.Query = "good";
                    window.Height = window.MinHeight;
                    ThemeManager.Apply(AppTheme.Dark);
                    await Task.Delay(600);
                    Shot("censor8-small.png");
                    Console.WriteLine(wrong == 0 ? "ALL OK" : $"{wrong} WRONG");
                    window.Closed += (_, _) => app.Shutdown();
                    window.Close();
                    return;
                }
                if (args.Length > 3 && args[3] == "commands")
                {
                    // ---- voice commands for WalkTalk itself: Twitch and Kick on and off, stop listening
                    TwitchTokenStore.Save(new TwitchSession("access", "refresh", DateTime.UtcNow.AddHours(4), "4242", "tester"));
                    KickTokenStore.Save(new KickSession("kick-access", "kick-refresh", DateTime.UtcNow.AddHours(4), 777, "tester"));
                    var connectedVm = new MainViewModel(); // loads the made-up sign-ins
                    var onTranscribed = typeof(MainViewModel).GetMethod("OnTranscribed", BindingFlags.Instance | BindingFlags.NonPublic)!;
                    void SayTo(MainViewModel m, string text) => onTranscribed.Invoke(m, [new TranscriptSegment(TimeSpan.Zero, TimeSpan.FromSeconds(1), text, 0.9f)]);
                    foreach (var phrase in new[] { "Twitch off.", "Turn on Twitch!", "turn twitch chat off", "Kick off", "Turn Kick on.", "Kick chat off!", "Let's kick off the stream." })
                    {
                        SayTo(connectedVm, phrase);
                        var said = connectedVm.Transcript.Last();
                        Console.WriteLine($"\"{phrase}\" -> command \"{said.CommandText}\", sent to {said.Deliveries.Count} | twitch on {connectedVm.Twitch.IsOn}, kick on {connectedVm.Kick.IsOn} | \"{connectedVm.StatusText}\"");
                    }
                    var listening = typeof(MainViewModel).GetProperty(nameof(MainViewModel.IsListening))!;
                    listening.SetValue(connectedVm, true);
                    SayTo(connectedVm, "Stop listening.");
                    await Task.Delay(300);
                    Console.WriteLine($"\"Stop listening.\" -> command \"{connectedVm.Transcript.Last().CommandText}\" | \"{connectedVm.StatusText}\"");
                    // not connected
                    TwitchTokenStore.Clear();
                    KickTokenStore.Clear();
                    var signedOut = new MainViewModel();
                    SayTo(signedOut, "Twitch on");
                    Console.WriteLine($"signed out, \"Twitch on\" -> twitch on {signedOut.Twitch.IsOn} | \"{signedOut.StatusText}\"");
                    foreach (var word in new[] { "Clean", "Send.", "stop listening please" })
                        Console.WriteLine($"match \"{word}\" -> {WhisperStt.Core.VoiceCommands.Match(word)?.ToString() ?? "(text)"}");
                    await connectedVm.ShutdownAsync();
                    await signedOut.ShutdownAsync();
                    window.Closed += (_, _) => app.Shutdown();
                    window.Close();
                    return;
                }
                if (funnyCheck)
                {
                    var funny = vm.Funny;
                    var onTranscribed = typeof(MainViewModel).GetMethod("OnTranscribed", BindingFlags.Instance | BindingFlags.NonPublic)!;
                    void SayIt(string text) => onTranscribed.Invoke(vm, [new TranscriptSegment(TimeSpan.Zero, TimeSpan.FromSeconds(1), text, 0.9f)]);
                    foreach (var e in funny.Effects) Console.WriteLine($"effect {e.Title}: reward \"{e.RewardTitle}\", sample \"{e.Sample}\"");
                    SayIt("Hello chat, I really love you.");
                    Console.WriteLine($"uwu off -> transcript \"{vm.Transcript.Last().Text}\"");
                    funny.Uwu.IsOn = true;
                    SayIt("Hello chat, I really love you.");
                    Console.WriteLine($"uwu on  -> transcript \"{vm.Transcript.Last().Text}\" | summary \"{funny.Summary}\"");
                    SayIt("clean");
                    Console.WriteLine($"a voice command stays as said -> \"{vm.Transcript.Last().Text}\"");
                    funny.Pirate.IsOn = true;
                    SayIt("Hello chat, I really love you.");
                    Console.WriteLine($"uwu + pirate -> \"{vm.Transcript.Last().Text}\" | summary \"{funny.Summary}\"");
                    funny.Drunk.IsOn = true;
                    SayIt("Hello chat, I really love you.");
                    Console.WriteLine($"all three -> \"{vm.Transcript.Last().Text}\" | summary \"{funny.Summary}\"");
                    funny.Pirate.IsOn = false; funny.Drunk.IsOn = false;
                    funny.Uwu.IsOn = false;
                    funny.OpenCommand.Execute(null);
                    await Task.Delay(700);
                    Shot("u1-dialog.png");

                    // rewards
                    Console.WriteLine($"wrong name: {funny.Redeemed("Twitch", "Hydrate", "viewer")}, platform off: {funny.Redeemed("Twitch", "UwU mode", "viewer")}");
                    funny.TwitchRedeem = true;
                    funny.KickRedeem = true;
                    Console.WriteLine($"right one: {funny.Redeemed("Twitch", "uwu MODE", "bob")} -> active {funny.Uwu.IsActive}, \"{funny.Summary}\", \"{funny.Uwu.RedeemedText}\"");
                    funny.Redeemed("Kick", "UwU mode", "alice");
                    Console.WriteLine($"twice -> \"{funny.Summary}\", \"{funny.Uwu.RedeemedText}\"");
                    Console.WriteLine($"pirate reward: {funny.Redeemed("Kick", "pirate mode", "carl")} -> \"{funny.Summary}\", \"{funny.Pirate.RedeemedText}\"");
                    funny.Pirate.StopCommand.Execute(null);
                    funny.Uwu.StopCommand.Execute(null);
                    Console.WriteLine($"stopped -> active {funny.AnyActive}, \"{funny.Summary}\"");

                    // Twitch: the subscription, a redemption, Twitch moving the connection, and another redemption
                    async Task Send(System.Net.WebSockets.WebSocket ws, string json) =>
                        await ws.SendAsync(System.Text.Encoding.UTF8.GetBytes(json), System.Net.WebSockets.WebSocketMessageType.Text, true, default);
                    string Redemption(string title, string viewer) =>
                        $"{{\"metadata\":{{\"message_type\":\"notification\",\"subscription_type\":\"channel.channel_points_custom_reward_redemption.add\"}},\"payload\":{{\"subscription\":{{}},\"event\":{{\"id\":\"e1\",\"user_name\":\"{viewer}\",\"user_input\":\"\",\"reward\":{{\"id\":\"r1\",\"title\":\"{title}\",\"cost\":100}}}}}}}}";
                    for (int i = 0; i < 50 && vm.Twitch.RedemptionStatus != "Listening for redemptions"; i++) await Task.Delay(100);
                    Console.WriteLine($"twitch: \"{vm.Twitch.RedemptionStatus}\"");
                    System.Net.WebSockets.WebSocket firstSocket; lock (eventSockets) firstSocket = eventSockets[0];
                    await Send(firstSocket, Redemption("UwU mode", "TwitchViewer"));
                    await Task.Delay(500);
                    Console.WriteLine($"twitch redemption -> active {funny.Uwu.IsActive}, \"{funny.Uwu.RedeemedText}\"");
                    funny.Uwu.StopCommand.Execute(null);
                    await Send(firstSocket, "{\"metadata\":{\"message_type\":\"session_reconnect\"},\"payload\":{\"session\":{\"id\":\"s\",\"reconnect_url\":\"ws://127.0.0.1:9161/moved\"}}}");
                    for (int i = 0; i < 30; i++) { await Task.Delay(100); lock (eventSockets) if (eventSockets.Count > 1) break; }
                    await Task.Delay(300);
                    System.Net.WebSockets.WebSocket secondSocket; lock (eventSockets) secondSocket = eventSockets.Last();
                    await Send(secondSocket, Redemption("UwU mode", "AfterTheMove"));
                    await Task.Delay(500);
                    Console.WriteLine($"after Twitch moved the connection -> \"{funny.Uwu.RedeemedText}\"");
                    funny.Uwu.StopCommand.Execute(null);

                    // Kick: one redemption already there (ignored), then a new one
                    lock (kickRedemptions) kickRedemptions.Add("{\"id\":\"old\",\"redeemed_at\":\"2026-11-29T09:00:00Z\",\"redeemer\":{\"user_id\":5},\"status\":\"pending\",\"user_input\":\"\"}");
                    funny.KickRedeem = false; funny.KickRedeem = true; // start afresh with the old one present
                    for (int i = 0; i < 30 && vm.Kick.RedemptionStatus != "Listening for redemptions"; i++) await Task.Delay(100);
                    await Task.Delay(700);
                    Console.WriteLine($"kick: \"{vm.Kick.RedemptionStatus}\", active after the old one {funny.Uwu.IsActive}");
                    lock (kickRedemptions) kickRedemptions.Add("{\"id\":\"new\",\"redeemed_at\":\"2026-11-29T12:00:00Z\",\"redeemer\":{\"user_id\":6},\"status\":\"pending\",\"user_input\":\"\"}");
                    for (int i = 0; i < 30 && !funny.Uwu.IsActive; i++) await Task.Delay(100);
                    Console.WriteLine($"kick redemption -> active {funny.Uwu.IsActive}, \"{funny.Uwu.RedeemedText}\"");
                    Shot("u2-redeemed.png");
                    lock (funnyLog) foreach (var l in funnyLog) Console.WriteLine($"   {(l.Length > 200 ? l[..200] : l)}");
                    funny.TwitchRedeem = false;
                    await Task.Delay(300);
                    var funnySaved = StateStore.Load();
                    Console.WriteLine($"saved: uwu {funnySaved.FunnyUwu}, twitch {funnySaved.FunnyTwitchRedeem}, kick {funnySaved.FunnyKickRedeem}, reward \"{funnySaved.FunnyRewardTitle}\" {funnySaved.FunnyRewardMinutes} min | twitch status now \"{vm.Twitch.RedemptionStatus}\"");
                    funny.IsOpen = false;
                    await Task.Delay(300);
                    Shot("u3-toolbar.png");
                    // the button up close, as the angel and as the demon (what hovering shows)
                    void ButtonShot(string name)
                    {
                        var button = (FrameworkElement)window.FindName("FunnyButton");
                        var bmp = new RenderTargetBitmap((int)(button.ActualWidth * 4), (int)(button.ActualHeight * 4), 384, 384, PixelFormats.Pbgra32);
                        var dv = new DrawingVisual();
                        using (var dc = dv.RenderOpen())
                        {
                            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x20, 0x20, 0x20)), null, new Rect(0, 0, button.ActualWidth, button.ActualHeight));
                            dc.DrawRectangle(new VisualBrush(button), null, new Rect(0, 0, button.ActualWidth, button.ActualHeight));
                        }
                        bmp.Render(dv);
                        var enc = new PngBitmapEncoder(); enc.Frames.Add(BitmapFrame.Create(bmp));
                        using var file = File.Create(Path.Combine(args[2], name)); enc.Save(file);
                    }
                    ButtonShot("u4-angel.png");
                    ((UIElement)window.FindName("AngelFace")).Opacity = 0;
                    ((UIElement)window.FindName("DemonFace")).Opacity = 1;
                    await Task.Delay(100);
                    ButtonShot("u5-demon.png");
                    window.Closed += (_, _) => app.Shutdown();
                    window.Close();
                    return;
                }
                if (args.Length > 3 && args[3] == "fold")
                {
                    // ---- cards fold to their name and switch, and stay folded
                    Shot("f1-open.png");
                    vm.VrChat.IsFolded = true;
                    vm.Twitch.IsFolded = true;
                    await Task.Delay(400);
                    Shot("f2-folded.png");
                    var folded = StateStore.Load().FoldedCards;
                    Console.WriteLine($"saved folded cards: {string.Join(", ", folded)}");
                    var card = (FrameworkElement)window.FindName("VrChatCard");
                    Console.WriteLine($"VRChat card height folded {card.ActualHeight:0}");
                    vm.VrChat.IsFolded = false;
                    await Task.Delay(300);
                    Console.WriteLine($"VRChat card height open {card.ActualHeight:0}, saved now: {string.Join(", ", StateStore.Load().FoldedCards)}");
                    window.Closed += (_, _) => app.Shutdown();
                    window.Close();
                    return;
                }
                if (kickCheck)
                {
                    var kick = vm.Kick;
                    Console.WriteLine($"kick: available {KickApi.IsAvailable}, state {kick.State}, detail \"{kick.Detail}\", obs on {kick.ObsOn}");
                    Shot("k1-card.png");
                    kick.ConnectCommand.Execute(null);
                    for (int i = 0; i < 100 && kick.State != TwitchState.Connected && kick.Status != TargetStatus.Failed; i++) await Task.Delay(100);
                    lock (kickLog) foreach (var l in kickLog) Console.WriteLine($"   {l}");
                    Console.WriteLine($"after connect: {kick.State}, on {kick.IsOn}, \"{kick.Detail}\", \"{kick.StatusText}\", hint \"{kick.ChannelHint}\", token file {File.Exists(KickTokenStore.FilePath)}");
                    Shot("k2-connected.png");

                    async Task KickSay(string text, string label)
                    {
                        kick.Deliver(null, text, null);
                        for (int i = 0; i < 50; i++) { await Task.Delay(100); if (kick.StatusText.StartsWith("Sent") || kick.Status == TargetStatus.Failed) break; }
                        string last; lock (kickChat) last = kickChat.LastOrDefault() ?? "";
                        Console.WriteLine($"{label}: \"{kick.StatusText}\" | posted {last}");
                    }
                    await KickSay("Hello Kick chat!", "own channel");
                    kick.Channel = "other";
                    await KickSay("Hello other channel", "other channel");
                    kick.Channel = "nobody";
                    await KickSay("Lost", "unknown channel");
                    kick.Channel = "";
                    kickExpireOnce = true;
                    await KickSay("After the token ran out", "token renewed");
                    kickNotSent = true;
                    await KickSay("Filtered", "not posted");
                    kickNotSent = false;
                    await KickSay(new string('a', 520) + " 😀", "long message");
                    string longOne; lock (kickChat) longOne = kickChat.Last();
                    var content = System.Text.Json.JsonDocument.Parse(longOne).RootElement.GetProperty("content").GetString()!;
                    Console.WriteLine($"   long message sent as {new System.Globalization.StringInfo(content).LengthInTextElements} characters, ends with \"{content[^3..]}\"");

                    // I'm streaming, on Kick
                    kick.StopOnStreamEnd = true;
                    Console.WriteLine($"I'm streaming: watches {kick.WatchesStream} | {kick.StreamEndHint}");
                    await Task.Delay(200);
                    {
                        var card = (FrameworkElement)window.FindName("KickCard");
                        var stack = new Stack<DependencyObject>([card]);
                        while (stack.Count > 0)
                        {
                            var node = stack.Pop();
                            if (node is CheckBox cb) Console.WriteLine($"   switch \"{System.Windows.Automation.AutomationProperties.GetName(cb)}\" checked {cb.IsChecked} enabled {cb.IsEnabled} visible {cb.IsVisible}");
                            for (int c = 0; c < VisualTreeHelper.GetChildrenCount(node); c++) stack.Push(VisualTreeHelper.GetChild(node, c));
                        }
                        Console.WriteLine($"   StreamSwitch {kick.StreamSwitch}");
                    }
                    var listening = typeof(MainViewModel).GetProperty(nameof(MainViewModel.IsListening))!;
                    var check = typeof(MainViewModel).GetMethod("CheckStreamAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
                    listening.SetValue(vm, true);
                    typeof(MainViewModel).GetProperty(nameof(MainViewModel.StatusText))!.SetValue(vm, "listening");
                    foreach (var (live, label) in new[] { (false, "not live yet"), (true, "live"), (false, "offline 1"), (false, "offline 2") })
                    {
                        kickLive = live;
                        await (Task)check.Invoke(vm, null)!;
                        Console.WriteLine($"stream {label,-12} -> status \"{vm.StatusText}\" | card \"{kick.StreamStatus}\"");
                    }
                    Shot("k3-streaming.png");
                    var kickSaved = StateStore.Load();
                    Console.WriteLine($"saved: on {kickSaved.KickOn}, channel \"{kickSaved.KickChannel}\", stop on end {kickSaved.KickStopOnStreamEnd}; stream key in the log: {kickLog.Any(l => l.Contains("secret-key"))}");
                    kick.DisconnectCommand.Execute(null);
                    await Task.Delay(500);
                    lock (kickLog) Console.WriteLine($"after disconnect: {kick.State}, token file {File.Exists(KickTokenStore.FilePath)}, revoke asked {kickLog.Any(l => l.StartsWith("POST /oauth/revoke"))}");
                    // a build without the Kick app
                    KickApi.ClientSecret = "";
                    Console.WriteLine($"without the app: can connect {kick.ConnectCommand.CanExecute(null)}, detail \"{kick.Detail}\"");
                    window.Closed += (_, _) => app.Shutdown();
                    window.Close();
                    return;
                }
                if (args.Length > 4 && args[3] == "import")
                {
                    // ---- a Curses template imported as a text template, then an avatar added to it and played
                    var obs = vm.Obs;
                    obs.OpenCommand.Execute(null);
                    await Task.Delay(700);
                    Shot("i1-list.png");
                    var drop = (FrameworkElement)window.FindName("ObsDropHint");
                    drop.Visibility = Visibility.Visible;
                    await Task.Delay(200);
                    Shot("i1b-drop-hint.png");
                    drop.Visibility = Visibility.Collapsed;
                    Console.WriteLine($"can import: .cursestmp {ObsViewModel.CanImport(args[4])}, .png {ObsViewModel.CanImport("x.png")}");
                    Console.WriteLine($"not a template: {obs.ImportTemplates([Path.Combine(sandbox, "beep.cursestmp")])} added | {obs.Status}");
                    File.WriteAllBytes(Path.Combine(sandbox, "junk.cursestmp"), [1, 2, 3, 4, 5, 200, 7]);
                    Console.WriteLine($"junk file: {obs.ImportTemplates([Path.Combine(sandbox, "junk.cursestmp")])} added | {obs.Status}");

                    var added = obs.ImportTemplates([args[4]]);
                    var t = obs.Editing!;
                    var s = t.Style;
                    Console.WriteLine($"imported {added}: \"{t.Name}\" {s.Width}x{s.Height} | status: {obs.Status}");
                    Console.WriteLine($"  text: font \"{s.FontFamily}\" (in list {obs.Families.Contains(s.FontFamily)}) {s.FontSize}px w{s.FontWeight} {s.Color} align {s.HorizontalAlign}/{s.VerticalAlign} auto {s.AutoWidth}/{s.AutoHeight} pad {s.PaddingX}");
                    Console.WriteLine($"  box: {s.Background} {s.ImageFit} slice {s.SliceSize}x{s.SliceScale} picture \"{s.BackgroundImage}\" border {s.Border}");
                    Console.WriteLine($"  animation: {s.Animate} {s.CharacterInterval}/{s.WordPause}/{s.SentenceInterval} ms, clear after {s.HideAfterSeconds}s in {s.ClearDuration}ms");
                    Console.WriteLine($"  typing sound: {s.TypingSound.Kind} \"{s.TypingSound.File}\" vol {s.TypingSound.Volume}");
                    var preview = (Microsoft.Web.WebView2.Wpf.WebView2)window.FindName("ObsPreview");
                    for (int i = 0; i < 40 && preview.CoreWebView2 is null; i++)
                        await Task.Delay(250);
                    await Task.Delay(2000);
                    Shot("i2-imported.png");

                    // an avatar: two faces drawn here, mouth closed and open
                    string Face(string name, bool open)
                    {
                        var path = Path.Combine(sandbox, name);
                        var bmp = new RenderTargetBitmap(96, 96, 96, 96, PixelFormats.Pbgra32);
                        var dv = new DrawingVisual();
                        using (var dc = dv.RenderOpen())
                        {
                            dc.DrawEllipse(Brushes.Gold, new Pen(Brushes.Black, 3), new Point(48, 48), 44, 44);
                            dc.DrawEllipse(Brushes.Black, null, new Point(33, 38), 5, 7);
                            dc.DrawEllipse(Brushes.Black, null, new Point(63, 38), 5, 7);
                            if (open) dc.DrawEllipse(Brushes.DarkRed, new Pen(Brushes.Black, 2), new Point(48, 68), 14, 11);
                            else dc.DrawLine(new Pen(Brushes.Black, 3), new Point(34, 68), new Point(62, 68));
                        }
                        bmp.Render(dv);
                        var enc = new PngBitmapEncoder();
                        enc.Frames.Add(BitmapFrame.Create(bmp));
                        using (var file = File.Create(path)) enc.Save(file);
                        return path;
                    }
                    Console.WriteLine($"avatar before: on {t.Avatar}");
                    Console.WriteLine($"base picture set {obs.SetAvatarImage(t, "base", args.Length > 6 ? args[5] : Face("closed.png", false))} -> on {t.Avatar} \"{s.AvatarImage}\" ({t.AvatarImageText})");
                    Console.WriteLine($"active picture set {obs.SetAvatarImage(t, "active", args.Length > 6 ? args[6] : Face("open.png", true))} -> \"{s.AvatarActiveImage}\" ({t.AvatarActiveImageText})");
                    Console.WriteLine($"not a picture: {obs.SetAvatarImage(t, "base", Path.Combine(sandbox, "junk.cursestmp"))} | {obs.Status}");
                    t.AvatarX = 400; t.AvatarY = 20; t.AvatarWidth = 90; t.AvatarHeight = 90;
                    t.AvatarOpacity = 0.8; t.AvatarActiveOpacity = 1; t.AvatarClearDelay = 3; t.AvatarClearDuration = 300; t.AvatarTransition = 120;
                    t.AvatarWidth = 0; // clamped
                    Console.WriteLine($"avatar: {t.AvatarX},{t.AvatarY} {t.AvatarWidth}x{t.AvatarHeight} opacity {t.AvatarOpacityText}/{t.AvatarActiveOpacityText} clear {t.AvatarClearDelayText} in {t.AvatarClearDurationText} {t.AvatarTransitionText}");
                    t.AvatarWidth = 90;
                    using var http = new System.Net.Http.HttpClient();
                    var port = obs.PortText;
                    foreach (var url in new[] { $"/avatar/{t.Id}/base", $"/avatar/{t.Id}/active", $"/avatar/{t.Id}/other", $"/bg/{t.Id}", $"/sound/{t.Id}/typing" })
                    {
                        var r = await http.GetAsync($"http://127.0.0.1:{port}{url}");
                        Console.WriteLine($"  {url}: {(int)r.StatusCode} {r.Content.Headers.ContentType} {r.Content.Headers.ContentLength}");
                    }

                    // open the Avatar section so it shows in the screenshot
                    Expander? Section(string header)
                    {
                        var stack = new Stack<DependencyObject>([window]);
                        while (stack.Count > 0)
                        {
                            var node = stack.Pop();
                            if (node is Expander ex && Equals(ex.Header, header)) return ex;
                            for (int c = 0; c < VisualTreeHelper.GetChildrenCount(node); c++) stack.Push(VisualTreeHelper.GetChild(node, c));
                        }
                        return null;
                    }
                    var avatarSection = Section("Avatar");
                    if (avatarSection is not null) { avatarSection.IsExpanded = true; await Task.Delay(300); avatarSection.BringIntoView(); }
                    await Task.Delay(1500);
                    async Task<string> Opacities() => await preview.CoreWebView2.ExecuteScriptAsync(
                        "JSON.stringify([getComputedStyle(avatarBase).opacity, getComputedStyle(avatarActive).opacity, getComputedStyle(avatar).display, getComputedStyle(box).borderImageSource.slice(0, 30), box.offsetWidth + 'x' + box.offsetHeight])");
                    Console.WriteLine($"page before talking (base, active, display, frame, box): {await Opacities()}");
                    Shot("i3-avatar.png");
                    obs.PlayDemoCommand.Execute(null);
                    await Task.Delay(500);
                    // with a turn every 120 ms, sampling every 40 ms should see both pictures several times
                    var turns = new List<string>();
                    for (int i = 0; i < 25; i++)
                    {
                        var o = await preview.CoreWebView2.ExecuteScriptAsync(
                            "getComputedStyle(avatarActive).opacity === '1' ? 'A' : getComputedStyle(avatarBase).opacity === '0.8' ? 'b' : '?'");
                        turns.Add(o.Trim('"'));
                        await Task.Delay(40);
                    }
                    Console.WriteLine($"page while writing (A = active, b = base, every 40 ms): {string.Concat(turns)}");
                    Shot("i4-talking.png");
                    for (int i = 0; i < 80; i++)
                    {
                        await Task.Delay(250);
                        var o = await Opacities();
                        if (o.StartsWith("\"[\\\"0.8")) { Console.WriteLine($"page after writing (+{(i + 1) * 250} ms): {o}"); break; }
                    }
                    Shot("i5-done.png");

                    // ---- glitch probe: frames of the real window (the preview included), while idle, while a setting
                    // changes quickly, and when the tile picture is taken; then the clear race, run in the page itself.
                    var probe = Path.Combine(args[2], "probe");
                    Directory.CreateDirectory(probe);
                    var hwnd = new System.Windows.Interop.WindowInteropHelper(window).Handle;
                    var previewBox = preview.TransformToAncestor(window).TransformBounds(new Rect(0, 0, preview.ActualWidth, preview.ActualHeight));
                    var dpi = VisualTreeHelper.GetDpi(window);
                    var region = new Int32Rect((int)(previewBox.X * dpi.DpiScaleX), (int)(previewBox.Y * dpi.DpiScaleY),
                        (int)(previewBox.Width * dpi.DpiScaleX), (int)(previewBox.Height * dpi.DpiScaleY));
                    var frames = new List<(string Label, long Ms, string Hash)>();
                    var clock = System.Diagnostics.Stopwatch.StartNew();
                    int frameNo = 0;
                    void Frame(string label)
                    {
                        var shot = Native.PrintWindow(hwnd);
                        if (shot is null) return;
                        var crop = new CroppedBitmap(shot, new Int32Rect(region.X, region.Y,
                            Math.Min(region.Width, shot.PixelWidth - region.X), Math.Min(region.Height, shot.PixelHeight - region.Y)));
                        var pixels = new byte[crop.PixelWidth * crop.PixelHeight * 4];
                        crop.CopyPixels(pixels, crop.PixelWidth * 4, 0);
                        var hash = Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(pixels))[..8];
                        frames.Add((label, clock.ElapsedMilliseconds, hash));
                        var enc = new PngBitmapEncoder();
                        enc.Frames.Add(BitmapFrame.Create(crop));
                        using var file = File.Create(Path.Combine(probe, $"{frameNo++:000}-{label}.png"));
                        enc.Save(file);
                    }
                    // scripts that take a while: started, then asked for their answer until it is there
                    async Task<string> RunAsync(string body)
                    {
                        await preview.CoreWebView2.ExecuteScriptAsync("window.__probe = undefined; (async () => { " + body + " })().then(r => window.__probe = String(r), e => window.__probe = 'error ' + e)");
                        for (int i = 0; i < 400; i++)
                        {
                            await Task.Delay(50);
                            var got = await preview.CoreWebView2.ExecuteScriptAsync("window.__probe === undefined ? null : window.__probe");
                            if (got != "null") return got;
                        }
                        return "(no answer)";
                    }
                    Console.WriteLine("after the demo (sentences, needed height, box height): " + await RunAsync("while (working) await new Promise(r => setTimeout(r, 100)); return box.children.length + ' ' + box.scrollHeight + ' ' + box.clientHeight;"));
                    await Task.Delay(1500); // the tile picture after the demo
                    if (args.Length > 6)
                    {
                        // as in the recording: 800 wide, the avatar inside the frame on the left, then the editor opened afresh
                        t.CanvasWidth = 800; t.AvatarX = 20; t.AvatarY = 20; t.AvatarWidth = 110; t.AvatarHeight = 110;
                        obs.BackCommand.Execute(null); await Task.Delay(500); obs.Editing = t;
                        for (int i = 0; i < 50; i++) { Frame("enter"); await Task.Delay(60); }
                    }
                    for (int i = 0; i < 10; i++) { Frame("idle"); await Task.Delay(100); }
                    for (int i = 0; i < 16; i++) { t.FontSize = 25 + i; Frame("drag"); await Task.Delay(40); }
                    // the tile picture is taken 0.9 s after the last change: watch that moment closely
                    for (int i = 0; i < 30; i++) { Frame("after"); await Task.Delay(50); }
                    t.FontSize = 25;
                    string Summary(string label)
                    {
                        var run = frames.Where(f => f.Label == label).ToList();
                        return $"{label}: {run.Count} frames, {run.Select(f => f.Hash).Distinct().Count()} different: " +
                               string.Join(" ", run.Select(f => f.Hash[..3]));
                    }
                    Console.WriteLine($"probe frames ({region.Width}x{region.Height}), first idle frame blank: {frames.FirstOrDefault().Hash}");
                    foreach (var label in new[] { "enter", "idle", "drag", "after" }) Console.WriteLine("  " + Summary(label));

                    // the race: a sentence that arrives while the box fades out must stay on screen
                    var race = await RunAsync(@"
                        const wait = ms => new Promise(r => setTimeout(r, ms));
                        receive('First sentence.');
                        while (working) await wait(50);
                        clearBox(true);
                        await wait(60);
                        receive('Second sentence.');
                        await wait((style.clearDuration || 0) + 400);
                        while (working) await wait(50);
                        return 'class=[' + box.className + '] text=[' + box.textContent + ']';");
                    Console.WriteLine($"race (sentence during the fade): {race}");
                    // clear delay: hidden 3 s after the last sentence, back with the next
                    var avatarClear = await RunAsync(@"
                        const wait = ms => new Promise(r => setTimeout(r, ms));
                        const o = () => getComputedStyle(avatar).opacity;
                        const shown = o();
                        await wait(3600);
                        const later = o();
                        receive('Back again.');
                        await wait(100);
                        return 'after the sentence ' + shown + ', 3.6 s later ' + later + ', with the next ' + o();");
                    Console.WriteLine($"avatar clear: {avatarClear}");
                    // no overlap: the text's left edge against the avatar's right edge (the avatar is on the right here)
                    var overlap = await preview.CoreWebView2.ExecuteScriptAsync(
                        "(() => { const a = avatar.getBoundingClientRect(), r = document.createRange(); r.selectNodeContents(box); const t = r.getBoundingClientRect();" +
                        " return 'text right ' + Math.round(t.right) + ' avatar left ' + Math.round(a.left) + ' box padding ' + getComputedStyle(box).padding; })()");
                    Console.WriteLine($"overlap (avatar right): {overlap}");
                    t.AvatarX = 20; t.AvatarY = 40; await Task.Delay(400);
                    overlap = await preview.CoreWebView2.ExecuteScriptAsync(
                        "(() => { const a = avatar.getBoundingClientRect(), r = document.createRange(); r.selectNodeContents(box); const t = r.getBoundingClientRect();" +
                        " return 'text left ' + Math.round(t.left) + ' avatar right ' + Math.round(a.right) + ' box padding ' + getComputedStyle(box).padding; })()");
                    Console.WriteLine($"overlap (avatar left, inside the frame): {overlap}");
                    t.AutoWidth = true; await Task.Delay(400);
                    overlap = await preview.CoreWebView2.ExecuteScriptAsync(
                        "(() => { const a = avatar.getBoundingClientRect(), b = box.getBoundingClientRect();" +
                        " return 'box left ' + Math.round(b.left) + ' avatar right ' + Math.round(a.right) + ' canvas padding ' + getComputedStyle(document.getElementById(\"canvas\")).padding; })()");
                    Console.WriteLine($"overlap (auto width: the box moves aside): {overlap}");
                    await preview.CoreWebView2.ExecuteScriptAsync("window.walktalkDemo()");
                    await Task.Delay(1500);
                    Frame("left-avatar");
                    t.AutoWidth = false;
                    await Task.Delay(400);
                    Frame("left-avatar-full");

                    // saved with the settings, and the files go away with the text template
                    obs.BackCommand.Execute(null);
                    await Task.Delay(1500);
                    Shot("i6-list.png");
                    var savedImport = StateStore.Load().ObsCanvases.FirstOrDefault(c => c.Id == t.Id);
                    Console.WriteLine($"saved: avatar {savedImport?.Avatar} \"{savedImport?.AvatarImage}\" \"{savedImport?.AvatarActiveImage}\" {savedImport?.AvatarX},{savedImport?.AvatarY} fit {savedImport?.ImageFit}");
                    var files = Directory.GetFiles(WhisperStt.Core.Obs.OverlayImages.Directory, t.Id + "*").Select(Path.GetFileName).ToList();
                    Console.WriteLine($"files: {string.Join(", ", files)}");
                    obs.ImportTemplates([args[4]]);
                    Console.WriteLine($"imported again: \"{obs.Editing?.Name}\", templates {obs.Canvases.Count}");
                    obs.Editing = t;
                    obs.DeleteCommand.Execute(null);
                    obs.DeleteCommand.Execute(null);
                    Console.WriteLine($"after delete: files left {Directory.GetFiles(WhisperStt.Core.Obs.OverlayImages.Directory, t.Id + "*").Length}, templates {obs.Canvases.Count}");
                    obs.IsOpen = false;
                    window.Closed += (_, _) => app.Shutdown();
                    window.Close();
                    return;
                }
                if (args.Length > 3 && args[3] == "obs")
                {
                    // ---- the OBS overlay: two canvases, styled differently; fonts, picture, port; what each page gets
                    var obs = vm.Obs;
                    obs.OpenCommand.Execute(null);
                    await Task.Delay(600);
                    Console.WriteLine($"dialog open {obs.IsOpen}, server running {obs.IsRunning}, canvases {obs.Canvases.Count} | {obs.Status}");
                    obs.AddCommand.Execute(null);
                    var canvas1 = obs.Editing!;
                    canvas1.CanvasWidth = 1280; canvas1.CanvasHeight = 300;
                    canvas1.FontSize = 64; canvas1.TextColor = "#FFE45C"; canvas1.TextColor = "not a color";
                    canvas1.Case = WhisperStt.Core.Obs.TextCase.Uppercase;
                    canvas1.FontWeight = 900;
                    canvas1.ShadowX = 4; canvas1.ShadowY = 4; canvas1.ShadowBlur = 8; canvas1.ShadowColor = "#AA000000";
                    canvas1.Outline = true; canvas1.OutlineWidth = 4; canvas1.OutlineColor = "#1A1A40";
                    canvas1.Lines = 2; canvas1.HideAfter = 0;
                    canvas1.AutoWidth = true; canvas1.AutoHeight = true; canvas1.PaddingX = 28; canvas1.PaddingY = 10;
                    canvas1.Background = WhisperStt.Core.Obs.BackgroundType.Gradient;
                    canvas1.BackgroundColor = "#CC9146FF"; canvas1.BackgroundColor2 = "#CC00F5D4"; canvas1.GradientAngle = 90;
                    canvas1.Border = true; canvas1.BorderWidth = 3; canvas1.BorderColor = "#FFFFFF"; canvas1.BorderRadius = 24;
                    canvas1.Animate = true; canvas1.RevealUnit = WhisperStt.Core.Obs.RevealUnit.Character; canvas1.RevealEffect = WhisperStt.Core.Obs.RevealEffect.Pop;
                    canvas1.CharacterInterval = 60; canvas1.WordPause = 120; canvas1.SentenceInterval = 800;
                    canvas1.ReplacePrevious = true; canvas1.ClearAnimation = WhisperStt.Core.Obs.ClearAnimation.SlideUp; canvas1.ClearDuration = 500;
                    canvas1.Sounds[0].Kind = "typewriter"; canvas1.Sounds[0].Volume = 0.4;
                    canvas1.Sounds[1].Kind = "pop";
                    canvas1.Sounds[3].Kind = "whoosh-out";
                    // a sound file of our own for "show": a short beep written as a WAV
                    var wavPath = Path.Combine(sandbox, "beep.wav");
                    {
                        const int rate = 22050; var samples = rate / 5;
                        using var wav = new BinaryWriter(File.Create(wavPath));
                        wav.Write("RIFF"u8); wav.Write(36 + samples * 2); wav.Write("WAVEfmt "u8); wav.Write(16); wav.Write((short)1); wav.Write((short)1);
                        wav.Write(rate); wav.Write(rate * 2); wav.Write((short)2); wav.Write((short)16); wav.Write("data"u8); wav.Write(samples * 2);
                        for (int i = 0; i < samples; i++) wav.Write((short)(Math.Sin(2 * Math.PI * 880 * i / rate) * 8000 * (1 - (double)i / samples)));
                    }
                    Console.WriteLine($"sound file set: {obs.SetSoundFile(canvas1.Sounds[2], wavPath)} -> {canvas1.Sounds[2].Kind} {canvas1.Style.ShowSound.File} ({canvas1.Sounds[2].FileText})");
                    Console.WriteLine($"canvas 1 \"{canvas1.Name}\" {canvas1.Url} | color after a bad value {canvas1.TextColor}");

                    obs.FontQuery = "bang";
                    for (int i = 0; i < 60 && obs.FontResults.Count == 0 && !obs.SearchStatus.StartsWith("Couldn't") && !obs.SearchStatus.StartsWith("No "); i++)
                        await Task.Delay(500);
                    var bangers = obs.FontResults.FirstOrDefault(r => r.Family == "Bangers");
                    if (bangers is not null)
                    {
                        obs.FontActionCommand.Execute(bangers);
                        for (int i = 0; i < 120 && !bangers.IsInstalled && !obs.SearchStatus.StartsWith("Couldn't"); i++)
                            await Task.Delay(500);
                    }
                    obs.FontQuery = "Inter";
                    for (int i = 0; i < 20 && !obs.FontResults.Any(r => r.Family == "Inter"); i++)
                        await Task.Delay(300);
                    var inter = obs.FontResults.FirstOrDefault(r => r.Family == "Inter");
                    Console.WriteLine($"fonts: Bangers installed {bangers?.IsInstalled}, canvas 1 font \"{canvas1.FontFamily}\"");
                    var preview = (Microsoft.Web.WebView2.Wpf.WebView2)window.FindName("ObsPreview");
                    for (int i = 0; i < 40 && preview.CoreWebView2 is null; i++)
                        await Task.Delay(250);
                    Console.WriteLine($"preview: browser ready {preview.CoreWebView2 is not null}, showing {preview.Source}");
                    await Task.Delay(1500);
                    Shot("o1-editor.png");

                    // alignment: icon buttons instead of lists
                    System.Windows.Controls.RadioButton? AlignButton(string name)
                    {
                        var stack = new Stack<DependencyObject>([window]);
                        while (stack.Count > 0)
                        {
                            var node = stack.Pop();
                            if (node is System.Windows.Controls.RadioButton rb && System.Windows.Automation.AutomationProperties.GetName(rb) == name)
                                return rb;
                            for (int c = 0; c < System.Windows.Media.VisualTreeHelper.GetChildrenCount(node); c++)
                                stack.Push(System.Windows.Media.VisualTreeHelper.GetChild(node, c));
                        }
                        return null;
                    }
                    var alignRight = AlignButton("Align right");
                    var alignTop = AlignButton("Align top");
                    Console.WriteLine($"align: before {canvas1.HorizontalAlign}/{canvas1.VerticalAlign}, center checked {AlignButton("Align center")?.IsChecked}, bottom checked {AlignButton("Align bottom")?.IsChecked}");
                    alignRight?.BringIntoView();
                    if (alignRight is not null) alignRight.IsChecked = true;
                    if (alignTop is not null) alignTop.IsChecked = true;
                    await Task.Delay(400);
                    Console.WriteLine($"align: after clicks {canvas1.HorizontalAlign}/{canvas1.VerticalAlign}, center checked {AlignButton("Align center")?.IsChecked}");
                    Shot("o1b-align.png");
                    canvas1.HorizontalAlign = WhisperStt.Core.Obs.HorizontalAlign.Center;
                    Console.WriteLine($"align: set from code -> center checked {AlignButton("Align center")?.IsChecked}, right checked {alignRight?.IsChecked}, top checked {alignTop?.IsChecked}");
                    canvas1.VerticalAlign = WhisperStt.Core.Obs.VerticalAlign.Bottom;
                    var caseBefore = canvas1.Case;
                    var lower = AlignButton("Lowercase");
                    Console.WriteLine($"case: before {caseBefore}, uppercase checked {AlignButton("Uppercase")?.IsChecked}");
                    if (lower is not null) lower.IsChecked = true;
                    await Task.Delay(300);
                    Console.WriteLine($"case: after click {canvas1.Case}, uppercase checked {AlignButton("Uppercase")?.IsChecked}");
                    Shot("o1c-case.png");
                    canvas1.Case = caseBefore;

                    // second canvas: a plain one with a picture background, from the + tile
                    obs.BackCommand.Execute(null);
                    obs.AddCommand.Execute(null);
                    var canvas2 = obs.Editing!;
                    canvas2.Name = "Chat box";
                    canvas2.CanvasWidth = 600; canvas2.CanvasHeight = 600;
                    canvas2.HorizontalAlign = WhisperStt.Core.Obs.HorizontalAlign.Left;
                    canvas2.VerticalAlign = WhisperStt.Core.Obs.VerticalAlign.Top;
                    canvas2.Lines = 4;
                    if (inter is not null)
                    {
                        obs.FontActionCommand.Execute(inter);
                        for (int i = 0; i < 120 && !inter.IsInstalled && !obs.SearchStatus.StartsWith("Couldn't"); i++)
                            await Task.Delay(500);
                    }
                    canvas2.FontWeight = 300;
                    var picture = Path.Combine(sandbox, "picture.png");
                    var bitmap = new RenderTargetBitmap(64, 64, 96, 96, PixelFormats.Pbgra32);
                    var drawing = new DrawingVisual();
                    using (var dc = drawing.RenderOpen())
                        dc.DrawRectangle(new LinearGradientBrush(Colors.DarkSlateBlue, Colors.DarkOrange, 45), null, new Rect(0, 0, 64, 64));
                    bitmap.Render(drawing);
                    var png = new PngBitmapEncoder();
                    png.Frames.Add(BitmapFrame.Create(bitmap));
                    using (var file = File.Create(picture))
                        png.Save(file);
                    canvas2.Background = WhisperStt.Core.Obs.BackgroundType.Image;
                    canvas2.SetImage(WhisperStt.Core.Obs.OverlayImages.Import(canvas2.Id, picture));
                    Console.WriteLine($"canvas 2 \"{canvas2.Name}\" font \"{canvas2.FontFamily}\" weight {canvas2.FontWeight}, picture \"{canvas2.Style.BackgroundImage}\" ({canvas2.ImageText})");
                    await Task.Delay(800);
                    await Task.Delay(1500);
                    Shot("o2-editor-picture.png");
                    obs.BackCommand.Execute(null);
                    for (int i = 0; i < 40 && !(canvas1.HasThumbnail && canvas2.HasThumbnail); i++) await Task.Delay(250);
                    Console.WriteLine($"tile pictures: canvas 1 {canvas1.HasThumbnail}, canvas 2 {canvas2.HasThumbnail}");
                    Shot("o3-canvases.png");

                    // what each OBS page receives
                    using var http = new System.Net.Http.HttpClient();
                    async Task<List<string>> Listen(string id, Func<Task> act)
                    {
                        using var stream = await http.GetStreamAsync($"http://127.0.0.1:{obs.PortText}/events?c={id}");
                        using var reader = new StreamReader(stream);
                        var got = new List<string>();
                        var reading = Task.Run(async () =>
                        {
                            string? line;
                            while ((line = await reader.ReadLineAsync()) is not null)
                                if (line.StartsWith("event:") || line.StartsWith("data:"))
                                    lock (got) got.Add(line);
                        });
                        await Task.Delay(300);
                        await act();
                        await Task.Delay(500);
                        lock (got) return [.. got];
                    }
                    var onTranscribed = typeof(MainViewModel).GetMethod("OnTranscribed", BindingFlags.Instance | BindingFlags.NonPublic)!;
                    void SayIt(string text) => onTranscribed.Invoke(vm, [new TranscriptSegment(TimeSpan.Zero, TimeSpan.FromSeconds(1), text, 0.9f)]);
                    var page = await http.GetStringAsync(canvas1.Url);
                    Console.WriteLine($"page for canvas 1: {page.Length} chars | picture served: {(await http.GetAsync($"http://127.0.0.1:{obs.PortText}/bg/{canvas2.Id}")).StatusCode}");
                    canvas2.IsOn = false;
                    var toFirst = await Listen(canvas1.Id, () => { SayIt("Hello chat, welcome to the stream!"); return Task.CompletedTask; });
                    var toSecond = await Listen(canvas2.Id, () => { SayIt("Canvas two is off, so nothing here."); return Task.CompletedTask; });
                    Console.WriteLine("canvas 1 got:");
                    foreach (var e in toFirst) Console.WriteLine($"   {(e.Length > 150 ? e[..150] + "…" : e)}");
                    Console.WriteLine($"canvas 2 (off) got lines: {toSecond.Count(e => e == "event: line")}");
                    canvas2.IsOn = true;
                    SayIt("Today we try two canvases.");
                    SayIt("The second one shows four sentences.");

                    // port change
                    obs.PortText = "7495";
                    obs.ApplyPortCommand.Execute(null);
                    await Task.Delay(300);
                    Console.WriteLine($"after the port change: {canvas1.Url} | running {obs.IsRunning} | {obs.Status}");
                    var moved = await http.GetAsync(canvas1.Url);
                    Console.WriteLine($"page on the new port: {moved.StatusCode}");
                    SayIt("Hello chat, welcome to the stream!");
                    SayIt("Today we try two canvases.");

                    // deleting asks twice
                    obs.AddCommand.Execute(null);
                    obs.DeleteCommand.Execute(null);
                    var asked = obs.DeleteText;
                    obs.DeleteCommand.Execute(null);
                    Console.WriteLine($"delete: canvas1 press \"{asked}\", canvases now {obs.Canvases.Count}, editing {obs.IsEditing}");
                    var savedState = StateStore.Load();
                    Console.WriteLine($"saved: {savedState.ObsCanvases.Count} canvases on port {savedState.ObsPort}: {string.Join(", ", savedState.ObsCanvases.Select(c => $"{c.Name} {c.Width}x{c.Height} on={c.IsOn}"))}");
                    Console.WriteLine($"KEEP-OPEN: 45 s at {canvas1.Url} and {canvas2.Url}");
                    await Task.Delay(45_000);
                    obs.IsOpen = false;
                    foreach (var c in obs.Canvases) c.IsOn = false;
                    await Task.Delay(300);
                    Console.WriteLine($"after switching everything off and closing: server running {obs.IsRunning}");
                    window.Closed += (_, _) => app.Shutdown();
                    window.Close();
                    return;
                }
                if (args.Length > 3 && args[3] == "dialogs")
                {
                    // ---- every dialog opens with the shared frame and closes on a click outside it
                    var dialogs = new (string Name, Action Open, Func<bool> IsOpen, string? Overlay)[]
                    {
                        ("hints", () => vm.OpenHintsCommand.Execute(null), () => vm.IsHintsOpen, "HintsOverlay"),
                        ("replacements", () => vm.Replacements.OpenCommand.Execute(null), () => vm.Replacements.IsOpen, "ReplacementsOverlay"),
                        ("read-aloud", () => vm.ReadAloud.OpenCommand.Execute(null), () => vm.ReadAloud.IsOpen, "ReadAloudOverlay"),
                        ("voice-training", () => vt.OpenCommand.Execute(null), () => vt.IsOpen, null),
                    };
                    foreach (var (name, open, isOpen, overlayName) in dialogs)
                    {
                        open();
                        await Task.Delay(700); // let the opening animation finish
                        Shot($"d-{name}.png");
                        var opened = isOpen();
                        if (overlayName is not null && window.FindName(overlayName) is UIElement overlay)
                            overlay.RaiseEvent(new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0,
                                System.Windows.Input.MouseButton.Left) { RoutedEvent = UIElement.MouseLeftButtonDownEvent });
                        else
                            vm.CloseDialogsCommand.Execute(null);
                        await Task.Delay(200);
                        Console.WriteLine($"{name,-15} opened {opened}, closed by {(overlayName is null ? "Esc" : "a click outside")}: {!isOpen()}");
                    }
                    Console.WriteLine($"test button text: \"{MainViewModel.TestText}\" | Twitch card: {vm.Twitch.Detail}");

                    // ---- the microphone path shared by dictation and voice training (nothing is kept)
                    if (vm.Microphones.Count > 0)
                    {
                        var recorder = new MicRecorder();
                        float loudest = 0;
                        recorder.LevelChanged += level => loudest = Math.Max(loudest, level);
                        recorder.Start(0);
                        await Task.Delay(700);
                        var bytes = recorder.Take().Length;
                        await recorder.StopAsync();
                        await recorder.StopAsync();
                        Console.WriteLine($"voice-training recorder: {bytes} bytes in 0.7 s (expected about {16000 * 2 * 7 / 10}), level meter moved: {loudest > 0}, stopped twice without error");

                        await using var tiny = await WhisperEngine.LoadAsync("tiny", "en");
                        var transcriber = new LiveTranscriber(tiny);
                        var levels = 0;
                        Exception? failed = null;
                        transcriber.LevelChanged += _ => Interlocked.Increment(ref levels);
                        transcriber.MicrophoneFailed += ex => failed = ex;
                        transcriber.StartMicrophone(0);
                        await Task.Delay(700);
                        await transcriber.StopAsync();
                        await transcriber.DisposeAsync();
                        Console.WriteLine($"dictation microphone: {levels} level updates in 0.7 s (expected about 14), failure reported: {failed?.Message ?? "none"}, stopped and disposed without error");
                    }
                    window.Closed += (_, _) => app.Shutdown();
                    window.Close();
                    return;
                }
                if (args.Length > 3 && args[3] == "train")
                {
                    // ---- a full training: two passes, the second on every recording
                    vm.SelectedModel = "turbo";
                    vt.OpenCommand.Execute(null);
                    await Task.Delay(3000);
                    Console.WriteLine($"intro: {vt.RecordedText}");
                    Console.WriteLine($"       button \"{vt.TrainText}\" enabled {vt.TrainCommand.CanExecute(null)} | {vt.TrainHint}");
                    Console.WriteLine($"       options: {string.Join("  ", vt.ShareOptions.Select(o => $"{o.Label}={o.TimeText}"))}");
                    Shot("t1-intro.png");
                    var clock = System.Diagnostics.Stopwatch.StartNew();
                    vt.TrainCommand.Execute(null);
                    await Task.Delay(1500);
                    var last = "";
                    var shots = 0;
                    while (vt.Step == VoiceTrainingStep.Working && clock.Elapsed < TimeSpan.FromMinutes(25))
                    {
                        await Task.Delay(2000);
                        var now = vt.ProgressText.Split(':')[0];
                        if (now != last)
                            Console.WriteLine($"   [{clock.Elapsed:mm\\:ss}] {vt.ProgressText} ({vt.Progress:P0})");
                        if (now != last && vt.ProgressText.StartsWith("Training on your voice") && shots++ < 2)
                            Shot($"t2-working-{shots}.png");
                        last = now;
                    }
                    await Task.Delay(500);
                    Console.WriteLine($"finished after {clock.Elapsed:mm\\:ss}: step {vt.Step} | {vt.IntroMessage}");
                    Console.WriteLine($"detail while working: {vt.ProgressDetail}");
                    Console.WriteLine($"title : {vt.ResultTitle}");
                    Console.WriteLine($"detail: {vt.ResultDetail}");
                    Console.WriteLine($"tiles : {vt.BeforeLabel} {vt.BeforeText} -> {vt.AfterLabel} {vt.AfterText} | can use {vt.CanUse}");
                    foreach (var example in vt.Examples)
                        Console.WriteLine($"   \"{example.Sentence}\"\n      before: {example.Before}\n      after : {example.After}");
                    Shot("t3-result.png");
                    if (vt.CanUse)
                    {
                        vt.UseCommand.Execute(null);
                        await Task.Delay(500);
                        var info = PersonalModel.Info;
                        Console.WriteLine($"accepted: sentences {info?.Sentences}, test sentences {info?.TestSentences}, files {info?.Files?.Count}, {info?.AccuracyBefore:P1} -> {info?.AccuracyAfter:P1}");
                        vt.OpenCommand.Execute(null);
                        await Task.Delay(500);
                        Console.WriteLine($"card: {vt.ModelText}");
                        Console.WriteLine($"button \"{vt.TrainText}\" | waiting {vt.HasPending} | {vt.ShareNote}");
                        Console.WriteLine($"options now: {string.Join("  ", vt.ShareOptions.Select(o => $"{o.Label}={o.TimeText}"))}");
                        Shot("t4-after.png");
                    }
                    Console.WriteLine($"measured step time saved: {string.Join(", ", StateStore.Load().TrainingStepSeconds.Select(p => $"{p.Key}={p.Value:0.00} s"))}");
                    window.Closed += (_, _) => app.Shutdown();
                    window.Close();
                    return;
                }
                if (args.Length > 3 && args[3] == "worc")
                {
                    // ---- a hard word said again: Review it, then teach the model (the user's own flow)
                    vm.SelectedModel = PersonalModel.Name;
                    var set = VoiceDataset.Open("en");
                    var old = set.Recordings.First(r => r.Text.Contains("orcestershire"));
                    var pcm = AudioFiles.WavToPcm(File.ReadAllBytes(set.PathOf(old)));
                    var source = new short[pcm.Length / 2];
                    Buffer.BlockCopy(pcm, 0, source, 0, pcm.Length);
                    var faster = new short[(int)(source.Length / 1.04)];   // said again, a little faster
                    for (int i = 0; i < faster.Length; i++)
                    {
                        var at = i * 1.04;
                        var k = Math.Min((int)at, source.Length - 2);
                        faster[i] = (short)(source[k] + (source[k + 1] - source[k]) * (at - k));
                    }
                    var bytes = new byte[faster.Length * 2];
                    Buffer.BlockCopy(faster, 0, bytes, 0, bytes.Length);

                    vm.NewHint = "Worcestershire";
                    vm.AddHintCommand.Execute(null);
                    typeof(MainViewModel).GetField("_reviewLanguage", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(vm, "en");
                    typeof(MainViewModel).GetMethod("OnTranscribed", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(vm,
                        [new TranscriptSegment(TimeSpan.Zero, TimeSpan.FromSeconds(4), "Can you buy live or expensive is the raw search higher sauce?", 0.8f)
                            { Clip = new SpokenClip(AudioFiles.PcmToWav(bytes)) }]);
                    var said = vm.Transcript[^1];
                    said.ReviewCommand.Execute(null);
                    Console.WriteLine($"note: {said.ReviewNote}");
                    said.EditText = "Can you believe how expensive is the worcestershire sauce?";
                    said.SaveReviewCommand.Execute(null);
                    await Task.Delay(300);
                    var now = VoiceDataset.Open("en").Recordings.Where(r => r.Text.Contains("orcestershire")).ToList();
                    Console.WriteLine($"saved as \"{said.Text}\" | recordings of the sentence now: {now.Count} ({string.Join(" / ", now.Select(r => $"\"{r.Text}\" corrected={r.Corrected}"))})");
                    Console.WriteLine($"banner: {vt.PendingText} | {vt.LearnText}");

                    var clock = System.Diagnostics.Stopwatch.StartNew();
                    vt.LearnCommand.Execute(null);
                    await Task.Delay(1500);
                    var last = "";
                    while (vt.Step == VoiceTrainingStep.Working && clock.Elapsed < TimeSpan.FromMinutes(12))
                    {
                        await Task.Delay(2000);
                        var head = vt.ProgressText.Split(':')[0];
                        if (head != last)
                            Console.WriteLine($"   [{clock.Elapsed:mm\\:ss}] {vt.ProgressText}");
                        last = head;
                    }
                    await Task.Delay(500);
                    Console.WriteLine($"finished after {clock.Elapsed:mm\\:ss}: {vt.Step} | {vt.IntroMessage}");
                    Console.WriteLine($"title : {vt.ResultTitle}");
                    Console.WriteLine($"detail: {vt.ResultDetail}");
                    Console.WriteLine($"tiles : {vt.BeforeLabel} {vt.BeforeText} -> {vt.AfterLabel} {vt.AfterText} | can use {vt.CanUse}");
                    foreach (var example in vt.Examples)
                        Console.WriteLine($"   \"{example.Sentence}\"\n      before: {example.Before}\n      after : {example.After}");
                    Shot("w1-result.png");
                    if (vt.CanUse)
                    {
                        vt.UseCommand.Execute(null);
                        await Task.Delay(500);
                        vt.OpenCommand.Execute(null);
                        await Task.Delay(500);
                        Console.WriteLine($"accepted. listed: {string.Join(" | ", vt.Corrections.Select(c => $"[{c.Status}] {c.Text}"))}");
                    }
                    window.Closed += (_, _) => app.Shutdown();
                    window.Close();
                    return;
                }
                vm.SelectedModel = PersonalModel.Name;

                // ---- A. the share of sentences
                Console.WriteLine("A. sentence share");
                vt.OpenCommand.Execute(null);
                await Task.Delay(3000);
                Console.WriteLine($"   {vt.CardText} | {vt.KitText}");
                foreach (var share in new[] { 100, 80, 60, 40, 20 })
                {
                    vt.Share = share;
                    await Task.Delay(150);
                    Console.WriteLine($"   {share}%: {vt.RecordedText}");
                    Console.WriteLine($"        {vt.ShareText}");
                    Console.WriteLine($"        button \"{vt.TrainText}\" enabled {vt.TrainCommand.CanExecute(null)} | {vt.TrainHint}");
                    if (share == 40)
                        Shot("1-share-40.png");
                }
                Console.WriteLine($"   options: {string.Join("  ", vt.ShareOptions.Select(o => $"{o.Label}={o.TimeText}{(o.IsSelected ? "*" : "")}"))}");
                Console.WriteLine($"   note: {vt.ShareNote}");
                Console.WriteLine($"   saved share: {StateStore.Load().VoiceTrainingShare}");
                vt.Share = 100;
                await Task.Delay(200);
                Shot("1-share-100.png");
                vt.CloseCommand.Execute(null);
                await Task.Delay(300);

                // ---- B. real engine: does a transcribed sentence carry its audio?
                Console.WriteLine("B. dictation with the voice model keeps the audio");
                var data = VoiceDataset.Open("en");
                var heldOut = data.Recordings.Where(r => r.HeldOut).ToList();
                var first = heldOut.First(r => r.Text.StartsWith("What do you want to do about the car"));
                var second = heldOut.First(r => r.Text.StartsWith("That was close"));
                var spoken = AudioFiles.WavToPcm(File.ReadAllBytes(data.PathOf(first)))
                    .Concat(AudioFiles.WavToPcm(File.ReadAllBytes(data.PathOf(second)))).ToArray();
                var truth = $"{first.Text} {second.Text}";

                var engine = await WhisperEngine.LoadAsync(PersonalModel.Name, "en");
                var segments = new List<TranscriptSegment>();
                async Task<List<TranscriptSegment>> Hear(bool keep)
                {
                    var heard = new List<TranscriptSegment>();
                    var transcriber = new LiveTranscriber(engine) { KeepAudio = keep };
                    transcriber.Transcribed += s => { lock (heard) heard.Add(s); };
                    var silence = new byte[16000 * 2 * 2];
                    foreach (var chunk in silence[..16000].Concat(spoken).Concat(silence).Chunk(1600))
                        transcriber.PushAudio(chunk);
                    await transcriber.DisposeAsync();
                    return heard;
                }
                var without = await Task.Run(() => Hear(false));
                segments = await Task.Run(() => Hear(true));
                await engine.DisposeAsync();
                Console.WriteLine($"   KeepAudio off: {without.Count} segment(s), with audio: {without.Count(s => s.Clip is not null)}");
                foreach (var s in segments)
                    Console.WriteLine($"   KeepAudio on : \"{s.Text}\" | audio {(s.Clip is null ? "none" : $"{s.Clip.Wav.Length / 32000.0:0.0} s")} | same clip as first: {ReferenceEquals(s.Clip, segments[0].Clip)}");
                Console.WriteLine($"   really said  : \"{truth}\"");

                // ---- C. the transcript: only the latest ten can be reviewed
                Console.WriteLine("C. transcript");
                typeof(MainViewModel).GetField("_reviewLanguage", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(vm, "en");
                var transcribed = typeof(MainViewModel).GetMethod("OnTranscribed", BindingFlags.Instance | BindingFlags.NonPublic)!;
                void Say(TranscriptSegment s) => transcribed.Invoke(vm, [s]);
                var filler = new SpokenClip(File.ReadAllBytes(data.PathOf(heldOut[0])));
                for (int i = 1; i <= 4; i++)
                    Say(new TranscriptSegment(TimeSpan.FromSeconds(i), TimeSpan.FromSeconds(i + 1), $"Older sentence number {i}.", 0.9f)
                        { Clip = new SpokenClip(filler.Wav) });
                Say(new TranscriptSegment(TimeSpan.FromSeconds(6), TimeSpan.FromSeconds(7), "No audio was kept for this one.", 0.9f));
                Say(new TranscriptSegment(TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(9), "Send.", 0.9f) { Clip = new SpokenClip(filler.Wav) });
                for (int i = 5; i <= 12; i++)
                    Say(new TranscriptSegment(TimeSpan.FromSeconds(10 + i), TimeSpan.FromSeconds(11 + i), $"Recent sentence number {i}.", 0.9f)
                        { Clip = new SpokenClip(filler.Wav) });
                var breath = new SpokenClip(filler.Wav);
                Say(new TranscriptSegment(TimeSpan.FromSeconds(24), TimeSpan.FromSeconds(26), "First half of one breath.", 0.9f) { Clip = breath });
                Say(new TranscriptSegment(TimeSpan.FromSeconds(26), TimeSpan.FromSeconds(28), "Second half of it.", 0.9f) { Clip = breath });
                foreach (var s in segments)
                    Say(s with { Start = TimeSpan.FromSeconds(30), End = TimeSpan.FromSeconds(36) });
                await Task.Delay(600);
                var reviewable = vm.Transcript.Where(l => l.CanReview).ToList();
                Console.WriteLine($"   {vm.Transcript.Count} lines, {reviewable.Count} with a Review button (limit {MainViewModel.ReviewableSentences}); first reviewable: \"{reviewable[0].Text}\"");
                Console.WriteLine($"   command line reviewable: {vm.Transcript.First(l => l.IsCommand).CanReview}; line without audio reviewable: {vm.Transcript.First(l => l.Text.StartsWith("No audio")).CanReview}");
                Shot("2-transcript.png");

                // ---- D. review
                Console.WriteLine("D. review");
                var other = vm.Transcript.First(l => l.Text == "Recent sentence number 12.");
                other.ReviewCommand.Execute(null);
                await Task.Delay(300);
                other.SaveReviewCommand.Execute(null);
                Console.WriteLine($"   saved unchanged -> \"{vm.StatusText}\" | still editing: {other.IsReviewing} | waiting: {vt.HasPending}");
                other.ReviewCommand.Execute(null);
                other.EditText = "   ";
                other.SaveReviewCommand.Execute(null);
                Console.WriteLine($"   saved empty -> note \"{other.ReviewNote}\" problem {other.ReviewProblem}");
                other.CancelReviewCommand.Execute(null);
                Console.WriteLine($"   cancelled -> editing {other.IsReviewing}, text \"{other.Text}\", button back {other.CanReview}");

                var before = vm.Transcript.Count;
                var line = vm.Transcript.Last(l => !l.IsCommand);
                line.ReviewCommand.Execute(null);
                await Task.Delay(500);
                Console.WriteLine($"   editor opens with \"{line.EditText}\"");
                Console.WriteLine($"   note: {line.ReviewNote}");
                Shot("3-reviewing.png");
                line.EditText = truth;
                await Task.Delay(200);
                line.SaveReviewCommand.Execute(null);
                await Task.Delay(500);
                var saved = VoiceDataset.Open("en").Recordings.FirstOrDefault(r => r.Text == truth);
                Console.WriteLine($"   saved -> line \"{line.Text}\" | corrected {line.IsCorrected} | lines {before} -> {vm.Transcript.Count}");
                Console.WriteLine($"   recording: {(saved is null ? "MISSING" : $"{saved.Seconds:0.0} s, held out {saved.HeldOut}, file exists {File.Exists(VoiceDataset.Open("en").PathOf(saved))}")}; recordings now {VoiceDataset.Open("en").Recordings.Count}");
                Console.WriteLine($"   status: {vm.StatusText}");
                Console.WriteLine($"   banner: {vt.HasPending} | {vt.PendingText} | button \"{vt.LearnText}\" enabled {vt.LearnCommand.CanExecute(null)}");
                Shot("4-saved.png");

                // correcting the same line a second time replaces the first correction
                line.ReviewCommand.Execute(null);
                line.EditText = truth + " Really.";
                line.SaveReviewCommand.Execute(null);
                var all = VoiceDataset.Open("en").Recordings;
                Console.WriteLine($"   corrected again -> recordings {all.Count}, old text kept {all.Any(r => r.Text == truth)}, new text kept {all.Any(r => r.Text == truth + " Really.")}");
                line.ReviewCommand.Execute(null);
                line.EditText = truth;
                line.SaveReviewCommand.Execute(null);
                Console.WriteLine($"   and back -> recordings {VoiceDataset.Open("en").Recordings.Count}, waiting: {vt.PendingText}");

                vm.ToggleThemeCommand.Execute(null);
                await Task.Delay(600);
                Shot("4-saved-light.png");
                vm.ToggleThemeCommand.Execute(null);

                // ---- the corrected sentences are listed in the Voice training dialog
                Console.WriteLine("G. list in Voice training");
                var breathLine = vm.Transcript.First(l => l.Text == "Recent sentence number 11.");
                breathLine.ReviewCommand.Execute(null);
                breathLine.EditText = "A second corrected sentence, a short one.";
                breathLine.SaveReviewCommand.Execute(null);
                vt.OpenCommand.Execute(null);
                await Task.Delay(1200);
                Console.WriteLine($"   listed: {string.Join(" | ", vt.Corrections.Select(c => $"[{c.Status}] {c.Text}"))}");
                var stored = VoiceDataset.Open("en").Recordings.Where(r => r.Corrected).Select(r => r.Text).ToList();
                Console.WriteLine($"   marked in the recordings file: {stored.Count}");
                var scroll = FindScroll(window, "Sentences you corrected");
                scroll?.ScrollToEnd();
                await Task.Delay(400);
                Shot("8-corrections.png");
                vt.RemoveCorrectionCommand.Execute(vt.Corrections.First(c => c.Text.StartsWith("A second")));
                await Task.Delay(300);
                Console.WriteLine($"   after deleting one: {vt.Corrections.Count} listed, recordings {VoiceDataset.Open("en").Recordings.Count}, waiting: {vt.PendingText}");
                vt.CloseCommand.Execute(null);
                await Task.Delay(300);

                // ---- E. teach the model
                if (learn)
                {
                    Console.WriteLine("E. teach my voice model");
                    var clock = System.Diagnostics.Stopwatch.StartNew();
                    vt.LearnCommand.Execute(null);
                    await Task.Delay(1500);
                    Console.WriteLine($"   dialog open {vt.IsOpen}, step {vt.Step}");
                    var last = "";
                    var shot = false;
                    while (vt.Step == VoiceTrainingStep.Working && clock.Elapsed < TimeSpan.FromMinutes(10))
                    {
                        await Task.Delay(2000);
                        var now = vt.ProgressText.Length > 26 ? vt.ProgressText[..26] : vt.ProgressText;
                        if (now != last)
                            Console.WriteLine($"   [{clock.Elapsed:mm\\:ss}] {vt.ProgressText} | {vt.ProgressDetail}");
                        last = now;
                        if (!shot && vt.ProgressText.StartsWith("Training on your voice"))
                        {
                            Shot("5-working.png");
                            shot = true;
                        }
                    }
                    await Task.Delay(500);
                    Console.WriteLine($"   finished after {clock.Elapsed:mm\\:ss}: step {vt.Step} | {vt.IntroMessage}");
                    Console.WriteLine($"   {vt.ResultTitle}");
                    Console.WriteLine($"   {vt.ResultDetail}");
                    Console.WriteLine($"   {vt.BeforeLabel} {vt.BeforeText} -> {vt.AfterLabel} {vt.AfterText} | can use {vt.CanUse}");
                    foreach (var example in vt.Examples)
                        Console.WriteLine($"     \"{example.Sentence}\"\n        before: {example.Before}\n        after : {example.After}");
                    Shot("6-result.png");
                    if (vt.CanUse)
                    {
                        vt.UseCommand.Execute(null);
                        await Task.Delay(500);
                        var info = PersonalModel.Info;
                        Console.WriteLine($"   accepted: files known {info?.Files?.Count}, sentences {info?.Sentences}, includes the correction {info?.Files?.Contains(VoiceDataset.Open("en").Recordings.First(r => r.Text == truth).File)}");
                        Console.WriteLine($"   waiting now: {vt.HasPending} | model selected {vm.SelectedModel} | {vm.StatusText}");
                    }
                    Console.WriteLine($"   measured step time saved: {string.Join(", ", StateStore.Load().TrainingStepSeconds.Select(p => $"{p.Key}={p.Value:0.00} s"))}");
                    Shot("7-after.png");
                }

                // ---- F. two sentences said in one breath are corrected together
                Console.WriteLine("F. one breath, two lines");
                var half = vm.Transcript.First(l => l.Text == "Second half of it.");
                var count = vm.Transcript.Count;
                half.ReviewCommand.Execute(null);
                Console.WriteLine($"   editor opens with \"{half.EditText}\"");
                Console.WriteLine($"   note: {half.ReviewNote}");
                half.EditText = "First half of one breath, second half of it.";
                half.SaveReviewCommand.Execute(null);
                await Task.Delay(300);
                Console.WriteLine($"   saved -> lines {count} -> {vm.Transcript.Count}, first half still listed: {vm.Transcript.Any(l => l.Text == "First half of one breath.")}, line \"{half.Text}\"");
                Console.WriteLine($"   waiting: {vt.HasPending} | {vt.PendingText}");
                Console.WriteLine($"   still reviewable: {vm.Transcript.Count(l => l.CanReview)} lines");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"FAILED: {ex}");
            }
            window.Closed += (_, _) => app.Shutdown();
            window.Close();
        });
        app.Run();
    }

    // The scroll viewer that contains a text block with the given text.
    static ScrollViewer? FindScroll(DependencyObject root, string text)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is TextBlock block && block.Text == text)
            {
                DependencyObject? up = block;
                while (up is not null and not ScrollViewer)
                    up = VisualTreeHelper.GetParent(up);
                return up as ScrollViewer;
            }
            if (FindScroll(child, text) is { } found)
                return found;
        }
        return null;
    }

    static void Capture(Window window, string output)
    {
        var content = (Panel)window.Content;
        content.SetResourceReference(Panel.BackgroundProperty, ThemeManager.Current == AppTheme.Light ? "ChromeBrush" : "WindowBrush");
        window.UpdateLayout();
        var dpi = VisualTreeHelper.GetDpi(window);
        var bmp = new RenderTargetBitmap((int)(content.ActualWidth * dpi.DpiScaleX), (int)(content.ActualHeight * dpi.DpiScaleY),
            dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        bmp.Render(content);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bmp));
        using (var file = File.Create(output))
            encoder.Save(file);
        content.ClearValue(Panel.BackgroundProperty);
    }
}

// A picture of a window as Windows composes it (the WebView2 preview included, which WPF's own capture leaves out).
static class Native
{
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool PrintWindow(IntPtr hwnd, IntPtr hdc, uint flags);
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr hwnd);
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern int ReleaseDC(IntPtr hwnd, IntPtr hdc);
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
    [System.Runtime.InteropServices.DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [System.Runtime.InteropServices.DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int w, int h);
    [System.Runtime.InteropServices.DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
    [System.Runtime.InteropServices.DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr obj);
    [System.Runtime.InteropServices.DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr hdc);
    struct RECT { public int Left, Top, Right, Bottom; }

    public static BitmapSource? PrintWindow(IntPtr hwnd)
    {
        if (!GetWindowRect(hwnd, out var r)) return null;
        int w = r.Right - r.Left, h = r.Bottom - r.Top;
        var screen = GetDC(IntPtr.Zero);
        var dc = CreateCompatibleDC(screen);
        var bmp = CreateCompatibleBitmap(screen, w, h);
        var old = SelectObject(dc, bmp);
        try
        {
            if (!PrintWindow(hwnd, dc, 2)) return null; // PW_RENDERFULLCONTENT
            var source = System.Windows.Interop.Imaging.CreateBitmapSourceFromHBitmap(bmp, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            source.Freeze();
            return source;
        }
        finally
        {
            SelectObject(dc, old);
            DeleteObject(bmp);
            DeleteDC(dc);
            ReleaseDC(IntPtr.Zero, screen);
        }
    }
}
