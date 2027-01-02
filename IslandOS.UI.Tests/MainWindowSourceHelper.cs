using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace IslandOS.UI.Tests
{
    internal static class MainWindowSourceHelper
    {
        public static string LocateUiDirectory()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null)
            {
                string candidate = Path.Combine(dir.FullName, "IslandOS.UI");
                if (File.Exists(Path.Combine(candidate, "MainWindow.xaml.cs")))
                {
                    return candidate;
                }
                dir = dir.Parent;
            }

            throw new DirectoryNotFoundException("Could not locate IslandOS.UI/MainWindow.xaml.cs.");
        }

        public static IReadOnlyList<string> GetMainWindowSourceFiles(string uiDir = null)
        {
            string dir = uiDir ?? LocateUiDirectory();
            var files = new List<string>();

            string corePath = Path.Combine(dir, "MainWindow.xaml.cs");
            if (File.Exists(corePath))
            {
                files.Add(corePath);
            }

            string modelsPath = Path.Combine(dir, "MainWindowModels.cs");
            if (File.Exists(modelsPath))
            {
                files.Add(modelsPath);
            }

            string featuresDir = Path.Combine(dir, "Features");
            if (Directory.Exists(featuresDir))
            {
                string[] featureFiles = Directory.GetFiles(featuresDir, "MainWindow.*.cs", SearchOption.TopDirectoryOnly);
                Array.Sort(featureFiles, StringComparer.OrdinalIgnoreCase);
                files.AddRange(featureFiles);
            }

            return files;
        }

        public static string ReadAllMainWindowSources(string uiDir = null)
        {
            IReadOnlyList<string> files = GetMainWindowSourceFiles(uiDir);
            return string.Join(Environment.NewLine, files.Select(File.ReadAllText));
        }

        public static string[] ReadAllMainWindowSourceLines(string uiDir = null)
        {
            IReadOnlyList<string> files = GetMainWindowSourceFiles(uiDir);
            return files.SelectMany(File.ReadAllLines).ToArray();
        }
    }
}
