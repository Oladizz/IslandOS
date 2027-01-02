using System;
using System.IO;
using System.Linq;
using Xunit;

namespace IslandOS.Tests
{
    public sealed class MainWindowModularArchitectureTests
    {
        [Fact]
        public void MainWindow_IsSplitIntoCompactCoreAndOneFilePerFeaturePartials()
        {
            string uiDir = RepoTestHelper.GetRepoPath("IslandOS.UI");
            string corePath = Path.Combine(uiDir, "MainWindow.xaml.cs");
            string modelsPath = Path.Combine(uiDir, "MainWindowModels.cs");
            string featuresDir = Path.Combine(uiDir, "Features");

            Assert.True(File.Exists(corePath), "MainWindow.xaml.cs must exist.");
            int coreLines = File.ReadAllLines(corePath).Length;
            Assert.True(coreLines < 1500, $"Expected compact MainWindow.xaml.cs (< 1500 lines), found {coreLines}.");

            Assert.True(Directory.Exists(featuresDir), "IslandOS.UI/Features directory must exist.");
            string[] featureFiles = Directory.GetFiles(featuresDir, "MainWindow.*.cs", SearchOption.TopDirectoryOnly);
            Assert.True(featureFiles.Length >= 20, $"Expected at least 20 feature partial files, found {featureFiles.Length}.");

            foreach (string file in featureFiles.OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            {
                string[] lines = File.ReadAllLines(file);
                string text = string.Join(Environment.NewLine, lines);
                string name = Path.GetFileName(file);
                Assert.True(lines.Length <= 2500, $"Feature file '{name}' exceeded 2500 lines ({lines.Length}).");
                Assert.Contains("public sealed partial class MainWindow", text, StringComparison.Ordinal);
            }

            Assert.True(File.Exists(modelsPath), "IslandOS.UI/MainWindowModels.cs must exist.");
            string modelsText = File.ReadAllText(modelsPath);
            Assert.Contains("public partial class CalendarEventItem", modelsText, StringComparison.Ordinal);
            Assert.Contains("public partial class ShelfCardItem", modelsText, StringComparison.Ordinal);
            Assert.Contains("public sealed partial class ShelfItemTemplateSelector", modelsText, StringComparison.Ordinal);
            Assert.Contains("public partial class RelayCommand", modelsText, StringComparison.Ordinal);
        }
    }
}
