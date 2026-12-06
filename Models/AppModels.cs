using System.Text.Json.Serialization;

namespace LingoDock.Models;

public sealed class SuggestionItem
{
    public string Word { get; set; } = string.Empty;
    public string Explanation { get; set; } = string.Empty;
}

public sealed class HistoryEntry
{
    public string Word { get; set; } = string.Empty;
    public string Summary { get; set; } = string.Empty;
    public DateTime LookedUpAt { get; set; } = DateTime.Now;

    [JsonIgnore]
    public string ToolTipText => $"{Word}\n{Summary}\n{LookedUpAt:MM-dd HH:mm}";
}

public sealed class AppSettings
{
    public bool AutoHide { get; set; } = true;
    public bool PinnedOpen { get; set; }
    public string DockSide { get; set; } = "Right";
    public bool StartWithWindows { get; set; }
    public bool HasLaunchedBefore { get; set; }
    public bool LowMemoryMode { get; set; } = true;
}

public sealed class AppState
{
    public AppSettings Settings { get; set; } = new();
    public List<HistoryEntry> History { get; set; } = [];
    public Dictionary<string, DictionaryResult> Cache { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}
