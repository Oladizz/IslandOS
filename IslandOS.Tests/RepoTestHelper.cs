using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using Xunit;

namespace IslandOS.Tests
{
    /// <summary>
    /// Shared repository-root locator, XDocument XML/XAML/MSBuild query helpers,
    /// and lightweight section-and-key parsers for INI (Inno Setup), TOML (Cargo), and GitHub Actions YAML.
    /// Zero third-party NuGet dependencies; completely independent of LF/CRLF line endings and formatting.
    /// </summary>
    internal static class RepoTestHelper
    {
        public static readonly XNamespace XamlNs = "http://schemas.microsoft.com/winfx/2006/xaml";

        private static readonly Lazy<string> CachedRepoRoot = new Lazy<string>(LocateRepoRoot);

        public static string GetRepoRoot() => CachedRepoRoot.Value;

        public static string GetRepoPath(params string[] relativeSegments)
        {
            string[] parts = new string[relativeSegments.Length + 1];
            parts[0] = GetRepoRoot();
            Array.Copy(relativeSegments, 0, parts, 1, relativeSegments.Length);
            return Path.Combine(parts);
        }

        private static string LocateRepoRoot()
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

        public static IReadOnlyList<string> GetMainWindowSourceFiles(string repoRoot = null)
        {
            string root = repoRoot ?? GetRepoRoot();
            string uiDir = Path.Combine(root, "IslandOS.UI");
            var files = new List<string>();

            string corePath = Path.Combine(uiDir, "MainWindow.xaml.cs");
            if (File.Exists(corePath))
            {
                files.Add(corePath);
            }

            string modelsPath = Path.Combine(uiDir, "MainWindowModels.cs");
            if (File.Exists(modelsPath))
            {
                files.Add(modelsPath);
            }

            string featuresDir = Path.Combine(uiDir, "Features");
            if (Directory.Exists(featuresDir))
            {
                string[] featureFiles = Directory.GetFiles(featuresDir, "MainWindow.*.cs", SearchOption.TopDirectoryOnly);
                Array.Sort(featureFiles, StringComparer.OrdinalIgnoreCase);
                files.AddRange(featureFiles);
            }

            return files;
        }

        public static string ReadAllMainWindowSources(string repoRoot = null)
        {
            IReadOnlyList<string> files = GetMainWindowSourceFiles(repoRoot);
            return string.Join(Environment.NewLine, files.Select(File.ReadAllText));
        }

        public static string[] ReadAllMainWindowSourceLines(string repoRoot = null)
        {
            IReadOnlyList<string> files = GetMainWindowSourceFiles(repoRoot);
            return files.SelectMany(File.ReadAllLines).ToArray();
        }

        // ====================================================================
        // XML / XAML / MSBUILD STRUCTURAL QUERIES (System.Xml.Linq.XDocument)
        // ====================================================================

        public static XDocument LoadXml(params string[] relativeSegments)
        {
            string path = GetRepoPath(relativeSegments);
            return XDocument.Load(path, LoadOptions.SetLineInfo);
        }

        public static XDocument ParseXml(string xmlContent)
        {
            return XDocument.Parse(xmlContent, LoadOptions.SetLineInfo);
        }

        public static XElement FindByXName(XDocument doc, string xName)
        {
            return doc.Descendants().FirstOrDefault(e =>
                string.Equals((string)e.Attribute(XamlNs + "Name"), xName, StringComparison.Ordinal));
        }

        public static XElement RequireByXName(XDocument doc, string xName, string expectedLocalName = null)
        {
            XElement element = FindByXName(doc, xName);
            Assert.True(element != null, $"Expected XAML element with x:Name=\"{xName}\" to exist.");
            if (!string.IsNullOrEmpty(expectedLocalName))
            {
                Assert.True(
                    string.Equals(element.Name.LocalName, expectedLocalName, StringComparison.Ordinal),
                    $"Expected XAML element x:Name=\"{xName}\" to be <{expectedLocalName}>, but was <{element.Name.LocalName}>.");
            }
            return element;
        }

        public static void AssertXNameAbsent(XDocument doc, string xName)
        {
            XElement element = FindByXName(doc, xName);
            Assert.True(element == null, $"Expected XAML element with x:Name=\"{xName}\" to be absent, but found <{element?.Name.LocalName}>.");
        }

        public static string GetAttributeValue(XElement element, string attributeLocalName)
        {
            return element?.Attributes()
                .FirstOrDefault(a => string.Equals(a.Name.LocalName, attributeLocalName, StringComparison.Ordinal))
                ?.Value;
        }

        public static void AssertAttributeEquals(XElement element, string attributeLocalName, string expectedValue)
        {
            string actual = GetAttributeValue(element, attributeLocalName);
            string elementLabel = (string)element.Attribute(XamlNs + "Name") ?? element.Name.LocalName;
            Assert.True(
                string.Equals(actual, expectedValue, StringComparison.Ordinal),
                $"Expected element '{elementLabel}' attribute '{attributeLocalName}' to equal \"{expectedValue}\", but was \"{actual ?? "<missing>"}\".");
        }

        public static bool IsBeforeInDocumentOrder(XDocument doc, XElement first, XElement second)
        {
            int firstIdx = -1;
            int secondIdx = -1;
            int idx = 0;
            foreach (XElement el in doc.Descendants())
            {
                if (ReferenceEquals(el, first)) firstIdx = idx;
                if (ReferenceEquals(el, second)) secondIdx = idx;
                idx++;
            }
            return firstIdx >= 0 && secondIdx > firstIdx;
        }

        public static string RequireMsBuildProperty(XDocument csproj, string propertyName)
        {
            XElement prop = csproj.Descendants()
                .Where(e => string.Equals(e.Parent?.Name.LocalName, "PropertyGroup", StringComparison.Ordinal))
                .FirstOrDefault(e => string.Equals(e.Name.LocalName, propertyName, StringComparison.Ordinal));

            Assert.True(prop != null, $"Expected MSBuild property <{propertyName}> in project file.");
            return prop.Value.Trim();
        }

        public static IReadOnlyList<XElement> FindMsBuildItems(XDocument csproj, string itemName)
        {
            return csproj.Descendants()
                .Where(e => string.Equals(e.Parent?.Name.LocalName, "ItemGroup", StringComparison.Ordinal) &&
                            string.Equals(e.Name.LocalName, itemName, StringComparison.Ordinal))
                .ToList();
        }

        // ====================================================================
        // LIGHTWEIGHT INI / INNO SETUP SECTION-AND-KEY PARSER (installer.iss)
        // ====================================================================

        public sealed class IniConfigDocument
        {
            private readonly Dictionary<string, List<string>> _sections =
                new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

            public static IniConfigDocument Load(params string[] relativeSegments)
            {
                return ParseLines(File.ReadLines(GetRepoPath(relativeSegments)));
            }

            public static IniConfigDocument ParseLines(IEnumerable<string> lines)
            {
                var doc = new IniConfigDocument();
                string currentSection = "";

                foreach (string rawLine in lines)
                {
                    string line = rawLine.Trim();
                    if (string.IsNullOrEmpty(line) || line.StartsWith(";", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    if (line.StartsWith("[", StringComparison.Ordinal) && line.EndsWith("]", StringComparison.Ordinal))
                    {
                        currentSection = line.Substring(1, line.Length - 2).Trim();
                        if (!doc._sections.ContainsKey(currentSection))
                        {
                            doc._sections[currentSection] = new List<string>();
                        }
                        continue;
                    }

                    if (!doc._sections.TryGetValue(currentSection, out var list))
                    {
                        list = new List<string>();
                        doc._sections[currentSection] = list;
                    }
                    list.Add(line);
                }

                return doc;
            }

            public bool HasSection(string sectionName) => _sections.ContainsKey(sectionName);

            public IReadOnlyList<string> GetSectionLines(string sectionName)
            {
                return _sections.TryGetValue(sectionName, out var lines)
                    ? lines
                    : Array.Empty<string>();
            }

            public string GetKeyValue(string sectionName, string key)
            {
                foreach (string line in GetSectionLines(sectionName))
                {
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    string k = line.Substring(0, eq).Trim();
                    if (string.Equals(k, key, StringComparison.OrdinalIgnoreCase))
                    {
                        return line.Substring(eq + 1).Trim();
                    }
                }
                return null;
            }

            /// <summary>
            /// Parses Inno Setup parameter entries such as:
            /// Type: files; Name: "{userstartup}\{#MyAppName}.lnk"
            /// </summary>
            public IReadOnlyList<Dictionary<string, string>> GetParameterEntries(string sectionName)
            {
                var entries = new List<Dictionary<string, string>>();
                foreach (string line in GetSectionLines(sectionName))
                {
                    var fields = ParseInnoParameterLine(line);
                    if (fields.Count > 0)
                    {
                        entries.Add(fields);
                    }
                }
                return entries;
            }

            private static Dictionary<string, string> ParseInnoParameterLine(string line)
            {
                var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var segments = SplitOutsideQuotes(line, ';');
                foreach (string segment in segments)
                {
                    string trimmed = segment.Trim();
                    if (string.IsNullOrEmpty(trimmed)) continue;
                    int colon = trimmed.IndexOf(':');
                    if (colon <= 0) continue;
                    string key = trimmed.Substring(0, colon).Trim();
                    string value = UnquoteInnoValue(trimmed.Substring(colon + 1).Trim());
                    result[key] = value;
                }
                return result;
            }

            private static List<string> SplitOutsideQuotes(string text, char separator)
            {
                var parts = new List<string>();
                bool inQuotes = false;
                int start = 0;
                for (int i = 0; i < text.Length; i++)
                {
                    char c = text[i];
                    if (c == '"')
                    {
                        if (inQuotes && i + 1 < text.Length && text[i + 1] == '"')
                        {
                            i++; // escaped quote ""
                        }
                        else
                        {
                            inQuotes = !inQuotes;
                        }
                    }
                    else if (c == separator && !inQuotes)
                    {
                        parts.Add(text.Substring(start, i - start));
                        start = i + 1;
                    }
                }
                parts.Add(text.Substring(start));
                return parts;
            }

            private static string UnquoteInnoValue(string value)
            {
                if (value.Length >= 2 && value[0] == '"' && value[value.Length - 1] == '"')
                {
                    return value.Substring(1, value.Length - 2).Replace("\"\"", "\"");
                }
                return value;
            }
        }

        // ====================================================================
        // LIGHTWEIGHT TOML SECTION-AND-KEY PARSER (IslandOS.Core/Cargo.toml)
        // ====================================================================

        public sealed class TomlConfigDocument
        {
            private readonly Dictionary<string, Dictionary<string, string>> _sections =
                new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);

            public static TomlConfigDocument Load(params string[] relativeSegments)
            {
                return ParseLines(File.ReadLines(GetRepoPath(relativeSegments)));
            }

            public static TomlConfigDocument ParseLines(IEnumerable<string> lines)
            {
                var doc = new TomlConfigDocument();
                string currentSection = "";

                foreach (string rawLine in lines)
                {
                    string line = StripTomlComment(rawLine).Trim();
                    if (string.IsNullOrEmpty(line)) continue;

                    if (line.StartsWith("[", StringComparison.Ordinal) && line.EndsWith("]", StringComparison.Ordinal))
                    {
                        currentSection = line.Substring(1, line.Length - 2).Trim();
                        if (!doc._sections.ContainsKey(currentSection))
                        {
                            doc._sections[currentSection] = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        }
                        continue;
                    }

                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;

                    string key = line.Substring(0, eq).Trim();
                    string value = UnquoteTomlValue(line.Substring(eq + 1).Trim());

                    if (!doc._sections.TryGetValue(currentSection, out var table))
                    {
                        table = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        doc._sections[currentSection] = table;
                    }
                    table[key] = value;
                }

                return doc;
            }

            public bool HasSection(string sectionName) => _sections.ContainsKey(sectionName);

            public string GetValue(string sectionName, string key)
            {
                return _sections.TryGetValue(sectionName, out var table) && table.TryGetValue(key, out string val)
                    ? val
                    : null;
            }

            private static string StripTomlComment(string line)
            {
                bool inQuotes = false;
                for (int i = 0; i < line.Length; i++)
                {
                    char c = line[i];
                    if (c == '"' && (i == 0 || line[i - 1] != '\\'))
                    {
                        inQuotes = !inQuotes;
                    }
                    else if (c == '#' && !inQuotes)
                    {
                        return line.Substring(0, i);
                    }
                }
                return line;
            }

            private static string UnquoteTomlValue(string value)
            {
                if (value.Length >= 2 &&
                    ((value[0] == '"' && value[value.Length - 1] == '"') ||
                     (value[0] == '\'' && value[value.Length - 1] == '\'')))
                {
                    return value.Substring(1, value.Length - 2);
                }
                return value;
            }
        }

        // ====================================================================
        // LIGHTWEIGHT GITHUB WORKFLOW PARSER (.github/workflows/build.yml)
        // ====================================================================

        public sealed class WorkflowStep
        {
            public string JobName { get; init; } = "";
            public string Name { get; set; } = "";
            public int OrderIndex { get; init; }
            public List<string> RunLines { get; } = new List<string>();
            public string RunScript => string.Join("\n", RunLines);
        }

        public sealed class WorkflowConfigDocument
        {
            public Dictionary<string, string> Concurrency { get; } =
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            public List<WorkflowStep> Steps { get; } = new List<WorkflowStep>();

            public static WorkflowConfigDocument Load(params string[] relativeSegments)
            {
                return ParseLines(File.ReadLines(GetRepoPath(relativeSegments)));
            }

            public static WorkflowConfigDocument ParseLines(IEnumerable<string> lines)
            {
                var doc = new WorkflowConfigDocument();
                string topSection = "";
                string currentJob = "";
                WorkflowStep currentStep = null;
                bool inRunBlock = false;
                int runBlockIndent = 0;

                foreach (string rawLine in lines)
                {
                    string line = rawLine.TrimEnd('\r', '\n');
                    string trimmed = line.Trim();

                    if (inRunBlock)
                    {
                        if (string.IsNullOrEmpty(trimmed))
                        {
                            currentStep?.RunLines.Add("");
                            continue;
                        }

                        int indent = CountLeadingSpaces(line);
                        if (indent >= runBlockIndent)
                        {
                            currentStep?.RunLines.Add(trimmed);
                            continue;
                        }

                        inRunBlock = false;
                    }

                    if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith("#", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    int leading = CountLeadingSpaces(line);

                    if (leading == 0 && trimmed.EndsWith(":", StringComparison.Ordinal))
                    {
                        topSection = trimmed.TrimEnd(':').Trim();
                        currentJob = "";
                        currentStep = null;
                        continue;
                    }

                    if (string.Equals(topSection, "concurrency", StringComparison.OrdinalIgnoreCase) && leading == 2)
                    {
                        int colon = trimmed.IndexOf(':');
                        if (colon > 0)
                        {
                            string key = trimmed.Substring(0, colon).Trim();
                            string val = trimmed.Substring(colon + 1).Trim();
                            doc.Concurrency[key] = val;
                        }
                        continue;
                    }

                    if (string.Equals(topSection, "jobs", StringComparison.OrdinalIgnoreCase))
                    {
                        if (leading == 2 && trimmed.EndsWith(":", StringComparison.Ordinal))
                        {
                            currentJob = trimmed.TrimEnd(':').Trim();
                            currentStep = null;
                            continue;
                        }

                        if (leading == 4 && trimmed.StartsWith("- ", StringComparison.Ordinal))
                        {
                            currentStep = new WorkflowStep
                            {
                                JobName = currentJob,
                                OrderIndex = doc.Steps.Count
                            };
                            doc.Steps.Add(currentStep);

                            string rest = trimmed.Substring(2).Trim();
                            ParseStepProperty(rest, currentStep, leading + 2, out inRunBlock, out runBlockIndent);
                            continue;
                        }

                        if (currentStep != null && leading >= 6)
                        {
                            ParseStepProperty(trimmed, currentStep, leading, out inRunBlock, out runBlockIndent);
                        }
                    }
                }

                return doc;
            }

            public WorkflowStep FindStepByName(string stepName)
            {
                return Steps.FirstOrDefault(s =>
                    string.Equals(s.Name, stepName, StringComparison.OrdinalIgnoreCase));
            }

            public WorkflowStep FindStepContainingRunText(string text)
            {
                return Steps.FirstOrDefault(s =>
                    s.RunLines.Any(l => l.Contains(text, StringComparison.Ordinal)));
            }

            public bool AnyRunLineContains(string text)
            {
                return Steps.Any(s => s.RunLines.Any(l => l.Contains(text, StringComparison.Ordinal)));
            }

            private static void ParseStepProperty(
                string trimmed,
                WorkflowStep step,
                int propIndent,
                out bool startsRunBlock,
                out int blockIndent)
            {
                startsRunBlock = false;
                blockIndent = 0;

                if (trimmed.StartsWith("name:", StringComparison.OrdinalIgnoreCase))
                {
                    step.Name = trimmed.Substring(5).Trim().Trim('"', '\'');
                }
                else if (trimmed.StartsWith("run:", StringComparison.OrdinalIgnoreCase))
                {
                    string val = trimmed.Substring(4).Trim();
                    if (val == "|" || val == "|-" || val == ">" || val == ">-")
                    {
                        startsRunBlock = true;
                        blockIndent = propIndent + 2;
                    }
                    else if (!string.IsNullOrEmpty(val))
                    {
                        step.RunLines.Add(val);
                    }
                }
            }

            private static int CountLeadingSpaces(string s)
            {
                int count = 0;
                while (count < s.Length && s[count] == ' ') count++;
                return count;
            }
        }
    }
}
