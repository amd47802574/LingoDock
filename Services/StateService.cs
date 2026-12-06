using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using LingoDock.Models;

namespace LingoDock.Services;

public sealed class StateService
{
    private const int MaxHistoryEntries = 24;
    private const int MaxCachedResults = 80;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNameCaseInsensitive = true
    };

    private readonly object _saveLock = new();

    public AppState State { get; private set; } = new();
    public string DataDirectory { get; }
    public string StateFilePath => Path.Combine(DataDirectory, "state.json");

    private StateService(string dataDirectory)
    {
        DataDirectory = dataDirectory;
    }

    public static StateService Load()
    {
        var dataDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "LingoDock");

        var service = new StateService(dataDirectory);
        Directory.CreateDirectory(dataDirectory);

        if (!File.Exists(service.StateFilePath))
        {
            return service;
        }

        try
        {
            var json = File.ReadAllText(service.StateFilePath);
            var loaded = JsonSerializer.Deserialize<AppState>(json, JsonOptions);
            if (loaded is not null)
            {
                loaded.Settings ??= new AppSettings();
                loaded.History ??= [];
                loaded.Cache = loaded.Cache is null
                    ? new Dictionary<string, DictionaryResult>(StringComparer.OrdinalIgnoreCase)
                    : new Dictionary<string, DictionaryResult>(loaded.Cache, StringComparer.OrdinalIgnoreCase);
                service.State = loaded;
            }
        }
        catch
        {
            try
            {
                var backupName = $"state.corrupt-{DateTime.Now:yyyyMMdd-HHmmss}.json";
                File.Move(service.StateFilePath, Path.Combine(dataDirectory, backupName), overwrite: true);
            }
            catch
            {
                // A broken settings file must never block application startup.
            }
        }

        return service;
    }

    public void Save()
    {
        lock (_saveLock)
        {
            try
            {
                Directory.CreateDirectory(DataDirectory);
                var temporaryPath = StateFilePath + ".tmp";
                var json = JsonSerializer.Serialize(State, JsonOptions);
                File.WriteAllText(temporaryPath, json);
                File.Move(temporaryPath, StateFilePath, overwrite: true);
            }
            catch
            {
                // Searches should keep working even if the disk is read-only or full.
            }
        }
    }

    public void AddHistory(DictionaryResult result)
    {
        State.History.RemoveAll(item =>
            string.Equals(item.Word, result.Word, StringComparison.OrdinalIgnoreCase));

        State.History.Insert(0, new HistoryEntry
        {
            Word = result.Word,
            Summary = result.Summary,
            LookedUpAt = DateTime.Now
        });

        if (State.History.Count > MaxHistoryEntries)
        {
            State.History.RemoveRange(MaxHistoryEntries, State.History.Count - MaxHistoryEntries);
        }

        Save();
    }

    public DictionaryResult? GetCached(string word)
    {
        return State.Cache.TryGetValue(word, out var result) ? result : null;
    }

    public void PutCache(DictionaryResult result)
    {
        result.FromCache = false;
        result.LookedUpAt = DateTime.Now;
        State.Cache[result.Word.Trim().ToLowerInvariant()] = result;

        if (State.Cache.Count > MaxCachedResults)
        {
            var oldestKeys = State.Cache
                .OrderBy(pair => pair.Value.LookedUpAt)
                .Take(State.Cache.Count - MaxCachedResults)
                .Select(pair => pair.Key)
                .ToArray();

            foreach (var key in oldestKeys)
            {
                State.Cache.Remove(key);
            }
        }

        Save();
    }

    public void SaveSettings()
    {
        Save();
    }
}
