using System.Collections.ObjectModel;
using System.Text;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using LingoDock.Models;
using LingoDock.Services;

namespace LingoDock.ViewModels;

public sealed class MainViewModel : ObservableObject, IDisposable
{
    private readonly DictionaryService _dictionaryService;
    private readonly StateService _stateService;
    private readonly PronunciationService _pronunciationService;
    private readonly DispatcherTimer _suggestionTimer;

    private CancellationTokenSource? _suggestionCancellation;
    private CancellationTokenSource? _searchCancellation;
    private bool _suppressSuggestions;
    private string _query = string.Empty;
    private DictionaryResult? _result;
    private bool _isLoading;
    private string? _errorMessage;
    private bool _isSuggestionPanelOpen;
    private string _statusText = "就绪 · 输入英文或中文开始双向查询";

    public MainViewModel(StateService stateService)
    {
        _stateService = stateService;
        _dictionaryService = new DictionaryService(stateService);
        _pronunciationService = new PronunciationService();

        _pronunciationService.PlaybackFailed += (_, message) =>
            StatusText = string.IsNullOrWhiteSpace(message)
                ? "发音播放失败，请稍后再试"
                : message;

        History = new ObservableCollection<HistoryEntry>(stateService.State.History);
        SuggestedWords = ["serendipity", "ephemeral", "resilience", "eloquent", "lucid", "wanderlust"];

        _suggestionTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(260) };
        _suggestionTimer.Tick += async (_, _) =>
        {
            _suggestionTimer.Stop();
            await LoadSuggestionsAsync();
        };

        SearchCommand = new AsyncRelayCommand(SearchAsync, () => !IsLoading && !string.IsNullOrWhiteSpace(Query));
        RetryCommand = new AsyncRelayCommand(SearchAsync, () => !IsLoading);
        ClearQueryCommand = new RelayCommand(ClearQuery);
        SelectSuggestionCommand = new RelayCommand<SuggestionItem>(SelectSuggestion);
        SearchSuggestedWordCommand = new RelayCommand<string>(SearchSuggestedWord);
        UseHistoryCommand = new RelayCommand<HistoryEntry>(UseHistory);
        ClearHistoryCommand = new RelayCommand(ClearHistory);
        PronounceCommand = new RelayCommand<string>(Pronounce);
        CopyResultCommand = new RelayCommand(CopyResult, () => Result is not null);
    }

    public ObservableCollection<HistoryEntry> History { get; }
    public ObservableCollection<SuggestionItem> Suggestions { get; } = [];
    public IReadOnlyList<string> SuggestedWords { get; }

    public ICommand SearchCommand { get; }
    public ICommand RetryCommand { get; }
    public ICommand ClearQueryCommand { get; }
    public ICommand SelectSuggestionCommand { get; }
    public ICommand SearchSuggestedWordCommand { get; }
    public ICommand UseHistoryCommand { get; }
    public ICommand ClearHistoryCommand { get; }
    public ICommand PronounceCommand { get; }
    public ICommand CopyResultCommand { get; }

    public string Query
    {
        get => _query;
        set
        {
            var suppressThisChange = _suppressSuggestions;
            _suppressSuggestions = false;
            if (!SetProperty(ref _query, value))
            {
                return;
            }

            OnPropertyChanged(nameof(IsQueryEmpty));
            (SearchCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();

            if (suppressThisChange)
            {
                return;
            }

            QueueSuggestions();
        }
    }

    public DictionaryResult? Result
    {
        get => _result;
        private set
        {
            if (!SetProperty(ref _result, value))
            {
                return;
            }

            OnPropertyChanged(nameof(HasResult));
            OnPropertyChanged(nameof(IsEmpty));
            (CopyResultCommand as RelayCommand)?.RaiseCanExecuteChanged();
        }
    }

    public bool IsLoading
    {
        get => _isLoading;
        private set
        {
            if (!SetProperty(ref _isLoading, value))
            {
                return;
            }

            OnPropertyChanged(nameof(IsEmpty));
            (SearchCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
            (RetryCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        }
    }

    public string? ErrorMessage
    {
        get => _errorMessage;
        private set
        {
            if (!SetProperty(ref _errorMessage, value))
            {
                return;
            }

            OnPropertyChanged(nameof(HasError));
            OnPropertyChanged(nameof(IsEmpty));
        }
    }

    public bool HasResult => Result is not null;
    public bool HasError => !string.IsNullOrWhiteSpace(ErrorMessage);
    public bool IsEmpty => !IsLoading && Result is null && !HasError;
    public bool IsQueryEmpty => string.IsNullOrEmpty(Query);
    public bool HasHistory => History.Count > 0;

    public bool IsSuggestionPanelOpen
    {
        get => _isSuggestionPanelOpen;
        private set
        {
            if (!SetProperty(ref _isSuggestionPanelOpen, value))
            {
                return;
            }

            OnPropertyChanged(nameof(HasSuggestions));
        }
    }

    public bool HasSuggestions => IsSuggestionPanelOpen && Suggestions.Count > 0;

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public async Task SearchAsync()
    {
        if (IsLoading)
        {
            return;
        }

        var rawQuery = Query.Trim();
        if (!DictionaryService.IsValidQuery(rawQuery))
        {
            Result = null;
            ErrorMessage = "请输入 1–64 个英文字母，或 1–64 个字符的中文词条。";
            StatusText = "输入格式不符合要求";
            IsSuggestionPanelOpen = false;
            return;
        }

        var isChinese = DictionaryService.ContainsCjk(rawQuery);
        _searchCancellation?.Cancel();
        _searchCancellation?.Dispose();
        _searchCancellation = new CancellationTokenSource();
        var cancellationToken = _searchCancellation.Token;

        _suggestionTimer.Stop();
        _suggestionCancellation?.Cancel();
        _suggestionCancellation?.Dispose();
        _suggestionCancellation = null;
        IsSuggestionPanelOpen = false;
        Suggestions.Clear();
        OnPropertyChanged(nameof(HasSuggestions));
        ErrorMessage = null;
        Result = null;
        IsLoading = true;
        StatusText = isChinese ? "正在查询中文译法…" : "正在查询…";

        try
        {
            var result = await _dictionaryService.SearchAsync(rawQuery, cancellationToken);
            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            Result = result;
            _stateService.AddHistory(result);
            SyncHistory();

            StatusText = result.FromCache
                ? $"{result.Source} · 离线可用"
                : $"{result.Source} · 已缓存到本机";
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (DictionaryLookupException ex)
        {
            ErrorMessage = ex.Message;
            StatusText = "查询失败";
        }
        catch (Exception)
        {
            ErrorMessage = "查询时发生了一个意外错误，请稍后重试。";
            StatusText = "查询失败";
        }
        finally
        {
            if (!cancellationToken.IsCancellationRequested)
            {
                IsLoading = false;
            }
        }
    }

    public void CloseSuggestions()
    {
        Suggestions.Clear();
        IsSuggestionPanelOpen = false;
        OnPropertyChanged(nameof(HasSuggestions));
    }

    public void PrepareForIdle()
    {
        _suggestionTimer.Stop();
        _suggestionCancellation?.Cancel();
        _suggestionCancellation?.Dispose();
        _suggestionCancellation = null;
        CloseSuggestions();
        _pronunciationService.ReleaseIdleResources();
    }

    public void Dispose()
    {
        _suggestionTimer.Stop();
        _suggestionCancellation?.Cancel();
        _suggestionCancellation?.Dispose();
        _searchCancellation?.Cancel();
        _searchCancellation?.Dispose();
        _pronunciationService.Dispose();
    }

    private void QueueSuggestions()
    {
        _suggestionTimer.Stop();
        _suggestionCancellation?.Cancel();
        _suggestionCancellation?.Dispose();
        _suggestionCancellation = new CancellationTokenSource();

        if (Query.Trim().Length < 2)
        {
            Suggestions.Clear();
            IsSuggestionPanelOpen = false;
            OnPropertyChanged(nameof(HasSuggestions));
            return;
        }

        _suggestionTimer.Start();
    }

    private async Task LoadSuggestionsAsync()
    {
        var queryAtRequest = Query.Trim();
        if (queryAtRequest.Length < 2)
        {
            return;
        }

        var cancellationToken = _suggestionCancellation?.Token ?? CancellationToken.None;
        var suggestions = await _dictionaryService.GetSuggestionsAsync(queryAtRequest, cancellationToken);
        if (cancellationToken.IsCancellationRequested || !string.Equals(queryAtRequest, Query.Trim(), StringComparison.Ordinal))
        {
            return;
        }

        Suggestions.Clear();
        foreach (var suggestion in suggestions)
        {
            Suggestions.Add(suggestion);
        }

        IsSuggestionPanelOpen = Suggestions.Count > 0;
        OnPropertyChanged(nameof(HasSuggestions));
    }

    private async void SelectSuggestion(SuggestionItem? suggestion)
    {
        if (suggestion is null)
        {
            return;
        }

        _suppressSuggestions = true;
        Query = suggestion.Word;
        IsSuggestionPanelOpen = false;
        Suggestions.Clear();
        OnPropertyChanged(nameof(HasSuggestions));
        await SearchAsync();
    }

    private async void SearchSuggestedWord(string? word)
    {
        if (string.IsNullOrWhiteSpace(word))
        {
            return;
        }

        _suppressSuggestions = true;
        Query = word;
        await SearchAsync();
    }

    private async void UseHistory(HistoryEntry? historyEntry)
    {
        if (historyEntry is null)
        {
            return;
        }

        _suppressSuggestions = true;
        Query = historyEntry.Word;
        await SearchAsync();
    }

    private void ClearQuery()
    {
        _suppressSuggestions = true;
        Query = string.Empty;
        Result = null;
        ErrorMessage = null;
        Suggestions.Clear();
        IsSuggestionPanelOpen = false;
        OnPropertyChanged(nameof(HasSuggestions));
        StatusText = "就绪 · 输入英文或中文开始双向查询";
    }

    private void ClearHistory()
    {
        _stateService.State.History.Clear();
        _stateService.SaveSettings();
        SyncHistory();
        StatusText = "历史记录已清空";
    }

    private void Pronounce(string? accent)
    {
        _ = PronounceAsync(accent);
    }

    private async Task PronounceAsync(string? accent)
    {
        if (Result is null)
        {
            return;
        }

        var isUk = string.Equals(accent, "uk", StringComparison.OrdinalIgnoreCase);
        var audioUrl = isUk ? Result.UkAudioUrl : Result.UsAudioUrl;
        if (string.IsNullOrWhiteSpace(audioUrl))
        {
            StatusText = "这个词暂时没有发音音频";
            return;
        }

        StatusText = isUk ? "正在加载英式发音…" : "正在加载美式发音…";
        var playbackStatus = await _pronunciationService.PlayAsync(audioUrl);
        if (playbackStatus == PronunciationPlaybackStatus.Started)
        {
            StatusText = isUk ? "正在播放英式发音…" : "正在播放美式发音…";
        }
        else if (playbackStatus == PronunciationPlaybackStatus.Failed
                 && StatusText.StartsWith("正在加载", StringComparison.Ordinal))
        {
            StatusText = "发音加载失败，请检查网络后重试";
        }
    }

    private void CopyResult()
    {
        if (Result is null)
        {
            return;
        }

        var builder = new StringBuilder();
        builder.AppendLine(Result.Word);
        if (!string.IsNullOrWhiteSpace(Result.Pinyin))
        {
            builder.AppendLine($"拼音 {Result.Pinyin}");
        }

        if (!string.IsNullOrWhiteSpace(Result.UkPhonetic))
        {
            builder.AppendLine($"英 {Result.UkPhonetic}");
        }

        if (!string.IsNullOrWhiteSpace(Result.UsPhonetic))
        {
            builder.AppendLine($"美 {Result.UsPhonetic}");
        }

        foreach (var meaning in Result.Meanings)
        {
            builder.AppendLine($"{meaning.PartOfSpeech} {string.Join("；", meaning.Definitions)}");
        }

        try
        {
            Clipboard.SetText(builder.ToString().Trim());
            StatusText = "释义已复制到剪贴板";
        }
        catch
        {
            StatusText = "复制失败，请稍后重试";
        }
    }

    private void SyncHistory()
    {
        History.Clear();
        foreach (var item in _stateService.State.History)
        {
            History.Add(item);
        }

        OnPropertyChanged(nameof(HasHistory));
    }
}
