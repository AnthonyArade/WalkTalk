using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Input;
using WhisperStt.Core;
using WhisperStt.Desktop.Mvvm;
using WhisperStt.Desktop.Services;

namespace WhisperStt.Desktop.ViewModels;

// Word replacements: the user looks up a word the model knows (or types any word or phrase) and gives
// the text to write in its place, such as an abbreviation or slang. Applied to every dictated sentence.
// Under the user's words come the ones "Censor slurs" writes as asterisks, by the categories
// that are on in its settings.
public sealed class ReplacementsViewModel : ObservableObject
{
    private const int MaxSuggestions = 14;

    private readonly Func<string> _getModel, _getLanguage;
    private readonly Action _changed;
    private ModelVocabulary _vocabulary = ModelVocabulary.Empty;
    private string? _vocabularyFrom;
    private bool _isOpen, _isLoading, _noModel;
    private string _query = "", _custom = "", _note = "";
    private bool _censorSlurs, _censorSettingsOpen;
    private readonly HashSet<string> _exceptions;
    private WordCensor _censor = new([]);

    public ReplacementsViewModel(AppState state, Func<string> getModel, Func<string> getLanguage, Action changed)
    {
        _getModel = getModel;
        _getLanguage = getLanguage;
        _changed = changed;
        foreach (var replacement in state.Replacements)
            Items.Add(replacement);
        _censorSlurs = state.CensorSlurs;
        _exceptions = [.. state.CensorExceptions];
        Categories = new (string Category, string Title)[]
        {
            ("ethnicity", "Ethnicity"), ("gender", "Gender and sexuality"), ("disability", "Disability"), ("women", "Women"),
            ("swearing", "Swearing"), ("sexual", "Sexual words"), ("threats", "Self-harm and threats")
        }.Select(c => new CensorSection(c.Category, c.Title, state.CensorCategories.Contains(c.Category), CategorySwitched)).ToList();
        UpdateCensored();

        OpenCommand = new RelayCommand(Open);
        CloseCommand = new RelayCommand(() => IsOpen = false);
        AddCommand = new RelayCommand(Add, () => WordReplacements.KeyOf(Query).Length > 0 && Custom.Trim().Length > 0);
        RemoveCommand = new RelayCommand<Replacement>(replacement =>
        {
            Items.Remove(replacement);
            CensorChanged();
        });
        AllowCommand = new RelayCommand<CensoredWord>(word =>
        {
            _exceptions.Add(word.From);
            CensorChanged();
        });
        CensorSettingsCommand = new RelayCommand(() => CensorSettingsOpen = !CensorSettingsOpen);
        PickCommand = new RelayCommand<string>(word =>
        {
            Query = word;
            Picked?.Invoke();
        });
    }

    // Raised when a suggested word was chosen, so the window can move the cursor to the replacement box.
    public event Action? Picked;

    public ObservableCollection<Replacement> Items { get; } = [];
    // What the list shows: the user's words, then each censored group: its section as a heading, and its words.
    public ObservableCollection<object> Rows { get; } = [];
    public ObservableCollection<string> Suggestions { get; } = [];

    public ICommand OpenCommand { get; }
    public ICommand CloseCommand { get; }
    public ICommand AddCommand { get; }
    public ICommand RemoveCommand { get; }
    public ICommand PickCommand { get; }
    public ICommand AllowCommand { get; }
    public ICommand CensorSettingsCommand { get; }

    // What "Censor slurs" covers, each with a switch in its settings.
    public IReadOnlyList<CensorSection> Categories { get; }

    // On: the words of the categories that are on join the list, under the user's own. Off: they leave it. Switching
    // it on again (or a category) brings back the ones taken off one by one.
    public bool CensorSlurs
    {
        get => _censorSlurs;
        set
        {
            if (!SetProperty(ref _censorSlurs, value))
                return;
            _exceptions.Clear();
            CensorChanged();
        }
    }

    public bool CensorSettingsOpen
    {
        get => _censorSettingsOpen;
        set => SetProperty(ref _censorSettingsOpen, value);
    }

    public bool IsOpen
    {
        get => _isOpen;
        set => SetProperty(ref _isOpen, value);
    }

    // The word or phrase to listen for. Typing searches the model's word list.
    public string Query
    {
        get => _query;
        set
        {
            if (SetProperty(ref _query, value))
                UpdateSuggestions();
        }
    }

    // What to write instead.
    public string Custom
    {
        get => _custom;
        set => SetProperty(ref _custom, value);
    }

    // One line under the search box: what the list is, or why a word isn't in it.
    public string Note
    {
        get => _note;
        private set => SetProperty(ref _note, value);
    }

    public string Summary => (Items.Count, CensorSlurs && Categories.Any(c => c.IsOn)) switch
    {
        (0, false) => "",
        (0, true) => " (censor on)",
        (var n, false) => $" ({n})",
        (var n, true) => $" ({n}, censor on)"
    };

    // A sentence with the user's replacements, then the censored words left in it hidden.
    public string Apply(string text) => _censor.Apply(WordReplacements.Apply(text, Items));

    // Some slurs belong to one language, and some are ordinary words in another ("en retard" in French).
    public void LanguageChanged() => UpdateCensored();

    public void WriteTo(AppState state)
    {
        state.Replacements = Items.ToList();
        state.CensorSlurs = CensorSlurs;
        state.CensorCategories = Categories.Where(c => c.IsOn).Select(c => c.Category).ToList();
        state.CensorExceptions = _exceptions.ToList();
    }

    private void UpdateCensored()
    {
        // A censored word the user has a replacement for is theirs, and one in two categories is listed once.
        var taken = Items.Select(r => WordCensor.KeyOf(r.From)).ToHashSet();
        foreach (var section in Categories)
            section.Words = !CensorSlurs || !section.IsOn ? [] : WordCensor.WordsFor(section.Category, _getLanguage())
                .Where(word => !_exceptions.Contains(word) && taken.Add(WordCensor.KeyOf(word)))
                .Select(word => new CensoredWord(word, section))
                .ToList();
        _censor = new WordCensor(Categories.SelectMany(c => c.Words).Select(w => w.From));
        UpdateRows();
    }

    // Changes only the rows that differ, so the list stays where it was scrolled to.
    private void UpdateRows()
    {
        List<object> wanted = [.. Items];
        foreach (var section in Categories.Where(c => c.Words.Count > 0))
            wanted.AddRange([section, .. section.Words]);
        var kept = wanted.ToHashSet();
        for (var i = 0; i < wanted.Count; i++)
        {
            while (i < Rows.Count && !kept.Contains(Rows[i]))
                Rows.RemoveAt(i);
            if (i == Rows.Count || !Rows[i].Equals(wanted[i]))
                Rows.Insert(i, wanted[i]);
        }
        while (Rows.Count > wanted.Count)
            Rows.RemoveAt(Rows.Count - 1);
    }

    private void Open()
    {
        CensorSettingsOpen = false;
        foreach (var section in Categories)
            section.IsShown = false;
        IsOpen = true;
        _ = LoadVocabularyAsync();
    }

    // The word list comes from the selected model's file; any downloaded model will do, since they
    // share the same vocabulary.
    private async Task LoadVocabularyAsync()
    {
        var path = ModelCatalog.PathIfDownloaded(_getModel())
                   ?? ModelCatalog.Names.Select(ModelCatalog.PathIfDownloaded).FirstOrDefault(p => p is not null);
        _noModel = path is null;
        if (path is null || path == _vocabularyFrom)
        {
            UpdateSuggestions();
            return;
        }

        _isLoading = true;
        UpdateSuggestions();
        try
        {
            _vocabulary = await Task.Run(() => ModelVocabulary.Load(path));
            _vocabularyFrom = path;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            _noModel = true; // unreadable: typing a word by hand still works
        }
        _isLoading = false;
        UpdateSuggestions();
    }

    private void UpdateSuggestions()
    {
        var found = _vocabulary.Search(Query, MaxSuggestions);
        Suggestions.Clear();
        foreach (var word in found)
            Suggestions.Add(word);

        var typed = Query.Trim();
        Note =
            _isLoading ? "Reading the model's word list…" :
            _noModel ? "No model is downloaded yet, so there is no word list to search. You can still type any word or phrase." :
            typed.Length == 0 ? $"{_vocabulary.Count:N0} words in the model's list. Any other word, or a phrase like “by the way”, works too: just type it." :
            typed.Contains(' ') ? "A phrase: it is replaced when these words are heard together." :
            found.Count == 0 ? "Not in the list as a single word. The model can still write it, so you can add it." :
            "";
    }

    private void Add()
    {
        var replacement = new Replacement(Query.Trim(), Custom.Trim());
        // One replacement per word or phrase: adding it again changes what is written.
        var key = WordReplacements.KeyOf(replacement.From);
        foreach (var old in Items.Where(r => WordReplacements.KeyOf(r.From) == key).ToList())
            Items.Remove(old);
        Items.Insert(0, replacement);
        Query = "";
        Custom = "";
        CensorChanged();
    }

    private void CategorySwitched(CensorSection section)
    {
        _exceptions.ExceptWith(WordCensor.AllWords(section.Category));
        CensorChanged();
    }

    private void CensorChanged()
    {
        UpdateCensored();
        Saved();
    }

    private void Saved()
    {
        OnPropertyChanged(nameof(Summary));
        _changed();
    }
}
