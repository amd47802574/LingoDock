using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using LingoDock.Models;

namespace LingoDock.Services;

public sealed partial class DictionaryService
{
    private static readonly HttpClient HttpClient = CreateHttpClient();
    private static readonly Regex TagRegex = new("<[^>]+>", RegexOptions.Compiled);
    private static readonly Regex PartOfSpeechRegex = new(
        @"^(?<pos>[a-zA-Z]{1,6}\.)\s*(?<definition>.+)$",
        RegexOptions.Compiled);

    private readonly StateService _state;

    public DictionaryService(StateService state)
    {
        _state = state;
    }

    public async Task<DictionaryResult> SearchAsync(string word, CancellationToken cancellationToken = default)
    {
        var normalized = NormalizeWord(word);
        var isChinese = ContainsCjk(normalized);
        var emptyMessage = isChinese
            ? "没有找到这个中文词条的英文译法，请换个词试试。"
            : "没有找到这个单词的释义，试试检查拼写或换一个词。";
        try
        {
            var result = await SearchOnlineAsync(normalized, isChinese, cancellationToken).ConfigureAwait(false);
            if (result is null || result.Meanings.Count == 0)
            {
                throw new DictionaryLookupException(emptyMessage);
            }

            _state.PutCache(result);
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (DictionaryLookupException)
        {
            var cached = _state.GetCached(normalized);
            if (cached is not null)
            {
                return MarkAsCached(cached);
            }

            throw;
        }
        catch (Exception ex)
        {
            var cached = _state.GetCached(normalized);
            if (cached is not null)
            {
                return MarkAsCached(cached);
            }

            throw new DictionaryLookupException(
                "网络暂时不可用，未找到本地缓存。请检查网络连接后重试。",
                ex);
        }
    }

    private async Task<DictionaryResult?> SearchOnlineAsync(
        string word,
        bool isChinese,
        CancellationToken cancellationToken)
    {
        if (isChinese)
        {
            return await SearchYoudaoAsync(word, true, cancellationToken).ConfigureAwait(false);
        }

        DictionaryResult? youdaoResult = null;
        Exception? youdaoError = null;

        try
        {
            youdaoResult = await SearchYoudaoAsync(word, false, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            youdaoError = ex;
        }

        if (youdaoResult is not null && youdaoResult.Meanings.Count > 0)
        {
            return youdaoResult;
        }

        var fallback = await SearchDictionaryApiAsync(word, cancellationToken).ConfigureAwait(false);
        if (fallback is not null)
        {
            if (youdaoResult is null)
            {
                return fallback;
            }

            MergeMissingData(youdaoResult, fallback);
            if (youdaoResult.Meanings.Count == 0)
            {
                youdaoResult.Meanings = fallback.Meanings;
            }

            youdaoResult.Source = "有道词典 + dictionaryapi.dev";
            return youdaoResult;
        }

        if (youdaoResult is not null)
        {
            return youdaoResult;
        }

        if (youdaoError is not null)
        {
            throw new DictionaryLookupException(
                "网络暂时不可用，请检查网络连接后重试。",
                youdaoError);
        }

        return null;
    }

    private static DictionaryResult MarkAsCached(DictionaryResult cached)
    {
        cached.FromCache = true;
        cached.LookedUpAt = DateTime.Now;
        if (!cached.Source.StartsWith("本地缓存", StringComparison.Ordinal))
        {
            cached.Source = $"本地缓存 · {cached.Source}";
        }

        return cached;
    }

    public async Task<IReadOnlyList<SuggestionItem>> GetSuggestionsAsync(
        string query,
        CancellationToken cancellationToken = default)
    {
        var trimmed = query.Trim();
        if (trimmed.Length < 2)
        {
            return [];
        }

        var language = ContainsCjk(trimmed) ? "zh" : "en";
        var url = "https://dict.youdao.com/suggest?num=7&ver=3.0&doctype=json&cache=false"
                  + $"&le={language}&q={Uri.EscapeDataString(trimmed)}";

        try
        {
            using var response = await HttpClient.GetAsync(url, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            using var document = JsonDocument.Parse(json);

            var entries = Path(document.RootElement, "data", "entries");
            var suggestions = new List<SuggestionItem>();
            foreach (var entry in Items(entries))
            {
                var word = CleanText(Text(Get(entry, "entry")));
                var explanation = CleanText(Text(Get(entry, "explain")));
                if (string.IsNullOrWhiteSpace(word))
                {
                    continue;
                }

                suggestions.Add(new SuggestionItem
                {
                    Word = word,
                    Explanation = explanation.Length > 110 ? explanation[..110] + "…" : explanation
                });

                if (suggestions.Count >= 6)
                {
                    break;
                }
            }

            return suggestions;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return [];
        }
        catch
        {
            return [];
        }
    }

    public static string NormalizeWord(string word)
    {
        var normalized = WhitespaceRegex().Replace(word.Trim(), " ");
        return normalized.ToLowerInvariant();
    }

    public static bool IsValidEnglishQuery(string query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return false;
        }

        var trimmed = query.Trim();
        return trimmed.Length <= 64 && EnglishQueryRegex().IsMatch(trimmed);
    }

    public static bool IsValidChineseQuery(string query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return false;
        }

        var trimmed = query.Trim();
        return trimmed.Length <= 64
               && ContainsCjk(trimmed)
               && !trimmed.Any(char.IsControl);
    }

    public static bool IsValidQuery(string query) =>
        ContainsCjk(query) ? IsValidChineseQuery(query) : IsValidEnglishQuery(query);

    public static bool ContainsCjk(string text) =>
        text.Any(character =>
            (character >= '\u3400' && character <= '\u4DBF')
            || (character >= '\u4E00' && character <= '\u9FFF')
            || (character >= '\uF900' && character <= '\uFAFF'));

    private static async Task<DictionaryResult> SearchYoudaoAsync(
        string word,
        bool isChinese,
        CancellationToken cancellationToken)
    {
        var url = "https://dict.youdao.com/jsonapi?q=" + Uri.EscapeDataString(word);
        using var response = await HttpClient.GetAsync(url, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        using var document = JsonDocument.Parse(json);
        return ParseYoudao(document.RootElement, word, isChinese);
    }

    private static DictionaryResult ParseYoudao(JsonElement root, string normalizedWord, bool isChinese)
    {
        if (isChinese)
        {
            return ParseChineseYoudao(root, normalizedWord);
        }

        var result = new DictionaryResult
        {
            Word = normalizedWord,
            Source = "有道词典"
        };

        var simpleWord = Items(Path(root, "simple", "word")).FirstOrDefault();
        var ecWord = Items(Path(root, "ec", "word")).FirstOrDefault();
        var wordNode = ecWord.ValueKind == JsonValueKind.Object ? ecWord : simpleWord;

        if (wordNode.ValueKind == JsonValueKind.Object)
        {
            result.UkPhonetic = CleanText(Text(Get(wordNode, "ukphone")));
            result.UsPhonetic = CleanText(Text(Get(wordNode, "usphone")));
            result.UkAudioUrl = BuildYoudaoVoiceUrl(Text(Get(wordNode, "ukspeech")));
            result.UsAudioUrl = BuildYoudaoVoiceUrl(Text(Get(wordNode, "usspeech")));

            var displayWord = CleanText(ReadLocalized(Path(wordNode, "return-phrase")));
            if (!string.IsNullOrWhiteSpace(displayWord))
            {
                result.Word = displayWord;
            }

            foreach (var exam in Items(Get(Path(root, "ec"), "exam_type")))
            {
                var label = CleanText(Text(exam));
                if (!string.IsNullOrWhiteSpace(label))
                {
                    result.ExamTypes.Add(label);
                }
            }

            ReadMeanings(wordNode, result.Meanings);
            ReadForms(wordNode, result.Forms);
        }

        if (result.Meanings.Count == 0)
        {
            ReadWebTranslation(root, normalizedWord, result.Meanings);
        }

        ReadExamples(root, result.Examples, false);
        ReadPhrases(root, result.Phrases);
        ReadSynonyms(root, result.Synonyms);

        if (string.IsNullOrWhiteSpace(result.UkPhonetic))
        {
            result.UkPhonetic = CleanText(Text(Get(simpleWord, "ukphone")));
        }

        if (string.IsNullOrWhiteSpace(result.UsPhonetic))
        {
            result.UsPhonetic = CleanText(Text(Get(simpleWord, "usphone")));
        }

        return result;
    }

    private static DictionaryResult ParseChineseYoudao(JsonElement root, string normalizedWord)
    {
        var result = new DictionaryResult
        {
            Word = normalizedWord,
            Source = "有道词典",
            IsChineseToEnglish = true
        };

        var ceWord = Items(Path(root, "ce", "word")).FirstOrDefault();
        if (ceWord.ValueKind == JsonValueKind.Object)
        {
            result.Pinyin = CleanText(Text(Get(ceWord, "phone")));

            var displayWord = CleanText(ReadLocalized(Path(ceWord, "return-phrase")));
            if (!string.IsNullOrWhiteSpace(displayWord))
            {
                result.Word = displayWord;
            }

            ReadChineseMeanings(ceWord, result.Meanings);
        }

        if (result.Meanings.Count == 0)
        {
            ReadChineseWebTranslations(root, normalizedWord, result.Meanings);
        }

        if (string.IsNullOrWhiteSpace(result.Pinyin))
        {
            result.Pinyin = CleanText(Text(Get(
                Items(Path(root, "simple", "word")).FirstOrDefault(),
                "phone")));
        }

        ReadExamples(root, result.Examples, true);
        return result;
    }

    private static void ReadMeanings(JsonElement wordNode, List<MeaningGroup> meanings)
    {
        var groupLookup = new Dictionary<string, MeaningGroup>(StringComparer.OrdinalIgnoreCase);

        foreach (var translationGroup in Items(Get(wordNode, "trs")))
        {
            foreach (var translation in Items(Get(translationGroup, "tr")))
            {
                var rawLine = CleanText(ReadLocalized(Get(translation, "l")));
                if (string.IsNullOrWhiteSpace(rawLine))
                {
                    continue;
                }

                var match = PartOfSpeechRegex.Match(rawLine);
                var partOfSpeech = match.Success ? match.Groups["pos"].Value : "释义";
                var body = match.Success ? match.Groups["definition"].Value : rawLine;

                if (!groupLookup.TryGetValue(partOfSpeech, out var group))
                {
                    group = new MeaningGroup { PartOfSpeech = partOfSpeech };
                    groupLookup[partOfSpeech] = group;
                    meanings.Add(group);
                }

                foreach (var definition in SplitDefinitions(body))
                {
                    if (!group.Definitions.Contains(definition, StringComparer.Ordinal))
                    {
                        group.Definitions.Add(definition);
                    }

                    if (group.Definitions.Count >= 8)
                    {
                        break;
                    }
                }
            }
        }
    }

    private static void ReadChineseMeanings(JsonElement wordNode, List<MeaningGroup> meanings)
    {
        var groupLookup = new Dictionary<string, MeaningGroup>(StringComparer.OrdinalIgnoreCase);

        foreach (var translationGroup in Items(Get(wordNode, "trs")))
        {
            foreach (var translation in Items(Get(translationGroup, "tr")))
            {
                var localized = Get(translation, "l");
                var expression = CleanText(ReadYoudaoRichText(Get(localized, "i")));
                if (string.IsNullOrWhiteSpace(expression))
                {
                    continue;
                }

                if (!groupLookup.TryGetValue(expression, out var group))
                {
                    group = new MeaningGroup { PartOfSpeech = expression };
                    groupLookup[expression] = group;
                    meanings.Add(group);
                }

                var gloss = CleanText(Text(Get(localized, "#tran")));
                foreach (var definition in SplitDefinitions(gloss))
                {
                    if (!group.Definitions.Contains(definition, StringComparer.Ordinal))
                    {
                        group.Definitions.Add(definition);
                    }

                    if (group.Definitions.Count >= 4)
                    {
                        break;
                    }
                }

                if (meanings.Count >= 6)
                {
                    return;
                }
            }
        }
    }

    private static void ReadChineseWebTranslations(
        JsonElement root,
        string normalizedWord,
        List<MeaningGroup> meanings)
    {
        var translations = Items(Path(root, "web_trans", "web-translation"));
        var best = translations.FirstOrDefault(item =>
            string.Equals(CleanText(Text(Get(item, "key"))), normalizedWord, StringComparison.OrdinalIgnoreCase));

        if (best.ValueKind == JsonValueKind.Undefined)
        {
            best = translations.FirstOrDefault();
        }

        var definitions = new List<string>();
        foreach (var translation in Items(Get(best, "trans")))
        {
            var value = CleanText(Text(Get(translation, "value")));
            if (!string.IsNullOrWhiteSpace(value)
                && !definitions.Contains(value, StringComparer.OrdinalIgnoreCase))
            {
                definitions.Add(value);
            }

            if (definitions.Count >= 8)
            {
                break;
            }
        }

        if (definitions.Count > 0)
        {
            meanings.Add(new MeaningGroup
            {
                PartOfSpeech = "英文表达",
                Definitions = definitions
            });
        }
    }

    private static void ReadForms(JsonElement wordNode, List<WordFormEntry> forms)
    {
        foreach (var wrapper in Items(Get(wordNode, "wfs")))
        {
            var form = Get(wrapper, "wf");
            var name = CleanText(Text(Get(form, "name")));
            var value = CleanText(Text(Get(form, "value")));
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(value))
            {
                continue;
            }

            forms.Add(new WordFormEntry { Name = name, Value = value });
        }
    }

    private static void ReadWebTranslation(JsonElement root, string normalizedWord, List<MeaningGroup> meanings)
    {
        var translations = Items(Path(root, "web_trans", "web-translation"));
        var best = translations.FirstOrDefault(item =>
            string.Equals(CleanText(Text(Get(item, "key"))), normalizedWord, StringComparison.OrdinalIgnoreCase));

        if (best.ValueKind == JsonValueKind.Undefined)
        {
            best = translations.FirstOrDefault();
        }

        var definitions = new List<string>();
        foreach (var translation in Items(Get(best, "trans")))
        {
            var value = CleanText(Text(Get(translation, "value")));
            if (!string.IsNullOrWhiteSpace(value) && !definitions.Contains(value))
            {
                definitions.Add(value);
            }

            if (definitions.Count >= 5)
            {
                break;
            }
        }

        if (definitions.Count > 0)
        {
            meanings.Add(new MeaningGroup
            {
                PartOfSpeech = "网络释义",
                Definitions = definitions
            });
        }
    }

    private static void ReadExamples(JsonElement root, List<ExampleSentence> examples, bool isChinese)
    {
        var pairs = Items(Path(root, "blng_sents_part", "sentence-pair"))
            .Concat(Items(Path(root, "auth_sents_part", "sentence-pair")));

        foreach (var pair in pairs)
        {
            var sentence = CleanText(Text(Get(pair, "sentence")));
            var translation = CleanText(Text(Get(pair, "sentence-translation")));
            var firstLine = isChinese ? translation : sentence;
            var secondLine = isChinese ? sentence : translation;
            if (string.IsNullOrWhiteSpace(firstLine))
            {
                continue;
            }

            if (examples.Any(item => string.Equals(item.Sentence, firstLine, StringComparison.Ordinal)))
            {
                continue;
            }

            examples.Add(new ExampleSentence
            {
                Sentence = firstLine,
                Translation = secondLine
            });

            if (examples.Count >= 3)
            {
                break;
            }
        }
    }

    private static void ReadPhrases(JsonElement root, List<PhraseEntry> phrases)
    {
        foreach (var wrapper in Items(Path(root, "phrs", "phrs")))
        {
            var phraseNode = Get(wrapper, "phr");
            var phrase = CleanText(ReadLocalized(Get(phraseNode, "headword")));
            var translation = string.Empty;

            foreach (var translationWrapper in Items(Get(phraseNode, "trs")))
            {
                var value = CleanText(ReadLocalized(Get(translationWrapper, "tr")));
                if (!string.IsNullOrWhiteSpace(value))
                {
                    translation = value;
                    break;
                }
            }

            if (string.IsNullOrWhiteSpace(phrase) || string.IsNullOrWhiteSpace(translation))
            {
                continue;
            }

            phrases.Add(new PhraseEntry { Phrase = phrase, Translation = translation });
            if (phrases.Count >= 6)
            {
                break;
            }
        }
    }

    private static void ReadSynonyms(JsonElement root, List<SynonymGroup> synonyms)
    {
        foreach (var wrapper in Items(Path(root, "syno", "synos")))
        {
            var syno = Get(wrapper, "syno");
            var partOfSpeech = CleanText(Text(Get(syno, "pos")));
            var words = new List<string>();

            foreach (var wordWrapper in Items(Get(syno, "ws")))
            {
                var word = CleanText(Text(Get(wordWrapper, "w")));
                if (!string.IsNullOrWhiteSpace(word))
                {
                    words.Add(word);
                }

                if (words.Count >= 14)
                {
                    break;
                }
            }

            if (words.Count > 0)
            {
                synonyms.Add(new SynonymGroup
                {
                    PartOfSpeech = partOfSpeech,
                    Words = words
                });
            }

            if (synonyms.Count >= 4)
            {
                break;
            }
        }
    }

    private static async Task<DictionaryResult?> SearchDictionaryApiAsync(
        string word,
        CancellationToken cancellationToken)
    {
        try
        {
            var url = "https://api.dictionaryapi.dev/api/v2/entries/en/" + Uri.EscapeDataString(word);
            using var response = await HttpClient.GetAsync(url, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var entry = document.RootElement.EnumerateArray().FirstOrDefault();
            if (entry.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var result = new DictionaryResult
            {
                Word = CleanText(Text(Get(entry, "word"))),
                Source = "dictionaryapi.dev · 英文释义"
            };

            if (string.IsNullOrWhiteSpace(result.Word))
            {
                result.Word = word;
            }

            foreach (var phonetic in Items(Get(entry, "phonetics")))
            {
                var text = CleanText(Text(Get(phonetic, "text")));
                var audio = CleanText(Text(Get(phonetic, "audio")));
                if (string.IsNullOrWhiteSpace(result.UkPhonetic) && !string.IsNullOrWhiteSpace(text))
                {
                    result.UkPhonetic = text;
                }

                if (string.IsNullOrWhiteSpace(result.UkAudioUrl) && !string.IsNullOrWhiteSpace(audio))
                {
                    result.UkAudioUrl = audio;
                }
            }

            foreach (var meaning in Items(Get(entry, "meanings")))
            {
                var group = new MeaningGroup
                {
                    PartOfSpeech = CleanText(Text(Get(meaning, "partOfSpeech")))
                };
                if (string.IsNullOrWhiteSpace(group.PartOfSpeech))
                {
                    group.PartOfSpeech = "英文释义";
                }

                foreach (var definitionWrapper in Items(Get(meaning, "definitions")).Take(3))
                {
                    var definition = CleanText(Text(Get(definitionWrapper, "definition")));
                    if (string.IsNullOrWhiteSpace(definition))
                    {
                        continue;
                    }

                    group.Definitions.Add(definition);

                    var example = CleanText(Text(Get(definitionWrapper, "example")));
                    if (!string.IsNullOrWhiteSpace(example)
                        && result.Examples.Count < 3
                        && !result.Examples.Any(item => item.Sentence == example))
                    {
                        result.Examples.Add(new ExampleSentence { Sentence = example });
                    }
                }

                if (group.Definitions.Count > 0)
                {
                    result.Meanings.Add(group);
                }
            }

            var synonyms = new List<string>();
            foreach (var meaning in Items(Get(entry, "meanings")))
            {
                foreach (var synonym in Items(Get(meaning, "synonyms")))
                {
                    var value = CleanText(Text(synonym));
                    if (!string.IsNullOrWhiteSpace(value) && !synonyms.Contains(value, StringComparer.OrdinalIgnoreCase))
                    {
                        synonyms.Add(value);
                    }
                }
            }

            if (synonyms.Count > 0)
            {
                result.Synonyms.Add(new SynonymGroup
                {
                    PartOfSpeech = "syn.",
                    Words = synonyms.Take(12).ToList()
                });
            }

            return result.Meanings.Count > 0 ? result : null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private static void MergeMissingData(DictionaryResult target, DictionaryResult fallback)
    {
        target.UkPhonetic ??= fallback.UkPhonetic;
        target.UsPhonetic ??= fallback.UsPhonetic;
        target.UkAudioUrl ??= fallback.UkAudioUrl;
        target.UsAudioUrl ??= fallback.UsAudioUrl;

        if (target.Examples.Count == 0)
        {
            target.Examples = fallback.Examples;
        }

        if (target.Synonyms.Count == 0)
        {
            target.Synonyms = fallback.Synonyms;
        }
    }

    private static string? BuildYoudaoVoiceUrl(string? speech)
    {
        if (string.IsNullOrWhiteSpace(speech))
        {
            return null;
        }

        return "https://dict.youdao.com/dictvoice?audio=" + speech.Trim();
    }

    private static HttpClient CreateHttpClient()
    {
        var handler = new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.Brotli
                                     | DecompressionMethods.Deflate
                                     | DecompressionMethods.GZip
        };

        var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(10)
        };

        client.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 "
            + "(KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        client.DefaultRequestHeaders.AcceptLanguage.ParseAdd("zh-CN,zh;q=0.9,en;q=0.8");
        return client;
    }

    private static JsonElement? Get(JsonElement? element, string propertyName)
    {
        if (element is not { ValueKind: JsonValueKind.Object } objectElement)
        {
            return null;
        }

        if (objectElement.TryGetProperty(propertyName, out var exact))
        {
            return exact;
        }

        foreach (var property in objectElement.EnumerateObject())
        {
            if (string.Equals(property.Name, propertyName, StringComparison.OrdinalIgnoreCase))
            {
                return property.Value;
            }
        }

        return null;
    }

    private static JsonElement? Path(JsonElement? element, params string[] propertyNames)
    {
        var current = element;
        foreach (var name in propertyNames)
        {
            current = Get(current, name);
            if (current is null)
            {
                return null;
            }
        }

        return current;
    }

    private static IEnumerable<JsonElement> Items(JsonElement? element)
    {
        if (element is { ValueKind: JsonValueKind.Array } array)
        {
            foreach (var item in array.EnumerateArray())
            {
                yield return item;
            }
        }
    }

    private static string? Text(JsonElement? element)
    {
        return element?.ValueKind switch
        {
            JsonValueKind.String => element.Value.GetString(),
            JsonValueKind.Number => element.Value.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => null
        };
    }

    private static string? ReadLocalized(JsonElement? element)
    {
        if (element is null)
        {
            return null;
        }

        if (element.Value.ValueKind == JsonValueKind.String)
        {
            return element.Value.GetString();
        }

        if (element.Value.ValueKind == JsonValueKind.Array)
        {
            var values = element.Value.EnumerateArray()
                .Select(item => ReadLocalized(item))
                .Where(item => !string.IsNullOrWhiteSpace(item));
            return string.Join(string.Empty, values);
        }

        if (element.Value.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var inner = Get(element, "i") ?? Get(element, "l");
        return inner is null ? null : ReadLocalized(inner);
    }

    private static string? ReadYoudaoRichText(JsonElement? element)
    {
        if (element is null)
        {
            return null;
        }

        if (element.Value.ValueKind == JsonValueKind.String)
        {
            return element.Value.GetString();
        }

        if (element.Value.ValueKind == JsonValueKind.Array)
        {
            return string.Concat(element.Value.EnumerateArray().Select(item => ReadYoudaoRichText(item)));
        }

        if (element.Value.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var text = Text(Get(element, "#text"));
        if (!string.IsNullOrWhiteSpace(text))
        {
            return text;
        }

        var inner = Get(element, "i") ?? Get(element, "l");
        return inner is null ? null : ReadYoudaoRichText(inner);
    }

    private static string CleanText(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var decoded = WebUtility.HtmlDecode(value);
        var withoutTags = TagRegex.Replace(decoded, string.Empty);
        return WhitespaceRegex().Replace(withoutTags, " ").Trim();
    }

    private static IEnumerable<string> SplitDefinitions(string body)
    {
        foreach (var part in body.Split(['；', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var cleaned = CleanText(part);
            if (!string.IsNullOrWhiteSpace(cleaned))
            {
                yield return cleaned;
            }
        }
    }

    [GeneratedRegex(@"\s+", RegexOptions.Compiled)]
    private static partial Regex WhitespaceRegex();

    [GeneratedRegex(@"^[A-Za-z][A-Za-z\-' ]{0,63}$", RegexOptions.Compiled)]
    private static partial Regex EnglishQueryRegex();
}

public sealed class DictionaryLookupException : Exception
{
    public DictionaryLookupException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}
