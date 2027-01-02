using System;
using System.Collections.Generic;
using System.Text.Json;
using IslandOS.UI;
using Xunit;

namespace IslandOS.Tests
{
    public sealed class AndroidAutocorrectEngineTests
    {
        private sealed class FakeSpellChecker : ISpellCheckProvider
        {
            private readonly Dictionary<string, string[]> _suggestions;

            public FakeSpellChecker(Dictionary<string, string[]> suggestions)
            {
                _suggestions = new Dictionary<string, string[]>(suggestions, StringComparer.OrdinalIgnoreCase);
            }

            public bool IsAvailable => true;
            public string ProviderName => "Fake Spellcheck";
            public bool CheckWord(string word) => !_suggestions.ContainsKey(word);

            public IReadOnlyList<string> GetSuggestions(string word, int maxSuggestions = 3)
            {
                if (_suggestions.TryGetValue(word, out string[] arr))
                {
                    var list = new List<string>();
                    for (int i = 0; i < arr.Length && i < maxSuggestions; i++) list.Add(arr[i]);
                    return list;
                }
                return Array.Empty<string>();
            }
        }

        private static AutocorrectReplacement TypeWord(AndroidAutocorrectEngine engine, string text)
        {
            AutocorrectReplacement last = null;
            foreach (char ch in text)
            {
                var rep = engine.OnCharacterTyped(ch, triggerCharAlreadyPassedThrough: true);
                if (rep != null) last = rep;
            }
            return last;
        }

        [Theory]
        [InlineData("dont ", "don't ", 5)]
        [InlineData("cant ", "can't ", 5)]
        [InlineData("wont ", "won't ", 5)]
        [InlineData("im ", "I'm ", 3)]
        [InlineData("ive ", "I've ", 4)]
        [InlineData("youre ", "you're ", 6)]
        [InlineData("teh ", "the ", 4)]
        [InlineData("recieve ", "receive ", 8)]
        [InlineData("andriod ", "Android ", 8)]
        [InlineData("rember ", "remember ", 7)]
        [InlineData("becuase ", "because ", 8)]
        public void AutoCorrectsCommonTyposAndContractions(string input, string expectedText, int expectedBackspaces)
        {
            var engine = new AndroidAutocorrectEngine { AutoCapitalize = false };
            var rep = TypeWord(engine, input);

            Assert.NotNull(rep);
            Assert.False(rep.IsUndo);
            Assert.Equal(expectedBackspaces, rep.BackspacesToSend);
            Assert.Equal(expectedText, rep.TextToType);
        }

        [Fact]
        public void PreservesTitleCaseAndAutoCapitalizesSentenceStartsAndStandaloneI()
        {
            var engine = new AndroidAutocorrectEngine { AutoCapitalize = true };

            var first = TypeWord(engine, "hello ");
            Assert.NotNull(first);
            Assert.Equal("Hello ", first.TextToType);

            var pronoun = TypeWord(engine, "i ");
            Assert.NotNull(pronoun);
            Assert.Equal("I ", pronoun.TextToType);

            // Second word mid-sentence stays lowercase.
            var mid = TypeWord(engine, "know ");
            Assert.Null(mid);

            // Sentence terminator re-arms auto-cap.
            Assert.Null(engine.OnCharacterTyped('t'));
            engine.OnEnterPressed();
            var afterEnter = TypeWord(engine, "dont ");
            Assert.NotNull(afterEnter);
            Assert.Equal("Don't ", afterEnter.TextToType);
        }

        [Fact]
        public void DoubleSpaceInsertsPeriodAndArmsSentenceStartCapitalization()
        {
            var now = new DateTime(2027, 1, 2, 12, 0, 0, DateTimeKind.Utc);
            var engine = new AndroidAutocorrectEngine(utcNowProvider: () => now)
            {
                AutoCapitalize = true,
                DoubleSpacePeriod = true
            };

            TypeWord(engine, "Hello ");
            now = now.AddMilliseconds(300);
            var rep = engine.OnCharacterTyped(' ', triggerCharAlreadyPassedThrough: true);

            Assert.NotNull(rep);
            Assert.True(rep.IsDoubleSpacePeriod);
            Assert.Equal(2, rep.BackspacesToSend);
            Assert.Equal(". ", rep.TextToType);

            var nextWord = TypeWord(engine, "world ");
            Assert.NotNull(nextWord);
            Assert.Equal("World ", nextWord.TextToType);
        }

        [Fact]
        public void BackspaceAfterAutoCorrectionUndoesAndSessionIgnoresWord()
        {
            var now = new DateTime(2027, 1, 2, 12, 0, 0, DateTimeKind.Utc);
            var engine = new AndroidAutocorrectEngine(utcNowProvider: () => now)
            {
                AutoCapitalize = false
            };

            var fix = TypeWord(engine, "teh ");
            Assert.NotNull(fix);
            Assert.Equal("the ", fix.TextToType);

            now = now.AddMilliseconds(400);
            var undo = engine.OnBackspace(triggerBackspaceAlreadyPassedThrough: true);
            Assert.NotNull(undo);
            Assert.True(undo.IsUndo);
            Assert.Equal(3, undo.BackspacesToSend); // "the " length 4 minus 1 already passed through
            Assert.Equal("teh ", undo.TextToType);

            // Typing the undone word again in the same session must NOT re-correct it.
            var retry = TypeWord(engine, "teh ");
            Assert.Null(retry);
        }

        [Fact]
        public void SmartSkipsUrlsEmailsDigitsIdentifiersAcronymsAndCodeProcesses()
        {
            var engine = new AndroidAutocorrectEngine { AutoCapitalize = false };

            Assert.Null(TypeWord(engine, "user@gmail.com "));
            Assert.Null(TypeWord(engine, "snake_case "));
            Assert.Null(TypeWord(engine, "camelCase "));
            Assert.Null(TypeWord(engine, "API "));
            Assert.Null(TypeWord(engine, "v2 "));
            Assert.Null(TypeWord(engine, "https://example.com "));

            Assert.True(AndroidAutocorrectEngine.IsSkippedProcessName("Code.exe"));
            Assert.True(AndroidAutocorrectEngine.IsSkippedProcessName("WindowsTerminal"));
            Assert.True(AndroidAutocorrectEngine.IsSkippedProcessName("pwsh"));
            Assert.True(AndroidAutocorrectEngine.IsSkippedProcessName("windsurf"));
            Assert.False(AndroidAutocorrectEngine.IsSkippedProcessName("notepad"));
            Assert.False(AndroidAutocorrectEngine.IsSkippedProcessName("chrome"));
        }

        [Fact]
        public void SpellCheckerProvidesConservativeFixesAndThreeChipSuggestions()
        {
            var spell = new FakeSpellChecker(new Dictionary<string, string[]>
            {
                ["speling"] = new[] { "spelling", "peeling", "spieling" },
                ["xyzzzzz"] = new[] { "apples" } // edit distance too large -> do NOT auto-replace
            });

            var engine = new AndroidAutocorrectEngine(spell) { AutoCapitalize = false, ShowSuggestions = true };
            AutocorrectSuggestionSnapshot latest = null;
            engine.SuggestionsChanged += snap => latest = snap;

            TypeWord(engine, "speling");
            Assert.NotNull(latest);
            Assert.True(latest.Visible);
            Assert.Equal("speling", latest.TypedWord);
            Assert.Equal(new[] { "speling", "spelling", "peeling" }, latest.Suggestions);

            // Clicking Chip 1 applies primary suggestion and replaces typed word.
            var chipAction = engine.ApplySuggestionChip(1);
            Assert.NotNull(chipAction);
            Assert.Equal(7, chipAction.BackspacesToSend);
            Assert.Equal("spelling ", chipAction.TextToType);

            // Clicking Chip 0 keeps & learns the typed word.
            TypeWord(engine, "speling");
            Assert.Null(engine.ApplySuggestionChip(0));
            Assert.Contains("speling", engine.GetPersonalIgnoredWords());
            Assert.Null(TypeWord(engine, "speling "));

            // Unrelated OS suggestion far from typed word must NOT auto-replace.
            Assert.Null(TypeWord(engine, "xyzzzzz "));
        }

        [Fact]
        public void PersistedSettingsRoundTripsMicDeviceAndAutocorrectSettings()
        {
            var defaults = new PersistedSettings();
            Assert.Equal(string.Empty, defaults.SelectedMicDeviceId);
            Assert.True(defaults.AutocorrectEnabled);
            Assert.True(defaults.AutocorrectShowSuggestions);
            Assert.True(defaults.AutocorrectAutoCapitalize);
            Assert.True(defaults.AutocorrectDoubleSpacePeriod);
            Assert.True(defaults.AutocorrectSkipCodeApps);

            var custom = new PersistedSettings
            {
                SelectedMicDeviceId = "{0.0.1.00000000}.{abc}",
                AutocorrectEnabled = false,
                AutocorrectShowSuggestions = false,
                AutocorrectAutoCapitalize = false,
                AutocorrectDoubleSpacePeriod = false,
                AutocorrectSkipCodeApps = false,
                AutocorrectIgnoredWords = new List<string> { "IslandOS", "Oladizz" }
            };

            string json = JsonSerializer.Serialize(custom);
            var loaded = JsonSerializer.Deserialize<PersistedSettings>(json);

            Assert.NotNull(loaded);
            Assert.Equal(custom.SelectedMicDeviceId, loaded.SelectedMicDeviceId);
            Assert.False(loaded.AutocorrectEnabled);
            Assert.False(loaded.AutocorrectShowSuggestions);
            Assert.False(loaded.AutocorrectAutoCapitalize);
            Assert.False(loaded.AutocorrectDoubleSpacePeriod);
            Assert.False(loaded.AutocorrectSkipCodeApps);
            Assert.Equal(custom.AutocorrectIgnoredWords, loaded.AutocorrectIgnoredWords);
        }
    }
}
