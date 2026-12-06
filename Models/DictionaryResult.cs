using System.Text.Json.Serialization;

namespace LingoDock.Models;

public sealed class DictionaryResult
{
    public string Word { get; set; } = string.Empty;
    public string? Pinyin { get; set; }
    public string? UkPhonetic { get; set; }
    public string? UsPhonetic { get; set; }
    public string? UkAudioUrl { get; set; }
    public string? UsAudioUrl { get; set; }
    public List<string> ExamTypes { get; set; } = [];
    public List<MeaningGroup> Meanings { get; set; } = [];
    public List<ExampleSentence> Examples { get; set; } = [];
    public List<PhraseEntry> Phrases { get; set; } = [];
    public List<WordFormEntry> Forms { get; set; } = [];
    public List<SynonymGroup> Synonyms { get; set; } = [];
    public string Source { get; set; } = "有道词典";
    public bool FromCache { get; set; }
    public bool IsChineseToEnglish { get; set; }
    public DateTime LookedUpAt { get; set; } = DateTime.Now;

    [JsonIgnore]
    public bool HasPinyin => !string.IsNullOrWhiteSpace(Pinyin);

    [JsonIgnore]
    public bool HasPhonetics => !string.IsNullOrWhiteSpace(UkPhonetic) || !string.IsNullOrWhiteSpace(UsPhonetic);

    [JsonIgnore]
    public bool HasExamTypes => ExamTypes.Count > 0;

    [JsonIgnore]
    public bool HasMeanings => Meanings.Count > 0;

    [JsonIgnore]
    public bool HasExamples => Examples.Count > 0;

    [JsonIgnore]
    public bool HasPhrases => Phrases.Count > 0;

    [JsonIgnore]
    public bool HasForms => Forms.Count > 0;

    [JsonIgnore]
    public bool HasSynonyms => Synonyms.Count > 0;

    [JsonIgnore]
    public string DirectionLabel => IsChineseToEnglish ? "中 → 英" : "英 → 中";

    [JsonIgnore]
    public string MeaningsTitle => IsChineseToEnglish ? "英文表达" : "中文释义";

    [JsonIgnore]
    public string Summary
    {
        get
        {
            var first = Meanings.FirstOrDefault()?.Definitions.FirstOrDefault();
            if (string.IsNullOrWhiteSpace(first))
            {
                return Source;
            }

            return first.Length > 56 ? first[..56] + "…" : first;
        }
    }
}

public sealed class MeaningGroup
{
    public string PartOfSpeech { get; set; } = "释义";
    public List<string> Definitions { get; set; } = [];
}

public sealed class ExampleSentence
{
    public string Sentence { get; set; } = string.Empty;
    public string Translation { get; set; } = string.Empty;
}

public sealed class PhraseEntry
{
    public string Phrase { get; set; } = string.Empty;
    public string Translation { get; set; } = string.Empty;
}

public sealed class WordFormEntry
{
    public string Name { get; set; } = string.Empty;
    public string Value { get; set; } = string.Empty;

    [JsonIgnore]
    public string Display => $"{Name} · {Value}";
}

public sealed class SynonymGroup
{
    public string PartOfSpeech { get; set; } = string.Empty;
    public List<string> Words { get; set; } = [];
}
