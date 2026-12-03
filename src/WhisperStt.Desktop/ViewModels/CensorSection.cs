using System.Windows.Input;
using WhisperStt.Core;
using WhisperStt.Desktop.Mvvm;

namespace WhisperStt.Desktop.ViewModels;

// One category of "Censor slurs": its switch in the censor's settings, and the heading of its words in the list.
public sealed class CensorSection : ObservableObject
{
    private readonly Action<CensorSection> _switched;
    private bool _isOn, _isShown;
    private IReadOnlyList<CensoredWord> _words = [];

    public CensorSection(string category, string title, bool isOn, Action<CensorSection> switched)
    {
        Category = category;
        Title = title;
        _isOn = isOn;
        _switched = switched;
        ToggleShownCommand = new RelayCommand(() => IsShown = !IsShown);
    }

    // As in CensorList.txt, and in the saved settings.
    public string Category { get; }
    public string Title { get; }
    public ICommand ToggleShownCommand { get; }

    public bool IsOn
    {
        get => _isOn;
        set
        {
            if (SetProperty(ref _isOn, value))
                _switched(this);
        }
    }

    // Whether the list spells the words out; covered each time the dialog opens, so it can be opened on stream.
    public bool IsShown
    {
        get => _isShown;
        set => SetProperty(ref _isShown, value);
    }

    // The words being censored: none while this category or the censor is off.
    public IReadOnlyList<CensoredWord> Words
    {
        get => _words;
        set
        {
            if (SetProperty(ref _words, value))
                OnPropertyChanged(nameof(Heading));
        }
    }

    public string Heading => $"{Title} ({Words.Count})";
}

public sealed record CensoredWord(string From, CensorSection Section)
{
    public string To { get; } = WordCensor.Mask(From);

    // The word with only its first and last letters showing.
    public string Covered { get; } = string.Join(' ', From.Split(' ').Select(w => w.Length < 4 ? w[0] + new string('•', w.Length - 1) : w[0] + new string('•', w.Length - 2) + w[^1]));
}
