using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Windows.Input;
using System.Windows.Threading;
using WhisperStt.Core;
using WhisperStt.Desktop.Mvvm;
using WhisperStt.Desktop.Services;

namespace WhisperStt.Desktop.ViewModels;

// The built-in Kick destination, like Twitch's: once the user has connected their Kick account, every sentence is
// posted as a chat message in the chosen channel, and "I'm streaming" can stop listening when their stream ends.
// Sign-in is OAuth: the user approves WalkTalk on kick.com in their browser, which then comes back to WalkTalk.
public sealed class KickViewModel : ObservableObject, IStreamWatcher
{
    public const string Name = "Kick";
    public string Platform => Name;

    // Settable so tests don't open a real browser.
    public static Action<string> OpenBrowser { get; set; } = url => Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });

    private readonly Action _changed;
    private readonly Action<Action> _post;
    private KickSession? _session;
    // A renewal already under way is shared by everyone who needs a fresh sign-in, as a renewal key may work only once.
    private readonly Lock _renewGate = new();
    private Task<KickSession>? _renewing;
    private bool _unsaved;          // renewed, but the new key couldn't be written yet
    private volatile bool _closing; // no renewal is started then: one cut short would leave a used key behind
    // Renewing daily keeps the renewal key in use, so the sign-in doesn't expire while WalkTalk is used.
    private readonly DispatcherTimer _keepAlive = new() { Interval = TimeSpan.FromHours(1) };
    private CancellationTokenSource? _connecting;
    private Task _sending = Task.CompletedTask;   // messages go out one at a time, in the order spoken
    private (string Channel, long Id)? _channelId;
    private string _signInUrl = "";

    private TwitchState _state;
    private bool _isOn, _stopOnStreamEnd, _obsOn;
    private string _channel, _statusText = "Ready", _streamStatus = "";
    private TargetStatus _status;

    public KickViewModel(AppState state, Action changed, Action<Action> post)
    {
        _changed = changed;
        _post = post;
        _channel = state.KickChannel;
        _isOn = state.KickOn;
        _stopOnStreamEnd = state.KickStopOnStreamEnd;
        _session = KickTokenStore.Load();
        _state = _session is null ? TwitchState.Disconnected : TwitchState.Connected;
        if (!KickApi.IsAvailable && _session is null)
            _statusText = "Not available in this build";

        ConnectCommand = new RelayCommand(() => _ = ConnectAsync(), () => State == TwitchState.Disconnected && KickApi.IsAvailable);
        CancelCommand = new RelayCommand(() => _connecting?.Cancel());
        OpenPageCommand = new RelayCommand(() => Open(_signInUrl));
        DisconnectCommand = new RelayCommand(Disconnect);
        TestCommand = new RelayCommand(() => Deliver(null, MainViewModel.TestText, null));

        _keepAlive.Tick += (_, _) => _ = KeepAliveAsync();
        _keepAlive.Start();
        _ = KeepAliveAsync();
    }

    public ICommand ConnectCommand { get; }
    public ICommand CancelCommand { get; }
    public ICommand OpenPageCommand { get; }
    public ICommand DisconnectCommand { get; }
    public ICommand TestCommand { get; }

    public TwitchState State
    {
        get => _state;
        private set
        {
            if (!SetProperty(ref _state, value))
                return;
            OnPropertyChanged(nameof(Detail));
            OnPropertyChanged(nameof(IsActive));
            OnPropertyChanged(nameof(ChannelHint));
            OnPropertyChanged(nameof(WatchesStream));
            CommandManager.InvalidateRequerySuggested();
            UpdateRedemptions();
        }
    }

    // -- reward redemptions, for the Funny mode. Kick only pushes them to a public web server, so WalkTalk asks for
    // them every few seconds while asked for and connected. Those already there when it starts are ignored.

    public event Action<string, string>? Redeemed; // reward title, viewer
    private CancellationTokenSource? _polling;
    private bool _watchRedemptions;
    private string _redemptionStatus = "";

    public bool WatchRedemptions
    {
        get => _watchRedemptions;
        set
        {
            if (_watchRedemptions == value)
                return;
            _watchRedemptions = value;
            UpdateRedemptions();
        }
    }

    public string RedemptionStatus
    {
        get => _redemptionStatus;
        private set => SetProperty(ref _redemptionStatus, value);
    }

    // Settable so tests don't wait 5 seconds between checks.
    public static TimeSpan RedemptionCheckInterval { get; set; } = TimeSpan.FromSeconds(5);

    private void UpdateRedemptions()
    {
        var wanted = _watchRedemptions && State == TwitchState.Connected;
        if (wanted && _polling is null)
        {
            _polling = new CancellationTokenSource();
            RedemptionStatus = "Connecting to Kick…";
            _ = PollRedemptionsAsync(_polling.Token);
        }
        else if (!wanted && _polling is not null)
        {
            _polling.Cancel();
            _polling = null;
        }
        if (!wanted)
            RedemptionStatus = State == TwitchState.Connected ? "" : "Connect Kick first (in the sidebar).";
    }

    private async Task PollRedemptionsAsync(CancellationToken ct)
    {
        var seen = new HashSet<string>();
        var first = true;
        while (!ct.IsCancellationRequested)
        {
            var wait = RedemptionCheckInterval;
            try
            {
                var found = await WithSessionAsync(async s =>
                {
                    // Rewards that skip the queue are accepted at once, so both lists are looked at.
                    var list = await KickApi.RedemptionsAsync(s, "pending", ct);
                    list.AddRange(await KickApi.RedemptionsAsync(s, "accepted", ct));
                    return list;
                });
                foreach (var redemption in found.Where(r => seen.Add(r.Id)).OrderBy(r => r.RedeemedAt))
                {
                    if (first)
                        continue;
                    var viewer = await WithSessionAsync(s => KickApi.UserNameAsync(s, redemption.ViewerId, ct));
                    if (!ct.IsCancellationRequested)
                        _post(() => Redeemed?.Invoke(redemption.Reward, viewer));
                }
                first = false;
                _post(() => { if (!ct.IsCancellationRequested) RedemptionStatus = "Listening for redemptions"; });
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (KickException ex)
            {
                _post(() => { if (!ct.IsCancellationRequested) RedemptionStatus = ex.Message; });
                wait = TimeSpan.FromMinutes(1);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or UnauthorizedAccessException)
            {
                _post(() => { if (!ct.IsCancellationRequested) RedemptionStatus = "Lost Kick for a moment, trying again…"; });
                wait = TimeSpan.FromSeconds(15);
            }
            try
            {
                await Task.Delay(wait, ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    // Folded: the card shows only its name and switch.
    public bool IsFolded
    {
        get => _isFolded;
        set
        {
            if (SetProperty(ref _isFolded, value))
                _changed();
        }
    }
    private bool _isFolded;

    public bool IsOn
    {
        get => _isOn;
        set
        {
            if (!SetProperty(ref _isOn, value))
                return;
            OnPropertyChanged(nameof(IsActive));
            _changed();
        }
    }

    // Sentences are posted only when an account is connected and the switch is on.
    public bool IsActive => IsOn && State == TwitchState.Connected;

    // The channel to write in, as in kick.com/<name>. Empty means the user's own channel.
    public string Channel
    {
        get => _channel;
        set
        {
            if (SetProperty(ref _channel, value.Trim().TrimStart('#', '@')))
                _changed();
        }
    }

    // "I'm streaming": stop listening when the user's own stream ends (only with an OBS text template on).
    public bool StopOnStreamEnd
    {
        get => _stopOnStreamEnd;
        set
        {
            if (!SetProperty(ref _stopOnStreamEnd, value))
                return;
            OnPropertyChanged(nameof(WatchesStream));
            OnPropertyChanged(nameof(StreamSwitch));
            _changed();
        }
    }

    // What the switch shows: off while OBS is off, even though the choice is kept for when it comes back on.
    public bool StreamSwitch
    {
        get => StopOnStreamEnd && ObsOn;
        set
        {
            if (ObsOn)
                StopOnStreamEnd = value;
        }
    }

    // Told by the main window whenever an OBS text template is switched on or off.
    public bool ObsOn
    {
        get => _obsOn;
        set
        {
            if (!SetProperty(ref _obsOn, value))
                return;
            OnPropertyChanged(nameof(StreamEndHint));
            OnPropertyChanged(nameof(WatchesStream));
            OnPropertyChanged(nameof(StreamSwitch));
        }
    }

    public bool WatchesStream => StopOnStreamEnd && ObsOn && State == TwitchState.Connected;

    public string StreamEndHint => ObsOn
        ? "When your Kick stream ends, listening stops by itself."
        : "Turn on an OBS text template first.";

    public string StreamStatus
    {
        get => _streamStatus;
        set => SetProperty(ref _streamStatus, value);
    }

    public async Task<(bool? Live, string Problem)> IsLiveAsync()
    {
        try
        {
            if (_session is not { } session)
                return (null, "not connected to Kick");
            return (await WithSessionAsync(s => KickApi.IsLiveAsync(s, s.UserId)), "");
        }
        catch (Exception ex)
        {
            return (null, ex switch
            {
                KickException => ex.Message,
                UnauthorizedAccessException => "Kick rejected the sign-in. Disconnect and connect again.",
                HttpRequestException or TaskCanceledException => "couldn't reach Kick",
                _ => ex.Message
            });
        }
    }

    public string ChannelHint => _session is { } session ? $"{session.Name} (your own)" : "Channel name";

    public string Detail => State switch
    {
        TwitchState.Connected => $"Chat · signed in as {_session?.Name}",
        TwitchState.Connecting => "Approve WalkTalk on the Kick page that opened in your browser.",
        _ => KickApi.IsAvailable ? "Chat · not connected" : "Chat · this build of WalkTalk has no Kick app set up"
    };

    public TargetStatus Status
    {
        get => _status;
        private set => SetProperty(ref _status, value);
    }

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public void WriteTo(AppState state)
    {
        state.KickChannel = Channel;
        state.KickOn = IsOn;
        state.KickStopOnStreamEnd = StopOnStreamEnd;
    }

    private async Task ConnectAsync()
    {
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMinutes(10)); // a sign-in left open gives up
        _connecting = cancellation;
        State = TwitchState.Connecting;
        Report(TargetStatus.Ready, "Waiting for your approval…");
        try
        {
            _session = await KickApi.SignInAsync(url =>
            {
                _signInUrl = url;
                _post(() => Open(url));
            }, cancellation.Token);
            KickTokenStore.Save(_session);
            _channelId = null;
            State = TwitchState.Connected;
            IsOn = true;
            Report(TargetStatus.Sent, $"Connected as {_session.Name}");
        }
        catch (OperationCanceledException)
        {
            State = TwitchState.Disconnected;
            Report(TargetStatus.Ready, "Ready");
        }
        catch (Exception ex) when (ex is KickException or HttpRequestException or IOException or UnauthorizedAccessException)
        {
            State = TwitchState.Disconnected;
            Report(TargetStatus.Failed, ex switch
            {
                KickException => ex.Message,
                UnauthorizedAccessException => "Kick rejected the sign-in. Try again.",
                _ => $"Couldn't reach Kick: {ex.Message}"
            });
        }
        finally
        {
            _connecting = null;
        }
    }

    // Only ever opens Kick's sign-in page (a web address), never anything else.
    private void Open(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            return;
        try
        {
            OpenBrowser(uri.AbsoluteUri);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Report(TargetStatus.Failed, "Couldn't open the browser. Press Open page to try again.");
        }
    }

    private void Disconnect()
    {
        var session = _session;
        _session = null;
        _channelId = null;
        KickTokenStore.Clear();
        State = TwitchState.Disconnected;
        Report(TargetStatus.Ready, "Disconnected");
        if (session is not null)
            _ = KickApi.SignOutAsync(session);
    }

    // Posts a sentence to chat. Voice commands have no meaning there, so they are simply ticked off.
    public void Deliver(VoiceCommand? command, string text, DeliveryViewModel? delivery)
    {
        if (command is not null)
        {
            if (delivery is not null)
                delivery.State = DeliveryState.Sent;
            return;
        }
        _sending = _sending.ContinueWith(_ => SendAsync(text, delivery), TaskScheduler.Default).Unwrap();
    }

    private async Task SendAsync(string text, DeliveryViewModel? delivery)
    {
        try
        {
            await WithSessionAsync(async s => { await KickApi.SendMessageAsync(s, await ChannelIdAsync(s), text); return true; });
            _post(() =>
            {
                Report(TargetStatus.Sent, $"Sent at {DateTime.Now:HH:mm:ss}");
                if (delivery is not null)
                    delivery.State = DeliveryState.Sent;
            });
        }
        catch (Exception ex) when (ex is KickException or UnauthorizedAccessException or HttpRequestException or TaskCanceledException)
        {
            var message = ex switch
            {
                KickException => ex.Message,
                UnauthorizedAccessException => "Kick rejected the sign-in. Disconnect and connect again.",
                _ => "Couldn't reach Kick. Check your internet connection."
            };
            _post(() =>
            {
                Report(TargetStatus.Failed, message);
                if (delivery is not null)
                {
                    delivery.State = DeliveryState.Failed;
                    delivery.Error = message;
                }
            });
        }
    }

    // Runs a call with a fresh access token: renewed first when about to run out, and once more if Kick refuses it.
    private async Task<T> WithSessionAsync<T>(Func<KickSession, Task<T>> call)
    {
        var session = _session ?? throw new KickException("Not connected to Kick.");
        if (session.ExpiresAt < DateTime.UtcNow.AddMinutes(1))
            session = await RenewAsync(session);
        try
        {
            return await call(session);
        }
        catch (UnauthorizedAccessException)
        {
            return await call(await RenewAsync(session));
        }
    }

    // A fresh sign-in. When several parts of WalkTalk need one at the same moment (a sentence, the stream check, the
    // rewards), they share a single renewal; a part still holding a sign-in that was already renewed gets the new one.
    // (Compared by access token: Kick may hand back the same renewal key.)
    private Task<KickSession> RenewAsync(KickSession used)
    {
        if (_closing)
            return Task.FromException<KickSession>(new KickException("WalkTalk is closing."));
        lock (_renewGate)
        {
            if (_session is { } current && current.AccessToken != used.AccessToken)
                return Task.FromResult(current);
            return _renewing ??= RenewOnceAsync(used);
        }
    }

    // Renews with the key in memory. If Kick refuses it, the key saved on disk is tried before giving up: it can be newer
    // (renewed by another copy of WalkTalk). Any other failure (no internet, Kick down) keeps the current key: the
    // sign-in stays and the renewal is simply tried again later.
    private async Task<KickSession> RefreshOrSavedAsync(KickSession used)
    {
        try
        {
            return await KickApi.RefreshAsync(used);
        }
        catch (KickException ex) when (ex.SignInLost && KickTokenStore.Load() is { } saved && saved != used)
        {
            ErrorLog.Note("Kick refused the sign-in WalkTalk had in memory; trying the one saved on disk");
            return await KickApi.RefreshAsync(saved);
        }
    }

    private async Task<KickSession> RenewOnceAsync(KickSession used)
    {
        try
        {
            var renewed = await RefreshOrSavedAsync(used);
            lock (_renewGate)
            {
                // Disconnected (or connected again) while this was under way: that choice stands.
                if (_session?.AccessToken != used.AccessToken)
                    throw new KickException("Not connected to Kick.");
                _session = renewed;
            }
            SaveSession(renewed, "renewed and saved");
            return renewed;
        }
        catch (KickException ex) when (ex.SignInLost)
        {
            // Kick really refused the renewal key (revoked, or expired): only then is the user asked to connect again.
            lock (_renewGate)
                if (_session?.AccessToken == used.AccessToken)
                    _session = null;
            ErrorLog.Write($"Kick sign-in lost, Kick refused to renew it ({ex.Message})");
            _post(() =>
            {
                if (_session is not null)
                    return;
                _channelId = null;
                KickTokenStore.Clear();
                State = TwitchState.Disconnected;
                Report(TargetStatus.Failed, "Your Kick sign-in expired or was revoked. Press Connect to sign in again.");
            });
            throw;
        }
        finally
        {
            lock (_renewGate)
                _renewing = null;
        }
    }

    // The old key no longer works once renewed, so the new one must reach the disk. If it can't be written now, the
    // session goes on with it and it is written again every hour and when WalkTalk closes.
    private void SaveSession(KickSession session, string what)
    {
        try
        {
            KickTokenStore.Save(session);
            _unsaved = false;
            ErrorLog.Note($"Kick sign-in {what}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _unsaved = true;
            ErrorLog.Write("Kick sign-in renewed, but it couldn't be saved; trying again later", ex);
        }
    }

    private void SaveIfUnsaved()
    {
        if (_unsaved && _session is { } session)
            SaveSession(session, "saved (it couldn't be earlier)");
    }

    // Renews a sign-in more than a day old, when WalkTalk starts and then every hour it stays open. A failure to reach
    // Kick is tried again the next hour.
    private async Task KeepAliveAsync()
    {
        SaveIfUnsaved();
        if (_session is not { } session || session.ExpiresAt > DateTime.UtcNow.AddHours(-20) || !KickApi.IsAvailable)
            return;
        try
        {
            await RenewAsync(session);
        }
        catch (Exception ex) when (ex is KickException or HttpRequestException or TaskCanceledException or IOException)
        {
        }
    }

    private async Task<long> ChannelIdAsync(KickSession session)
    {
        var channel = Channel;
        if (channel.Length == 0 || channel.Equals(session.Name, StringComparison.OrdinalIgnoreCase))
            return session.UserId;
        if (_channelId is { } known && known.Channel.Equals(channel, StringComparison.OrdinalIgnoreCase))
            return known.Id;
        var id = await KickApi.FindChannelAsync(session, channel);
        _channelId = (channel, id);
        return id;
    }

    private void Report(TargetStatus status, string text)
    {
        Status = status;
        StatusText = text;
    }

    public void Shutdown()
    {
        _closing = true;
        SaveIfUnsaved();
        _keepAlive.Stop();
        _connecting?.Cancel();
        _polling?.Cancel();
        _polling = null;
    }
}
