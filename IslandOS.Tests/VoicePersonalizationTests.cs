using System;
using System.IO;
using IslandOS.UI;
using Xunit;

namespace IslandOS.Tests
{
    public sealed class VoicePersonalizationTests
    {
        private static string GetRepoRoot()
        {
            string dir = AppContext.BaseDirectory;
            while (!string.IsNullOrEmpty(dir))
            {
                if (Directory.Exists(Path.Combine(dir, "IslandOS.UI")))
                {
                    return dir;
                }
                dir = Directory.GetParent(dir)?.FullName;
            }
            throw new DirectoryNotFoundException("Could not locate repository root containing IslandOS.UI.");
        }

        [Fact]
        public void ApplyCorrections_ReplacesMultiWordAndSingleWordSafely()
        {
            var profile = VoiceProfile.CreateDefault();
            profile.Corrections["screen shut"] = "screenshot";
            profile.Corrections["wotsapp"] = "whatsapp";

            Assert.Equal("take a screenshot", VoicePersonalizer.ApplyCorrections("take a screen shut", profile));
            Assert.Equal("open whatsapp", VoicePersonalizer.ApplyCorrections("open wotsapp", profile));
            // Must respect word boundaries and not corrupt partial substrings.
            Assert.Equal("screen shutter", VoicePersonalizer.ApplyCorrections("screen shutter", profile));
        }

        [Fact]
        public void RecordRule_ClassifiesCommandsAsAliasesAndWordsAsCorrections()
        {
            var profile = VoiceProfile.CreateDefault();

            VoicePersonalizer.RecordRule(profile, "my browser", "open chrome");
            Assert.True(VoicePersonalizer.TryResolveAlias("please my browser", profile, out string expanded));
            Assert.Equal("open chrome", expanded);
            Assert.False(profile.Corrections.ContainsKey("my browser"));

            VoicePersonalizer.RecordRule(profile, "oladiz", "Oladizz");
            Assert.Equal("Oladizz", profile.Corrections["oladiz"]);
            Assert.False(profile.Aliases.ContainsKey("oladiz"));

            Assert.True(VoicePersonalizer.RemoveRule(profile, "my browser", isAlias: true));
            Assert.False(VoicePersonalizer.TryResolveAlias("my browser", profile, out _));
        }

        [Fact]
        public void TryResolveMacro_MatchesBuiltInMacros()
        {
            var profile = VoiceProfile.CreateDefault();
            Assert.True(VoicePersonalizer.TryResolveMacro("please study mode", profile, out var study));
            Assert.Contains("data guard on", study.Commands);

            Assert.True(VoicePersonalizer.TryResolveMacro("recording mode", profile, out var rec));
            Assert.Contains("captions on", rec.Commands);
        }

        [Fact]
        public void MatchFuzzyCommand_HandlesTyposAndGuardsDestructiveCommands()
        {
            // Close safe typo -> auto-executes
            var safe = VoicePersonalizer.MatchFuzzyCommand("take a screen shut");
            Assert.NotNull(safe);
            Assert.Equal("take a screenshot", safe.CanonicalCommand);
            Assert.False(safe.NeedsConfirmation);

            // Destructive fuzzy match -> ALWAYS requires confirmation
            var destructive = VoicePersonalizer.MatchFuzzyCommand("lok scren");
            Assert.NotNull(destructive);
            Assert.Equal("lock screen", destructive.CanonicalCommand);
            Assert.True(destructive.NeedsConfirmation);
        }

        [Theory]
        [InlineData("please record this", VoiceIntentKind.ActiveWindowAction, "record")]
        [InlineData("can you allow this app", VoiceIntentKind.ActiveWindowAction, "allow")]
        [InlineData("block this", VoiceIntentKind.ActiveWindowAction, "block")]
        [InlineData("Hey Lola, please open chrome", VoiceIntentKind.OpenApp, "chrome")]
        public void VoiceIntentParser_HandlesActiveWindowAndPolitePrefixes(
            string input,
            VoiceIntentKind expectedKind,
            string expectedTarget)
        {
            var intent = VoiceIntentParser.Parse(input);
            Assert.True(intent.IsMatched);
            Assert.Equal(expectedKind, intent.Kind);
            Assert.Equal(expectedTarget, intent.Target, ignoreCase: true);
        }

        [Fact]
        public void BuildHotwordsList_IncludesDefaultsMacrosAliasesAndInstalledApps()
        {
            var profile = VoiceProfile.CreateDefault();
            VoicePersonalizer.RecordRule(profile, "work chat", "open teams");
            VoicePersonalizer.RecordRule(profile, "oladiz", "Oladizz");

            string hotwords = VoicePersonalizer.BuildHotwordsList(profile, new[] { "Spotify", "Discord" });
            Assert.Contains("Lola :3.0", hotwords);
            Assert.Contains("IslandOS :3.0", hotwords);
            Assert.Contains("study mode :2.5", hotwords);
            Assert.Contains("work chat :2.5", hotwords);
            Assert.Contains("Oladizz :2.5", hotwords);
            Assert.Contains("Spotify :2.0", hotwords);
        }

        [Fact]
        public void VoiceProfileStore_RoundTripsJsonAndHandlesCorruptFile()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "islandos-voice-profile-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            string filePath = Path.Combine(tempDir, "voice_profile.json");

            try
            {
                var store = new VoiceProfileStore(filePath);
                var profile = store.Load();
                VoicePersonalizer.RecordRule(profile, "my code", "open vs code");
                store.Save(profile);

                var loaded = store.Load();
                Assert.True(VoicePersonalizer.TryResolveAlias("my code", loaded, out string target));
                Assert.Equal("open vs code", target);

                File.WriteAllText(filePath, "{broken");
                var fallback = store.Load();
                Assert.NotNull(fallback);
                Assert.NotEmpty(fallback.Macros);
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public void MainWindowXaml_ContainsCollapsiblePersonalizeDrawer()
        {
            string xaml = File.ReadAllText(Path.Combine(GetRepoRoot(), "IslandOS.UI", "MainWindow.xaml"));
            Assert.Contains("x:Name=\"VoicePersonalizeToggleBtn\"", xaml);
            Assert.Contains("x:Name=\"VoicePersonalizeContainer\" Visibility=\"Collapsed\"", xaml);
            Assert.Contains("x:Name=\"VoiceLearnFromBox\"", xaml);
            Assert.Contains("x:Name=\"VoiceLearnToBox\"", xaml);
            Assert.Contains("x:Name=\"VoiceLearnedItemsList\"", xaml);
        }
    }
}
