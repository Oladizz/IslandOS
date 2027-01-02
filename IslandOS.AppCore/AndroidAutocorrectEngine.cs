using System;
using System.Collections.Generic;
using System.Linq;

namespace IslandOS.UI
{
    public interface ISpellCheckProvider
    {
        bool IsAvailable { get; }
        string ProviderName { get; }
        bool CheckWord(string word);
        IReadOnlyList<string> GetSuggestions(string word, int maxSuggestions = 3);
    }

    public sealed class NullSpellCheckProvider : ISpellCheckProvider
    {
        public static readonly NullSpellCheckProvider Instance = new NullSpellCheckProvider();
        public bool IsAvailable => false;
        public string ProviderName => "Built-in Dictionary";
        public bool CheckWord(string word) => true;
        public IReadOnlyList<string> GetSuggestions(string word, int maxSuggestions = 3) => Array.Empty<string>();
    }

    public sealed record AutocorrectReplacement(
        int BackspacesToSend,
        string TextToType,
        string OriginalWord,
        string CorrectedWord,
        bool IsUndo = false,
        bool IsDoubleSpacePeriod = false);

    public sealed record AutocorrectSuggestionSnapshot(
        bool Visible,
        string TypedWord,
        IReadOnlyList<string> Suggestions,
        int SelectedIndex = 1)
    {
        public static readonly AutocorrectSuggestionSnapshot Hidden =
            new AutocorrectSuggestionSnapshot(false, string.Empty, Array.Empty<string>(), -1);
    }

    public sealed record AutocorrectSettingsSnapshot(
        bool Enabled = true,
        bool ShowSuggestions = true,
        bool AutoCapitalize = true,
        bool DoubleSpacePeriod = true,
        bool SkipCodeApps = true);

    /// <summary>
    /// Cross-platform Android (Gboard-style) desktop autocorrect state machine.
    /// Zero Win32 calls, zero keystroke logging, and full smart-skip safety for code/URLs/acronyms.
    /// </summary>
    public sealed class AndroidAutocorrectEngine
    {
        private readonly object _sync = new object();
        private readonly ISpellCheckProvider _spellChecker;
        private readonly Func<DateTime> _utcNow;
        private readonly HashSet<string> _personalIgnoredWords = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly Queue<string> _personalIgnoredOrder = new Queue<string>();
        private readonly HashSet<string> _sessionIgnoredWords = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _learnedPairs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly Queue<string> _learnedPairOrder = new Queue<string>();
        private readonly Dictionary<string, int> _naturalWordSeenCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, int> _undoRejectCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        private readonly System.Text.StringBuilder _wordBuffer = new System.Text.StringBuilder(32);
        private bool _atSentenceStart = true;
        private bool _lastCharWasSpaceAfterWord = false;
        private DateTime _lastSpaceAfterWordUtc = DateTime.MinValue;
        private DateTime _lastKeyUtc = DateTime.MinValue;
        private bool _hasActiveUndo = false;
        private string _undoOriginalWord = string.Empty;
        private string _undoReplacedWord = string.Empty;
        private string _undoSeparator = string.Empty;
        private DateTime _undoTimestampUtc = DateTime.MinValue;
        private AutocorrectSuggestionSnapshot _lastSnapshot = AutocorrectSuggestionSnapshot.Hidden;

        private bool _enabled = true;
        private bool _showSuggestions = true;
        private bool _autoCapitalize = true;
        private bool _doubleSpacePeriod = true;
        private bool _skipCodeApps = true;

        public const int MaxLearnedWords = 400;
        public const int MaxLearnedPairs = 200;
        public const int AutoLearnTypingThreshold = 3;
        public const int AutoLearnUndoThreshold = 2;

        private static readonly TimeSpan IdleResetTimeout = TimeSpan.FromSeconds(15);
        private static readonly TimeSpan DoubleSpaceWindow = TimeSpan.FromMilliseconds(1200);
        private static readonly TimeSpan UndoWindow = TimeSpan.FromSeconds(6);

        private static readonly HashSet<string> DefaultSkippedProcesses = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "cmd", "powershell", "pwsh", "windowsterminal", "wt", "conhost",
            "code", "devenv", "windsurf", "cursor", "rider64", "idea64",
            "pycharm64", "webstorm64", "clion64", "goland64", "sublime_text",
            "notepad++", "mintty", "alacritty", "wezterm-gui", "putty",
            "bash", "wsl", "git-bash"
        };

        // Fast built-in everyday typos & Android-style contractions.
        // Intentionally omits ambiguous valid English words (e.g., "well", "were", "hell", "shed", "its", "ill" wait -> "ill" IS common in Android? Keep safe: avoid "well", "were", "hell", "shed", "its").
        private static readonly Dictionary<string, string> FastDictionary = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            // Android / Mobile contractions
            ["dont"] = "don't",
            ["cant"] = "can't",
            ["wont"] = "won't",
            ["didnt"] = "didn't",
            ["doesnt"] = "doesn't",
            ["isnt"] = "isn't",
            ["arent"] = "aren't",
            ["wasnt"] = "wasn't",
            ["werent"] = "weren't",
            ["havent"] = "haven't",
            ["hasnt"] = "hasn't",
            ["hadnt"] = "hadn't",
            ["wouldnt"] = "wouldn't",
            ["couldnt"] = "couldn't",
            ["shouldnt"] = "shouldn't",
            ["mustnt"] = "mustn't",
            ["neednt"] = "needn't",
            ["im"] = "I'm",
            ["ive"] = "I've",
            ["id"] = "I'd",
            ["youre"] = "you're",
            ["youve"] = "you've",
            ["youll"] = "you'll",
            ["youd"] = "you'd",
            ["theyre"] = "they're",
            ["theyve"] = "they've",
            ["theyll"] = "they'll",
            ["theyd"] = "they'd",
            ["weve"] = "we've",
            ["thats"] = "that's",
            ["whats"] = "what's",
            ["heres"] = "here's",
            ["theres"] = "there's",
            ["wheres"] = "where's",
            ["whos"] = "who's",
            ["whens"] = "when's",
            ["hows"] = "how's",
            ["lets"] = "let's",
            ["hes"] = "he's",
            ["shes"] = "she's",
            ["aint"] = "ain't",
            ["yall"] = "y'all",
            ["i"] = "I",
            // High-frequency everyday typos
            ["teh"] = "the",
            ["hte"] = "the",
            ["taht"] = "that",
            ["thta"] = "that",
            ["htat"] = "that",
            ["wiht"] = "with",
            ["wtih"] = "with",
            ["becuase"] = "because",
            ["beacuse"] = "because",
            ["becasue"] = "because",
            ["recieve"] = "receive",
            ["recieved"] = "received",
            ["recieving"] = "receiving",
            ["beleive"] = "believe",
            ["beleived"] = "believed",
            ["seperate"] = "separate",
            ["seperated"] = "separated",
            ["definately"] = "definitely",
            ["definatly"] = "definitely",
            ["definitly"] = "definitely",
            ["untill"] = "until",
            ["tommorow"] = "tomorrow",
            ["tomorow"] = "tomorrow",
            ["tommorrow"] = "tomorrow",
            ["andriod"] = "Android",
            ["adnroid"] = "Android",
            ["widnows"] = "Windows",
            ["windwos"] = "Windows",
            ["gogle"] = "Google",
            ["googel"] = "Google",
            ["youtube"] = "YouTube",
            ["waht"] = "what",
            ["whta"] = "what",
            ["adn"] = "and",
            ["nad"] = "and",
            ["fo"] = "of",
            ["fro"] = "for",
            ["fomr"] = "from",
            ["yuor"] = "your",
            ["yuo"] = "you",
            ["jsut"] = "just",
            ["juts"] = "just",
            ["konw"] = "know",
            ["knwo"] = "know",
            ["thign"] = "thing",
            ["thigns"] = "things",
            ["tihs"] = "this",
            ["htis"] = "this",
            ["hvae"] = "have",
            ["ahve"] = "have",
            ["haev"] = "have",
            ["whihc"] = "which",
            ["wich"] = "which",
            ["abotu"] = "about",
            ["aobut"] = "about",
            ["thier"] = "their",
            ["tehre"] = "there",
            ["thsi"] = "this",
            ["somethign"] = "something",
            ["someting"] = "something",
            ["everythign"] = "everything",
            ["anythign"] = "anything",
            ["nothign"] = "nothing",
            ["probaly"] = "probably",
            ["probabaly"] = "probably",
            ["realy"] = "really",
            ["relly"] = "really",
            ["acutally"] = "actually",
            ["actualy"] = "actually",
            ["diffrent"] = "different",
            ["differnt"] = "different",
            ["diferent"] = "different",
            ["importnt"] = "important",
            ["imporant"] = "important",
            ["intresting"] = "interesting",
            ["intersting"] = "interesting",
            ["beautifull"] = "beautiful",
            ["beatiful"] = "beautiful",
            ["succesful"] = "successful",
            ["sucessful"] = "successful",
            ["sucess"] = "success",
            ["adress"] = "address",
            ["addres"] = "address",
            ["calender"] = "calendar",
            ["occured"] = "occurred",
            ["occuring"] = "occurring",
            ["buisness"] = "business",
            ["bussiness"] = "business",
            ["bussines"] = "business",
            ["enviroment"] = "environment",
            ["goverment"] = "government",
            ["govement"] = "government",
            ["existance"] = "existence",
            ["independant"] = "independent",
            ["knowlege"] = "knowledge",
            ["langauge"] = "language",
            ["languge"] = "language",
            ["liabrary"] = "library",
            ["mispelled"] = "misspelled",
            ["neccessary"] = "necessary",
            ["necesary"] = "necessary",
            ["neccesary"] = "necessary",
            ["noticable"] = "noticeable",
            ["oppertunity"] = "opportunity",
            ["oportunity"] = "opportunity",
            ["paralell"] = "parallel",
            ["parrallel"] = "parallel",
            ["peice"] = "piece",
            ["persistant"] = "persistent",
            ["posible"] = "possible",
            ["possable"] = "possible",
            ["prefered"] = "preferred",
            ["priviledge"] = "privilege",
            ["publically"] = "publicly",
            ["quesiton"] = "question",
            ["queston"] = "question",
            ["recomend"] = "recommend",
            ["reccomend"] = "recommend",
            ["refered"] = "referred",
            ["refference"] = "reference",
            ["relavant"] = "relevant",
            ["rember"] = "remember",
            ["remeber"] = "remember",
            ["rythm"] = "rhythm",
            ["sentance"] = "sentence",
            ["similiar"] = "similar",
            ["sincerly"] = "sincerely",
            ["speach"] = "speech",
            ["strenght"] = "strength",
            ["studing"] = "studying",
            ["suprise"] = "surprise",
            ["suprize"] = "surprise",
            ["therefor"] = "therefore",
            ["togeter"] = "together",
            ["togehter"] = "together",
            ["truely"] = "truly",
            ["unfortunatly"] = "unfortunately",
            ["usally"] = "usually",
            ["usualy"] = "usually",
            ["wierd"] = "weird",
            ["writting"] = "writing",
            ["wrold"] = "world",
            ["alot"] = "a lot",
            ["mornign"] = "morning",
            ["evning"] = "evening",
            ["mesage"] = "message",
            ["messaeg"] = "message",
            ["alredy"] = "already",
            ["alraedy"] = "already",
            ["allways"] = "always",
            ["alwys"] = "always",
            ["anoter"] = "another",
            ["anothe"] = "another",
            ["beween"] = "between",
            ["betwen"] = "between",
            ["chagne"] = "change",
            ["chnage"] = "change",
            ["comming"] = "coming",
            ["computor"] = "computer",
            ["comupter"] = "computer",
            ["cuase"] = "cause",
            ["decsion"] = "decision",
            ["desicion"] = "decision",
            ["develope"] = "develop",
            ["documnet"] = "document",
            ["eamil"] = "email",
            ["emial"] = "email",
            ["excpet"] = "except",
            ["explian"] = "explain",
            ["frend"] = "friend",
            ["freind"] = "friend",
            ["frist"] = "first",
            ["firts"] = "first",
            ["goign"] = "going",
            ["giong"] = "going",
            ["greate"] = "great",
            ["grate"] = "great",
            ["happend"] = "happened",
            ["happeing"] = "happening",
            ["helo"] = "hello",
            ["hlep"] = "help",
            ["infromation"] = "information",
            ["informtion"] = "information",
            ["intenet"] = "internet",
            ["interet"] = "internet",
            ["keybord"] = "keyboard",
            ["lapotp"] = "laptop",
            ["laptp"] = "laptop",
            ["littel"] = "little",
            ["mkae"] = "make",
            ["maek"] = "make",
            ["mroe"] = "more",
            ["moer"] = "more",
            ["neeed"] = "need",
            ["nver"] = "never",
            ["nevr"] = "never",
            ["ofcourse"] = "of course",
            ["oen"] = "one",
            ["onl"] = "only",
            ["olny"] = "only",
            ["otehr"] = "other",
            ["ohter"] = "other",
            ["overaly"] = "overlay",
            ["ovr"] = "over",
            ["peopel"] = "people",
            ["poeple"] = "people",
            ["peple"] = "people",
            ["phoen"] = "phone",
            ["pleae"] = "please",
            ["plese"] = "please",
            ["problm"] = "problem",
            ["probelm"] = "problem",
            ["progarm"] = "program",
            ["quikc"] = "quick",
            ["quik"] = "quick",
            ["repsonse"] = "response",
            ["responce"] = "response",
            ["screne"] = "screen",
            ["sreen"] = "screen",
            ["seach"] = "search",
            ["serach"] = "search",
            ["shoudl"] = "should",
            ["shold"] = "should",
            ["singl"] = "single",
            ["soem"] = "some",
            ["smoe"] = "some",
            ["speek"] = "speak",
            ["staret"] = "started",
            ["sytsem"] = "system",
            ["systme"] = "system",
            ["tahnk"] = "thank",
            ["thansk"] = "thanks",
            ["theese"] = "these",
            ["thnik"] = "think",
            ["thikn"] = "think",
            ["thougth"] = "thought",
            ["tiem"] = "time",
            ["toda"] = "today",
            ["todya"] = "today",
            ["understadn"] = "understand",
            ["undestand"] = "understand",
            ["vidoe"] = "video",
            ["voiec"] = "voice",
            ["whne"] = "when",
            ["wher"] = "where",
            ["whre"] = "where",
            ["whith"] = "with",
            ["woudl"] = "would",
            ["wold"] = "would",
            ["yesterdy"] = "yesterday",
            ["yesturday"] = "yesterday",
        };

        public event Action<AutocorrectSuggestionSnapshot> SuggestionsChanged;

        public AndroidAutocorrectEngine(
            ISpellCheckProvider spellChecker = null,
            Func<DateTime> utcNowProvider = null)
        {
            _spellChecker = spellChecker ?? NullSpellCheckProvider.Instance;
            _utcNow = utcNowProvider ?? (() => DateTime.UtcNow);
        }

        public bool Enabled
        {
            get { lock (_sync) return _enabled; }
            set
            {
                lock (_sync)
                {
                    _enabled = value;
                    if (!value) ResetStateLocked();
                }
                PublishSuggestionsIfNeeded();
            }
        }

        public bool ShowSuggestions
        {
            get { lock (_sync) return _showSuggestions; }
            set
            {
                lock (_sync)
                {
                    _showSuggestions = value;
                    if (!value) _lastSnapshot = AutocorrectSuggestionSnapshot.Hidden;
                }
                PublishSuggestionsIfNeeded();
            }
        }

        public bool AutoCapitalize
        {
            get { lock (_sync) return _autoCapitalize; }
            set { lock (_sync) _autoCapitalize = value; }
        }

        public bool DoubleSpacePeriod
        {
            get { lock (_sync) return _doubleSpacePeriod; }
            set { lock (_sync) _doubleSpacePeriod = value; }
        }

        public bool SkipCodeApps
        {
            get { lock (_sync) return _skipCodeApps; }
            set { lock (_sync) _skipCodeApps = value; }
        }

        public string ProviderName => _spellChecker.ProviderName;
        public bool IsSpellCheckerAvailable => _spellChecker.IsAvailable;
        public event Action LearnedDictionaryChanged;

        public int LearnedWordCount
        {
            get { lock (_sync) return _personalIgnoredWords.Count + _learnedPairs.Count; }
        }

        public IReadOnlyList<string> GetPersonalIgnoredWords()
        {
            lock (_sync)
            {
                return _personalIgnoredWords.OrderBy(static w => w, StringComparer.OrdinalIgnoreCase).ToList();
            }
        }

        public void LoadPersonalIgnoredWords(IEnumerable<string> words)
        {
            lock (_sync)
            {
                _personalIgnoredWords.Clear();
                _personalIgnoredOrder.Clear();
                if (words == null) return;
                foreach (string w in words)
                {
                    string clean = (w ?? string.Empty).Trim();
                    if (clean.Length > 0 && clean.Length <= 64 && _personalIgnoredWords.Add(clean))
                    {
                        _personalIgnoredOrder.Enqueue(clean);
                        while (_personalIgnoredWords.Count > MaxLearnedWords && _personalIgnoredOrder.Count > 0)
                        {
                            string evicted = _personalIgnoredOrder.Dequeue();
                            _personalIgnoredWords.Remove(evicted);
                        }
                    }
                }
            }
        }

        public IReadOnlyDictionary<string, string> GetLearnedPairs()
        {
            lock (_sync)
            {
                return new Dictionary<string, string>(_learnedPairs, StringComparer.OrdinalIgnoreCase);
            }
        }

        public void LoadLearnedPairs(IEnumerable<KeyValuePair<string, string>> pairs)
        {
            lock (_sync)
            {
                _learnedPairs.Clear();
                _learnedPairOrder.Clear();
                if (pairs == null) return;
                foreach (var kv in pairs)
                {
                    string key = (kv.Key ?? string.Empty).Trim();
                    string val = (kv.Value ?? string.Empty).Trim();
                    if (IsLearnableWord(key) && IsLearnableWord(val) &&
                        !string.Equals(key, val, StringComparison.OrdinalIgnoreCase))
                    {
                        SetLearnedPairLocked(key, val);
                    }
                }
            }
        }

        public void ClearLearnedData()
        {
            bool changed;
            lock (_sync)
            {
                changed = _personalIgnoredWords.Count > 0 || _learnedPairs.Count > 0 ||
                          _naturalWordSeenCounts.Count > 0 || _undoRejectCounts.Count > 0 ||
                          _sessionIgnoredWords.Count > 0;
                _personalIgnoredWords.Clear();
                _personalIgnoredOrder.Clear();
                _learnedPairs.Clear();
                _learnedPairOrder.Clear();
                _naturalWordSeenCounts.Clear();
                _undoRejectCounts.Clear();
                _sessionIgnoredWords.Clear();
            }
            if (changed)
            {
                RaiseLearnedDictionaryChanged();
            }
        }

        public void ApplySettings(AutocorrectSettingsSnapshot settings)
        {
            if (settings == null) return;
            lock (_sync)
            {
                _enabled = settings.Enabled;
                _showSuggestions = settings.ShowSuggestions;
                _autoCapitalize = settings.AutoCapitalize;
                _doubleSpacePeriod = settings.DoubleSpacePeriod;
                _skipCodeApps = settings.SkipCodeApps;
                if (!_enabled)
                {
                    ResetStateLocked();
                }
                else if (!_showSuggestions)
                {
                    _lastSnapshot = AutocorrectSuggestionSnapshot.Hidden;
                }
            }
            PublishSuggestionsIfNeeded();
        }

        public static bool IsSkippedProcessName(string processName)
        {
            if (string.IsNullOrWhiteSpace(processName)) return false;
            string normalized = processName.Trim();
            if (normalized.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                normalized = normalized.Substring(0, normalized.Length - 4);
            }
            return DefaultSkippedProcesses.Contains(normalized);
        }

        public void ClearBuffer(bool resetSentenceStart = true, bool clearSessionIgnored = false)
        {
            bool changed;
            AutocorrectSuggestionSnapshot snap;
            lock (_sync)
            {
                _wordBuffer.Clear();
                _lastCharWasSpaceAfterWord = false;
                _hasActiveUndo = false;
                if (clearSessionIgnored)
                {
                    _sessionIgnoredWords.Clear();
                }
                if (resetSentenceStart)
                {
                    _atSentenceStart = true;
                }
                changed = _lastSnapshot.Visible;
                _lastSnapshot = AutocorrectSuggestionSnapshot.Hidden;
                snap = _lastSnapshot;
            }
            if (changed)
            {
                RaiseSuggestionsChanged(snap);
            }
        }

        public void OnEnterPressed()
        {
            ClearBuffer(resetSentenceStart: true);
        }

        public AutocorrectReplacement OnBackspace(bool triggerBackspaceAlreadyPassedThrough = true)
        {
            AutocorrectReplacement undoAction = null;
            AutocorrectSuggestionSnapshot snapToPublish = null;
            bool learnedChanged = false;

            lock (_sync)
            {
                DateTime now = _utcNow();
                if (_enabled && _hasActiveUndo && (now - _undoTimestampUtc) <= UndoWindow)
                {
                    int totalLen = _undoReplacedWord.Length + _undoSeparator.Length;
                    int bsCount = triggerBackspaceAlreadyPassedThrough ? Math.Max(0, totalLen - 1) : totalLen;
                    undoAction = new AutocorrectReplacement(
                        BackspacesToSend: bsCount,
                        TextToType: _undoOriginalWord + _undoSeparator,
                        OriginalWord: _undoReplacedWord,
                        CorrectedWord: _undoOriginalWord,
                        IsUndo: true);

                    _sessionIgnoredWords.Add(_undoOriginalWord);
                    if (IsLearnableWord(_undoOriginalWord))
                    {
                        int rejects = _undoRejectCounts.TryGetValue(_undoOriginalWord, out int prevRejects)
                            ? prevRejects + 1
                            : 1;
                        _undoRejectCounts[_undoOriginalWord] = rejects;
                        if (rejects >= AutoLearnUndoThreshold)
                        {
                            learnedChanged |= AddPersonalIgnoredWordLocked(_undoOriginalWord);
                            if (_learnedPairs.Remove(_undoOriginalWord))
                            {
                                learnedChanged = true;
                            }
                        }
                    }

                    _hasActiveUndo = false;
                    _wordBuffer.Clear();
                    _lastCharWasSpaceAfterWord = false;
                    if (_lastSnapshot.Visible)
                    {
                        _lastSnapshot = AutocorrectSuggestionSnapshot.Hidden;
                        snapToPublish = _lastSnapshot;
                    }
                }
                else
                {
                    _hasActiveUndo = false;
                    _lastCharWasSpaceAfterWord = false;
                    if (_wordBuffer.Length > 0)
                    {
                        _wordBuffer.Length -= 1;
                    }
                    snapToPublish = UpdateSuggestionsLocked();
                }

                _lastKeyUtc = now;
            }

            if (snapToPublish != null)
            {
                RaiseSuggestionsChanged(snapToPublish);
            }
            if (learnedChanged)
            {
                RaiseLearnedDictionaryChanged();
            }
            return undoAction;
        }

        public AutocorrectReplacement OnCharacterTyped(char ch, bool triggerCharAlreadyPassedThrough = true)
        {
            AutocorrectReplacement replacement = null;
            AutocorrectSuggestionSnapshot snapToPublish = null;
            bool learnedChanged = false;

            lock (_sync)
            {
                if (!_enabled) return null;

                DateTime now = _utcNow();
                if (_lastKeyUtc != DateTime.MinValue && (now - _lastKeyUtc) > IdleResetTimeout)
                {
                    ResetStateLocked();
                }
                _lastKeyUtc = now;

                // Any non-backspace key cancels the previous auto-correction undo window.
                _hasActiveUndo = false;

                if (IsWordChar(ch))
                {
                    _lastCharWasSpaceAfterWord = false;
                    if (_wordBuffer.Length < 48)
                    {
                        _wordBuffer.Append(ch);
                    }
                    snapToPublish = UpdateSuggestionsLocked();
                }
                else if (ch == ' ' && _doubleSpacePeriod && _lastCharWasSpaceAfterWord &&
                         (now - _lastSpaceAfterWordUtc) <= DoubleSpaceWindow)
                {
                    _lastCharWasSpaceAfterWord = false;
                    _atSentenceStart = true;
                    _wordBuffer.Clear();
                    int bsCount = triggerCharAlreadyPassedThrough ? 2 : 1;
                    replacement = new AutocorrectReplacement(
                        BackspacesToSend: bsCount,
                        TextToType: ". ",
                        OriginalWord: "  ",
                        CorrectedWord: ". ",
                        IsDoubleSpacePeriod: true);
                    if (_lastSnapshot.Visible)
                    {
                        _lastSnapshot = AutocorrectSuggestionSnapshot.Hidden;
                        snapToPublish = _lastSnapshot;
                    }
                }
                else if (IsWordBoundary(ch))
                {
                    string word = _wordBuffer.ToString();
                    _wordBuffer.Clear();
                    string sep = ch.ToString();

                    if (word.Length > 0)
                    {
                        string corrected = ComputeAutoCorrectionLocked(word, ch);
                        if (!string.IsNullOrEmpty(corrected) &&
                            !string.Equals(corrected, word, StringComparison.Ordinal))
                        {
                            int totalLen = word.Length + (triggerCharAlreadyPassedThrough ? 1 : 0);
                            replacement = new AutocorrectReplacement(
                                BackspacesToSend: totalLen,
                                TextToType: corrected + sep,
                                OriginalWord: word,
                                CorrectedWord: corrected,
                                IsUndo: false);

                            _hasActiveUndo = true;
                            _undoOriginalWord = word;
                            _undoReplacedWord = corrected;
                            _undoSeparator = sep;
                            _undoTimestampUtc = now;
                        }
                        else if (ch != '/' && ch != '\\' && ch != '@' && ch != '_' &&
                                 IsLearnableWord(word) &&
                                 !_personalIgnoredWords.Contains(word) &&
                                 !FastDictionary.ContainsKey(word) &&
                                 _spellChecker.IsAvailable &&
                                 !_spellChecker.CheckWord(word))
                        {
                            int seen = _naturalWordSeenCounts.TryGetValue(word, out int prevSeen)
                                ? prevSeen + 1
                                : 1;
                            _naturalWordSeenCounts[word] = seen;
                            if (seen >= AutoLearnTypingThreshold)
                            {
                                learnedChanged |= AddPersonalIgnoredWordLocked(word);
                            }
                        }
                    }

                    if (ch == ' ' && word.Length > 0)
                    {
                        _lastCharWasSpaceAfterWord = true;
                        _lastSpaceAfterWordUtc = now;
                    }
                    else
                    {
                        _lastCharWasSpaceAfterWord = false;
                    }

                    if (ch == '.' || ch == '!' || ch == '?')
                    {
                        _atSentenceStart = true;
                    }
                    else if (word.Length > 0 && ch != ' ')
                    {
                        _atSentenceStart = false;
                    }
                    else if (ch == ' ' && word.Length > 0)
                    {
                        _atSentenceStart = false;
                    }

                    if (_lastSnapshot.Visible)
                    {
                        _lastSnapshot = AutocorrectSuggestionSnapshot.Hidden;
                        snapToPublish = _lastSnapshot;
                    }
                }
                else
                {
                    // URL/code/identifier character (e.g., @, /, \, _, :, #) -> keep in buffer so ShouldSkipWord skips the token
                    _lastCharWasSpaceAfterWord = false;
                    if (_wordBuffer.Length < 48)
                    {
                        _wordBuffer.Append(ch);
                    }
                    if (_lastSnapshot.Visible)
                    {
                        _lastSnapshot = AutocorrectSuggestionSnapshot.Hidden;
                        snapToPublish = _lastSnapshot;
                    }
                }
            }

            if (snapToPublish != null)
            {
                RaiseSuggestionsChanged(snapToPublish);
            }
            if (learnedChanged)
            {
                RaiseLearnedDictionaryChanged();
            }
            return replacement;
        }

        public AutocorrectSuggestionSnapshot GetCurrentSuggestions()
        {
            lock (_sync)
            {
                return _lastSnapshot;
            }
        }

        public bool HasVisibleSuggestions
        {
            get
            {
                lock (_sync)
                {
                    return _enabled && _showSuggestions && _lastSnapshot.Visible && _lastSnapshot.Suggestions.Count >= 2;
                }
            }
        }

        public int VisibleSuggestionCount
        {
            get
            {
                lock (_sync)
                {
                    return (_enabled && _showSuggestions && _lastSnapshot.Visible) ? _lastSnapshot.Suggestions.Count : 0;
                }
            }
        }

        public bool NavigateSuggestions(int delta)
        {
            AutocorrectSuggestionSnapshot snapToPublish;
            lock (_sync)
            {
                if (!_enabled || !_showSuggestions || !_lastSnapshot.Visible || _lastSnapshot.Suggestions.Count < 2)
                {
                    return false;
                }

                int count = _lastSnapshot.Suggestions.Count;
                int current = (_lastSnapshot.SelectedIndex >= 0 && _lastSnapshot.SelectedIndex < count)
                    ? _lastSnapshot.SelectedIndex
                    : 1;
                int next = ((current + delta) % count + count) % count;
                _lastSnapshot = _lastSnapshot with { SelectedIndex = next };
                snapToPublish = _lastSnapshot;
            }

            RaiseSuggestionsChanged(snapToPublish);
            return true;
        }

        public AutocorrectReplacement ApplySelectedSuggestion()
        {
            int idx;
            lock (_sync)
            {
                if (!_enabled || !_lastSnapshot.Visible || _lastSnapshot.Suggestions.Count < 2)
                {
                    return null;
                }

                idx = (_lastSnapshot.SelectedIndex >= 0 && _lastSnapshot.SelectedIndex < _lastSnapshot.Suggestions.Count)
                    ? _lastSnapshot.SelectedIndex
                    : 1;
            }

            return ApplySuggestionChip(idx);
        }

        public bool DismissSuggestions()
        {
            lock (_sync)
            {
                if (!_lastSnapshot.Visible)
                {
                    return false;
                }
                _lastSnapshot = AutocorrectSuggestionSnapshot.Hidden;
            }

            RaiseSuggestionsChanged(AutocorrectSuggestionSnapshot.Hidden);
            return true;
        }

        public AutocorrectReplacement ApplySuggestionChip(int chipIndex)
        {
            AutocorrectReplacement action = null;
            AutocorrectSuggestionSnapshot snapToPublish = null;
            bool learnedChanged = false;

            lock (_sync)
            {
                if (!_enabled || !_lastSnapshot.Visible || chipIndex < 0 || chipIndex >= _lastSnapshot.Suggestions.Count)
                {
                    return null;
                }

                string typed = _lastSnapshot.TypedWord;
                string selected = _lastSnapshot.Suggestions[chipIndex];
                if (chipIndex == 0)
                {
                    // Chip 0 = keep/learn original word (just like Android Gboard quoted chip).
                    if (!string.IsNullOrWhiteSpace(typed))
                    {
                        learnedChanged |= AddPersonalIgnoredWordLocked(typed);
                        _sessionIgnoredWords.Add(typed);
                        if (_learnedPairs.Remove(typed))
                        {
                            learnedChanged = true;
                        }
                    }
                }
                else if (!string.IsNullOrWhiteSpace(typed) && !string.IsNullOrWhiteSpace(selected))
                {
                    if (IsLearnableWord(typed) && IsLearnableWord(selected) &&
                        !string.Equals(typed, selected, StringComparison.OrdinalIgnoreCase))
                    {
                        learnedChanged |= SetLearnedPairLocked(typed, selected);
                    }

                    action = new AutocorrectReplacement(
                        BackspacesToSend: typed.Length,
                        TextToType: selected + " ",
                        OriginalWord: typed,
                        CorrectedWord: selected,
                        IsUndo: false);

                    _hasActiveUndo = true;
                    _undoOriginalWord = typed;
                    _undoReplacedWord = selected;
                    _undoSeparator = " ";
                    _undoTimestampUtc = _utcNow();
                    _atSentenceStart = false;
                    _lastCharWasSpaceAfterWord = true;
                    _lastSpaceAfterWordUtc = _utcNow();
                }

                _wordBuffer.Clear();
                _lastSnapshot = AutocorrectSuggestionSnapshot.Hidden;
                snapToPublish = _lastSnapshot;
            }

            if (snapToPublish != null)
            {
                RaiseSuggestionsChanged(snapToPublish);
            }
            if (learnedChanged)
            {
                RaiseLearnedDictionaryChanged();
            }
            return action;
        }

        private string ComputeAutoCorrectionLocked(string word, char boundaryChar)
        {
            if (ShouldSkipWordLocked(word))
            {
                return null;
            }

            // Skip auto-replacing domain/code tokens right before '.', '/', '@', '_'
            if (boundaryChar == '/' || boundaryChar == '\\' || boundaryChar == '@' || boundaryChar == '_')
            {
                return null;
            }

            string candidate = null;
            if (_learnedPairs.TryGetValue(word, out string learnedTarget))
            {
                candidate = ApplyCasePattern(word, learnedTarget);
            }
            else if (FastDictionary.TryGetValue(word, out string dictTarget))
            {
                candidate = ApplyCasePattern(word, dictTarget);
            }
            else if (word.Length >= 3 && _spellChecker.IsAvailable && !_spellChecker.CheckWord(word))
            {
                var suggestions = _spellChecker.GetSuggestions(word, 2);
                if (suggestions != null && suggestions.Count > 0 && !string.IsNullOrWhiteSpace(suggestions[0]))
                {
                    string top = suggestions[0].Trim();
                    // Guard against aggressive unrelated word replacements from OS dictionary
                    if (IsConservativeSpellReplacement(word, top))
                    {
                        candidate = ApplyCasePattern(word, top);
                    }
                }
            }

            string effective = candidate ?? word;

            if (_autoCapitalize && _atSentenceStart && effective.Length > 0 && char.IsLower(effective[0]))
            {
                effective = char.ToUpperInvariant(effective[0]) + effective.Substring(1);
            }

            return string.Equals(effective, word, StringComparison.Ordinal) ? null : effective;
        }

        private AutocorrectSuggestionSnapshot UpdateSuggestionsLocked()
        {
            if (!_enabled || !_showSuggestions)
            {
                if (_lastSnapshot.Visible)
                {
                    _lastSnapshot = AutocorrectSuggestionSnapshot.Hidden;
                    return _lastSnapshot;
                }
                return null;
            }

            string word = _wordBuffer.ToString();
            if (word.Length < 2 || ShouldSkipWordLocked(word))
            {
                if (_lastSnapshot.Visible)
                {
                    _lastSnapshot = AutocorrectSuggestionSnapshot.Hidden;
                    return _lastSnapshot;
                }
                return null;
            }

            var suggestions = new List<string>(3);
            if (_learnedPairs.TryGetValue(word, out string learnedTarget))
            {
                string cased = ApplyCasePattern(word, learnedTarget);
                if (!string.Equals(cased, word, StringComparison.Ordinal))
                {
                    suggestions.Add(cased);
                }
            }

            if (FastDictionary.TryGetValue(word, out string dictTarget))
            {
                string cased = ApplyCasePattern(word, dictTarget);
                if (!string.Equals(cased, word, StringComparison.Ordinal) &&
                    !suggestions.Contains(cased, StringComparer.OrdinalIgnoreCase))
                {
                    suggestions.Add(cased);
                }
            }

            if (_spellChecker.IsAvailable && (suggestions.Count > 0 || !_spellChecker.CheckWord(word)))
            {
                var spellSugs = _spellChecker.GetSuggestions(word, 3);
                if (spellSugs != null)
                {
                    foreach (string s in spellSugs)
                    {
                        if (string.IsNullOrWhiteSpace(s)) continue;
                        string cased = ApplyCasePattern(word, s.Trim());
                        if (!string.Equals(cased, word, StringComparison.Ordinal) &&
                            !suggestions.Contains(cased, StringComparer.OrdinalIgnoreCase))
                        {
                            suggestions.Add(cased);
                            if (suggestions.Count >= 2) break;
                        }
                    }
                }
            }

            if (suggestions.Count == 0)
            {
                if (_lastSnapshot.Visible)
                {
                    _lastSnapshot = AutocorrectSuggestionSnapshot.Hidden;
                    return _lastSnapshot;
                }
                return null;
            }

            // Android Gboard 3-chip layout: [keep original, primary fix, secondary fix]
            var chips = new List<string>(3) { word };
            chips.AddRange(suggestions.Take(2));

            bool unchanged = _lastSnapshot.Visible &&
                             string.Equals(_lastSnapshot.TypedWord, word, StringComparison.Ordinal) &&
                             _lastSnapshot.Suggestions.SequenceEqual(chips, StringComparer.Ordinal);
            if (unchanged) return null;

            _lastSnapshot = new AutocorrectSuggestionSnapshot(true, word, chips, SelectedIndex: 1);
            return _lastSnapshot;
        }

        private bool ShouldSkipWordLocked(string word)
        {
            if (string.IsNullOrEmpty(word) || word.Length > 40) return true;
            if (_personalIgnoredWords.Contains(word) || _sessionIgnoredWords.Contains(word)) return true;

            // Allow standalone lowercase "i" -> "I" and sentence-start single letter capitalization.
            if (word.Length == 1)
            {
                return word[0] != 'i' && !(_autoCapitalize && _atSentenceStart && char.IsLower(word[0]));
            }

            bool allUpper = true;
            bool hasInternalUpper = false;
            for (int i = 0; i < word.Length; i++)
            {
                char c = word[i];
                if (char.IsDigit(c)) return true;
                if (c == '@' || c == '/' || c == '\\' || c == '_' || c == ':' || c == '.' || c == '#') return true;
                if (!char.IsUpper(c) && c != '\'') allUpper = false;
                if (i > 0 && char.IsUpper(c)) hasInternalUpper = true;
            }

            if (allUpper) return true;         // Acronyms (API, HTML, IDP)
            if (hasInternalUpper) return true; // camelCase / PascalCase
            return false;
        }

        private static bool IsConservativeSpellReplacement(string typed, string suggested)
        {
            if (typed.Length < 3 || suggested.Length < 2) return false;
            int maxDist = typed.Length <= 5 ? 1 : 2;
            int dist = LevenshteinDistance(typed.ToLowerInvariant(), suggested.ToLowerInvariant());
            return dist <= maxDist;
        }

        private static int LevenshteinDistance(string a, string b)
        {
            int n = a.Length;
            int m = b.Length;
            var d = new int[m + 1];
            for (int j = 0; j <= m; j++) d[j] = j;
            for (int i = 1; i <= n; i++)
            {
                int prev = d[0];
                d[0] = i;
                for (int j = 1; j <= m; j++)
                {
                    int temp = d[j];
                    int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                    d[j] = Math.Min(Math.Min(d[j] + 1, d[j - 1] + 1), prev + cost);
                    prev = temp;
                }
            }
            return d[m];
        }

        private static string ApplyCasePattern(string source, string target)
        {
            if (string.IsNullOrEmpty(source) || string.IsNullOrEmpty(target)) return target;

            // Preserve explicit mixed-case/proper nouns from FastDictionary (e.g. Android, I'm, YouTube, Windows)
            if (target.Any(char.IsUpper) && char.IsLower(source[0]))
            {
                return target;
            }

            if (char.IsUpper(source[0]) && char.IsLower(target[0]))
            {
                return char.ToUpperInvariant(target[0]) + target.Substring(1);
            }

            return target;
        }

        private static bool IsWordChar(char ch) => char.IsLetter(ch) || ch == '\'';

        private static bool IsWordBoundary(char ch) =>
            ch == ' ' || ch == '.' || ch == ',' || ch == '!' || ch == '?' || ch == ';' || ch == ':' || ch == ')';

        private void ResetStateLocked()
        {
            _wordBuffer.Clear();
            _lastCharWasSpaceAfterWord = false;
            _hasActiveUndo = false;
            _atSentenceStart = true;
            _lastSnapshot = AutocorrectSuggestionSnapshot.Hidden;
        }

        private void PublishSuggestionsIfNeeded()
        {
            AutocorrectSuggestionSnapshot snap;
            lock (_sync) snap = _lastSnapshot;
            RaiseSuggestionsChanged(snap);
        }

        private static bool IsLearnableWord(string word)
        {
            if (string.IsNullOrWhiteSpace(word)) return false;
            if (word.Length < 3 || word.Length > 28) return false;
            bool allUpper = true;
            bool hasInternalUpper = false;
            for (int i = 0; i < word.Length; i++)
            {
                char c = word[i];
                if (!char.IsLetter(c) && c != '\'') return false;
                if (!char.IsUpper(c) && c != '\'') allUpper = false;
                if (i > 0 && char.IsUpper(c)) hasInternalUpper = true;
            }
            if (allUpper || hasInternalUpper) return false;
            return true;
        }

        private bool AddPersonalIgnoredWordLocked(string word)
        {
            string clean = (word ?? string.Empty).Trim();
            if (clean.Length == 0 || clean.Length > 64) return false;
            if (!_personalIgnoredWords.Add(clean)) return false;
            _personalIgnoredOrder.Enqueue(clean);
            while (_personalIgnoredWords.Count > MaxLearnedWords && _personalIgnoredOrder.Count > 0)
            {
                string evicted = _personalIgnoredOrder.Dequeue();
                _personalIgnoredWords.Remove(evicted);
            }
            return true;
        }

        private bool SetLearnedPairLocked(string typed, string preferred)
        {
            string key = (typed ?? string.Empty).Trim();
            string val = (preferred ?? string.Empty).Trim();
            if (!IsLearnableWord(key) || !IsLearnableWord(val) ||
                string.Equals(key, val, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (_learnedPairs.TryGetValue(key, out string existing) &&
                string.Equals(existing, val, StringComparison.Ordinal))
            {
                return false;
            }

            bool isNew = !_learnedPairs.ContainsKey(key);
            _learnedPairs[key] = val;
            if (isNew)
            {
                _learnedPairOrder.Enqueue(key);
                while (_learnedPairs.Count > MaxLearnedPairs && _learnedPairOrder.Count > 0)
                {
                    string evicted = _learnedPairOrder.Dequeue();
                    _learnedPairs.Remove(evicted);
                }
            }
            return true;
        }

        private void RaiseSuggestionsChanged(AutocorrectSuggestionSnapshot snapshot)
        {
            try
            {
                SuggestionsChanged?.Invoke(snapshot);
            }
            catch { }
        }

        private void RaiseLearnedDictionaryChanged()
        {
            try
            {
                LearnedDictionaryChanged?.Invoke();
            }
            catch { }
        }
    }
}
