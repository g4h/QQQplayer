using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace QQPlayer.Core.Services;

/// <summary>Comprehensive dictionary service with built-in vocabulary, lemmatization and online fallback.</summary>
public sealed class DictionaryService : IDictionaryService
{
    private readonly ILogger? _logger;
    private readonly HttpClient _http;
    private readonly ConcurrentDictionary<string, WordDefinition> _cache = new(StringComparer.OrdinalIgnoreCase);

    public DictionaryService(ILogger? logger = null, HttpClient? httpClient = null)
    {
        _logger = logger;
        _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
        InitializeBuiltinVocabulary();
    }

    public async Task<WordDefinition?> LookupAsync(string rawWord, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(rawWord)) return null;

        var cleaned = CleanWord(rawWord);
        if (string.IsNullOrEmpty(cleaned)) return null;

        // 1. Direct cache / builtin lookup
        if (_cache.TryGetValue(cleaned, out var cached))
            return cached;

        // 2. Lemmatization (irregular forms + suffix stripping)
        var candidates = GetLemmaCandidates(cleaned);
        foreach (var candidate in candidates)
        {
            if (_cache.TryGetValue(candidate, out var baseDef))
            {
                var resolved = new WordDefinition(
                    Word: cleaned,
                    BaseWord: candidate.Equals(cleaned, StringComparison.OrdinalIgnoreCase) ? null : candidate,
                    Phonetic: baseDef.Phonetic,
                    Translation: baseDef.Translation,
                    Pos: baseDef.Pos,
                    Detail: baseDef.Detail,
                    AudioUrl: $"https://dict.youdao.com/dictvoice?audio={Uri.EscapeDataString(candidate)}&type=2"
                );
                _cache[cleaned] = resolved;
                return resolved;
            }
        }

        // 3. Online dictionary lookup fallback
        try
        {
            var onlineDef = await LookupOnlineAsync(cleaned, ct).ConfigureAwait(false);
            if (onlineDef is not null)
            {
                _cache[cleaned] = onlineDef;
                return onlineDef;
            }
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "Online dictionary lookup failed for {Word}", cleaned);
        }

        return null;
    }

    private static string CleanWord(string text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        var trimmed = text.Trim();
        // Remove trailing and leading non-letter/apostrophe characters
        trimmed = Regex.Replace(trimmed, @"^[^a-zA-Z']+|[^a-zA-Z']+$", "");
        return trimmed.ToLowerInvariant();
    }

    private static readonly Dictionary<string, string> IrregularForms = new(StringComparer.OrdinalIgnoreCase)
    {
        ["i'm"] = "i", ["you're"] = "you", ["he's"] = "he", ["she's"] = "she", ["it's"] = "it",
        ["we're"] = "we", ["they're"] = "they", ["that's"] = "that", ["what's"] = "what",
        ["there's"] = "there", ["here's"] = "here", ["who's"] = "who", ["let's"] = "let",
        ["don't"] = "do", ["doesn't"] = "do", ["didn't"] = "do",
        ["can't"] = "can", ["cannot"] = "can", ["won't"] = "will", ["shan't"] = "shall",
        ["isn't"] = "be", ["aren't"] = "be", ["wasn't"] = "be", ["weren't"] = "be",
        ["haven't"] = "have", ["hasn't"] = "have", ["hadn't"] = "have",
        ["wouldn't"] = "would", ["couldn't"] = "could", ["shouldn't"] = "should",
        ["went"] = "go", ["gone"] = "go", ["goes"] = "go", ["going"] = "go",
        ["was"] = "be", ["were"] = "be", ["been"] = "be", ["being"] = "be", ["am"] = "be", ["is"] = "be", ["are"] = "be",
        ["had"] = "have", ["has"] = "have", ["having"] = "have",
        ["did"] = "do", ["done"] = "do", ["does"] = "do", ["doing"] = "do",
        ["said"] = "say", ["saying"] = "say", ["says"] = "say",
        ["made"] = "make", ["making"] = "make", ["makes"] = "make",
        ["took"] = "take", ["taken"] = "take", ["taking"] = "take", ["takes"] = "take",
        ["saw"] = "see", ["seen"] = "see", ["seeing"] = "see", ["sees"] = "see",
        ["knew"] = "know", ["known"] = "know", ["knowing"] = "know", ["knows"] = "know",
        ["thought"] = "think", ["thinking"] = "think", ["thinks"] = "think",
        ["came"] = "come", ["coming"] = "come", ["comes"] = "come",
        ["gave"] = "give", ["given"] = "give", ["giving"] = "give", ["gives"] = "give",
        ["found"] = "find", ["finding"] = "find", ["finds"] = "find",
        ["told"] = "tell", ["telling"] = "tell", ["tells"] = "tell",
        ["became"] = "become", ["becoming"] = "become", ["becomes"] = "become",
        ["left"] = "leave", ["leaving"] = "leave", ["leaves"] = "leave",
        ["felt"] = "feel", ["feeling"] = "feel", ["feels"] = "feel",
        ["brought"] = "bring", ["bringing"] = "bring", ["brings"] = "bring",
        ["began"] = "begin", ["begun"] = "begin", ["beginning"] = "begin", ["begins"] = "begin",
        ["kept"] = "keep", ["keeping"] = "keep", ["keeps"] = "keep",
        ["held"] = "hold", ["holding"] = "hold", ["holds"] = "hold",
        ["wrote"] = "write", ["written"] = "write", ["writing"] = "write", ["writes"] = "write",
        ["stood"] = "stand", ["standing"] = "stand", ["stands"] = "stand",
        ["heard"] = "hear", ["hearing"] = "hear", ["hears"] = "hear",
        ["let"] = "let", ["lets"] = "let", ["letting"] = "let",
        ["meant"] = "mean", ["meaning"] = "mean", ["means"] = "mean",
        ["set"] = "set", ["setting"] = "set", ["sets"] = "set",
        ["met"] = "meet", ["meeting"] = "meet", ["meets"] = "meet",
        ["ran"] = "run", ["running"] = "run", ["runs"] = "run",
        ["paid"] = "pay", ["paying"] = "pay", ["pays"] = "pay",
        ["sat"] = "sit", ["sitting"] = "sit", ["sits"] = "sit",
        ["spoke"] = "speak", ["spoken"] = "speak", ["speaking"] = "speak", ["speaks"] = "speak",
        ["lay"] = "lie", ["lain"] = "lie", ["lying"] = "lie", ["lies"] = "lie",
        ["led"] = "lead", ["leading"] = "lead", ["leads"] = "lead",
        ["read"] = "read", ["reading"] = "read", ["reads"] = "read",
        ["grew"] = "grow", ["grown"] = "grow", ["growing"] = "grow", ["grows"] = "grow",
        ["lost"] = "lose", ["losing"] = "lose", ["loses"] = "lose",
        ["fell"] = "fall", ["fallen"] = "fall", ["falling"] = "fall", ["falls"] = "fall",
        ["sent"] = "send", ["sending"] = "send", ["sends"] = "send",
        ["built"] = "build", ["building"] = "build", ["builds"] = "build",
        ["understood"] = "understand", ["understanding"] = "understand", ["understands"] = "understand",
        ["drew"] = "draw", ["drawn"] = "draw", ["drawing"] = "draw", ["draws"] = "draw",
        ["broke"] = "break", ["broken"] = "break", ["breaking"] = "break", ["breaks"] = "break",
        ["spent"] = "spend", ["spending"] = "spend", ["spends"] = "spend",
        ["cut"] = "cut", ["cutting"] = "cut", ["cuts"] = "cut",
        ["rose"] = "rise", ["risen"] = "rise", ["rising"] = "rise", ["rises"] = "rise",
        ["drove"] = "drive", ["driven"] = "drive", ["driving"] = "drive", ["drives"] = "drive",
        ["bought"] = "buy", ["buying"] = "buy", ["buys"] = "buy",
        ["wore"] = "wear", ["worn"] = "wear", ["wearing"] = "wear", ["wears"] = "wear",
        ["chose"] = "choose", ["chosen"] = "choose", ["choosing"] = "choose", ["chooses"] = "choose",
        ["taught"] = "teach", ["teaching"] = "teach", ["teaches"] = "teach",
        ["caught"] = "catch", ["catching"] = "catch", ["catches"] = "catch",
        ["slept"] = "sleep", ["sleeping"] = "sleep", ["sleeps"] = "sleep",
        ["drank"] = "drink", ["drunk"] = "drink", ["drinking"] = "drink", ["drinks"] = "drink",
        ["ate"] = "eat", ["eaten"] = "eat", ["eating"] = "eat", ["eats"] = "eat",
        ["swam"] = "swim", ["swum"] = "swim", ["swimming"] = "swim", ["swims"] = "swim",
        ["flew"] = "fly", ["flown"] = "fly", ["flying"] = "fly", ["flies"] = "fly",
        ["forgot"] = "forget", ["forgotten"] = "forget", ["forgetting"] = "forget", ["forgets"] = "forget",
        ["won"] = "win", ["winning"] = "win", ["wins"] = "win",
        ["hid"] = "hide", ["hidden"] = "hide", ["hiding"] = "hide", ["hides"] = "hide",
        ["sang"] = "sing", ["sung"] = "sing", ["singing"] = "sing", ["sings"] = "sing",
        ["children"] = "child", ["men"] = "man", ["women"] = "woman", ["feet"] = "foot",
        ["teeth"] = "tooth", ["mice"] = "mouse", ["people"] = "person",
        ["better"] = "good", ["best"] = "good", ["worse"] = "bad", ["worst"] = "bad",
        ["more"] = "many", ["most"] = "many", ["less"] = "little", ["least"] = "little",
        ["further"] = "far", ["furthest"] = "far"
    };

    private static List<string> GetLemmaCandidates(string word)
    {
        var list = new List<string>();
        if (IrregularForms.TryGetValue(word, out var irregular))
            list.Add(irregular);

        // Standard suffix rules
        if (word.EndsWith("ies", StringComparison.OrdinalIgnoreCase) && word.Length > 3)
            list.Add(word[..^3] + "y");

        if (word.EndsWith("ied", StringComparison.OrdinalIgnoreCase) && word.Length > 3)
            list.Add(word[..^3] + "y");

        if (word.EndsWith("es", StringComparison.OrdinalIgnoreCase) && word.Length > 3)
        {
            list.Add(word[..^2]);
            list.Add(word[..^1]);
        }

        if (word.EndsWith("ed", StringComparison.OrdinalIgnoreCase) && word.Length > 3)
        {
            list.Add(word[..^2]);
            list.Add(word[..^1]);
            // Double consonant: e.g. stopped -> stop, planned -> plan
            if (word.Length > 4 && word[^3] == word[^4])
                list.Add(word[..^3]);
        }

        if (word.EndsWith("ing", StringComparison.OrdinalIgnoreCase) && word.Length > 4)
        {
            list.Add(word[..^3]);
            list.Add(word[..^3] + "e");
            // Double consonant: e.g. running -> run, swimming -> swim
            if (word.Length > 5 && word[^4] == word[^5])
                list.Add(word[..^4]);
        }

        if (word.EndsWith("s", StringComparison.OrdinalIgnoreCase) && word.Length > 2)
            list.Add(word[..^1]);

        if (word.EndsWith("ly", StringComparison.OrdinalIgnoreCase) && word.Length > 3)
            list.Add(word[..^2]);

        if (word.EndsWith("er", StringComparison.OrdinalIgnoreCase) && word.Length > 3)
        {
            list.Add(word[..^2]);
            list.Add(word[..^1]);
        }

        if (word.EndsWith("est", StringComparison.OrdinalIgnoreCase) && word.Length > 4)
        {
            list.Add(word[..^3]);
            list.Add(word[..^2]);
        }

        return list;
    }

    private async Task<WordDefinition?> LookupOnlineAsync(string word, CancellationToken ct)
    {
        try
        {
            var url = $"https://dict.youdao.com/suggest?q={Uri.EscapeDataString(word)}&num=1&doctype=json";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64)");
            using var res = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode) return null;

            var json = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("data", out var data)) return null;
            if (!data.TryGetProperty("entries", out var entries) || entries.GetArrayLength() == 0) return null;

            var entry = entries[0];
            var entryWord = entry.TryGetProperty("entry", out var eVal) ? eVal.GetString() : word;
            var explain = entry.TryGetProperty("explain", out var expVal) ? expVal.GetString() : null;

            if (string.IsNullOrWhiteSpace(explain)) return null;

            return new WordDefinition(
                Word: word,
                BaseWord: string.Equals(entryWord, word, StringComparison.OrdinalIgnoreCase) ? null : entryWord,
                Phonetic: null,
                Translation: explain,
                Pos: null,
                AudioUrl: $"https://dict.youdao.com/dictvoice?audio={Uri.EscapeDataString(entryWord ?? word)}&type=2"
            );
        }
        catch
        {
            return null;
        }
    }

    private void InitializeBuiltinVocabulary()
    {
        // Contractions & common spoken forms
        AddEntry("i'm", "/aɪm/", "abbr. 我是 (I am 的缩写)");
        AddEntry("you're", "/jʊə/", "abbr. 你是，你们是 (you are 的缩写)");
        AddEntry("he's", "/hiːz/", "abbr. 他是 / 他有 (he is / he has 的缩写)");
        AddEntry("she's", "/ʃiːz/", "abbr. 她是 / 她有 (she is / she has 的缩写)");
        AddEntry("it's", "/ɪts/", "abbr. 它是 (it is / it has 的缩写)");
        AddEntry("we're", "/wɪə/", "abbr. 我们是 (we are 的缩写)");
        AddEntry("they're", "/ðeə/", "abbr. 他们是 (they are 的缩写)");
        AddEntry("that's", "/ðæts/", "abbr. 那是 (that is 的缩写)");
        AddEntry("what's", "/wɒts/", "abbr. 什么是 (what is 的缩写)");
        AddEntry("there's", "/ðeəz/", "abbr. 有，存在 (there is 的缩写)");
        AddEntry("here's", "/hɪəz/", "abbr. 这是，这里有 (here is 的缩写)");
        AddEntry("who's", "/huːz/", "abbr. 谁是 (who is 的缩写)");
        AddEntry("let's", "/lets/", "abbr. 让我们 (let us 的缩写)");
        AddEntry("don't", "/dəʊnt/", "abbr. 不，别 (do not 的缩写)");
        AddEntry("doesn't", "/ˈdʌznt/", "abbr. 不，未 (does not 的缩写)");
        AddEntry("didn't", "/ˈdɪdnt/", "abbr. 没有，未 (did not 的缩写)");
        AddEntry("can't", "/kɑːnt/", "abbr. 不能，无法 (cannot 的缩写)");
        AddEntry("won't", "/wəʊnt/", "abbr. 将不，不会 (will not 的缩写)");
        AddEntry("isn't", "/ˈɪznt/", "abbr. 不是 (is not 的缩写)");
        AddEntry("aren't", "/ɑːnt/", "abbr. 不是 (are not 的缩写)");
        AddEntry("wasn't", "/ˈwɒznt/", "abbr. 不是 (was not 的缩写)");
        AddEntry("weren't", "/wɜːnt/", "abbr. 不是 (were not 的缩写)");
        AddEntry("haven't", "/ˈhævnt/", "abbr. 没有 (have not 的缩写)");
        AddEntry("hasn't", "/ˈhæznt/", "abbr. 没有 (has not 的缩写)");
        AddEntry("hadn't", "/ˈhædnt/", "abbr. 还没有 (had not 的缩写)");
        AddEntry("wouldn't", "/ˈwʊdnt/", "abbr. 不会，将不 (would not 的缩写)");
        AddEntry("couldn't", "/ˈkʊdnt/", "abbr. 不能，无法 (could not 的缩写)");
        AddEntry("shouldn't", "/ˈʃʊdnt/", "abbr. 不应该 (should not 的缩写)");

        // Core high-frequency English words database
        AddEntry("the", "/ðə/", "art. 这，那，这些，那些");
        AddEntry("be", "/biː/", "v. 是，存在，成为；aux. (与分词构成进行时或被动语态)");
        AddEntry("to", "/tuː/", "prep. 向，往，到；至，达；adv. 关上");
        AddEntry("of", "/ɒv/", "prep. 关于；属于…的；由…制成");
        AddEntry("and", "/ænd/", "conj. 和，与；而且；那么；然后");
        AddEntry("a", "/eɪ/", "art. 一，一个；每一");
        AddEntry("in", "/ɪn/", "prep. 在…里；在…期间；adv. 在内，向内；adj. 在家的");
        AddEntry("that", "/ðæt/", "pron. 那，那个；conj. 引导从句；adj. 那个");
        AddEntry("have", "/hæv/", "v. 有，拥有；经历；吃，喝；aux. 已经");
        AddEntry("i", "/aɪ/", "pron. 我");
        AddEntry("it", "/ɪt/", "pron. 它；这；那");
        AddEntry("for", "/fɔː/", "prep. 为了；给；对于；conj. 因为");
        AddEntry("not", "/nɒt/", "adv. 不，没，不是");
        AddEntry("on", "/ɒn/", "prep. 在…上；在…时候；adv. 向前，继续");
        AddEntry("with", "/wɪð/", "prep. 和…一起；用；随着；有");
        AddEntry("he", "/hiː/", "pron. 他");
        AddEntry("as", "/æz/", "prep. 作为；conj. 当…时；如同；因为；adv. 同样地");
        AddEntry("you", "/juː/", "pron. 你，你们");
        AddEntry("do", "/duː/", "v. 做，干；从事；aux. 构成疑问或否定句");
        AddEntry("at", "/æt/", "prep. 在；在…时；向，朝");
        AddEntry("this", "/ðɪs/", "pron. 这，这个；adj. 这，这个");
        AddEntry("but", "/bʌt/", "conj. 但是，可是；prep. 除…之外；adv. 仅仅");
        AddEntry("his", "/hɪz/", "pron. 他的");
        AddEntry("by", "/baɪ/", "prep. 通过，被；在…旁边；依照；adv. 经过");
        AddEntry("from", "/frɒm/", "prep. 从…来；离开；由于；根据");
        AddEntry("they", "/ðeɪ/", "pron. 他们，她们，它们");
        AddEntry("we", "/wiː/", "pron. 我们");
        AddEntry("say", "/seɪ/", "v. 说，讲；说明；表明；n. 发言权");
        AddEntry("her", "/hɜː/", "pron. 她的；她 (宾格)");
        AddEntry("she", "/ʃiː/", "pron. 她");
        AddEntry("or", "/ɔː/", "conj. 或者，还是；否则，不然");
        AddEntry("an", "/æn/", "art. 一 (在元音前代替 a)");
        AddEntry("will", "/wɪl/", "aux. 将要；愿意；n. 意志，决心；遗嘱");
        AddEntry("my", "/maɪ/", "pron. 我的");
        AddEntry("one", "/wʌn/", "num. 一；pron. 一个人；adj. 某一，同一个");
        AddEntry("all", "/ɔːl/", "adj. 所有的，全部的；pron. 一切；adv. 完全");
        AddEntry("would", "/wʊd/", "aux. 将，愿意 (will 的过去式)");
        AddEntry("there", "/ðeə/", "adv. 在那里；往那里；pron. (表示存在)");
        AddEntry("their", "/ðeə/", "pron. 他们的，她们的，它们的");
        AddEntry("what", "/wɒt/", "pron. 什么；多么；adj. 什么，多么");
        AddEntry("so", "/səʊ/", "adv. 如此，这么；非常；conj. 所以，因此");
        AddEntry("up", "/ʌp/", "adv. 向上；起来；prep. 沿着…往上；adj. 向上的");
        AddEntry("out", "/aʊt/", "adv. 出，向外；在外；熄灭；prep. 通过…向外");
        AddEntry("if", "/ɪf/", "conj. 如果，假如；是否");
        AddEntry("about", "/əˈbaʊt/", "prep. 关于；在…周围；adv. 大约，到处");
        AddEntry("who", "/huː/", "pron. 谁，什么人");
        AddEntry("get", "/ɡet/", "v. 得到，获得；使得；变得；到达");
        AddEntry("which", "/wɪtʃ/", "pron. 哪一个，哪一些；adj. 哪一个");
        AddEntry("go", "/ɡəʊ/", "v. 去，走；进行；运转；n. 尝试");
        AddEntry("me", "/miː/", "pron. 我 (宾格)");
        AddEntry("when", "/wen/", "adv. 何时；conj. 当…的时候");
        AddEntry("make", "/meɪk/", "v. 制造，做；使成为；使得；n. 品牌，制造");
        AddEntry("can", "/kæn/", "aux. 能，可以；会；n. 罐头");
        AddEntry("like", "/laɪk/", "v. 喜欢，喜爱；prep. 像，如同；adj. 相似的");
        AddEntry("time", "/taɪm/", "n. 时间；时刻；次，回；时代；v. 为…计时");
        AddEntry("no", "/nəʊ/", "adv. 不，没有；adj. 没有，无；n. 拒绝，否决");
        AddEntry("just", "/dʒʌst/", "adv. 正好，恰好；仅仅，刚才；adj. 公正的");
        AddEntry("him", "/hɪm/", "pron. 他 (宾格)");
        AddEntry("know", "/nəʊ/", "v. 知道，了解；认识；认出");
        AddEntry("take", "/teɪk/", "v. 拿取；乘车；花费；接受；记录；理解");
        AddEntry("people", "/ˈpiːpl/", "n. 人，人们；人民；民族");
        AddEntry("person", "/ˈpɜːsn/", "n. 人；人物；个人");
        AddEntry("child", "/tʃaɪld/", "n. 儿童，小孩；孩子；产物");
        AddEntry("man", "/mæn/", "n. 男人；人类；人；v. 配备人员");
        AddEntry("woman", "/ˈwʊmən/", "n. 妇女，女性；女人");
        AddEntry("run", "/rʌn/", "v. 跑，奔跑；运转，运行；管理；n. 跑步；长跑；赛程");
        AddEntry("bad", "/bæd/", "adj. 坏的，恶劣的；不适的；有害的");
        AddEntry("foot", "/fʊt/", "n. 脚，足；英尺；底部");
        AddEntry("tooth", "/tuːθ/", "n. 牙齿；齿状物");
        AddEntry("mouse", "/maʊs/", "n. 老鼠；鼠标");
        AddEntry("into", "/ˈɪntuː/", "prep. 进入…里；变成，成为");
        AddEntry("year", "/jɪə/", "n. 年，年份；年度；岁数");
        AddEntry("your", "/jɔː/", "pron. 你的，你们的");
        AddEntry("good", "/ɡʊd/", "adj. 好的，优良的；乖的；n. 好处，利益");
        AddEntry("some", "/sʌm/", "adj. 一些，若干；某个；pron. 若干，部分");
        AddEntry("could", "/kʊd/", "aux. 能，可以 (can 的过去式)");
        AddEntry("them", "/ðem/", "pron. 他们，她们，它们 (宾格)");
        AddEntry("see", "/siː/", "v. 看见；明白，领会；看望；考虑");
        AddEntry("other", "/ˈʌðə/", "adj. 其他的，别的；pron. 其他的人或物");
        AddEntry("than", "/ðæn/", "prep. 比，比较；conj. 比");
        AddEntry("then", "/ðen/", "adv. 当时；然后，接着；那么");
        AddEntry("now", "/naʊ/", "adv. 现在，如今；立刻；conj. 既然");
        AddEntry("look", "/lʊk/", "v. 看，瞧；显得，看起来；n. 看，眼神；外表");
        AddEntry("only", "/ˈəʊnli/", "adv. 仅仅，只有；adj. 唯一的，仅有的");
        AddEntry("come", "/kʌm/", "v. 来，来到；产生；开始；发生");
        AddEntry("its", "/ɪts/", "pron. 它的");
        AddEntry("over", "/ˈəʊvə/", "prep. 在…上方；越过；超过；adv. 结束；倒下");
        AddEntry("think", "/θɪŋk/", "v. 想，思考；认为，以为；料想");
        AddEntry("also", "/ˈɔːlsəʊ/", "adv. 也，同样；而且");
        AddEntry("back", "/bæk/", "adv. 向后；回原处；n. 背部；后面；adj. 后面的");
        AddEntry("after", "/ˈɑːftə/", "prep. 在…之后；conj. 在…之后；adv. 后来");
        AddEntry("use", "/juːz/", "v. 使用，利用；耗费；n. (/juːs/) 用途，使用");
        AddEntry("two", "/tuː/", "num. 二，两；n. 两个");
        AddEntry("how", "/haʊ/", "adv. 如何，怎样；多么");
        AddEntry("our", "/ˈaʊə/", "pron. 我们的");
        AddEntry("work", "/wɜːk/", "n. 工作；著作；作品；v. 工作；运转；产生效果");
        AddEntry("first", "/fɜːst/", "num. 第一；adv. 首先，最初；adj. 第一的");
        AddEntry("well", "/wel/", "adv. 好地；充分地；adj. 健康的；n. 水井");
        AddEntry("way", "/weɪ/", "n. 道路；方法，方式；方向；习惯");
        AddEntry("even", "/ˈiːvn/", "adv. 甚至，连；adj. 平坦的；偶数的；均等的");
        AddEntry("new", "/njuː/", "adj. 新的，新鲜的；生疏的");
        AddEntry("want", "/wɒnt/", "v. 想要，希望；需要；缺少；n. 需要，匮乏");
        AddEntry("because", "/bɪˈkɒz/", "conj. 因为，由于");
        AddEntry("any", "/ˈeni/", "adj. 任何的；一些；pron. 无论哪个");
        AddEntry("these", "/ðiːz/", "pron. 这些；adj. 这些");
        AddEntry("give", "/ɡɪv/", "v. 给，给予；赠送；举办；产生");
        AddEntry("day", "/deɪ/", "n. 一天，白天；时期；节日");
        AddEntry("most", "/məʊst/", "adj. 大多数的；adv. 最；极其；pron. 大多数");
        AddEntry("us", "/ʌs/", "pron. 我们 (宾格)");
        AddEntry("study", "/ˈstʌdi/", "v. 学习，研究；细察；n. 学习，研究；书房");
        AddEntry("course", "/kɔːs/", "n. 课程；进程；航线；一道菜");
        AddEntry("lesson", "/ˈlesn/", "n. 功课，课；教训");
        AddEntry("learn", "/lɜːn/", "v. 学习，学会；得知，认识到");
        AddEntry("watch", "/wɒtʃ/", "v. 观看，注视；看守；n. 手表；监视");
        AddEntry("play", "/pleɪ/", "v. 玩耍；演奏；播放；打球；n. 游戏；戏剧");
        AddEntry("player", "/ˈpleɪə/", "n. 播放器；运动员；演员；演奏者");
        AddEntry("video", "/ˈvɪdiəʊ/", "n. 视频，录像；adj. 录像的，视频的");
        AddEntry("movie", "/ˈmuːvi/", "n. 电影，影片");
        AddEntry("subtitle", "/ˈsʌbtaɪtl/", "n. 字幕；副标题；v. 加字幕于");
        AddEntry("music", "/ˈmjuːzɪk/", "n. 音乐，乐曲");
        AddEntry("audio", "/ˈɔːdiəʊ/", "n. 音频，声音；adj. 声音的，音频的");
        AddEntry("sound", "/saʊnd/", "n. 声音，声响；v. 听起来；发出声音；adj. 健康的");
        AddEntry("word", "/wɜːd/", "n. 单词，词；话语；消息；诺言");
        AddEntry("text", "/tekst/", "n. 文本，课文；短信；v. 发短信");
        AddEntry("screen", "/skriːn/", "n. 屏幕，荧幕；银幕；屏风；v. 遮蔽，筛选");
        AddEntry("pause", "/pɔːz/", "v. 暂停，中止；n. 暂停，停顿");
        AddEntry("stop", "/stɒp/", "v. 停止，阻碍；停留；n. 停止；车站");
        AddEntry("start", "/stɑːt/", "v. 开始，着手；出发；n. 开始，起点");
        AddEntry("help", "/help/", "v. 帮助，援助；促进；n. 帮助，补救办法");
        AddEntry("search", "/sɜːtʃ/", "v. 搜寻，查找；搜查；n. 搜寻，搜索");
        AddEntry("find", "/faɪnd/", "v. 找到，发现；发觉；认为；n. 发现物");
        AddEntry("open", "/ˈəʊpən/", "adj. 开放的，公开的；v. 打开，开始");
        AddEntry("close", "/kləʊz/", "v. 关闭；结束；adj. (/kləʊs/) 接近的，亲密的");
        AddEntry("save", "/seɪv/", "v. 保存；救，挽救；节省；储蓄");
        AddEntry("delete", "/dɪˈliːt/", "v. 删除，划掉");
        AddEntry("remove", "/rɪˈmuːv/", "v. 移开，移除；脱掉；去除");
        AddEntry("add", "/æd/", "v. 增加，添加；加起来；补充说");
        AddEntry("edit", "/ˈedɪt/", "v. 编辑，校订；剪辑；n. 编辑");
        AddEntry("view", "/vjuː/", "n. 视野，风景；观点；v. 看待，观看");
        AddEntry("show", "/ʃəʊ/", "v. 展示，显出；带领；n. 展览；表演，节目");
        AddEntry("hide", "/haɪd/", "v. 隐藏，躲避；隐瞒；n. 兽皮");
        AddEntry("clear", "/klɪə/", "adj. 清楚的，清晰的；晴朗的；v. 清除，清理");
        AddEntry("clean", "/kliːn/", "adj. 干净的，整洁的；v. 打扫，清洗");
        AddEntry("speed", "/spiːd/", "n. 速度，速率；快；v. 加速，快速行驶");
        AddEntry("fast", "/fɑːst/", "adj. 快的，迅速的；adv. 快地；紧紧地");
        AddEntry("slow", "/sləʊ/", "adj. 慢的，缓慢的；迟钝的；v. 放慢");
        AddEntry("high", "/haɪ/", "adj. 高的；高级的；高尚的；adv. 高地");
        AddEntry("low", "/ləʊ/", "adj. 低的；矮的；低沉的；adv. 低声地");
        AddEntry("volume", "/ˈvɒljuːm/", "n. 音量；体积，容量；卷，册");
        AddEntry("track", "/træk/", "n. 轨道；音轨；径迹；v. 追踪，跟踪");
        AddEntry("file", "/faɪl/", "n. 文件，档案；文件夹；v. 归档");
        AddEntry("folder", "/ˈfəʊldə/", "n. 文件夹，折叠机");
        AddEntry("library", "/ˈlaɪbrəri/", "n. 媒体库；图书馆，藏书室");
        AddEntry("setting", "/ˈsetɪŋ/", "n. 设置；背景；安装；调节装置");
        AddEntry("theme", "/θiːm/", "n. 主题，题目；主题曲；风格");
        AddEntry("skin", "/skɪn/", "n. 皮肤；外皮；外观界面");
        AddEntry("color", "/ˈkʌlə/", "n. 颜色，色彩；肤色；v. 涂颜色");
        AddEntry("window", "/ˈwɪndəʊ/", "n. 窗户，窗口");
        AddEntry("full", "/fʊl/", "adj. 满的，充满的；完整的；充分的");
        AddEntry("hover", "/ˈhɒvə/", "v. 盘旋；悬停；徘徊");
        AddEntry("mouse", "/maʊs/", "n. 鼠标；老鼠");
        AddEntry("click", "/klɪk/", "v. 点击，按动；发出咔嗒声；n. 点击，咔嗒声");
        AddEntry("drag", "/dræɡ/", "v. 拖拽，拉；迫使；n. 拖，累赘");
        AddEntry("drop", "/drɒp/", "v. 落下，掉下；放弃；n. 滴；微量");
        AddEntry("love", "/lʌv/", "v. 喜爱，热爱；n. 爱，爱情；喜好");
        AddEntry("hate", "/heɪt/", "v. 讨厌，憎恨；n. 厌恶，仇恨");
        AddEntry("happy", "/ˈhæpi/", "adj. 快乐的，幸福的；乐意的");
        AddEntry("sad", "/sæd/", "adj. 悲伤的，难过的；令人遗憾的");
        AddEntry("life", "/laɪf/", "n. 生命，生活；人生；寿命");
        AddEntry("world", "/wɜːld/", "n. 世界，地球；天下；界，领域");
        AddEntry("friend", "/frend/", "n. 朋友，友人；支持者");
        AddEntry("family", "/ˈfæməli/", "n. 家庭，家族；亲属；家属");
        AddEntry("home", "/həʊm/", "n. 家，故乡；首页；adv. 在家；回家");
        AddEntry("school", "/skuːl/", "n. 学校，学派；v. 训练，教育");
        AddEntry("book", "/bʊk/", "n. 书，书籍；账册；v. 预订");
        AddEntry("story", "/ˈstɔːri/", "n. 故事，小说；情节；新闻报道");
        AddEntry("name", "/neɪm/", "n. 名字，名称；名誉；v. 命名，任命");
        AddEntry("question", "/ˈkwestʃən/", "n. 问题，疑问；v. 询问，怀疑");
        AddEntry("answer", "/ˈɑːnsə/", "v. 回答，答复；满足；n. 答案，答复");
        AddEntry("problem", "/ˈprɒbləm/", "n. 问题，疑难问题；难题");
        AddEntry("solution", "/səˈluːʃn/", "n. 解决方案；解决办法；溶液");
        AddEntry("reason", "/ˈriːzn/", "n. 原因，理由；理性；v. 推论，讲理");
        AddEntry("result", "/rɪˈzʌlt/", "n. 结果，后果；成果；v. 发生，导致");
        AddEntry("change", "/tʃeɪndʒ/", "v. 改变，变化；更换；n. 变化；零钱");
        AddEntry("system", "/ˈsɪstəm/", "n. 系统，体系；制度；体制");
        AddEntry("number", "/ˈnʌmbə/", "n. 数字，号码；数量；v. 编号；总计");
        AddEntry("point", "/pɔɪnt/", "n. 点；要点；分数；v. 指向，指明");
        AddEntry("line", "/laɪn/", "n. 线条；路线；排，行；v. 排队；加衬里");
        AddEntry("side", "/saɪd/", "n. 边，侧；旁边；方面；adj. 旁的，侧面的");
        AddEntry("place", "/pleɪs/", "n. 地方，场所；名次；v. 放置，安排");
        AddEntry("part", "/pɑːt/", "n. 部分；零件；角色；v. 分开，分离");
        AddEntry("fact", "/fækt/", "n. 事实，真相；实际情况");
        AddEntry("matter", "/ˈmætə/", "n. 事情；物质；麻烦；v. 要紧，有关系");
        AddEntry("mind", "/maɪnd/", "n. 头脑，思想；心思；v. 介意，照顾");
        AddEntry("heart", "/hɑːt/", "n. 心脏；心灵；核心，中心");
        AddEntry("body", "/ˈbɒdi/", "n. 身体，躯体；主体；尸体");
        AddEntry("head", "/hed/", "n. 头部；首领；前端；v. 朝向；领导");
        AddEntry("hand", "/hænd/", "n. 手；指针；帮手；v. 传递，交给");
        AddEntry("eye", "/aɪ/", "n. 眼睛；眼力；眼光；v. 注视，审视");
        AddEntry("face", "/feɪs/", "n. 脸，面孔；正面；v. 面对，朝向");
        AddEntry("door", "/dɔː/", "n. 门，通道；门口");
        AddEntry("room", "/ruːm/", "n. 房间，室；空间，余地");
        AddEntry("car", "/kɑː/", "n. 汽车，轿车；车厢");
        AddEntry("city", "/ˈsɪti/", "n. 城市，都市");
        AddEntry("country", "/ˈkʌntri/", "n. 国家；乡村，农村");
        AddEntry("state", "/steɪt/", "n. 状态；国家；州；v. 陈述，说明");
        AddEntry("water", "/ˈwɔːtə/", "n. 水；海域；v. 浇水；流口水");
        AddEntry("food", "/fuːd/", "n. 食物，食品；粮食");
        AddEntry("money", "/ˈmʌni/", "n. 钱，货币；财产");
        AddEntry("night", "/naɪt/", "n. 夜晚，黑夜；夜间");
        AddEntry("morning", "/ˈmɔːnɪŋ/", "n. 早晨，上午");
        AddEntry("evening", "/ˈiːvnɪŋ/", "n. 傍晚，晚上");
        AddEntry("today", "/təˈdeɪ/", "adv. 今天，现今；n. 今天，当今");
        AddEntry("tomorrow", "/təˈmɒrəʊ/", "adv. 明天；n. 明天，未来");
        AddEntry("yesterday", "/ˈjestədeɪ/", "adv. 昨天；n. 昨天，往昔");
        AddEntry("week", "/wiːk/", "n. 星期，周；工作周");
        AddEntry("month", "/mʌnθ/", "n. 月，月份");
        AddEntry("hour", "/ˈaʊə/", "n. 小时，钟头；时间，时刻");
        AddEntry("minute", "/ˈmɪnɪt/", "n. 分钟；瞬间；备忘录；adj. (/maɪˈnjuːt/) 微小的");
        AddEntry("second", "/ˈsekənd/", "num. 第二；n. 秒；瞬间；v. 赞同");
        AddEntry("joke", "/dʒəʊk/", "n. 笑话，玩笑；v. 开玩笑，说笑话");
        AddEntry("joking", "/ˈdʒəʊkɪŋ/", "adj. 开玩笑的；v. 开玩笑 (joke 的现在分词)");
        AddEntry("really", "/ˈrɪəli/", "adv. 真正地，确实；十分，很；真的吗");
        AddEntry("true", "/truː/", "adj. 真实的，正确的；忠诚的；adv. 真实地");
        AddEntry("false", "/fɔːls/", "adj. 错误的；虚伪的；假的");
        AddEntry("right", "/raɪt/", "adj. 正确的；右边的；合适；adv. 正好；向右；n. 权利；右");
        AddEntry("wrong", "/rɒŋ/", "adj. 错误的；不道德的；adv. 错误地；n. 错事");
        AddEntry("sure", "/ʃʊə/", "adj. 确信的，肯定的；必然的；adv. 当然，确实");
        AddEntry("maybe", "/ˈmeɪbi/", "adv. 也许，可能；大概");
        AddEntry("perhaps", "/pəˈhæps/", "adv. 大概，也许；可能");
        AddEntry("please", "/pliːz/", "int. 请；v. 使高兴，取悦");
        AddEntry("thank", "/θæŋk/", "v. 感谢，道谢；n. 感谢，感激");
        AddEntry("sorry", "/ˈsɒri/", "adj. 抱歉的，遗憾的；对不起");
        AddEntry("welcome", "/ˈwelkəm/", "int. 欢迎；adj. 受欢迎的；v. 欢迎；n. 接待");
        AddEntry("hello", "/həˈləʊ/", "int. 你好，喂；n. 招呼，问候");
        AddEntry("goodbye", "/ˌɡʊdˈbaɪ/", "int. 再见；n. 告别，道别");
        AddEntry("yes", "/jes/", "adv. 是，对的；n. 肯定，赞同");
        AddEntry("never", "/ˈnevə/", "adv. 决不，从未；绝不");
        AddEntry("always", "/ˈɔːlweɪz/", "adv. 总是，一直；永远");
        AddEntry("sometimes", "/ˈsʌmtaɪmz/", "adv. 有时，间或");
        AddEntry("often", "/ˈɒfn/", "adv. 常常，经常");
        AddEntry("usually", "/ˈjuːʒuəli/", "adv. 通常，平常");
        AddEntry("again", "/əˈɡen/", "adv. 再一次，又，重新");
        AddEntry("almost", "/ˈɔːlməʊst/", "adv. 几乎，差不多");
        AddEntry("enough", "/ɪˈnʌf/", "adj. 足够的，充足的；adv. 足够地；pron. 足够");
        AddEntry("much", "/mʌtʃ/", "adj. 大量的，多的；adv. 非常，十分；pron. 许多");
        AddEntry("many", "/ˈmeni/", "adj. 许多的，多的；pron. 许多人或物");
        AddEntry("little", "/ˈlɪtl/", "adj. 小的；少量的；adv. 少许，毫不；n. 一点");
        AddEntry("big", "/bɪɡ/", "adj. 大的，巨大的；重要的");
        AddEntry("small", "/smɔːl/", "adj. 小的，微少的；不重要的");
        AddEntry("great", "/ɡreɪt/", "adj. 伟大的；巨大的；极好的；美妙的");
        AddEntry("huge", "/hjuːdʒ/", "adj. 庞大的，巨大的；极多的");
        AddEntry("tiny", "/ˈtaɪni/", "adj. 极小的，微小的");
        AddEntry("hot", "/hɒt/", "adj. 热的，烫的；辣的；热烈的");
        AddEntry("cold", "/kəʊld/", "adj. 寒冷的；冷淡的；n. 感冒；寒冷");
        AddEntry("warm", "/wɔːm/", "adj. 温暖的，暖和的；热情的；v. 使温暖");
        AddEntry("cool", "/kuːl/", "adj. 凉爽的；冷静的；酷的；v. 冷却");
        AddEntry("easy", "/ˈiːzi/", "adj. 容易的，不费力的；安逸的");
        AddEntry("hard", "/hɑːd/", "adj. 困难的；硬的；努力的；adv. 努力地；猛烈地");
        AddEntry("simple", "/ˈsɪmpl/", "adj. 简单的，单纯的；简朴的");
        AddEntry("difficult", "/ˈdɪfɪkəlt/", "adj. 困难的，艰难的；难对付的");
        AddEntry("important", "/ɪmˈpɔːtnt/", "adj. 重要的，重大的；有势力的");
        AddEntry("interesting", "/ˈɪntrəstɪŋ/", "adj. 有趣的，引人入胜的");
        AddEntry("beautiful", "/ˈbjuːtɪfl/", "adj. 美丽的，漂亮的；出色的");
        AddEntry("smart", "/smɑːt/", "adj. 聪明的，聪颖的；敏捷的；时髦的");
        AddEntry("clever", "/ˈklevə/", "adj. 聪明的，灵巧的；机敏的");
        AddEntry("stupid", "/ˈstjuːpɪd/", "adj. 愚蠢的，笨拙的；无聊的");
        AddEntry("crazy", "/ˈkreɪzi/", "adj. 疯狂的，发狂的；狂热的");
        AddEntry("ready", "/ˈredi/", "adj. 准备好的；现成的；乐意的");
        AddEntry("free", "/friː/", "adj. 自由的；免费的；空闲的；v. 释放");
        AddEntry("busy", "/ˈbɪzi/", "adj. 忙碌的，繁忙的；占线的");
        AddEntry("fast", "/fɑːst/", "adj. 快速的；紧的；adv. 迅速地");
        AddEntry("slow", "/sləʊ/", "adj. 缓慢的；迟钝的；v. 减速");
        AddEntry("quick", "/kwɪk/", "adj. 快的，敏捷的；急剧的；adv. 迅速地");
        AddEntry("quiet", "/ˈkwaɪət/", "adj. 安静的，平稳的；v. 使平静");
        AddEntry("loud", "/laʊd/", "adj. 大声的，响亮的；adv. 大声地");
        AddEntry("listen", "/ˈlɪsn/", "v. 听，倾听；听从");
        AddEntry("hear", "/hɪə/", "v. 听见，听到；得知");
        AddEntry("speak", "/spiːk/", "v. 说话，讲话；演说；讲某种语言");
        AddEntry("talk", "/tɔːk/", "v. 谈话，谈论；商谈；n. 谈话，演讲");
        AddEntry("tell", "/tel/", "v. 告诉，吩咐；辨别，讲述");
        AddEntry("ask", "/ɑːsk/", "v. 询问，问；要求，请求；邀请");
        AddEntry("understand", "/ˌʌndəˈstænd/", "v. 理解，懂；明白，获悉");
        AddEntry("remember", "/rɪˈmembə/", "v. 记得，记住；回忆起；代…问候");
        AddEntry("forget", "/fəˈɡet/", "v. 忘记，遗忘；忽略");
        AddEntry("believe", "/bɪˈliːv/", "v. 相信，信任；认为");
        AddEntry("hope", "/həʊp/", "v. 希望，期望；n. 希望，期望");
        AddEntry("wish", "/wɪʃ/", "v. 希望，祝愿；想要；n. 愿望，祝福");
        AddEntry("feel", "/fiːl/", "v. 感觉，触摸；以为；摸索；n. 触觉，感觉");
        AddEntry("try", "/traɪ/", "v. 尝试，试图；审讯；n. 尝试，努力");
        AddEntry("need", "/niːd/", "v. 需要，必须；n. 需求，需要；必要");
        AddEntry("must", "/mʌst/", "aux. 必须，应当；一定，必定；n. 必不可少的事物");
        AddEntry("should", "/ʃʊd/", "aux. 应当，应该；可能，将要");
        AddEntry("may", "/meɪ/", "aux. 可以；也许，可能；祝愿；n. 五月");
        AddEntry("might", "/maɪt/", "aux. 可能，也许 (may 的过去式)；n. 力量，威力");
    }

    private void AddEntry(string word, string phonetic, string translation)
    {
        var def = new WordDefinition(
            Word: word,
            BaseWord: null,
            Phonetic: phonetic,
            Translation: translation,
            Pos: null,
            Detail: null,
            AudioUrl: $"https://dict.youdao.com/dictvoice?audio={Uri.EscapeDataString(word)}&type=2"
        );
        _cache[word] = def;
    }
}
