using System.Windows.Input;
using System.Windows.Threading;
using WhisperStt.Core;
using WhisperStt.Desktop.Mvvm;
using WhisperStt.Desktop.Services;

namespace WhisperStt.Desktop.ViewModels;

// One playful rewrite in the Funny mode (UwU, Pirate, Drunk): on by its switch, or for a while when a viewer
// redeems its reward (each redemption adds that much time).
public sealed class FunnyEffectViewModel : ObservableObject
{
    private readonly Action _changed;
    private readonly Func<double> _minutes;
    private bool _isOn;
    private string _rewardTitle;
    private DateTime _redeemedUntil = DateTime.MinValue;
    private string _redeemedBy = "";

    public FunnyEffectViewModel(string key, string title, string description, string defaultReward, Func<string, string> transform,
        bool isOn, string rewardTitle, Func<double> minutes, Action changed)
    {
        Key = key;
        Title = title;
        Description = description;
        DefaultReward = defaultReward;
        Transform = transform;
        _isOn = isOn;
        _rewardTitle = string.IsNullOrWhiteSpace(rewardTitle) ? defaultReward : rewardTitle.Trim();
        _minutes = minutes;
        _changed = changed;
        Sample = transform(SampleText);
        StopCommand = new RelayCommand(() => { _redeemedUntil = DateTime.MinValue; Refresh(); _changed(); });
    }

    public const string SampleText = "Hello chat! I really love this stream, what a cute little cat.";

    public string Key { get; }
    public string Title { get; }
    public string Description { get; }
    public string DefaultReward { get; }
    public Func<string, string> Transform { get; }
    public string Sample { get; }
    public ICommand StopCommand { get; }

    public bool IsOn
    {
        get => _isOn;
        set
        {
            if (!SetProperty(ref _isOn, value))
                return;
            Refresh();
            _changed();
        }
    }

    // The reward viewers redeem for this effect, by its name on Twitch or Kick (the same name on both).
    public string RewardTitle
    {
        get => _rewardTitle;
        set
        {
            if (SetProperty(ref _rewardTitle, string.IsNullOrWhiteSpace(value) ? DefaultReward : value.Trim()))
                _changed();
        }
    }

    public TimeSpan RedeemedLeft => _redeemedUntil > FunnyViewModel.Now() ? _redeemedUntil - FunnyViewModel.Now() : TimeSpan.Zero;
    public bool IsRedeemed => RedeemedLeft > TimeSpan.Zero;
    public bool IsActive => IsOn || IsRedeemed;
    public string RedeemedText => IsRedeemed ? $"{_redeemedBy} turned it on · {FunnyViewModel.Clock(RedeemedLeft)} left" : "";

    public void Redeem(string platform, string viewer)
    {
        var now = FunnyViewModel.Now();
        _redeemedUntil = (_redeemedUntil > now ? _redeemedUntil : now).AddMinutes(_minutes());
        _redeemedBy = string.IsNullOrWhiteSpace(viewer) ? $"A viewer on {platform}" : $"{viewer} on {platform}";
        Refresh();
    }

    public void Refresh()
    {
        OnPropertyChanged(nameof(IsActive));
        OnPropertyChanged(nameof(IsRedeemed));
        OnPropertyChanged(nameof(RedeemedLeft));
        OnPropertyChanged(nameof(RedeemedText));
    }
}

// The Funny mode: playful rewrites of what is said before it goes anywhere (fields, chats, the OBS overlay, the
// transcript, read-aloud). Several can be on at once; they are applied Pirate, then Drunk, then UwU (so UwU's
// faces come last and stay whole). Viewers can turn each on for a while by redeeming its reward on Twitch or Kick.
public sealed class FunnyViewModel : ObservableObject
{
    private readonly Action _changed;
    private readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly IReadOnlyList<FunnyEffectViewModel> _applyOrder;
    private bool _isOpen, _twitchRedeem, _kickRedeem;
    private double _rewardMinutes;

    public FunnyViewModel(AppState state, Action changed)
    {
        _changed = changed;
        _twitchRedeem = state.FunnyTwitchRedeem;
        _kickRedeem = state.FunnyKickRedeem;
        _rewardMinutes = Math.Clamp(state.FunnyRewardMinutes, 1, 60);
        void Changed() { Refresh(); _changed(); }
        Pirate = new FunnyEffectViewModel("pirate", "Pirate", "Talk like a pirate: ahoy, matey, ye, aye, grog, and a cry of arr now and then.",
            "Pirate mode", TextEffects.Pirate, state.FunnyPirate, state.FunnyPirateReward, () => RewardMinutes, Changed);
        Drunk = new FunnyEffectViewModel("drunk", "Drunk", "Stretched vowels, slurred s, swapped letters and the odd hiccup.",
            "Drunk mode", TextEffects.Drunk, state.FunnyDrunk, state.FunnyDrunkReward, () => RewardMinutes, Changed);
        Uwu = new FunnyEffectViewModel("uwu", "UwU", "Cute speak: l and r as w, stutters and faces. The rules of uwuify by Daniel Liu (MIT License).",
            "UwU mode", Uwuify.Apply, state.FunnyUwu, state.FunnyRewardTitle, () => RewardMinutes, Changed);
        Effects = [Uwu, Drunk, Pirate];        // the order they are shown in
        _applyOrder = [Pirate, Drunk, Uwu];    // the order they are applied in: UwU last, so its faces stay whole
        OpenCommand = new RelayCommand(() => IsOpen = true);
        _clock.Tick += (_, _) => Refresh();
    }

    public ICommand OpenCommand { get; }

    // For tests: what "now" is.
    public static Func<DateTime> Now { get; set; } = () => DateTime.UtcNow;

    public FunnyEffectViewModel Pirate { get; }
    public FunnyEffectViewModel Drunk { get; }
    public FunnyEffectViewModel Uwu { get; }
    public IReadOnlyList<FunnyEffectViewModel> Effects { get; }

    public bool IsOpen
    {
        get => _isOpen;
        set => SetProperty(ref _isOpen, value);
    }

    public bool TwitchRedeem
    {
        get => _twitchRedeem;
        set
        {
            if (SetProperty(ref _twitchRedeem, value))
                _changed();
        }
    }

    public bool KickRedeem
    {
        get => _kickRedeem;
        set
        {
            if (SetProperty(ref _kickRedeem, value))
                _changed();
        }
    }

    // How long a redemption turns its effect on.
    public double RewardMinutes
    {
        get => _rewardMinutes;
        set
        {
            if (!SetProperty(ref _rewardMinutes, Math.Round(Math.Clamp(value, 1, 60))))
                return;
            OnPropertyChanged(nameof(RewardMinutesText));
            _changed();
        }
    }

    public string RewardMinutesText => RewardMinutes == 1 ? "1 minute" : $"{RewardMinutes:0} minutes";

    public bool AnyActive => Effects.Any(e => e.IsActive);

    // On the toolbar button: which effects are on, and the time left when viewers turned one on.
    public string Summary
    {
        get
        {
            var active = Effects.Where(e => e.IsActive).ToList();
            if (active.Count == 0)
                return "Off";
            var names = active.Count <= 2 ? string.Join(" + ", active.Select(e => e.Title)) : $"{active.Count} on";
            var left = active.Where(e => !e.IsOn && e.IsRedeemed).Select(e => e.RedeemedLeft).DefaultIfEmpty().Max();
            return left > TimeSpan.Zero ? $"{names} {Clock(left)}" : names;
        }
    }

    // A sentence as it should be sent, with the effects that are on.
    public string Transform(string text)
    {
        foreach (var effect in _applyOrder)
            if (effect.IsActive)
                text = effect.Transform(text);
        return text;
    }

    // A viewer redeemed a reward on Twitch or Kick: if the platform is allowed, the effect with that reward turns on.
    public bool Redeemed(string platform, string reward, string viewer)
    {
        var allowed = platform == TwitchViewModel.Name ? TwitchRedeem : platform == KickViewModel.Name && KickRedeem;
        var effect = Effects.FirstOrDefault(e => e.RewardTitle.Equals(reward.Trim(), StringComparison.OrdinalIgnoreCase));
        if (!allowed || effect is null)
            return false;
        effect.Redeem(platform, viewer);
        Refresh();
        return true;
    }

    public void WriteTo(AppState state)
    {
        state.FunnyUwu = Uwu.IsOn;
        state.FunnyRewardTitle = Uwu.RewardTitle;
        state.FunnyPirate = Pirate.IsOn;
        state.FunnyPirateReward = Pirate.RewardTitle;
        state.FunnyDrunk = Drunk.IsOn;
        state.FunnyDrunkReward = Drunk.RewardTitle;
        state.FunnyTwitchRedeem = TwitchRedeem;
        state.FunnyKickRedeem = KickRedeem;
        state.FunnyRewardMinutes = RewardMinutes;
    }

    private void Refresh()
    {
        if (Effects.Any(e => e.IsRedeemed))
            _clock.Start();
        else
            _clock.Stop();
        foreach (var effect in Effects)
            effect.Refresh();
        OnPropertyChanged(nameof(AnyActive));
        OnPropertyChanged(nameof(Summary));
    }

    public static string Clock(TimeSpan time) => $"{(int)time.TotalMinutes}:{time.Seconds:00}";
}
