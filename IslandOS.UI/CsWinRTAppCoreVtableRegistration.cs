#if WINDOWS
using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using WinRT;

namespace IslandOS.UI
{
    /// <summary>
    /// Registers AOT/trimming-safe CsWinRT CCW vtable entries for <see cref="System.ComponentModel.INotifyPropertyChanged"/>
    /// model types defined in <c>IslandOS.AppCore</c> (which targets <c>net8.0</c> without <c>WinRT.SourceGenerator</c>).
    /// Prevents <see cref="ComWrappersSupport"/> from falling back to reflection-based JIT vtable lookup when XAML binds
    /// to populated <see cref="DataGuardAppEntry"/>, <see cref="WifiSessionAppUsage"/>, or <see cref="DataGuardStatus"/> items
    /// under <c>PublishTrimmed=true</c>.
    /// </summary>
    internal static class CsWinRTAppCoreVtableRegistration
    {
#pragma warning disable CA2255 // Application-level CsWinRT AOT vtable registration mirroring WinRT.SourceGenerator's GlobalVtableLookup
        [ModuleInitializer]
#pragma warning restore CA2255
        internal static void Initialize()
        {
            ComWrappersSupport.RegisterTypeComInterfaceEntriesLookup(LookupVtableEntries);
            ComWrappersSupport.RegisterTypeRuntimeClassNameLookup(LookupRuntimeClassName);
        }

        private static ComWrappers.ComInterfaceEntry[] LookupVtableEntries(Type type)
        {
            if (type == typeof(DataGuardAppEntry)
                || type == typeof(WifiSessionAppUsage)
                || type == typeof(DataGuardStatus))
            {
                return new ComWrappers.ComInterfaceEntry[]
                {
                    new ComWrappers.ComInterfaceEntry
                    {
                        IID = global::ABI.System.ComponentModel.INotifyPropertyChangedMethods.IID,
                        Vtable = global::ABI.System.ComponentModel.INotifyPropertyChangedMethods.AbiToProjectionVftablePtr
                    }
                };
            }

            return default;
        }

        private static string LookupRuntimeClassName(Type type)
        {
            if (type == typeof(DataGuardAppEntry)
                || type == typeof(WifiSessionAppUsage)
                || type == typeof(DataGuardStatus))
            {
                return "Microsoft.UI.Xaml.Data.INotifyPropertyChanged";
            }

            return null;
        }
    }
}
#endif
