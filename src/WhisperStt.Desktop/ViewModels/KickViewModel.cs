using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Windows.Input;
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
        }
    }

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
                if (ex is KickException { SignInLost: true })
                {
                    _session = null;
                    KickTokenStore.Clear();
                    State = TwitchState.Disconnected;
                }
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

    private async Task<KickSession> RenewAsync(KickSession session)
    {
        var renewed = await KickApi.RefreshAsync(session);
        _session = renewed;
        KickTokenStore.Save(renewed);
        return renewed;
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

    public void Shutdown() => _connecting?.Cancel();
}
