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
                AutocorrectIgnoredWords = new List<string> { "IslandOS", "Oladizz" },
                AutocorrectLearnedPairs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["speling"] = "spelling",
                    ["wrk"] = "work"
                }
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
            Assert.NotNull(loaded.AutocorrectLearnedPairs);
            Assert.Equal("spelling", loaded.AutocorrectLearnedPairs["speling"]);
            Assert.Equal("work", loaded.AutocorrectLearnedPairs["wrk"]);
        }

        [Fact]
        public void TwoBackspaceUndosAcrossFocusSwitch_AutoLearnsWordPermanently()
        {
            var now = new DateTime(2027, 1, 2, 12, 0, 0, DateTimeKind.Utc);
            var engine = new AndroidAutocorrectEngine(utcNowProvider: () => now)
            {
                AutoCapitalize = false
            };

            int learnedEvents = 0;
            engine.LearnedDictionaryChanged += () => learnedEvents++;

            // First undo: session-ignored only, NOT yet permanently learned.
            var fix1 = TypeWord(engine, "teh ");
            Assert.NotNull(fix1);
            now = now.AddMilliseconds(300);
            var undo1 = engine.OnBackspace(triggerBackspaceAlreadyPassedThrough: true);
            Assert.NotNull(undo1);
            Assert.True(undo1.IsUndo);
            Assert.DoesNotContain("teh", engine.GetPersonalIgnoredWords(), StringComparer.OrdinalIgnoreCase);
            Assert.Equal(0, learnedEvents);

            // Within the same session, it stays suppressed.
            Assert.Null(TypeWord(engine, "teh "));

            // Switch focus/app context -> clears session ignore, keeps undo counter.
            engine.ClearBuffer(resetSentenceStart: true, clearSessionIgnored: true);
            var fix2 = TypeWord(engine, "teh ");
            Assert.NotNull(fix2);
            now = now.AddMilliseconds(300);
            var undo2 = engine.OnBackspace(triggerBackspaceAlreadyPassedThrough: true);
            Assert.NotNull(undo2);
            Assert.True(undo2.IsUndo);

            // Second undo promotes word permanently and fires LearnedDictionaryChanged.
            Assert.Contains("teh", engine.GetPersonalIgnoredWords(), StringComparer.OrdinalIgnoreCase);
            Assert.True(learnedEvents >= 1);

            // Stays ignored even after another focus switch.
            engine.ClearBuffer(resetSentenceStart: true, clearSessionIgnored: true);
            Assert.Null(TypeWord(engine, "teh "));

            // Persists cleanly into a brand-new engine instance.
            var reloaded = new AndroidAutocorrectEngine(utcNowProvider: () => now) { AutoCapitalize = false };
            reloaded.LoadPersonalIgnoredWords(engine.GetPersonalIgnoredWords());
            Assert.Null(TypeWord(reloaded, "teh "));
        }

        [Fact]
        public void ThreeNaturalTypingsOfUnrecognizedCleanWord_AutoLearnsAndSkipsNoise()
        {
            var spell = new FakeSpellChecker(new Dictionary<string, string[]>
            {
                ["oladizz"] = new[] { "odyssey", "ladies" },
                ["API"] = new[] { "apt" },
                ["v2"] = new[] { "vs" }
            });

            var engine = new AndroidAutocorrectEngine(spell) { AutoCapitalize = false };
            int learnedEvents = 0;
            engine.LearnedDictionaryChanged += () => learnedEvents++;

            // 1st and 2nd typing do not yet permanently learn the word.
            Assert.Null(TypeWord(engine, "oladizz "));
            Assert.Null(TypeWord(engine, "oladizz "));
            Assert.DoesNotContain("oladizz", engine.GetPersonalIgnoredWords(), StringComparer.OrdinalIgnoreCase);
            Assert.Equal(0, learnedEvents);

            // 3rd typing promotes "oladizz" permanently.
            Assert.Null(TypeWord(engine, "oladizz "));
            Assert.Contains("oladizz", engine.GetPersonalIgnoredWords(), StringComparer.OrdinalIgnoreCase);
            Assert.Equal(1, learnedEvents);

            // Noise tokens (ALL-CAPS, digits, URLs) must NEVER auto-learn.
            for (int i = 0; i < 4; i++)
            {
                TypeWord(engine, "API ");
                TypeWord(engine, "v2 ");
                TypeWord(engine, "https://example.com ");
            }
            var learned = engine.GetPersonalIgnoredWords();
            Assert.DoesNotContain("API", learned, StringComparer.OrdinalIgnoreCase);
            Assert.DoesNotContain("v2", learned, StringComparer.OrdinalIgnoreCase);
            Assert.DoesNotContain("https://example.com", learned, StringComparer.OrdinalIgnoreCase);
        }

        [Fact]
        public void ChipSelectionLearnsPairAndPrioritizesIt_AndClearLearnedDataResetsAll()
        {
            var spell = new FakeSpellChecker(new Dictionary<string, string[]>
            {
                ["speling"] = new[] { "spelling", "peeling", "spieling" }
            });

            var engine = new AndroidAutocorrectEngine(spell) { AutoCapitalize = false, ShowSuggestions = true };
            int learnedEvents = 0;
            engine.LearnedDictionaryChanged += () => learnedEvents++;

            TypeWord(engine, "speling");
            var chipAction = engine.ApplySuggestionChip(1);
            Assert.NotNull(chipAction);
            Assert.Equal("spelling ", chipAction.TextToType);
            Assert.True(learnedEvents >= 1);

            var pairs = engine.GetLearnedPairs();
            Assert.True(pairs.TryGetValue("speling", out string preferred));
            Assert.Equal("spelling", preferred);
            Assert.Equal(1, engine.LearnedWordCount);

            // Learned pair persists into a fresh engine and takes priority for auto-correction & suggestions.
            var reloaded = new AndroidAutocorrectEngine(spell) { AutoCapitalize = false, ShowSuggestions = true };
            reloaded.LoadLearnedPairs(pairs);
            Assert.Equal(1, reloaded.LearnedWordCount);
            var autoFixed = TypeWord(reloaded, "speling ");
            Assert.NotNull(autoFixed);
            Assert.Equal("spelling ", autoFixed.TextToType);

            AutocorrectSuggestionSnapshot snap = null;
            reloaded.SuggestionsChanged += s => snap = s;
            TypeWord(reloaded, "speling");
            Assert.NotNull(snap);
            Assert.True(snap.Visible);
            Assert.Equal("spelling", snap.Suggestions[1]);

            // ClearLearnedData wipes both ignored words and learned pairs and fires LearnedDictionaryChanged.
            int clearEvents = 0;
            reloaded.LearnedDictionaryChanged += () => clearEvents++;
            reloaded.LoadPersonalIgnoredWords(new[] { "oladizz" });
            Assert.Equal(2, reloaded.LearnedWordCount);

            reloaded.ClearLearnedData();
            Assert.Equal(0, reloaded.LearnedWordCount);
            Assert.Empty(reloaded.GetPersonalIgnoredWords());
            Assert.Empty(reloaded.GetLearnedPairs());
            Assert.True(clearEvents >= 1);
        }

        [Fact]
        public void NavigateSuggestions_CyclesForwardBackwardAndAppliesSelectedChip()
        {
            var spell = new FakeSpellChecker(new Dictionary<string, string[]>
            {
                ["speling"] = new[] { "spelling", "peeling", "spieling" },
                ["teh"] = new[] { "the" }
            });

            var engine = new AndroidAutocorrectEngine(spell) { AutoCapitalize = false, ShowSuggestions = true };
            AutocorrectSuggestionSnapshot latest = null;
            engine.SuggestionsChanged += s => latest = s;

            // Starts on primary suggestion (index 1).
            TypeWord(engine, "speling");
            Assert.True(engine.HasVisibleSuggestions);
            Assert.Equal(3, engine.VisibleSuggestionCount);
            Assert.Equal(1, latest.SelectedIndex);

            // Cycle forward: 1 -> 2 -> 0 -> 1.
            Assert.True(engine.NavigateSuggestions(1));
            Assert.Equal(2, latest.SelectedIndex);
            Assert.True(engine.NavigateSuggestions(1));
            Assert.Equal(0, latest.SelectedIndex);
            Assert.True(engine.NavigateSuggestions(1));
            Assert.Equal(1, latest.SelectedIndex);

            // Cycle backward: 1 -> 0 -> 2 -> 1.
            Assert.True(engine.NavigateSuggestions(-1));
            Assert.Equal(0, latest.SelectedIndex);
            Assert.True(engine.NavigateSuggestions(-1));
            Assert.Equal(2, latest.SelectedIndex);

            // Apply selected chip 2 ("peeling") -> replaces word AND learns pair.
            var rep2 = engine.ApplySelectedSuggestion();
            Assert.NotNull(rep2);
            Assert.Equal("peeling ", rep2.TextToType);
            Assert.Equal("peeling", engine.GetLearnedPairs()["speling"]);

            // Navigate to chip 0 on a 2-chip snapshot (1 -> 0) and apply -> keeps & learns word.
            TypeWord(engine, "teh");
            Assert.Equal(2, engine.VisibleSuggestionCount);
            Assert.True(engine.NavigateSuggestions(1));
            Assert.Equal(0, latest.SelectedIndex);
            Assert.True(engine.NavigateSuggestions(1));
            Assert.Equal(1, latest.SelectedIndex);
            Assert.True(engine.NavigateSuggestions(-1));
            Assert.Equal(0, latest.SelectedIndex);
            Assert.Null(engine.ApplySelectedSuggestion());
            Assert.Contains("teh", engine.GetPersonalIgnoredWords(), StringComparer.OrdinalIgnoreCase);

            // DismissSuggestions hides snapshot and disarms navigation.
            TypeWord(engine, "speling");
            Assert.True(engine.HasVisibleSuggestions);
            Assert.True(engine.DismissSuggestions());
            Assert.False(engine.HasVisibleSuggestions);
            Assert.False(latest.Visible);
            Assert.False(engine.DismissSuggestions());
        }

        [Fact]
        public void EvaluateSuggestionShortcut_MapsZeroConflictShortcutsOnlyWhenBarVisible()
        {
            const uint vkTab = 0x09;
            const uint vkReturn = 0x0D;
            const uint vkEscape = 0x1B;
            const uint vkLeft = 0x25;
            const uint vkRight = 0x27;
            const uint vk1 = 0x31;
            const uint vk2 = 0x32;
            const uint vk3 = 0x33;
            const uint vkNumPad3 = 0x63;
            const uint vkShift = 0x10;
            const uint vkControl = 0x11;
            const uint vkMenu = 0x12;

            // Bar hidden -> nothing intercepted.
            Assert.Equal(AutocorrectSuggestionShortcutKind.None, AutocorrectKeyboardHook.EvaluateSuggestionShortcut(vkTab, false, false, false, false, 0));
            Assert.Equal(AutocorrectSuggestionShortcutKind.None, AutocorrectKeyboardHook.EvaluateSuggestionShortcut(vkEscape, false, false, false, false, 0));
            Assert.Equal(AutocorrectSuggestionShortcutKind.None, AutocorrectKeyboardHook.EvaluateSuggestionShortcut(vkLeft, false, false, true, false, 0));
            Assert.Equal(AutocorrectSuggestionShortcutKind.None, AutocorrectKeyboardHook.EvaluateSuggestionShortcut(vk1, false, false, true, false, 0));

            // Bare modifiers do not clear the bar while preparing a chord.
            Assert.Equal(AutocorrectSuggestionShortcutKind.IgnoreBareModifier, AutocorrectKeyboardHook.EvaluateSuggestionShortcut(vkMenu, false, false, true, false, 3));
            Assert.Equal(AutocorrectSuggestionShortcutKind.IgnoreBareModifier, AutocorrectKeyboardHook.EvaluateSuggestionShortcut(vkShift, true, false, false, false, 3));
            Assert.Equal(AutocorrectSuggestionShortcutKind.IgnoreBareModifier, AutocorrectKeyboardHook.EvaluateSuggestionShortcut(vkControl, false, true, false, false, 3));

            // Direct typing shortcuts.
            Assert.Equal(AutocorrectSuggestionShortcutKind.AcceptSelected, AutocorrectKeyboardHook.EvaluateSuggestionShortcut(vkTab, false, false, false, false, 3));
            Assert.Equal(AutocorrectSuggestionShortcutKind.NavigateNext, AutocorrectKeyboardHook.EvaluateSuggestionShortcut(vkTab, true, false, false, false, 3));
            Assert.Equal(AutocorrectSuggestionShortcutKind.Dismiss, AutocorrectKeyboardHook.EvaluateSuggestionShortcut(vkEscape, false, false, false, false, 3));

            // Alt chords.
            Assert.Equal(AutocorrectSuggestionShortcutKind.NavigatePrev, AutocorrectKeyboardHook.EvaluateSuggestionShortcut(vkLeft, false, false, true, false, 3));
            Assert.Equal(AutocorrectSuggestionShortcutKind.NavigateNext, AutocorrectKeyboardHook.EvaluateSuggestionShortcut(vkRight, false, false, true, false, 3));
            Assert.Equal(AutocorrectSuggestionShortcutKind.AcceptSelected, AutocorrectKeyboardHook.EvaluateSuggestionShortcut(vkReturn, false, false, true, false, 3));
            Assert.Equal(AutocorrectSuggestionShortcutKind.PickChip0, AutocorrectKeyboardHook.EvaluateSuggestionShortcut(vk1, false, false, true, false, 3));
            Assert.Equal(AutocorrectSuggestionShortcutKind.PickChip1, AutocorrectKeyboardHook.EvaluateSuggestionShortcut(vk2, false, false, true, false, 3));
            Assert.Equal(AutocorrectSuggestionShortcutKind.PickChip2, AutocorrectKeyboardHook.EvaluateSuggestionShortcut(vk3, false, false, true, false, 3));
            Assert.Equal(AutocorrectSuggestionShortcutKind.PickChip2, AutocorrectKeyboardHook.EvaluateSuggestionShortcut(vkNumPad3, false, false, true, false, 3));
            Assert.Equal(AutocorrectSuggestionShortcutKind.None, AutocorrectKeyboardHook.EvaluateSuggestionShortcut(vk3, false, false, true, false, 2));

            // Ctrl / Win combos are never intercepted.
            Assert.Equal(AutocorrectSuggestionShortcutKind.None, AutocorrectKeyboardHook.EvaluateSuggestionShortcut(vkTab, false, true, false, false, 3));
            Assert.Equal(AutocorrectSuggestionShortcutKind.None, AutocorrectKeyboardHook.EvaluateSuggestionShortcut(vk1, false, true, false, false, 3));
            Assert.Equal(AutocorrectSuggestionShortcutKind.None, AutocorrectKeyboardHook.EvaluateSuggestionShortcut(vk1, false, false, false, true, 3));
        }
    }
}
