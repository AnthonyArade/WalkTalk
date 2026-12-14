using System.Collections.ObjectModel;
using System.Threading.Channels;
using System.Windows.Automation;
using System.Windows.Input;
using System.Windows.Threading;
using WhisperStt.Core;
using WhisperStt.Core.Training;
using WhisperStt.Desktop.Mvvm;
using WhisperStt.Desktop.Services;
using WhisperStt.Desktop.Targets;

namespace WhisperStt.Desktop.ViewModels;

public sealed class MainViewModel : ObservableObject
{
    // What every Test button sends.
    public const string TestText = "Hello from WalkTalk.";
    // How many of the latest sentences keep their audio, so they can be reviewed.
    public const int ReviewableSentences = 10;

    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private readonly ReviewActions _reviewActions;
    // The language sentences are being kept for review in, or null when they aren't kept.
    private string? _reviewLanguage;
    // Writes to other apps run one at a time, in the order the sentences were spoken.
    private readonly Channel<Delivery> _deliveries = Channel.CreateUnbounded<Delivery>(new() { SingleReader = true });
    private WhisperEngine? _engine;
    private LiveTranscriber? _transcriber;
    // "Only my voice": the user's voice as learned from their recordings, kept until they record more.
    private readonly SemaphoreSlim _voicePrintGate = new(1);
    private VoicePrint? _voicePrint;
    private List<string> _voicePrintFiles = [];
    private bool _onlyMyVoice;
    private DateTime _sessionStart;
    private CancellationTokenSource? _pickCancellation;
    private readonly DispatcherTimer _undoTimer = new() { Interval = TimeSpan.FromSeconds(8) };
    private (TargetViewModel Target, int Index)? _removed;
    private string _undoText = "";
    // "Stop when my stream ends": while listening, each platform with the option on (Twitch, Kick) is asked every
    // 30 seconds whether the stream is live. Per platform: whether it has been seen live, and offline answers in a row.
    private readonly DispatcherTimer _streamTimer = new() { Interval = TimeSpan.FromSeconds(30) };
    private readonly Dictionary<IStreamWatcher, (bool SeenLive, int OfflineChecks)> _streams = [];
    private bool _checkingStream;

    private string? _selectedMicrophone;
    private string _selectedModel;
    private LanguageOption _selectedLanguage;
    private string _newHint = "";
    private bool _isListening, _isLoading, _isSpeaking, _isBusy, _isPicking, _isHintsOpen;
    private double _level;
    private string _statusText = "Ready.";
    private string _pickMessage = "";

    public MainViewModel()
    {
        Microphones = LiveTranscriber.GetMicrophones();
        _reviewActions = new ReviewActions(StartReview, SaveReview, CancelReview);
        var state = StateStore.Load();
        _selectedMicrophone = Microphones.Contains(state.Microphone) ? state.Microphone : Microphones.FirstOrDefault();
        _onlyMyVoice = state.OnlyMyVoice;
        RefreshModels();
        _selectedModel = Models.Contains(state.Model) ? state.Model : "turbo";
        _selectedLanguage = Languages.FirstOrDefault(l => l.Code == state.TranscriptionLanguage)
            ?? Languages.First(l => l.Code == LanguageOption.DefaultCode);
        foreach (var hint in HintCorrector.ParseHints(state.WordHints))
            WordHintList.Add(hint);
        foreach (var target in state.Targets)
            Targets.Add(CreateTarget(target.Target, target.Name, target.IsOn, target.PressEnter, element: null, target.Folded));
        VoiceTraining = new VoiceTrainingViewModel(state, new VoiceTrainingHost(
            GetMicrophone: () => MicrophoneNumber,
            GetModel: () => SelectedModel,
            CanRun: () => CanChangeSettings && Microphones.Count > 0,
            UseVoiceModel: UseVoiceModel,
            ModelsChanged: madeFrom => RefreshModels(madeFrom),
            Changed: SaveState,
            Post: Post));
        VrChat = new VrChatViewModel(state.VrChat, SaveState);
        Twitch = new TwitchViewModel(state, SaveState, Post);
        Kick = new KickViewModel(state, SaveState, Post);
        Funny = new FunnyViewModel(state, SaveState);
        // A viewer redeeming the Funny reward on Twitch or Kick; each platform listens only while the Funny dialog allows it.
        Twitch.Redeemed += (reward, viewer) => Funny.Redeemed(TwitchViewModel.Name, reward, viewer);
        Kick.Redeemed += (reward, viewer) => Funny.Redeemed(KickViewModel.Name, reward, viewer);
        Twitch.WatchRedemptions = Funny.TwitchRedeem;
        Kick.WatchRedemptions = Funny.KickRedeem;
        Funny.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(FunnyViewModel.TwitchRedeem))
                Twitch.WatchRedemptions = Funny.TwitchRedeem;
            else if (e.PropertyName == nameof(FunnyViewModel.KickRedeem))
                Kick.WatchRedemptions = Funny.KickRedeem;
        };
        VrChat.IsFolded = state.FoldedCards.Contains(VrChatViewModel.Name);
        Twitch.IsFolded = state.FoldedCards.Contains(TwitchViewModel.Name);
        Kick.IsFolded = state.FoldedCards.Contains(KickViewModel.Name);
        Obs = new ObsViewModel(state, SaveState);
        Twitch.ObsOn = Kick.ObsOn = Obs.AnyOn;
        Obs.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ObsViewModel.AnyOn))
                Twitch.ObsOn = Kick.ObsOn = Obs.AnyOn;
        };
        _streamTimer.Tick += async (_, _) => await CheckStreamAsync();
        // Switching the option (or OBS) on while listening checks right away instead of at the next tick.
        foreach (var platform in new System.ComponentModel.INotifyPropertyChanged[] { Twitch, Kick })
            platform.PropertyChanged += async (_, e) =>
            {
                if (e.PropertyName == nameof(IStreamWatcher.WatchesStream))
                    await CheckStreamAsync();
            };
        Replacements = new ReplacementsViewModel(state, () => SelectedModel, () => SelectedLanguage.Code, SaveState);
        ReadAloud = new ReadAloudViewModel(state, SaveState, Post);
        ReadAloud.ReadingChanged += OnReadingAloudChanged;
        ReadAloud.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ReadAloudViewModel.IsReading))
                OnStateChanged();
        };

        if (Microphones.Count == 0)
            _statusText = "No microphone found. Connect one and restart the app.";

        AddTargetCommand = new AsyncRelayCommand(PickTargetAsync);
        CancelPickCommand = new RelayCommand(() => _pickCancellation?.Cancel(), () => IsPicking);
        // Always clickable: with no microphone it says so above the transcript instead of silently doing nothing.
        ToggleListeningCommand = new AsyncRelayCommand(ToggleListeningAsync);
        DismissStartProblemCommand = new RelayCommand(() => StartProblem = "");
        CopyStartProblemCommand = new RelayCommand(() => ClipboardHelper.TrySetText($"{_startProblemDetails}{Environment.NewLine}{Environment.NewLine}Log file: {ErrorLog.FilePath}"));
        ClearTranscriptCommand = new RelayCommand(Transcript.Clear, () => Transcript.Count > 0);
        CopyTranscriptCommand = new RelayCommand(
            () => ClipboardHelper.TrySetText(string.Join(Environment.NewLine, Transcript.Where(l => !l.IsCommand).Select(l => l.Text))),
            () => Transcript.Count > 0);
        UndoRemoveCommand = new RelayCommand(UndoRemove, () => CanUndo);
        _undoTimer.Tick += (_, _) => ClearUndo();
        OpenHintsCommand = new RelayCommand(() => IsHintsOpen = true);
        CloseHintsCommand = new RelayCommand(() => IsHintsOpen = false);
        ToggleThemeCommand = new RelayCommand(() =>
        {
            ThemeManager.Apply(IsLightTheme ? AppTheme.Dark : AppTheme.Light);
            OnPropertyChanged(nameof(IsLightTheme));
            OnPropertyChanged(nameof(ThemeToggleText));
            SaveState();
        });
        CloseDialogsCommand = new RelayCommand(() =>
        {
            IsHintsOpen = false;
            Replacements.IsOpen = false;
            ReadAloud.IsOpen = false;
            Funny.IsOpen = false;
            Obs.IsOpen = false;
            if (VoiceTraining.IsOpen)
                VoiceTraining.Close();
        });
        AddHintCommand = new RelayCommand(AddHints, () => HintCorrector.ParseHints(NewHint).Count > 0);
        RemoveHintCommand = new RelayCommand<string>(RemoveHint);
        WordHintList.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(WordHints));
            OnPropertyChanged(nameof(HintsSummary));
            SaveState();
        };

        _ = Task.Run(DeliverAsync);
    }

    // Raised after a new target is picked, so the window can offer to rename it.
    public event Action<TargetViewModel>? TargetAdded;

    public ObservableCollection<TargetViewModel> Targets { get; } = [];
    public ObservableCollection<TranscriptLine> Transcript { get; } = [];
    public IReadOnlyList<string> Microphones { get; }
    // The standard models, plus "my voice" once the user has trained one.
    public ObservableCollection<string> Models { get; } = [];
    public IReadOnlyList<LanguageOption> Languages => LanguageOption.All;

    public ICommand AddTargetCommand { get; }
    public ICommand CancelPickCommand { get; }
    public ICommand ToggleListeningCommand { get; }
    public ICommand ClearTranscriptCommand { get; }
    public ICommand CopyTranscriptCommand { get; }
    public ICommand UndoRemoveCommand { get; }
    public ICommand CloseDialogsCommand { get; }
    public ICommand ToggleThemeCommand { get; }

    // Dark is the original look; Light uses the WalkTalk brand colors.
    public bool IsLightTheme => ThemeManager.Current == AppTheme.Light;
    public string ThemeToggleText => IsLightTheme ? "Switch to dark theme" : "Switch to light theme";
    public ReadAloudViewModel ReadAloud { get; }
    public VoiceTrainingViewModel VoiceTraining { get; }
    public ReplacementsViewModel Replacements { get; }
    public VrChatViewModel VrChat { get; }
    public TwitchViewModel Twitch { get; }
    public KickViewModel Kick { get; }
    public FunnyViewModel Funny { get; }

    private IEnumerable<IStreamWatcher> StreamWatchers => [Twitch, Kick];
    public ObsViewModel Obs { get; }
    public ICommand OpenHintsCommand { get; }
    public ICommand CloseHintsCommand { get; }
    public ICommand AddHintCommand { get; }
    public ICommand RemoveHintCommand { get; }

    public string? SelectedMicrophone
    {
        get => _selectedMicrophone;
        set { if (SetProperty(ref _selectedMicrophone, value)) SaveState(); }
    }

    // The selected microphone's device number, -1 when none is selected.
    private int MicrophoneNumber => SelectedMicrophone is null ? -1 : Microphones.ToList().IndexOf(SelectedMicrophone);

    // A level meter like a VU meter: it rises instantly with the voice and falls back gently instead of flickering.
    public static double MeterLevel(float heard, double shown) => Math.Max(heard, shown * 0.82);

    public string SelectedModel
    {
        get => _selectedModel;
        set
        {
            if (!SetProperty(ref _selectedModel, value))
                return;
            SaveState();
            VoiceTraining?.Refresh(); // which model would be trained, and whether sentences wait for it
        }
    }

    public LanguageOption SelectedLanguage
    {
        get => _selectedLanguage;
        set
        {
            if (!SetProperty(ref _selectedLanguage, value))
                return;
            Replacements?.LanguageChanged(); // null only while the constructor is still running
            SaveState();
        }
    }

    // Names and terms Whisper should expect, so it spells them right (e.g. "WalkTalk, Twitch, GG").
    public ObservableCollection<string> WordHintList { get; } = [];

    // The list as Whisper receives it; a change takes effect the next time listening starts.
    public string WordHints => string.Join(", ", WordHintList);

    // Shown after "Word hints" on its button, like the replacements: " (3)", nothing when there are none.
    public string HintsSummary => WordHintList.Count switch { 0 => "", var n => $" ({n})" };

    public bool IsHintsOpen
    {
        get => _isHintsOpen;
        set => SetProperty(ref _isHintsOpen, value);
    }

    public string NewHint
    {
        get => _newHint;
        set => SetProperty(ref _newHint, value);
    }

    // Accepts one word or several separated by commas, so a pasted list works too.
    private void AddHints()
    {
        foreach (var hint in HintCorrector.ParseHints(NewHint))
            if (!WordHintList.Contains(hint, StringComparer.OrdinalIgnoreCase))
                WordHintList.Add(hint);
        NewHint = "";
        if (IsListening)
            StatusText = "New word hints apply the next time you press Start listening.";
    }

    private void RemoveHint(string hint) => WordHintList.Remove(hint);

    // Keeps the model list in step with whether a personal model exists. If the selected one was just
    // removed, falls back to the model it was trained from.
    private void RefreshModels(string madeFrom = "turbo")
    {
        var wanted = PersonalModel.Exists ? ModelCatalog.Names.Append(PersonalModel.Name) : ModelCatalog.Names;
        var selected = _selectedModel;
        foreach (var name in wanted.Where(n => !Models.Contains(n)).ToList())
            Models.Add(name);
        if (!PersonalModel.Exists && Models.Remove(PersonalModel.Name) && selected == PersonalModel.Name)
            SelectedModel = Models.Contains(madeFrom) ? madeFrom : "turbo";
    }

    // The user accepted the model trained on their voice: switch to it, in the language it was trained for.
    private void UseVoiceModel(string language)
    {
        SelectedModel = PersonalModel.Name;
        if (Languages.FirstOrDefault(l => l.Code == language) is { } option)
            SelectedLanguage = option;
        StatusText = $"Now using your voice model · {SelectedLanguage.Name}. Press Start listening to try it.";
    }

    public bool IsPicking
    {
        get => _isPicking;
        private set
        {
            if (SetProperty(ref _isPicking, value))
                CommandManager.InvalidateRequerySuggested();
        }
    }

    public string PickMessage
    {
        get => _pickMessage;
        private set => SetProperty(ref _pickMessage, value);
    }

    public bool IsListening
    {
        get => _isListening;
        private set { if (SetProperty(ref _isListening, value)) OnStateChanged(); }
    }

    public bool IsLoading
    {
        get => _isLoading;
        private set { if (SetProperty(ref _isLoading, value)) OnStateChanged(); }
    }

    public bool IsSpeaking
    {
        get => _isSpeaking;
        private set { if (SetProperty(ref _isSpeaking, value)) OnStateChanged(); }
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set { if (SetProperty(ref _isBusy, value)) OnStateChanged(); }
    }

    public double Level
    {
        get => _level;
        private set => SetProperty(ref _level, value);
    }

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    // Why listening couldn't start, shown in red above the transcript until closed or listening starts. The full
    // details (for "Copy details") are also in the error log.
    public string StartProblem
    {
        get => _startProblem;
        private set
        {
            if (SetProperty(ref _startProblem, value))
                OnPropertyChanged(nameof(HasStartProblem));
        }
    }
    private string _startProblem = "", _startProblemDetails = "";
    public bool HasStartProblem => StartProblem.Length > 0;
    public ICommand DismissStartProblemCommand { get; }
    public ICommand CopyStartProblemCommand { get; }

    private void ReportStartProblem(string message, string details)
    {
        StatusText = message;
        StartProblem = message;
        _startProblemDetails = details;
    }

    // Only what sounds like the user's own recordings is written; games, videos, songs and other people are ignored.
    // Can be switched while listening, e.g. when a friend wants to talk too.
    public bool OnlyMyVoice
    {
        get => _onlyMyVoice;
        set
        {
            if (!SetProperty(ref _onlyMyVoice, value))
                return;
            SaveState();
            _ = ApplyOnlyMyVoiceAsync();
        }
    }

    private async Task ApplyOnlyMyVoiceAsync()
    {
        if (!OnlyMyVoice)
        {
            if (_transcriber is { } hearing)
                hearing.OnlyVoice = null;
            StatusText = "Writing everyone's voice.";
            return;
        }
        try
        {
            var voice = await LoadVoicePrintAsync();
            if (!OnlyMyVoice)
                return;   // switched off again while the voice was being learned
            if (_transcriber is { } hearing)
                hearing.OnlyVoice = voice;
            StatusText = "Writing only your voice. Anyone else is ignored.";
        }
        catch (Exception ex)
        {
            OnlyMyVoice = false;
            ReportStartProblem($"Couldn't turn on Only my voice: {ex.Message}", ErrorLog.Write("Couldn't turn on Only my voice", ex));
        }
    }

    // Downloads the speaker recognition model the first time, then learns the user's voice from the sentences they
    // read in Voice training. Runs one at a time: the switch and Start listening can both ask for it.
    private async Task<VoicePrint> LoadVoicePrintAsync()
    {
        await _voicePrintGate.WaitAsync();
        try
        {
            var files = VoiceDataset.ReadAloudFiles();
            if (files.Count < VoicePrint.MinRecordings)
                throw new InvalidOperationException($"WalkTalk doesn't know your voice yet. Open Voice training and read at least {VoicePrint.MinRecordings} sentences aloud " +
                    $"(you have {files.Count}). You don't need to train a model.");
            if (_voicePrint is not null && files.SequenceEqual(_voicePrintFiles))
                return _voicePrint;
            var model = await ModelCatalog.EnsureSpeakerModelAsync(progress =>
                Post(() => StatusText = $"Downloading voice recognition (one time only)… {progress}"));
            Post(() => StatusText = "Learning your voice from your recordings…");
            var learned = await VoicePrint.CreateAsync(model, files);
            if (_transcriber is null)
                _voicePrint?.Dispose();
            _voicePrintFiles = files;
            return _voicePrint = learned;
        }
        finally
        {
            _voicePrintGate.Release();
        }
    }

    // For the log: how much each stretch of speech sounded like the user, never what was said.
    private static string DescribeVoice(VoiceMatch match) =>
        string.Create(System.Globalization.CultureInfo.InvariantCulture, $"Heard {match.Heard.TotalSeconds:0.0} s of voice, score {match.Score:0.00}: ") +
        (!match.IsUser ? "ignored, not your voice"
            : match.Heard - match.Kept < TimeSpan.FromSeconds(0.1) ? "kept"
            : string.Create(System.Globalization.CultureInfo.InvariantCulture, $"kept {match.Kept.TotalSeconds:0.0} s, the rest wasn't your voice"));

    public bool CanChangeSettings => !IsListening && !IsLoading;

    public string StartButtonText => IsLoading ? "Loading…" : IsListening ? "Stop" : "Start listening";

    public string StateText =>
        IsLoading ? "Loading model" :
        ReadAloud.IsReading ? "Reading aloud" :
        !IsListening ? "Idle" :
        IsSpeaking ? "Hearing speech" :
        IsBusy ? "Transcribing" :
        "Listening";

    // Shown under the last transcript line while a sentence is still on its way.
    public string PendingText => !IsListening ? "" : IsSpeaking ? "Hearing speech…" : IsBusy ? "Transcribing…" : "";

    private void OnStateChanged()
    {
        OnPropertyChanged(nameof(CanChangeSettings));
        OnPropertyChanged(nameof(StartButtonText));
        OnPropertyChanged(nameof(StateText));
        OnPropertyChanged(nameof(PendingText));
        // Others in VRChat see the typing bubble while a sentence is being heard or written out.
        VrChat?.SetTyping(IsListening && (IsSpeaking || IsBusy));
    }

    private async Task ToggleListeningAsync()
    {
        if (IsListening)
        {
            await StopAsync();
            return;
        }

        if (Microphones.Count == 0)
        {
            ReportStartProblem("No microphone found. Connect one (and allow WalkTalk to use it in Windows' privacy settings), then restart WalkTalk.",
                ErrorLog.Write("Couldn't start listening: no microphone found"));
            return;
        }
        var deviceNumber = MicrophoneNumber;
        if (deviceNumber < 0)
        {
            ReportStartProblem("Choose a microphone first, in the Microphone list at the top.",
                ErrorLog.Write($"Couldn't start listening: no microphone chosen (microphones found: {Microphones.Count}, saved: {SelectedMicrophone ?? "none"})"));
            return;
        }

        IsLoading = true;
        try
        {
            if (_engine is null || _engine.ModelName != SelectedModel || _engine.Language != SelectedLanguage.Code ||
                _engine.Prompt != WordHints)
            {
                if (_engine is not null)
                    await _engine.DisposeAsync();
                _engine = null;
                _engine = await WhisperEngine.LoadAsync(SelectedModel, SelectedLanguage.Code, WordHints,
                    message => Post(() => StatusText = message));
            }

            // Trouble with recognising the user's voice must not keep them from dictating: it is reported, and everyone is heard.
            string? voiceProblem = null;
            VoicePrint? onlyVoice = null;
            if (OnlyMyVoice)
                try
                {
                    onlyVoice = await LoadVoicePrintAsync();
                }
                catch (Exception ex)
                {
                    voiceProblem = ex.Message;
                    _startProblemDetails = ErrorLog.Write("Couldn't use Only my voice", ex);
                }
            var transcriber = new LiveTranscriber(_engine) { OnlyVoice = onlyVoice };
            // With the voice model, the audio of each sentence is kept for a while, so a transcript the
            // user corrects can be learned from. It needs a voice model that can be updated, used in the
            // language it was trained for.
            _reviewLanguage = _engine.ModelName == PersonalModel.Name && PersonalModel.Info is { Files: not null } info &&
                              info.Language == _engine.Language
                ? info.Language
                : null;
            transcriber.KeepAudio = _reviewLanguage is not null;
            transcriber.LevelChanged += level => Post(() => Level = MeterLevel(level, Level));
            transcriber.SpeakingChanged += speaking => Post(() => IsSpeaking = speaking);
            transcriber.BusyChanged += busy => Post(() => IsBusy = busy);
            transcriber.Transcribed += segment => Post(() => OnTranscribed(segment));
            transcriber.VoiceChecked += match => ErrorLog.Note(DescribeVoice(match));
            transcriber.TranscriptionFailed += ex =>
            {
                ErrorLog.Write("Couldn't transcribe a sentence", ex);
                Post(() => StatusText = $"Could not transcribe a sentence: {ex.Message}");
            };
            transcriber.MicrophoneFailed += ex =>
            {
                ErrorLog.Write("The microphone stopped working", ex);
                Post(() => OnMicrophoneFailed(ex));
            };

            _sessionStart = DateTime.Now;
            transcriber.StartMicrophone(deviceNumber);
            _transcriber = transcriber;
            IsListening = true;
            StartProblem = voiceProblem is null ? "" : $"Only my voice isn't working, so everyone is being heard: {voiceProblem}";
            _streams.Clear();
            _streamTimer.Start();
            _ = CheckStreamAsync();
            StatusText = $"Listening on {SelectedMicrophone} · model {SelectedModel} on the {_engine.Backend} · {SelectedLanguage.Name}" +
                (_engine.Backend == "CPU" ? " · no usable GPU found, so this will be slower" : "");
        }
        catch (Exception ex)
        {
            ReportStartProblem($"Couldn't start listening: {ex.Message}",
                ErrorLog.Write($"Couldn't start listening (model {SelectedModel}, language {SelectedLanguage.Code}, microphone {SelectedMicrophone})", ex));
        }
        finally
        {
            IsLoading = false;
        }
    }

    // Stops listening once the user's stream has ended, on any platform with "I'm streaming" on (Twitch, Kick).
    // Listening may start before the stream does, so nothing happens until the stream has been seen live; and a
    // stream that drops for a moment and comes back must not stop it, so it takes two "offline" answers in a row.
    // What each check found is shown in that platform's card.
    private async Task CheckStreamAsync()
    {
        foreach (var platform in StreamWatchers.Where(p => !IsListening || !p.WatchesStream))
            platform.StreamStatus = "";
        var watched = StreamWatchers.Where(p => IsListening && p.WatchesStream).ToList();
        if (watched.Count == 0 || _checkingStream)
            return;
        _checkingStream = true;
        try
        {
            foreach (var platform in watched)
            {
                if (platform.StreamStatus.Length == 0)
                    platform.StreamStatus = "Checking your stream…";
                var (live, problem) = await platform.IsLiveAsync();
                if (!IsListening || !platform.WatchesStream)
                {
                    platform.StreamStatus = "";
                    continue;
                }
                var time = DateTime.Now.ToString("HH:mm:ss");
                var (seenLive, offline) = _streams.GetValueOrDefault(platform);
                if (live is null)
                {
                    platform.StreamStatus = $"Couldn't check your stream ({problem}) · {time}";
                    continue;
                }
                if (live.Value)
                {
                    _streams[platform] = (true, 0);
                    platform.StreamStatus = $"Your stream is live · checked {time}";
                    continue;
                }
                if (!seenLive)
                {
                    platform.StreamStatus = $"Your stream isn't live yet · checked {time}";
                    continue;
                }
                _streams[platform] = (true, ++offline);
                if (offline < 2)
                {
                    platform.StreamStatus = $"Your stream looks offline · checking again to be sure · {time}";
                    continue;
                }
                await StopAsync();
                StatusText = $"Your {platform.Platform} stream ended, so listening stopped.";
                return;
            }
        }
        finally
        {
            _checkingStream = false;
        }
    }

    private async Task StopAsync()
    {
        var transcriber = _transcriber;
        if (transcriber is null)
            return;
        _transcriber = null;
        _streamTimer.Stop();
        foreach (var platform in StreamWatchers)
            platform.StreamStatus = "";

        StatusText = "Finishing the last sentence…";
        await transcriber.DisposeAsync();

        // Free the graphics card's memory for other apps (games...) while not listening.
        // The next Start loads the model again, which takes a few seconds.
        if (_engine is not null)
        {
            await _engine.DisposeAsync();
            _engine = null;
        }

        IsListening = false;
        IsSpeaking = false;
        IsBusy = false;
        Level = 0;
        StatusText = "Stopped. The model was unloaded to free the graphics card's memory.";
    }

    private async void OnMicrophoneFailed(Exception ex)
    {
        await StopAsync();
        StatusText = $"The microphone stopped: {ex.Message}";
    }

    // Closing (or Windows shutting down): Twitch and Kick stop renewing their sign-in first, since a renewal cut short
    // by the end of the process would leave a used key on disk.
    public void BeginClosing()
    {
        Twitch.Shutdown();
        Kick.Shutdown();
    }

    public async Task ShutdownAsync()
    {
        BeginClosing();
        _pickCancellation?.Cancel();
        await VoiceTraining.ShutdownAsync();
        await StopAsync();
        if (_engine is not null)
            await _engine.DisposeAsync();
        _engine = null;
        _voicePrint?.Dispose();
        _voicePrint = null;
        ReadAloud.Dispose();
        VrChat.Dispose();
        _streamTimer.Stop();
        Twitch.Shutdown();
        Kick.Shutdown();
        Obs.Dispose();
    }

    // While a sentence is read aloud through speakers, the microphone would hear it: pause it if asked to,
    // and resume a moment after the voice stops so the room's echo isn't picked up either.
    private async void OnReadingAloudChanged(bool reading)
    {
        if (reading)
        {
            if (ReadAloud.PauseMic && _transcriber is not null)
                _transcriber.Muted = true;
            return;
        }
        await Task.Delay(300);
        if (!ReadAloud.IsReading && _transcriber is not null)
            _transcriber.Muted = false;
    }

    // A sentence that is only a command word ("Clean", "Send") acts on the fields instead of being written.
    private void OnTranscribed(TranscriptSegment segment)
    {
        // A command is recognised from what was actually said; anything else gets the user's replacements
        // ("by the way" written as "btw") before it is shown, written to the fields or read aloud.
        var command = VoiceCommands.Match(segment.Text);
        // Commands for WalkTalk itself (Twitch on, Kick off, Stop listening...) go nowhere: they are carried out here.
        if (command is { } appCommand && VoiceCommands.IsAppCommand(appCommand))
        {
            Transcript.Add(new TranscriptLine(_sessionStart + segment.Start, segment.Text, [], appCommand,
                heard: segment.Text, clip: null, language: _reviewLanguage ?? "", review: _reviewActions));
            RunAppCommand(appCommand);
            return;
        }
        // ... and then the Funny mode (uwu speak while it is on).
        var text = command is null ? Funny.Transform(Replacements.Apply(segment.Text)) : segment.Text;
        var targets = Targets.Where(t => t.IsOn).ToList();
        var deliveries = targets.Select(t => new DeliveryViewModel(t.Name)).ToList();
        var vrChat = VrChat.IsOn ? new DeliveryViewModel(VrChatViewModel.Name) : null;
        var twitch = Twitch.IsActive ? new DeliveryViewModel(TwitchViewModel.Name) : null;
        var kick = Kick.IsActive ? new DeliveryViewModel(KickViewModel.Name) : null;
        if (vrChat is not null)
            deliveries.Add(vrChat);
        if (twitch is not null)
            deliveries.Add(twitch);
        if (kick is not null)
            deliveries.Add(kick);
        Transcript.Add(new TranscriptLine(_sessionStart + segment.Start, text, deliveries, command,
            heard: segment.Text, clip: segment.Clip, language: _reviewLanguage ?? "", review: _reviewActions));
        ForgetOldAudio();
        for (int i = 0; i < targets.Count; i++)
            _deliveries.Writer.TryWrite(new Delivery(targets[i], command, text, deliveries[i]));
        if (vrChat is not null)
            VrChat.Deliver(command, text, vrChat);
        if (twitch is not null)
            Twitch.Deliver(command, text, twitch);
        if (kick is not null)
            Kick.Deliver(command, text, kick);
        if (command is null)
        {
            ReadAloud.Speak(WordCensor.ForSpeech(text));
            Obs.Show(text);
        }
        else if (command == VoiceCommand.Clear)
            Obs.Clear();
    }

    // Carries out a command for WalkTalk itself, and says what it did in the status bar.
    private void RunAppCommand(VoiceCommand command)
    {
        void Chat(string name, bool connected, bool on, Action<bool> set)
        {
            if (!connected)
            {
                StatusText = $"Heard \"{name} {(on ? "on" : "off")}\", but {name} isn't connected. Connect it in the sidebar first.";
                return;
            }
            set(on);
            StatusText = $"{name} chat {(on ? "on" : "off")} (voice command).";
        }

        switch (command)
        {
            case VoiceCommand.TwitchOn or VoiceCommand.TwitchOff:
                Chat(TwitchViewModel.Name, Twitch.State == TwitchState.Connected, command == VoiceCommand.TwitchOn, on => Twitch.IsOn = on);
                break;
            case VoiceCommand.KickOn or VoiceCommand.KickOff:
                Chat(KickViewModel.Name, Kick.State == TwitchState.Connected, command == VoiceCommand.KickOn, on => Kick.IsOn = on);
                break;
            case VoiceCommand.StopListening:
                _ = StopListeningAsync();
                break;
        }
    }

    private async Task StopListeningAsync()
    {
        await StopAsync();
        StatusText = "Listening stopped (voice command).";
    }

    // -- reviewing a sentence: the user corrects what was written, and the voice model learns from it

    // The audio of only the latest sentences is kept. Sentences said in one breath share their audio,
    // so they are let go together.
    private void ForgetOldAudio()
    {
        while (Transcript.Count(l => l.Clip is not null && !l.IsCommand) > ReviewableSentences)
        {
            var oldest = Transcript.First(l => l.Clip is not null && !l.IsCommand);
            var together = SaidTogether(oldest);
            if (together.Any(l => l.IsReviewing))
                return; // being corrected right now: keep it until that is done
            foreach (var line in together)
                line.Clip = null;
        }
        // Voice commands aren't counted above; far enough back, their audio goes too.
        for (int i = Transcript.Count - 3 * ReviewableSentences - 1; i >= 0; i--)
            if (Transcript[i].IsCommand && !Transcript[i].IsReviewing)
                Transcript[i].Clip = null;
    }

    private List<TranscriptLine> SaidTogether(TranscriptLine line) =>
        Transcript.Where(l => ReferenceEquals(l.Clip, line.Clip)).ToList();

    private static string HeardText(IEnumerable<TranscriptLine> lines) => string.Join(" ", lines.Select(l => l.Heard));

    private void StartReview(TranscriptLine line)
    {
        if (line.Clip is null)
            return;
        foreach (var other in Transcript.Where(l => l.IsReviewing).ToList())
            CancelReview(other);
        var together = SaidTogether(line);
        line.EditText = HeardText(together);
        line.ReviewNote = together.Count > 1
            ? "Said in one breath with the sentence next to it, so they are corrected together. Type exactly what you said, with capitals where they belong."
            : "Type exactly what you said, with capitals where they belong, then press Save.";
        line.ReviewProblem = false;
        line.IsReviewing = true;
    }

    private void CancelReview(TranscriptLine line)
    {
        line.IsReviewing = false;
        ForgetOldAudio();
    }

    // The corrected text and the sentence's audio become a recording for voice training.
    private void SaveReview(TranscriptLine line)
    {
        if (line.Clip is not { } clip)
        {
            line.IsReviewing = false;
            return;
        }
        var text = string.Join(' ', line.EditText.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (text.Length == 0)
        {
            line.ReviewNote = "Type what you said, or press Cancel.";
            line.ReviewProblem = true;
            return;
        }
        var together = SaidTogether(line);
        if (text == HeardText(together))
        {
            CancelReview(line);
            StatusText = "Nothing was changed, so there is nothing to learn.";
            return;
        }

        // A word from the word hints gets the spelling it has there ("worcestershire" becomes
        // "Worcestershire"): the model learns a word faster in the form it already knows.
        text = HintCorrector.Apply(text, WordHintList.ToList());
        var (file, problem) = VoiceTraining.AddCorrection(line.Language, text, clip.Wav, line.CorrectionFile);
        if (problem is not null)
        {
            line.ReviewNote = problem;
            line.ReviewProblem = true;
            return;
        }
        line.CorrectionFile = file;

        // The audio now belongs to this one line: sentences said with it are folded into it.
        foreach (var other in together.Where(l => l != line))
        {
            other.Clip = null;
            if (!other.IsCommand)
                Transcript.Remove(other);
        }
        line.Heard = text;
        line.Text = Replacements.Apply(text);
        line.IsCorrected = true;
        line.IsReviewing = false;
        ForgetOldAudio();
        StatusText = !VoiceTraining.HasPending
            ? "Correction saved. Your voice model learns it the next time you retrain it in Voice training."
            : IsListening
                ? "Correction saved. Stop listening, then press “Teach my voice model” so it learns it."
                : "Correction saved. Press “Teach my voice model” so it learns it.";
    }

    private sealed record Delivery(TargetViewModel Target, VoiceCommand? Command, string Text, DeliveryViewModel? Status);

    private async Task DeliverAsync()
    {
        await foreach (var (target, command, text, delivery) in _deliveries.Reader.ReadAllAsync())
        {
            try
            {
                Action report;
                switch (command)
                {
                    case VoiceCommand.Clear:
                        target.Clear();
                        report = () => target.ReportDone("Cleared");
                        break;
                    case VoiceCommand.Send:
                        target.PressEnterKey();
                        report = () => target.ReportDone("Sent with Enter");
                        break;
                    default:
                        var method = target.Write(text);
                        report = () => target.ReportSent(method);
                        break;
                }
                Post(() =>
                {
                    report();
                    if (delivery is not null)
                        delivery.State = DeliveryState.Sent;
                });
            }
            catch (Exception ex)
            {
                var message = ex is ElementNotAvailableException ? "The field went away. Is the app still open?" : ex.Message;
                Post(() =>
                {
                    target.ReportFailed(message);
                    if (delivery is not null)
                    {
                        delivery.State = DeliveryState.Failed;
                        delivery.Error = message;
                    }
                    StatusText = $"{target.Name}: {message}";
                });
            }
        }
    }

    private async Task PickTargetAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        _pickCancellation = timeout;
        IsPicking = true;
        PickMessage = "Click the text field you want to write to, in any app.";
        try
        {
            while (true)
            {
                var result = await TargetPicker.PickAsync(timeout.Token);
                if (result.Element is null)
                {
                    PickMessage = result.Problem!;
                    continue;
                }

                var element = result.Element;
                var info = await Task.Run(() => TargetLocator.Describe(element));
                var existing = Targets.FirstOrDefault(t => IsSameField(t.Info, info));
                if (existing is not null)
                {
                    StatusText = $"That field is already in the list as \"{existing.Name}\".";
                    return;
                }

                var target = CreateTarget(info, UniqueName(info.DefaultName), isOn: true, pressEnter: false, element);
                Targets.Add(target);
                SaveState();
                StatusText = $"Added \"{target.Name}\". Click its name to rename it.";
                TargetAdded?.Invoke(target);
                return;
            }
        }
        catch (OperationCanceledException)
        {
            StatusText = "Adding a field was cancelled.";
        }
        catch (Exception ex)
        {
            StatusText = $"Couldn't read that field: {ex.Message}";
        }
        finally
        {
            _pickCancellation = null;
            IsPicking = false;
        }
    }

    private static bool IsSameField(TargetInfo a, TargetInfo b) =>
        a.ProcessName == b.ProcessName && a.ControlTypeId == b.ControlTypeId &&
        a.AutomationId == b.AutomationId && a.ElementName == b.ElementName && a.ClassName == b.ClassName;

    private string UniqueName(string name)
    {
        var candidate = name;
        for (int n = 2; Targets.Any(t => t.Name.Equals(candidate, StringComparison.OrdinalIgnoreCase)); n++)
            candidate = $"{name} ({n})";
        return candidate;
    }

    private TargetViewModel CreateTarget(TargetInfo info, string name, bool isOn, bool pressEnter, AutomationElement? element, bool folded = false) =>
        new(info, name, isOn, pressEnter, element, SaveState, RemoveTarget,
            target => _deliveries.Writer.TryWrite(new Delivery(target, null, TestText, null))) { IsFolded = folded };

    // Deleting is immediate; a short-lived Undo replaces a confirmation dialog.
    private void RemoveTarget(TargetViewModel target)
    {
        var index = Targets.IndexOf(target);
        Targets.Remove(target);
        SaveState();
        _removed = (target, index);
        UndoText = $"Removed “{target.Name}”";
        OnPropertyChanged(nameof(CanUndo));
        _undoTimer.Stop();
        _undoTimer.Start();
    }

    private void UndoRemove()
    {
        if (_removed is not { } removed)
            return;
        Targets.Insert(Math.Min(removed.Index, Targets.Count), removed.Target);
        SaveState();
        ClearUndo();
    }

    private void ClearUndo()
    {
        _undoTimer.Stop();
        _removed = null;
        OnPropertyChanged(nameof(CanUndo));
    }

    public bool CanUndo => _removed is not null;

    public string UndoText
    {
        get => _undoText;
        private set => SetProperty(ref _undoText, value);
    }

    private void SaveState()
    {
        try
        {
            var state = new AppState
            {
                Microphone = SelectedMicrophone,
                Model = SelectedModel,
                TranscriptionLanguage = SelectedLanguage.Code,
                WordHints = WordHints,
                Theme = ThemeManager.Current.ToString(),
                Targets = Targets.Select(t => new TargetState { Name = t.Name, IsOn = t.IsOn, PressEnter = t.PressEnter, Folded = t.IsFolded, Target = t.Info }).ToList()
            };
            // These are null only while the constructor is still running; keep what was loaded then.
            if (VoiceTraining is null || ReadAloud is null || Replacements is null || VrChat is null || Twitch is null || Kick is null || Funny is null || Obs is null)
                return;
            Replacements.WriteTo(state);
            state.VrChat = VrChat.IsOn;
            state.FoldedCards = new (string Name, bool Folded)[] { (VrChatViewModel.Name, VrChat.IsFolded), (TwitchViewModel.Name, Twitch.IsFolded), (KickViewModel.Name, Kick.IsFolded) }
                .Where(c => c.Folded).Select(c => c.Name).ToList();
            Twitch.WriteTo(state);
            Kick.WriteTo(state);
            Funny.WriteTo(state);
            state.OnlyMyVoice = OnlyMyVoice;
            Obs.WriteTo(state);
            VoiceTraining.WriteTo(state);
            ReadAloud.WriteTo(state);
            StateStore.Save(state);
        }
        catch (Exception ex)
        {
            StatusText = $"Could not save your fields: {ex.Message}";
        }
    }

    private void Post(Action action) => _dispatcher.BeginInvoke(action);
}
