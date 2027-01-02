using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.InteropServices;

namespace IslandOS.UI
{
    /// <summary>
    /// Windows 10/11 built-in offline spellcheck provider backed by ISpellCheckerFactory COM interop.
    /// Gracefully degrades to unavailable on Linux or stripped Windows builds.
    /// </summary>
    public sealed class WindowsSpellCheckProvider : ISpellCheckProvider, IDisposable
    {
        private static readonly Guid CLSID_SpellCheckerFactory = new Guid("7AB36653-1796-484B-BDFA-E74F1DB7C1DC");

        [ComImport]
        [Guid("8E018A9D-2415-4677-BF08-794EA61F94BB")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface ISpellCheckerFactory
        {
            [PreserveSig]
            int get_SupportedLanguages(out IEnumString value);

            [PreserveSig]
            int IsSupported([MarshalAs(UnmanagedType.LPWStr)] string languageTag, out int value);

            [PreserveSig]
            int CreateSpellChecker([MarshalAs(UnmanagedType.LPWStr)] string languageTag, out ISpellChecker value);
        }

        [ComImport]
        [Guid("B6FD0B71-E2BC-4653-8D05-F197E412770B")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface ISpellChecker
        {
            [PreserveSig]
            int get_LanguageTag(out IntPtr value);

            [PreserveSig]
            int Check([MarshalAs(UnmanagedType.LPWStr)] string text, out IEnumSpellingError value);

            [PreserveSig]
            int Suggest([MarshalAs(UnmanagedType.LPWStr)] string word, out IEnumString value);
        }

        [ComImport]
        [Guid("803E3BD4-2828-4410-8290-418D1D73C762")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IEnumSpellingError
        {
            [PreserveSig]
            int Next(out ISpellingError value);
        }

        [ComImport]
        [Guid("B7C82D61-FBE8-4B47-9B27-6C0D2E0DE0A3")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface ISpellingError
        {
            [PreserveSig]
            int get_StartIndex(out uint value);

            [PreserveSig]
            int get_Length(out uint value);

            [PreserveSig]
            int get_CorrectiveAction(out int value);

            [PreserveSig]
            int get_Replacement(out IntPtr value);
        }

        [ComImport]
        [Guid("00000101-0000-0000-C000-000000000046")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IEnumString
        {
            [PreserveSig]
            int Next(uint celt, [Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] IntPtr[] rgelt, out uint pceltFetched);

            [PreserveSig]
            int Skip(uint celt);

            [PreserveSig]
            int Reset();

            [PreserveSig]
            int Clone(out IEnumString ppenum);
        }

        private readonly object _sync = new object();
        private ISpellChecker _checker;
        private string _languageTag = string.Empty;
        private bool _disposed;

        public bool IsAvailable
        {
            get { lock (_sync) return _checker != null && !_disposed; }
        }

        public string ProviderName
        {
            get
            {
                lock (_sync)
                {
                    return _checker != null && !string.IsNullOrEmpty(_languageTag)
                        ? $"Windows Spellcheck ({_languageTag})"
                        : "Built-in Dictionary";
                }
            }
        }

        [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(ISpellCheckerFactory))]
        [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(ISpellChecker))]
        [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(IEnumSpellingError))]
        [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(ISpellingError))]
        [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(IEnumString))]
        public bool Initialize()
        {
            if (!OperatingSystem.IsWindows())
            {
                return false;
            }

            lock (_sync)
            {
                if (_disposed) return false;
                if (_checker != null) return true;

                ISpellCheckerFactory factory = null;
                try
                {
                    Type factoryType = Type.GetTypeFromCLSID(CLSID_SpellCheckerFactory);
                    if (factoryType == null) return false;
                    factory = Activator.CreateInstance(factoryType) as ISpellCheckerFactory;
                    if (factory == null) return false;

                    string[] candidates =
                    {
                        CultureInfo.CurrentUICulture.Name,
                        CultureInfo.CurrentCulture.Name,
                        "en-US",
                        "en-GB"
                    };

                    foreach (string tag in candidates)
                    {
                        if (string.IsNullOrWhiteSpace(tag)) continue;
                        if (factory.IsSupported(tag, out int supported) == 0 && supported != 0)
                        {
                            if (factory.CreateSpellChecker(tag, out ISpellChecker checker) == 0 && checker != null)
                            {
                                _checker = checker;
                                _languageTag = tag;
                                return true;
                            }
                        }
                    }
                }
                catch
                {
                    return false;
                }
                finally
                {
                    SafeRelease(factory);
                }
                return false;
            }
        }

        public bool CheckWord(string word)
        {
            if (string.IsNullOrWhiteSpace(word)) return true;
            lock (_sync)
            {
                if (_disposed || _checker == null) return true;
                IEnumSpellingError errors = null;
                ISpellingError first = null;
                try
                {
                    if (_checker.Check(word, out errors) != 0 || errors == null) return true;
                    // S_OK (0) means an error was returned; S_FALSE (1) means no errors.
                    if (errors.Next(out first) == 0 && first != null)
                    {
                        return false;
                    }
                    return true;
                }
                catch
                {
                    return true;
                }
                finally
                {
                    SafeRelease(first);
                    SafeRelease(errors);
                }
            }
        }

        public IReadOnlyList<string> GetSuggestions(string word, int maxSuggestions = 3)
        {
            if (string.IsNullOrWhiteSpace(word) || maxSuggestions <= 0) return Array.Empty<string>();
            lock (_sync)
            {
                if (_disposed || _checker == null) return Array.Empty<string>();
                IEnumString enumStr = null;
                try
                {
                    if (_checker.Suggest(word, out enumStr) != 0 || enumStr == null)
                    {
                        return Array.Empty<string>();
                    }

                    var results = new List<string>(maxSuggestions);
                    var ptrs = new IntPtr[1];
                    while (results.Count < maxSuggestions)
                    {
                        int hr = enumStr.Next(1, ptrs, out uint fetched);
                        if (hr != 0 || fetched == 0 || ptrs[0] == IntPtr.Zero) break;
                        try
                        {
                            string item = Marshal.PtrToStringUni(ptrs[0]);
                            if (!string.IsNullOrWhiteSpace(item))
                            {
                                results.Add(item);
                            }
                        }
                        finally
                        {
                            Marshal.FreeCoTaskMem(ptrs[0]);
                            ptrs[0] = IntPtr.Zero;
                        }
                    }
                    return results;
                }
                catch
                {
                    return Array.Empty<string>();
                }
                finally
                {
                    SafeRelease(enumStr);
                }
            }
        }

        private static void SafeRelease(object comObj)
        {
            if (!OperatingSystem.IsWindows()) return;
            try
            {
                if (comObj != null && Marshal.IsComObject(comObj))
                {
                    Marshal.ReleaseComObject(comObj);
                }
            }
            catch { }
        }

        public void Dispose()
        {
            lock (_sync)
            {
                if (_disposed) return;
                _disposed = true;
                SafeRelease(_checker);
                _checker = null;
            }
        }
    }
}
