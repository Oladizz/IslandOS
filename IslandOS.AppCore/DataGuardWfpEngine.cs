using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace IslandOS.UI
{
    internal interface IDataGuardWfpEngine : IDisposable
    {
        event Action<DataGuardBlockedEvent> BlockedEventRecorded;
        (int AppliedRuleCount, List<string> SkippedPaths) ApplyRules(IReadOnlyList<string> allowedExecutablePaths, bool allowEssentials);
        List<DataGuardBlockedEvent> DrainBlockedEvents(int maxCount);
        List<DataGuardBlockedEvent> GetRecentBlockedEvents();
    }

    /// <summary>
    /// Manages a dynamic Windows Filtering Platform (WFP) session that enforces
    /// an allowlist of executable paths. Because the session uses
    /// FWPM_SESSION_FLAG_DYNAMIC, Windows automatically removes every provider,
    /// sublayer, and filter added here if this process exits or crashes.
    /// </summary>
    internal sealed class DataGuardWfpEngine : IDataGuardWfpEngine
    {
        private const uint ERROR_SUCCESS = 0;
        private const uint FWP_E_FILTER_NOT_FOUND = 0x80320003u;
        private const uint RPC_C_AUTHN_DEFAULT = 0xFFFFFFFFu;

        // Verified against microsoft/windows-rs v0.48.0 and Windows SDK fwptypes.h / fwpmtypes.h.
        private const uint FWPM_SESSION_FLAG_DYNAMIC = 1u;
        private const uint FWPM_FILTER_FLAG_NONE = 0u;
        private const uint FWP_CONDITION_FLAG_IS_LOOPBACK = 1u;
        private const int FWPM_ENGINE_COLLECT_NET_EVENTS = 0;
        private const uint FWPM_NET_EVENT_FLAG_APP_ID_SET = 0x00000020u;
        private const int FWPM_NET_EVENT_TYPE_CLASSIFY_DROP = 2;

        private const uint FWP_ACTION_FLAG_TERMINATING = 0x00001000u;
        private const uint FWP_ACTION_BLOCK = 0x00000001u | FWP_ACTION_FLAG_TERMINATING;  // 0x00001001 (4097)
        private const uint FWP_ACTION_PERMIT = 0x00000002u | FWP_ACTION_FLAG_TERMINATING; // 0x00001002 (4098)

        private const int FWP_MATCH_EQUAL = 0;
        private const int FWP_MATCH_FLAGS_ALL_SET = 6;

        private const int FWP_UINT8 = 1;
        private const int FWP_UINT16 = 2;
        private const int FWP_UINT32 = 3;
        private const int FWP_BYTE_BLOB_TYPE = 12;
        private const int FWP_V6_ADDR_MASK = 0x101;

        internal const byte IPPROTO_ICMP = 1;
        internal const byte IPPROTO_TCP = 6;
        internal const byte IPPROTO_UDP = 17;
        internal const byte IPPROTO_ICMPV6 = 58;

        internal const byte WeightEssentials = 12;
        private const byte WeightAllowedApp = 10;
        private const byte WeightCatchAllBlock = 1;

        internal const uint LoopbackConditionFlag = FWP_CONDITION_FLAG_IS_LOOPBACK;

        private const ushort SubLayerWeight = 0x7FFF;

        internal Guid ProviderKey { get; } = Guid.NewGuid();
        internal Guid SubLayerKey { get; } = Guid.NewGuid();

        // Verified against microsoft/windows-rs v0.48.0 WindowsFilteringPlatform/mod.rs.
        private static readonly Guid FWPM_LAYER_ALE_AUTH_CONNECT_V4 = new Guid("c38d57d1-05a7-4c33-904f-7fbceee60e82");
        private static readonly Guid FWPM_LAYER_ALE_AUTH_CONNECT_V6 = new Guid("4a72393b-319f-44bc-84c3-ba54dcb3b6b4");
        private static readonly Guid FWPM_LAYER_ALE_AUTH_RECV_ACCEPT_V4 = new Guid("e1cd9fe7-f4b5-4273-96c0-592e487b8650");
        private static readonly Guid FWPM_LAYER_ALE_AUTH_RECV_ACCEPT_V6 = new Guid("a3b42c97-9f04-4672-b87e-cee9c483257f");

        private static readonly Guid FWPM_CONDITION_ALE_APP_ID = new Guid("d78e1e87-8644-4ea5-9437-d809ecefc971");
        private static readonly Guid FWPM_CONDITION_IP_REMOTE_ADDRESS = new Guid("b235ae9a-1d64-49b8-a44c-5ff3d9095045");
        private static readonly Guid FWPM_CONDITION_IP_REMOTE_PORT = new Guid("c35a604d-d22b-4e1a-91b4-68f674ee674b");
        private static readonly Guid FWPM_CONDITION_IP_LOCAL_PORT = new Guid("0c1ba1af-5765-453f-af22-a8f791ac775b");
        // In Windows SDK fwpmtypes.h, FWPM_CONDITION_ICMP_TYPE aliases IP_LOCAL_PORT and FWPM_CONDITION_ICMP_CODE aliases IP_REMOTE_PORT.
        private static readonly Guid FWPM_CONDITION_ICMP_TYPE = FWPM_CONDITION_IP_LOCAL_PORT;
        private static readonly Guid FWPM_CONDITION_ICMP_CODE = FWPM_CONDITION_IP_REMOTE_PORT;
        private static readonly Guid FWPM_CONDITION_IP_PROTOCOL = new Guid("3971ef2b-623e-4f9a-8cb1-6e79b806b9a7");
        private static readonly Guid FWPM_CONDITION_FLAGS = new Guid("632ce23b-5167-435c-86d7-e903684aa80c");

        private static readonly Guid[] AllAleLayers =
        {
            FWPM_LAYER_ALE_AUTH_CONNECT_V4,
            FWPM_LAYER_ALE_AUTH_CONNECT_V6,
            FWPM_LAYER_ALE_AUTH_RECV_ACCEPT_V4,
            FWPM_LAYER_ALE_AUTH_RECV_ACCEPT_V6
        };

        private readonly object _sync = new object();
        private readonly DataGuardWfpFilterState _filterState = new DataGuardWfpFilterState();
        private readonly DataGuardBlockedEventBuffer _blockedEvents =
            new DataGuardBlockedEventBuffer(DataGuardBlockedEventBuffer.DefaultCapacity);
        private readonly ConcurrentDictionary<ulong, byte> _catchAllFilterIdSet =
            new ConcurrentDictionary<ulong, byte>();
        private IntPtr _engineHandle;
        private IntPtr _netEventSubscriptionHandle;
        private FWPM_NET_EVENT_CALLBACK0 _netEventCallback;
        private IReadOnlyDictionary<string, string> _ntDeviceToDosMap;
        private int _disposedFlag;
        private bool _disposed;

        /// <summary>
        /// Raised on WFP event callbacks whenever a blocked executable passes cooldown coalescing.
        /// </summary>
        public event Action<DataGuardBlockedEvent> BlockedEventRecorded;

        public DataGuardWfpEngine()
            : this(openNativeSession: true)
        {
        }

        internal DataGuardWfpEngine(bool openNativeSession)
        {
            if (!openNativeSession)
            {
                return;
            }

            if (!OperatingSystem.IsWindows())
            {
                throw new PlatformNotSupportedException("Data Guard WFP engine requires Windows.");
            }

            try
            {
                OpenSessionAndRegisterObjects();
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        /// <summary>
        /// Atomically applies only changed Data Guard WFP filters inside a BFE transaction.
        /// </summary>
        public (int AppliedRuleCount, List<string> SkippedPaths) ApplyRules(
            IReadOnlyList<string> allowedExecutablePaths,
            bool allowEssentials)
        {
            lock (_sync)
            {
                if (_disposed || _engineHandle == IntPtr.Zero)
                {
                    throw new ObjectDisposedException(nameof(DataGuardWfpEngine));
                }

                NativeWfpBackend backend = new NativeWfpBackend(this);
                try
                {
                    (int appliedRuleCount, List<string> skippedPaths) =
                        _filterState.ApplyDiff(backend, allowedExecutablePaths, allowEssentials);
                    SyncCatchAllFilterIdSet();
                    _blockedEvents.RemovePaths(allowedExecutablePaths);
                    return (appliedRuleCount, skippedPaths);
                }
                finally
                {
                    backend.Dispose();
                }
            }
        }

        public List<DataGuardBlockedEvent> DrainBlockedEvents(int maxCount = DataGuardPipeProtocol.MaxBlockedEventsPerResponse)
        {
            return _blockedEvents.Drain(maxCount);
        }

        public List<DataGuardBlockedEvent> GetRecentBlockedEvents()
        {
            return _blockedEvents.GetSnapshot();
        }

        public void RemoveAllowedFromBlockedBuffer(IEnumerable<string> allowedExecutablePaths)
        {
            _blockedEvents.RemovePaths(allowedExecutablePaths);
        }

        public void Dispose()
        {
            IntPtr engineHandle;
            IntPtr subHandle;
            lock (_sync)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                Volatile.Write(ref _disposedFlag, 1);
                _filterState.Clear();
                _catchAllFilterIdSet.Clear();
                _blockedEvents.Clear();

                subHandle = _netEventSubscriptionHandle;
                _netEventSubscriptionHandle = IntPtr.Zero;
                engineHandle = _engineHandle;
                _engineHandle = IntPtr.Zero;
            }

            // Unsubscribe outside _sync to avoid deadlocking with an in-flight RPC callback.
            if (engineHandle != IntPtr.Zero && subHandle != IntPtr.Zero)
            {
                try
                {
                    _ = FwpmNetEventUnsubscribe0(engineHandle, subHandle);
                }
                catch
                {
                }
            }

            _netEventCallback = null;

            if (engineHandle != IntPtr.Zero)
            {
                _ = FwpmEngineClose0(engineHandle);
            }
        }

        private void OpenSessionAndRegisterObjects()
        {
            IntPtr sessionNamePtr = IntPtr.Zero;
            IntPtr sessionDescPtr = IntPtr.Zero;
            IntPtr providerNamePtr = IntPtr.Zero;
            IntPtr providerDescPtr = IntPtr.Zero;
            IntPtr subLayerNamePtr = IntPtr.Zero;
            IntPtr subLayerDescPtr = IntPtr.Zero;
            IntPtr providerKeyPtr = IntPtr.Zero;
            bool inTransaction = false;

            try
            {
                sessionNamePtr = Marshal.StringToHGlobalUni("IslandOS Data Guard Session");
                sessionDescPtr = Marshal.StringToHGlobalUni("Dynamic fail-safe allowlist session for IslandOS Data Guard.");

                FWPM_SESSION0 session = new FWPM_SESSION0
                {
                    displayData = new FWPM_DISPLAY_DATA0
                    {
                        name = sessionNamePtr,
                        description = sessionDescPtr
                    },
                    flags = FWPM_SESSION_FLAG_DYNAMIC,
                    txnWaitTimeoutInMSec = 10000
                };

                uint status = FwpmEngineOpen0(null, RPC_C_AUTHN_DEFAULT, IntPtr.Zero, ref session, out IntPtr handle);
                ThrowIfWfpError(status, "FwpmEngineOpen0");
                _engineHandle = handle;

                status = FwpmTransactionBegin0(_engineHandle, 0);
                ThrowIfWfpError(status, "FwpmTransactionBegin0");
                inTransaction = true;

                // Dynamic provider (flags = 0, never persistent).
                providerNamePtr = Marshal.StringToHGlobalUni("IslandOS Data Guard");
                providerDescPtr = Marshal.StringToHGlobalUni("IslandOS Data Guard dynamic WFP provider.");
                FWPM_PROVIDER0 provider = new FWPM_PROVIDER0
                {
                    providerKey = ProviderKey,
                    displayData = new FWPM_DISPLAY_DATA0
                    {
                        name = providerNamePtr,
                        description = providerDescPtr
                    },
                    flags = 0
                };

                status = FwpmProviderAdd0(_engineHandle, ref provider, IntPtr.Zero);
                ThrowIfWfpError(status, "FwpmProviderAdd0");

                // Dynamic high-weight sublayer (flags = 0, never persistent).
                providerKeyPtr = AllocGuid(ProviderKey);
                subLayerNamePtr = Marshal.StringToHGlobalUni("IslandOS Data Guard Allowlist");
                subLayerDescPtr = Marshal.StringToHGlobalUni("Dynamic allowlist sublayer for IslandOS Data Guard.");
                FWPM_SUBLAYER0 subLayer = new FWPM_SUBLAYER0
                {
                    subLayerKey = SubLayerKey,
                    displayData = new FWPM_DISPLAY_DATA0
                    {
                        name = subLayerNamePtr,
                        description = subLayerDescPtr
                    },
                    flags = 0,
                    providerKey = providerKeyPtr,
                    weight = SubLayerWeight
                };

                status = FwpmSubLayerAdd0(_engineHandle, ref subLayer, IntPtr.Zero);
                ThrowIfWfpError(status, "FwpmSubLayerAdd0");

                status = FwpmTransactionCommit0(_engineHandle);
                ThrowIfWfpError(status, "FwpmTransactionCommit0");
                inTransaction = false;

                TrySubscribeNetEvents();
            }
            catch
            {
                if (inTransaction && _engineHandle != IntPtr.Zero)
                {
                    try
                    {
                        _ = FwpmTransactionAbort0(_engineHandle);
                    }
                    catch
                    {
                    }
                }

                throw;
            }
            finally
            {
                FreeHGlobal(ref providerKeyPtr);
                FreeHGlobal(ref subLayerDescPtr);
                FreeHGlobal(ref subLayerNamePtr);
                FreeHGlobal(ref providerDescPtr);
                FreeHGlobal(ref providerNamePtr);
                FreeHGlobal(ref sessionDescPtr);
                FreeHGlobal(ref sessionNamePtr);
            }
        }

        private void AddEssentialBaseFilters(IntPtr providerKeyPtr, List<ulong> filterIds)
        {
            IReadOnlyList<DataGuardWfpFilterDescriptor> descriptors = DataGuardWfpEssentialPolicy.GetEssentialBaseFilters();
            for (int i = 0; i < descriptors.Count; i++)
            {
                AddFilterFromDescriptor(descriptors[i], providerKeyPtr, IntPtr.Zero, filterIds);
            }
        }

        private bool TryAddEssentialDnsFilters(
            IntPtr providerKeyPtr,
            List<ulong> filterIds,
            out string skippedPath)
        {
            // Essential filters scoped to svchost.exe: DHCPv4, DHCPv6, and DNS (UDP/TCP 53).
            // Ports 80/443/7680 are intentionally NOT allowed so Windows Update, BITS,
            // and Delivery Optimization remain blocked.
            // If svchost.exe AppId resolution fails, record the skipped path and do NOT
            // fall back to unscoped permit filters.
            string svchostPath = GetSvchostPath();
            IntPtr svchostAppId = IntPtr.Zero;
            try
            {
                uint status = FwpmGetAppIdFromFileName0(svchostPath, out svchostAppId);
                if (status != ERROR_SUCCESS || svchostAppId == IntPtr.Zero)
                {
                    skippedPath = svchostPath;
                    return false;
                }

                IReadOnlyList<DataGuardWfpFilterDescriptor> descriptors = DataGuardWfpEssentialPolicy.GetEssentialSvchostFilters();
                for (int i = 0; i < descriptors.Count; i++)
                {
                    AddFilterFromDescriptor(descriptors[i], providerKeyPtr, svchostAppId, filterIds);
                }

                skippedPath = null;
                return true;
            }
            finally
            {
                if (svchostAppId != IntPtr.Zero)
                {
                    FwpmFreeMemory0(ref svchostAppId);
                }
            }
        }

        private void AddFilterFromDescriptor(
            DataGuardWfpFilterDescriptor descriptor,
            IntPtr providerKeyPtr,
            IntPtr svchostAppId,
            List<ulong> filterIds)
        {
            List<IntPtr> allocatedBuffers = null;
            try
            {
                int count = descriptor.Conditions.Count;
                FWPM_FILTER_CONDITION0[] conditions = new FWPM_FILTER_CONDITION0[count];
                for (int i = 0; i < count; i++)
                {
                    DataGuardWfpConditionDescriptor cond = descriptor.Conditions[i];
                    switch (cond.Kind)
                    {
                        case DataGuardWfpConditionKind.FlagsAllSet:
                            conditions[i] = MakeFlagsCondition(cond.Uint32Value);
                            break;
                        case DataGuardWfpConditionKind.AppIdSvchost:
                            if (svchostAppId == IntPtr.Zero)
                            {
                                throw new InvalidOperationException("svchost.exe AppId pointer is required for filter: " + descriptor.Name);
                            }

                            conditions[i] = MakeAppIdCondition(svchostAppId);
                            break;
                        case DataGuardWfpConditionKind.IpProtocol:
                            conditions[i] = MakeProtocolCondition(cond.ByteValue);
                            break;
                        case DataGuardWfpConditionKind.LocalPort:
                            conditions[i] = MakeLocalPortCondition(cond.Uint16Value);
                            break;
                        case DataGuardWfpConditionKind.RemotePort:
                            conditions[i] = MakeRemotePortCondition(cond.Uint16Value);
                            break;
                        case DataGuardWfpConditionKind.IcmpType:
                            conditions[i] = MakeIcmpTypeCondition(cond.Uint16Value);
                            break;
                        case DataGuardWfpConditionKind.IcmpCode:
                            conditions[i] = MakeIcmpCodeCondition(cond.Uint16Value);
                            break;
                        case DataGuardWfpConditionKind.RemoteIpv6Prefix:
                            IntPtr maskPtr = AllocIpv6AddrAndMask(cond.Ipv6PrefixAddress, cond.Ipv6PrefixLength);
                            allocatedBuffers ??= new List<IntPtr>(2);
                            allocatedBuffers.Add(maskPtr);
                            conditions[i] = MakeRemoteIpv6PrefixCondition(maskPtr);
                            break;
                        default:
                            throw new ArgumentOutOfRangeException(nameof(descriptor), "Unsupported WFP condition kind: " + cond.Kind);
                    }
                }

                AddFilter(
                    MapLayerGuid(descriptor.Layer),
                    providerKeyPtr,
                    descriptor.Name,
                    descriptor.Description,
                    FWP_ACTION_PERMIT,
                    descriptor.Weight,
                    conditions,
                    filterIds);
            }
            finally
            {
                if (allocatedBuffers != null)
                {
                    for (int i = 0; i < allocatedBuffers.Count; i++)
                    {
                        IntPtr ptr = allocatedBuffers[i];
                        FreeHGlobal(ref ptr);
                    }
                }
            }
        }

        private static Guid MapLayerGuid(DataGuardWfpLayer layer)
        {
            return layer switch
            {
                DataGuardWfpLayer.AleAuthConnectV4 => FWPM_LAYER_ALE_AUTH_CONNECT_V4,
                DataGuardWfpLayer.AleAuthConnectV6 => FWPM_LAYER_ALE_AUTH_CONNECT_V6,
                DataGuardWfpLayer.AleAuthRecvAcceptV4 => FWPM_LAYER_ALE_AUTH_RECV_ACCEPT_V4,
                DataGuardWfpLayer.AleAuthRecvAcceptV6 => FWPM_LAYER_ALE_AUTH_RECV_ACCEPT_V6,
                _ => throw new ArgumentOutOfRangeException(nameof(layer), "Unsupported WFP layer: " + layer)
            };
        }

        private bool TryAddAllowedAppFilters(
            IntPtr providerKeyPtr,
            string executablePath,
            List<ulong> filterIds)
        {
            IntPtr appIdPtr = IntPtr.Zero;
            try
            {
                uint status = FwpmGetAppIdFromFileName0(executablePath, out appIdPtr);
                if (status != ERROR_SUCCESS || appIdPtr == IntPtr.Zero)
                {
                    return false;
                }

                FWPM_FILTER_CONDITION0[] appConditions = { MakeAppIdCondition(appIdPtr) };
                string fileName = Path.GetFileName(executablePath);
                string displayName = "IslandOS Data Guard: Allow " + fileName;

                for (int i = 0; i < AllAleLayers.Length; i++)
                {
                    AddFilter(
                        AllAleLayers[i],
                        providerKeyPtr,
                        displayName,
                        "Permits all network traffic for the allowed executable.",
                        FWP_ACTION_PERMIT,
                        WeightAllowedApp,
                        appConditions,
                        filterIds);
                }

                return true;
            }
            finally
            {
                if (appIdPtr != IntPtr.Zero)
                {
                    FwpmFreeMemory0(ref appIdPtr);
                }
            }
        }

        private void DeleteFilterById(ulong filterId)
        {
            uint deleteStatus = FwpmFilterDeleteById0(_engineHandle, filterId);
            if (deleteStatus != ERROR_SUCCESS && deleteStatus != FWP_E_FILTER_NOT_FOUND)
            {
                ThrowIfWfpError(deleteStatus, "FwpmFilterDeleteById0");
            }
        }

        private sealed class NativeWfpBackend : IDataGuardWfpBackend, IDisposable
        {
            private readonly DataGuardWfpEngine _engine;
            private IntPtr _providerKeyPtr;

            public NativeWfpBackend(DataGuardWfpEngine engine)
            {
                _engine = engine;
            }

            private IntPtr EnsureProviderKeyPtr()
            {
                if (_providerKeyPtr == IntPtr.Zero)
                {
                    _providerKeyPtr = AllocGuid(_engine.ProviderKey);
                }

                return _providerKeyPtr;
            }

            public void BeginTransaction()
            {
                uint status = FwpmTransactionBegin0(_engine._engineHandle, 0);
                ThrowIfWfpError(status, "FwpmTransactionBegin0");
            }

            public void CommitTransaction()
            {
                uint status = FwpmTransactionCommit0(_engine._engineHandle);
                ThrowIfWfpError(status, "FwpmTransactionCommit0");
            }

            public void AbortTransaction()
            {
                _ = FwpmTransactionAbort0(_engine._engineHandle);
            }

            public void DeleteFilter(ulong filterId)
            {
                _engine.DeleteFilterById(filterId);
            }

            public void AddEssentialBaseFilters(List<ulong> filterIds)
            {
                _engine.AddEssentialBaseFilters(EnsureProviderKeyPtr(), filterIds);
            }

            public bool TryAddEssentialDnsFilters(List<ulong> filterIds, out string skippedPath)
            {
                return _engine.TryAddEssentialDnsFilters(EnsureProviderKeyPtr(), filterIds, out skippedPath);
            }

            public bool TryAddAllowedAppFilters(string executablePath, List<ulong> filterIds)
            {
                return _engine.TryAddAllowedAppFilters(EnsureProviderKeyPtr(), executablePath, filterIds);
            }

            public void AddCatchAllBlockFilters(List<ulong> filterIds)
            {
                _engine.AddCatchAllBlockFilters(EnsureProviderKeyPtr(), filterIds);
            }

            public void Dispose()
            {
                FreeHGlobal(ref _providerKeyPtr);
            }
        }

        private void AddCatchAllBlockFilters(IntPtr providerKeyPtr, List<ulong> filterIds)
        {
            for (int i = 0; i < AllAleLayers.Length; i++)
            {
                AddFilter(
                    AllAleLayers[i],
                    providerKeyPtr,
                    "IslandOS Data Guard: Block Other Apps",
                    "Blocks all traffic not explicitly permitted by Data Guard.",
                    FWP_ACTION_BLOCK,
                    WeightCatchAllBlock,
                    null,
                    filterIds);
            }
        }

        private void AddFilter(
            Guid layerKey,
            IntPtr providerKeyPtr,
            string name,
            string description,
            uint actionType,
            byte weightValue,
            FWPM_FILTER_CONDITION0[] conditions,
            List<ulong> filterIds)
        {
            IntPtr namePtr = IntPtr.Zero;
            IntPtr descPtr = IntPtr.Zero;
            IntPtr conditionsPtr = IntPtr.Zero;

            try
            {
                namePtr = Marshal.StringToHGlobalUni(name);
                descPtr = Marshal.StringToHGlobalUni(description);

                int conditionCount = conditions != null ? conditions.Length : 0;
                if (conditionCount > 0)
                {
                    int condSize = Marshal.SizeOf<FWPM_FILTER_CONDITION0>();
                    int totalBytes = condSize * conditionCount;
                    conditionsPtr = Marshal.AllocHGlobal(totalBytes);
                    // Zero the unmanaged buffer so explicit-layout padding bytes are deterministic.
                    Marshal.Copy(new byte[totalBytes], 0, conditionsPtr, totalBytes);

                    for (int i = 0; i < conditionCount; i++)
                    {
                        IntPtr dest = IntPtr.Add(conditionsPtr, i * condSize);
                        Marshal.StructureToPtr(conditions[i], dest, false);
                    }
                }

                FWPM_FILTER0 filter = new FWPM_FILTER0
                {
                    filterKey = Guid.NewGuid(),
                    displayData = new FWPM_DISPLAY_DATA0
                    {
                        name = namePtr,
                        description = descPtr
                    },
                    flags = FWPM_FILTER_FLAG_NONE,
                    providerKey = providerKeyPtr,
                    layerKey = layerKey,
                    subLayerKey = SubLayerKey,
                    weight = new FWP_VALUE0
                    {
                        type = FWP_UINT8,
                        uint8 = weightValue
                    },
                    numFilterConditions = (uint)conditionCount,
                    filterCondition = conditionsPtr,
                    action = new FWPM_ACTION0
                    {
                        type = actionType,
                        filterType = Guid.Empty
                    },
                    rawContext = 0
                };

                uint status = FwpmFilterAdd0(_engineHandle, ref filter, IntPtr.Zero, out ulong filterId);
                ThrowIfWfpError(status, "FwpmFilterAdd0");
                filterIds.Add(filterId);
            }
            finally
            {
                FreeHGlobal(ref conditionsPtr);
                FreeHGlobal(ref descPtr);
                FreeHGlobal(ref namePtr);
            }
        }

        private static string GetSvchostPath()
        {
            string sysDir = Environment.SystemDirectory;
            if (string.IsNullOrWhiteSpace(sysDir))
            {
                string systemRoot = Environment.GetEnvironmentVariable("SystemRoot");
                if (string.IsNullOrWhiteSpace(systemRoot))
                {
                    systemRoot = @"C:\Windows";
                }

                sysDir = Path.Combine(systemRoot, "System32");
            }

            return Path.Combine(sysDir, "svchost.exe");
        }

        private static FWPM_FILTER_CONDITION0 MakeFlagsCondition(uint flagMask)
        {
            return new FWPM_FILTER_CONDITION0
            {
                fieldKey = FWPM_CONDITION_FLAGS,
                matchType = FWP_MATCH_FLAGS_ALL_SET,
                conditionValue = new FWP_CONDITION_VALUE0
                {
                    type = FWP_UINT32,
                    uint32 = flagMask
                }
            };
        }

        private static FWPM_FILTER_CONDITION0 MakeProtocolCondition(byte protocol)
        {
            return new FWPM_FILTER_CONDITION0
            {
                fieldKey = FWPM_CONDITION_IP_PROTOCOL,
                matchType = FWP_MATCH_EQUAL,
                conditionValue = new FWP_CONDITION_VALUE0
                {
                    type = FWP_UINT8,
                    uint8 = protocol
                }
            };
        }

        private static FWPM_FILTER_CONDITION0 MakeLocalPortCondition(ushort portHostOrder)
        {
            return new FWPM_FILTER_CONDITION0
            {
                fieldKey = FWPM_CONDITION_IP_LOCAL_PORT,
                matchType = FWP_MATCH_EQUAL,
                conditionValue = new FWP_CONDITION_VALUE0
                {
                    type = FWP_UINT16,
                    uint16 = portHostOrder
                }
            };
        }

        private static FWPM_FILTER_CONDITION0 MakeRemotePortCondition(ushort portHostOrder)
        {
            return new FWPM_FILTER_CONDITION0
            {
                fieldKey = FWPM_CONDITION_IP_REMOTE_PORT,
                matchType = FWP_MATCH_EQUAL,
                conditionValue = new FWP_CONDITION_VALUE0
                {
                    type = FWP_UINT16,
                    uint16 = portHostOrder
                }
            };
        }

        private static FWPM_FILTER_CONDITION0 MakeIcmpTypeCondition(ushort icmpType)
        {
            return new FWPM_FILTER_CONDITION0
            {
                fieldKey = FWPM_CONDITION_ICMP_TYPE,
                matchType = FWP_MATCH_EQUAL,
                conditionValue = new FWP_CONDITION_VALUE0
                {
                    type = FWP_UINT16,
                    uint16 = icmpType
                }
            };
        }

        private static FWPM_FILTER_CONDITION0 MakeIcmpCodeCondition(ushort icmpCode)
        {
            return new FWPM_FILTER_CONDITION0
            {
                fieldKey = FWPM_CONDITION_ICMP_CODE,
                matchType = FWP_MATCH_EQUAL,
                conditionValue = new FWP_CONDITION_VALUE0
                {
                    type = FWP_UINT16,
                    uint16 = icmpCode
                }
            };
        }

        private static FWPM_FILTER_CONDITION0 MakeRemoteIpv6PrefixCondition(IntPtr v6AddrMaskPtr)
        {
            return new FWPM_FILTER_CONDITION0
            {
                fieldKey = FWPM_CONDITION_IP_REMOTE_ADDRESS,
                matchType = FWP_MATCH_EQUAL,
                conditionValue = new FWP_CONDITION_VALUE0
                {
                    type = FWP_V6_ADDR_MASK,
                    v6AddrMask = v6AddrMaskPtr
                }
            };
        }

        private static FWPM_FILTER_CONDITION0 MakeAppIdCondition(IntPtr appIdByteBlobPtr)
        {
            return new FWPM_FILTER_CONDITION0
            {
                fieldKey = FWPM_CONDITION_ALE_APP_ID,
                matchType = FWP_MATCH_EQUAL,
                conditionValue = new FWP_CONDITION_VALUE0
                {
                    type = FWP_BYTE_BLOB_TYPE,
                    byteBlob = appIdByteBlobPtr
                }
            };
        }

        internal static byte[] BuildIpv6AddrAndMaskBytes(string ipv6Address, byte prefixLength)
        {
            if (string.IsNullOrWhiteSpace(ipv6Address))
            {
                throw new ArgumentException("IPv6 prefix address must not be empty.", nameof(ipv6Address));
            }

            if (prefixLength > 128)
            {
                throw new ArgumentOutOfRangeException(nameof(prefixLength), "IPv6 prefix length must be between 0 and 128.");
            }

            if (!IPAddress.TryParse(ipv6Address, out IPAddress parsed) ||
                parsed.AddressFamily != AddressFamily.InterNetworkV6)
            {
                throw new ArgumentException("Invalid IPv6 address: " + ipv6Address, nameof(ipv6Address));
            }

            // FWP_V6_ADDR_AND_MASK layout (17 bytes): UINT8 addr[16] (network byte order) + UINT8 prefixLength.
            byte[] addrBytes = parsed.GetAddressBytes();
            byte[] payload = new byte[17];
            Buffer.BlockCopy(addrBytes, 0, payload, 0, 16);
            payload[16] = prefixLength;
            return payload;
        }

        private static IntPtr AllocIpv6AddrAndMask(string ipv6Address, byte prefixLength)
        {
            byte[] payload = BuildIpv6AddrAndMaskBytes(ipv6Address, prefixLength);
            IntPtr ptr = Marshal.AllocHGlobal(payload.Length);
            Marshal.Copy(payload, 0, ptr, payload.Length);
            return ptr;
        }

        private static IntPtr AllocGuid(Guid guid)
        {
            byte[] bytes = guid.ToByteArray();
            IntPtr ptr = Marshal.AllocHGlobal(bytes.Length);
            Marshal.Copy(bytes, 0, ptr, bytes.Length);
            return ptr;
        }

        private static void FreeHGlobal(ref IntPtr ptr)
        {
            if (ptr != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(ptr);
                ptr = IntPtr.Zero;
            }
        }

        private void SyncCatchAllFilterIdSet()
        {
            _catchAllFilterIdSet.Clear();
            IReadOnlyList<ulong> catchAllIds = _filterState.GetCatchAllFilterIds();
            for (int i = 0; i < catchAllIds.Count; i++)
            {
                _catchAllFilterIdSet[catchAllIds[i]] = 1;
            }
        }

        private void TrySubscribeNetEvents()
        {
            if (_engineHandle == IntPtr.Zero)
            {
                return;
            }

            try
            {
                FWP_VALUE0 enableNetEvents = new FWP_VALUE0
                {
                    type = FWP_UINT32,
                    uint32 = 1
                };
                _ = FwpmEngineSetOption0(_engineHandle, FWPM_ENGINE_COLLECT_NET_EVENTS, ref enableNetEvents);

                _ntDeviceToDosMap = BuildNtDeviceToDosMap();
                _netEventCallback = OnWfpNetEvent;

                FWPM_NET_EVENT_SUBSCRIPTION0 subscription = new FWPM_NET_EVENT_SUBSCRIPTION0
                {
                    enumTemplate = IntPtr.Zero,
                    flags = 0,
                    sessionKey = Guid.Empty
                };

                uint status = FwpmNetEventSubscribe0(
                    _engineHandle,
                    ref subscription,
                    _netEventCallback,
                    IntPtr.Zero,
                    out IntPtr eventsHandle);
                if (status == ERROR_SUCCESS && eventsHandle != IntPtr.Zero)
                {
                    _netEventSubscriptionHandle = eventsHandle;
                }
                else
                {
                    _netEventCallback = null;
                }
            }
            catch
            {
                // Best-effort telemetry: firewall enforcement must still succeed if net events are unavailable.
                _netEventCallback = null;
            }
        }

        private void OnWfpNetEvent(IntPtr context, IntPtr eventPtr)
        {
            if (eventPtr == IntPtr.Zero || Volatile.Read(ref _disposedFlag) != 0)
            {
                return;
            }

            try
            {
                FWPM_NET_EVENT0 netEvent = Marshal.PtrToStructure<FWPM_NET_EVENT0>(eventPtr);
                if (netEvent.type != FWPM_NET_EVENT_TYPE_CLASSIFY_DROP || netEvent.classifyDrop == IntPtr.Zero)
                {
                    return;
                }

                FWPM_NET_EVENT_CLASSIFY_DROP0 drop =
                    Marshal.PtrToStructure<FWPM_NET_EVENT_CLASSIFY_DROP0>(netEvent.classifyDrop);
                if (!_catchAllFilterIdSet.ContainsKey(drop.filterId))
                {
                    return;
                }

                if ((netEvent.header.flags & FWPM_NET_EVENT_FLAG_APP_ID_SET) == 0 ||
                    netEvent.header.appId.size < 2 ||
                    netEvent.header.appId.data == IntPtr.Zero)
                {
                    return;
                }

                int byteLen = (int)Math.Min(netEvent.header.appId.size, 65536u);
                byte[] appIdBytes = new byte[byteLen];
                Marshal.Copy(netEvent.header.appId.data, appIdBytes, 0, byteLen);
                string ntPath = Encoding.Unicode.GetString(appIdBytes).TrimEnd('\0', ' ');
                if (string.IsNullOrWhiteSpace(ntPath))
                {
                    return;
                }

                string dosPath = ConvertNtDevicePathToDosPath(ntPath, _ntDeviceToDosMap);
                if (string.IsNullOrWhiteSpace(dosPath) ||
                    DataGuardAppResolver.IsSystemNoiseProcess("", dosPath))
                {
                    return;
                }

                DateTime nowUtc = DateTime.UtcNow;
                _blockedEvents.RecordBlocked(dosPath, nowUtc);
                if (_blockedEvents.TryRecord(dosPath, nowUtc, out DataGuardBlockedEvent coalesced))
                {
                    BlockedEventRecorded?.Invoke(coalesced);
                }
            }
            catch
            {
                // Never allow unhandled exceptions to cross back into unmanaged WFP RPC threads.
            }
        }

        internal static string ConvertNtDevicePathToDosPath(
            string ntPath,
            IReadOnlyDictionary<string, string> deviceMap)
        {
            if (string.IsNullOrWhiteSpace(ntPath))
            {
                return "";
            }

            string trimmed = ntPath.Trim().TrimEnd('\0');
            if (DataGuardAppResolver.IsValidWindowsExecutablePath(trimmed, out _))
            {
                return trimmed;
            }

            if (deviceMap == null || deviceMap.Count == 0)
            {
                return "";
            }

            foreach (KeyValuePair<string, string> kvp in deviceMap)
            {
                string devicePrefix = kvp.Key;
                string driveLetter = kvp.Value;
                if (string.IsNullOrEmpty(devicePrefix) || string.IsNullOrEmpty(driveLetter))
                {
                    continue;
                }

                if (trimmed.StartsWith(devicePrefix, StringComparison.OrdinalIgnoreCase))
                {
                    int prefixLen = devicePrefix.Length;
                    if (trimmed.Length == prefixLen || trimmed[prefixLen] == '\\')
                    {
                        string candidate = driveLetter + trimmed.Substring(prefixLen);
                        if (DataGuardAppResolver.IsValidWindowsExecutablePath(candidate, out _))
                        {
                            return candidate;
                        }
                    }
                }
            }

            return "";
        }

        private static Dictionary<string, string> BuildNtDeviceToDosMap()
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (!OperatingSystem.IsWindows())
            {
                return map;
            }

            char[] buffer = new char[1024];
            for (char drive = 'A'; drive <= 'Z'; drive++)
            {
                string dosDrive = drive + ":";
                try
                {
                    uint len = QueryDosDeviceW(dosDrive, buffer, (uint)buffer.Length);
                    if (len == 0)
                    {
                        continue;
                    }

                    int firstNull = Array.IndexOf(buffer, '\0', 0, (int)Math.Min(len, (uint)buffer.Length));
                    string target = firstNull > 0
                        ? new string(buffer, 0, firstNull)
                        : new string(buffer, 0, (int)Math.Min(len, (uint)buffer.Length)).TrimEnd('\0');

                    if (!string.IsNullOrWhiteSpace(target))
                    {
                        map[target] = dosDrive;
                    }
                }
                catch
                {
                }
            }

            return map;
        }

        private static void ThrowIfWfpError(uint status, string operation)
        {
            if (status != ERROR_SUCCESS)
            {
                throw new InvalidOperationException($"{operation} failed with WFP error 0x{status:X8}.");
            }
        }

        // Exact x64 Win32 struct layouts verified against microsoft/windows-rs v0.48.0 and C ABI (gcc).

        [StructLayout(LayoutKind.Explicit, Size = 16)]
        private struct FWPM_DISPLAY_DATA0
        {
            [FieldOffset(0)]
            public IntPtr name;

            [FieldOffset(8)]
            public IntPtr description;
        }

        [StructLayout(LayoutKind.Explicit, Size = 16)]
        private struct FWP_BYTE_BLOB
        {
            [FieldOffset(0)]
            public uint size;

            [FieldOffset(8)]
            public IntPtr data;
        }

        [StructLayout(LayoutKind.Explicit, Size = 16)]
        private struct FWP_VALUE0
        {
            [FieldOffset(0)]
            public int type;

            [FieldOffset(8)]
            public byte uint8;

            [FieldOffset(8)]
            public ushort uint16;

            [FieldOffset(8)]
            public uint uint32;

            [FieldOffset(8)]
            public IntPtr byteBlob;
        }

        [StructLayout(LayoutKind.Explicit, Size = 16)]
        private struct FWP_CONDITION_VALUE0
        {
            [FieldOffset(0)]
            public int type;

            [FieldOffset(8)]
            public byte uint8;

            [FieldOffset(8)]
            public ushort uint16;

            [FieldOffset(8)]
            public uint uint32;

            [FieldOffset(8)]
            public IntPtr byteBlob;

            [FieldOffset(8)]
            public IntPtr v6AddrMask;
        }

        [StructLayout(LayoutKind.Explicit, Size = 40)]
        private struct FWPM_FILTER_CONDITION0
        {
            [FieldOffset(0)]
            public Guid fieldKey;

            [FieldOffset(16)]
            public int matchType;

            [FieldOffset(24)]
            public FWP_CONDITION_VALUE0 conditionValue;
        }

        [StructLayout(LayoutKind.Explicit, Size = 20)]
        private struct FWPM_ACTION0
        {
            [FieldOffset(0)]
            public uint type;

            [FieldOffset(4)]
            public Guid filterType;
        }

        [StructLayout(LayoutKind.Explicit, Size = 72)]
        private struct FWPM_SESSION0
        {
            [FieldOffset(0)]
            public Guid sessionKey;

            [FieldOffset(16)]
            public FWPM_DISPLAY_DATA0 displayData;

            [FieldOffset(32)]
            public uint flags;

            [FieldOffset(36)]
            public uint txnWaitTimeoutInMSec;

            [FieldOffset(40)]
            public uint processId;

            [FieldOffset(48)]
            public IntPtr sid;

            [FieldOffset(56)]
            public IntPtr username;

            [FieldOffset(64)]
            public int kernelMode;
        }

        [StructLayout(LayoutKind.Explicit, Size = 64)]
        private struct FWPM_PROVIDER0
        {
            [FieldOffset(0)]
            public Guid providerKey;

            [FieldOffset(16)]
            public FWPM_DISPLAY_DATA0 displayData;

            [FieldOffset(32)]
            public uint flags;

            [FieldOffset(40)]
            public FWP_BYTE_BLOB providerData;

            [FieldOffset(56)]
            public IntPtr serviceName;
        }

        [StructLayout(LayoutKind.Explicit, Size = 72)]
        private struct FWPM_SUBLAYER0
        {
            [FieldOffset(0)]
            public Guid subLayerKey;

            [FieldOffset(16)]
            public FWPM_DISPLAY_DATA0 displayData;

            [FieldOffset(32)]
            public uint flags;

            [FieldOffset(40)]
            public IntPtr providerKey;

            [FieldOffset(48)]
            public FWP_BYTE_BLOB providerData;

            [FieldOffset(64)]
            public ushort weight;
        }

        [StructLayout(LayoutKind.Explicit, Size = 200)]
        private struct FWPM_FILTER0
        {
            [FieldOffset(0)]
            public Guid filterKey;

            [FieldOffset(16)]
            public FWPM_DISPLAY_DATA0 displayData;

            [FieldOffset(32)]
            public uint flags;

            [FieldOffset(40)]
            public IntPtr providerKey;

            [FieldOffset(48)]
            public FWP_BYTE_BLOB providerData;

            [FieldOffset(64)]
            public Guid layerKey;

            [FieldOffset(80)]
            public Guid subLayerKey;

            [FieldOffset(96)]
            public FWP_VALUE0 weight;

            [FieldOffset(112)]
            public uint numFilterConditions;

            [FieldOffset(120)]
            public IntPtr filterCondition;

            [FieldOffset(128)]
            public FWPM_ACTION0 action;

            [FieldOffset(152)]
            public ulong rawContext;

            [FieldOffset(152)]
            public Guid providerContextKey;

            [FieldOffset(168)]
            public IntPtr reserved;

            [FieldOffset(176)]
            public ulong filterId;

            [FieldOffset(184)]
            public FWP_VALUE0 effectiveWeight;
        }

        [DllImport("fwpuclnt.dll", ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern uint FwpmEngineOpen0(
            [MarshalAs(UnmanagedType.LPWStr)] string serverName,
            uint authnService,
            IntPtr authIdentity,
            ref FWPM_SESSION0 session,
            out IntPtr engineHandle);

        [DllImport("fwpuclnt.dll", ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern uint FwpmEngineClose0(IntPtr engineHandle);

        [DllImport("fwpuclnt.dll", ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern uint FwpmTransactionBegin0(IntPtr engineHandle, uint flags);

        [DllImport("fwpuclnt.dll", ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern uint FwpmTransactionCommit0(IntPtr engineHandle);

        [DllImport("fwpuclnt.dll", ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern uint FwpmTransactionAbort0(IntPtr engineHandle);

        [DllImport("fwpuclnt.dll", ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern uint FwpmProviderAdd0(
            IntPtr engineHandle,
            ref FWPM_PROVIDER0 provider,
            IntPtr sd);

        [DllImport("fwpuclnt.dll", ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern uint FwpmSubLayerAdd0(
            IntPtr engineHandle,
            ref FWPM_SUBLAYER0 subLayer,
            IntPtr sd);

        [DllImport("fwpuclnt.dll", ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern uint FwpmFilterAdd0(
            IntPtr engineHandle,
            ref FWPM_FILTER0 filter,
            IntPtr sd,
            out ulong id);

        [DllImport("fwpuclnt.dll", ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern uint FwpmFilterDeleteById0(IntPtr engineHandle, ulong id);

        [DllImport("fwpuclnt.dll", ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern uint FwpmGetAppIdFromFileName0(
            [MarshalAs(UnmanagedType.LPWStr)] string fileName,
            out IntPtr appId);

        [StructLayout(LayoutKind.Explicit, Size = 32)]
        private struct FWPM_NET_EVENT_SUBSCRIPTION0
        {
            [FieldOffset(0)]
            public IntPtr enumTemplate;

            [FieldOffset(8)]
            public uint flags;

            [FieldOffset(12)]
            public Guid sessionKey;
        }

        [StructLayout(LayoutKind.Explicit, Size = 88)]
        private struct FWPM_NET_EVENT_HEADER0
        {
            [FieldOffset(0)]
            public long timeStamp;

            [FieldOffset(8)]
            public uint flags;

            [FieldOffset(12)]
            public int ipVersion;

            [FieldOffset(16)]
            public byte ipProtocol;

            [FieldOffset(52)]
            public ushort localPort;

            [FieldOffset(54)]
            public ushort remotePort;

            [FieldOffset(56)]
            public uint scopeId;

            [FieldOffset(64)]
            public FWP_BYTE_BLOB appId;

            [FieldOffset(80)]
            public IntPtr userId;
        }

        [StructLayout(LayoutKind.Explicit, Size = 104)]
        private struct FWPM_NET_EVENT0
        {
            [FieldOffset(0)]
            public FWPM_NET_EVENT_HEADER0 header;

            [FieldOffset(88)]
            public int type;

            [FieldOffset(96)]
            public IntPtr classifyDrop;
        }

        [StructLayout(LayoutKind.Explicit, Size = 16)]
        private struct FWPM_NET_EVENT_CLASSIFY_DROP0
        {
            [FieldOffset(0)]
            public ulong filterId;

            [FieldOffset(8)]
            public ushort layerId;
        }

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate void FWPM_NET_EVENT_CALLBACK0(IntPtr context, IntPtr @event);

        [DllImport("fwpuclnt.dll", ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern uint FwpmEngineSetOption0(
            IntPtr engineHandle,
            int option,
            ref FWP_VALUE0 newValue);

        [DllImport("fwpuclnt.dll", ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern uint FwpmNetEventSubscribe0(
            IntPtr engineHandle,
            ref FWPM_NET_EVENT_SUBSCRIPTION0 subscription,
            FWPM_NET_EVENT_CALLBACK0 callback,
            IntPtr context,
            out IntPtr eventsHandle);

        [DllImport("fwpuclnt.dll", ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern uint FwpmNetEventUnsubscribe0(
            IntPtr engineHandle,
            IntPtr eventsHandle);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true, CharSet = CharSet.Unicode)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern uint QueryDosDeviceW(
            string lpDeviceName,
            [Out] char[] lpTargetPath,
            uint ucchMax);

        [DllImport("fwpuclnt.dll", ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern void FwpmFreeMemory0(ref IntPtr p);
    }

    internal interface IDataGuardWfpBackend
    {
        void BeginTransaction();
        void CommitTransaction();
        void AbortTransaction();
        void DeleteFilter(ulong filterId);
        void AddEssentialBaseFilters(List<ulong> filterIds);
        bool TryAddEssentialDnsFilters(List<ulong> filterIds, out string skippedPath);
        bool TryAddAllowedAppFilters(string executablePath, List<ulong> filterIds);
        void AddCatchAllBlockFilters(List<ulong> filterIds);
    }

    internal sealed class DataGuardWfpDiffPlan
    {
        public bool AddCatchAll { get; init; }
        public bool AddEssentialBase { get; init; }
        public bool AddEssentialDns { get; init; }
        public bool RemoveEssentials { get; init; }
        public List<string> RemovedAppKeys { get; init; } = new List<string>();
        public List<(string Key, string ExecutablePath)> AddedApps { get; init; } = new List<(string Key, string ExecutablePath)>();
        public List<string> InvalidSkippedPaths { get; init; } = new List<string>();

        public bool HasChanges =>
            AddCatchAll ||
            AddEssentialBase ||
            AddEssentialDns ||
            RemoveEssentials ||
            RemovedAppKeys.Count > 0 ||
            AddedApps.Count > 0;
    }

    internal sealed class DataGuardWfpFilterState
    {
        private readonly List<ulong> _catchAllFilterIds = new List<ulong>();
        private readonly List<ulong> _essentialBaseFilterIds = new List<ulong>();
        private readonly List<ulong> _essentialDnsFilterIds = new List<ulong>();
        private readonly Dictionary<string, List<ulong>> _allowedAppFilterIds =
            new Dictionary<string, List<ulong>>(StringComparer.OrdinalIgnoreCase);

        public int ActiveFilterCount
        {
            get
            {
                int total = _catchAllFilterIds.Count + _essentialBaseFilterIds.Count + _essentialDnsFilterIds.Count;
                foreach (List<ulong> ids in _allowedAppFilterIds.Values)
                {
                    total += ids.Count;
                }

                return total;
            }
        }

        public bool HasCatchAllFilters => _catchAllFilterIds.Count > 0;
        public bool HasEssentialBaseFilters => _essentialBaseFilterIds.Count > 0;
        public bool HasEssentialDnsFilters => _essentialDnsFilterIds.Count > 0;
        public int ActiveAllowedAppCount => _allowedAppFilterIds.Count;
        public IReadOnlyList<ulong> GetCatchAllFilterIds() => _catchAllFilterIds.ToArray();
        public bool IsCatchAllFilterId(ulong filterId) => _catchAllFilterIds.Contains(filterId);

        public void Clear()
        {
            _catchAllFilterIds.Clear();
            _essentialBaseFilterIds.Clear();
            _essentialDnsFilterIds.Clear();
            _allowedAppFilterIds.Clear();
        }

        public DataGuardWfpDiffPlan PlanDiff(
            IReadOnlyList<string> allowedExecutablePaths,
            bool allowEssentials)
        {
            List<string> invalidSkippedPaths = new List<string>();
            Dictionary<string, string> desiredApps = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            List<string> desiredOrder = new List<string>();

            if (allowedExecutablePaths != null)
            {
                for (int i = 0; i < allowedExecutablePaths.Count; i++)
                {
                    string exePath = allowedExecutablePaths[i];
                    if (!DataGuardAppResolver.IsValidWindowsExecutablePath(exePath, out _))
                    {
                        if (!string.IsNullOrWhiteSpace(exePath))
                        {
                            invalidSkippedPaths.Add(exePath);
                        }

                        continue;
                    }

                    string normalizedKey = DataGuardAppResolver.NormalizePathKey(exePath);
                    if (desiredApps.TryAdd(normalizedKey, exePath))
                    {
                        desiredOrder.Add(normalizedKey);
                    }
                }
            }

            List<string> removedAppKeys = new List<string>();
            foreach (string existingKey in _allowedAppFilterIds.Keys)
            {
                if (!desiredApps.ContainsKey(existingKey))
                {
                    removedAppKeys.Add(existingKey);
                }
            }

            List<(string Key, string ExecutablePath)> addedApps = new List<(string Key, string ExecutablePath)>();
            for (int i = 0; i < desiredOrder.Count; i++)
            {
                string key = desiredOrder[i];
                if (!_allowedAppFilterIds.ContainsKey(key))
                {
                    addedApps.Add((key, desiredApps[key]));
                }
            }

            bool addCatchAll = _catchAllFilterIds.Count == 0;
            bool addEssentialBase = allowEssentials && _essentialBaseFilterIds.Count == 0;
            bool addEssentialDns = allowEssentials && _essentialDnsFilterIds.Count == 0;
            bool removeEssentials = !allowEssentials && (_essentialBaseFilterIds.Count > 0 || _essentialDnsFilterIds.Count > 0);

            return new DataGuardWfpDiffPlan
            {
                AddCatchAll = addCatchAll,
                AddEssentialBase = addEssentialBase,
                AddEssentialDns = addEssentialDns,
                RemoveEssentials = removeEssentials,
                RemovedAppKeys = removedAppKeys,
                AddedApps = addedApps,
                InvalidSkippedPaths = invalidSkippedPaths
            };
        }

        public (int AppliedRuleCount, List<string> SkippedPaths) ApplyDiff(
            IDataGuardWfpBackend backend,
            IReadOnlyList<string> allowedExecutablePaths,
            bool allowEssentials)
        {
            ArgumentNullException.ThrowIfNull(backend);

            DataGuardWfpDiffPlan plan = PlanDiff(allowedExecutablePaths, allowEssentials);
            if (!plan.HasChanges)
            {
                return (ActiveFilterCount, new List<string>(plan.InvalidSkippedPaths));
            }

            List<string> skippedPaths = new List<string>();
            List<ulong> addedEssentialBaseIds = plan.AddEssentialBase ? new List<ulong>(8) : null;
            List<ulong> addedEssentialDnsIds = plan.AddEssentialDns ? new List<ulong>(8) : null;
            List<ulong> addedCatchAllIds = plan.AddCatchAll ? new List<ulong>(4) : null;
            Dictionary<string, List<ulong>> addedAppFilterIds = plan.AddedApps.Count > 0
                ? new Dictionary<string, List<ulong>>(plan.AddedApps.Count, StringComparer.OrdinalIgnoreCase)
                : null;

            bool inTransaction = false;
            try
            {
                backend.BeginTransaction();
                inTransaction = true;

                if (plan.RemoveEssentials)
                {
                    for (int i = 0; i < _essentialBaseFilterIds.Count; i++)
                    {
                        backend.DeleteFilter(_essentialBaseFilterIds[i]);
                    }

                    for (int i = 0; i < _essentialDnsFilterIds.Count; i++)
                    {
                        backend.DeleteFilter(_essentialDnsFilterIds[i]);
                    }
                }

                for (int i = 0; i < plan.RemovedAppKeys.Count; i++)
                {
                    List<ulong> idsToDelete = _allowedAppFilterIds[plan.RemovedAppKeys[i]];
                    for (int j = 0; j < idsToDelete.Count; j++)
                    {
                        backend.DeleteFilter(idsToDelete[j]);
                    }
                }

                if (plan.AddEssentialBase)
                {
                    backend.AddEssentialBaseFilters(addedEssentialBaseIds);
                }

                if (plan.AddEssentialDns)
                {
                    if (!backend.TryAddEssentialDnsFilters(addedEssentialDnsIds, out string skippedDnsPath))
                    {
                        if (!string.IsNullOrWhiteSpace(skippedDnsPath))
                        {
                            skippedPaths.Add(skippedDnsPath);
                        }
                    }
                }

                if (plan.InvalidSkippedPaths.Count > 0)
                {
                    skippedPaths.AddRange(plan.InvalidSkippedPaths);
                }

                for (int i = 0; i < plan.AddedApps.Count; i++)
                {
                    (string key, string exePath) = plan.AddedApps[i];
                    List<ulong> appIds = new List<ulong>(4);
                    if (backend.TryAddAllowedAppFilters(exePath, appIds))
                    {
                        addedAppFilterIds[key] = appIds;
                    }
                    else
                    {
                        skippedPaths.Add(exePath);
                    }
                }

                if (plan.AddCatchAll)
                {
                    backend.AddCatchAllBlockFilters(addedCatchAllIds);
                }

                backend.CommitTransaction();
                inTransaction = false;

                // Commit succeeded: update tracked state atomically.
                if (plan.RemoveEssentials)
                {
                    _essentialBaseFilterIds.Clear();
                    _essentialDnsFilterIds.Clear();
                }

                if (addedEssentialBaseIds != null && addedEssentialBaseIds.Count > 0)
                {
                    _essentialBaseFilterIds.AddRange(addedEssentialBaseIds);
                }

                if (addedEssentialDnsIds != null && addedEssentialDnsIds.Count > 0)
                {
                    _essentialDnsFilterIds.AddRange(addedEssentialDnsIds);
                }

                for (int i = 0; i < plan.RemovedAppKeys.Count; i++)
                {
                    _allowedAppFilterIds.Remove(plan.RemovedAppKeys[i]);
                }

                if (addedAppFilterIds != null)
                {
                    foreach (KeyValuePair<string, List<ulong>> entry in addedAppFilterIds)
                    {
                        _allowedAppFilterIds[entry.Key] = entry.Value;
                    }
                }

                if (addedCatchAllIds != null && addedCatchAllIds.Count > 0)
                {
                    _catchAllFilterIds.AddRange(addedCatchAllIds);
                }

                return (ActiveFilterCount, skippedPaths);
            }
            catch
            {
                if (inTransaction)
                {
                    try
                    {
                        backend.AbortTransaction();
                    }
                    catch
                    {
                        // Best-effort abort; BFE also aborts on session close.
                    }
                }

                throw;
            }
        }
    }

    internal enum DataGuardWfpLayer
    {
        AleAuthConnectV4,
        AleAuthConnectV6,
        AleAuthRecvAcceptV4,
        AleAuthRecvAcceptV6
    }

    internal enum DataGuardWfpConditionKind
    {
        FlagsAllSet,
        AppIdSvchost,
        IpProtocol,
        LocalPort,
        RemotePort,
        IcmpType,
        IcmpCode,
        RemoteIpv6Prefix
    }

    internal sealed class DataGuardWfpConditionDescriptor
    {
        public DataGuardWfpConditionKind Kind { get; init; }
        public uint Uint32Value { get; init; }
        public byte ByteValue { get; init; }
        public ushort Uint16Value { get; init; }
        public string Ipv6PrefixAddress { get; init; }
        public byte Ipv6PrefixLength { get; init; }

        public static DataGuardWfpConditionDescriptor FlagsAllSet(uint flags) =>
            new DataGuardWfpConditionDescriptor { Kind = DataGuardWfpConditionKind.FlagsAllSet, Uint32Value = flags };

        public static DataGuardWfpConditionDescriptor AppIdSvchost() =>
            new DataGuardWfpConditionDescriptor { Kind = DataGuardWfpConditionKind.AppIdSvchost };

        public static DataGuardWfpConditionDescriptor IpProtocol(byte protocol) =>
            new DataGuardWfpConditionDescriptor { Kind = DataGuardWfpConditionKind.IpProtocol, ByteValue = protocol };

        public static DataGuardWfpConditionDescriptor LocalPort(ushort port) =>
            new DataGuardWfpConditionDescriptor { Kind = DataGuardWfpConditionKind.LocalPort, Uint16Value = port };

        public static DataGuardWfpConditionDescriptor RemotePort(ushort port) =>
            new DataGuardWfpConditionDescriptor { Kind = DataGuardWfpConditionKind.RemotePort, Uint16Value = port };

        public static DataGuardWfpConditionDescriptor IcmpType(ushort type) =>
            new DataGuardWfpConditionDescriptor { Kind = DataGuardWfpConditionKind.IcmpType, Uint16Value = type };

        public static DataGuardWfpConditionDescriptor IcmpCode(ushort code) =>
            new DataGuardWfpConditionDescriptor { Kind = DataGuardWfpConditionKind.IcmpCode, Uint16Value = code };

        public static DataGuardWfpConditionDescriptor RemoteIpv6Prefix(string address, byte prefixLength) =>
            new DataGuardWfpConditionDescriptor
            {
                Kind = DataGuardWfpConditionKind.RemoteIpv6Prefix,
                Ipv6PrefixAddress = address,
                Ipv6PrefixLength = prefixLength
            };
    }

    internal sealed class DataGuardWfpFilterDescriptor
    {
        public string Name { get; init; }
        public string Description { get; init; }
        public DataGuardWfpLayer Layer { get; init; }
        public byte Weight { get; init; }
        public bool RequiresSvchostAppId { get; init; }
        public IReadOnlyList<DataGuardWfpConditionDescriptor> Conditions { get; init; }
    }

    /// <summary>
    /// Pure, platform-independent definition of Data Guard essential WFP permit filters.
    /// Consumed directly by <see cref="DataGuardWfpEngine"/> and inspected by unit tests
    /// on both Linux and Windows.
    /// </summary>
    internal static class DataGuardWfpEssentialPolicy
    {
        private static readonly DataGuardWfpLayer[] AllAleLayers =
        {
            DataGuardWfpLayer.AleAuthConnectV4,
            DataGuardWfpLayer.AleAuthConnectV6,
            DataGuardWfpLayer.AleAuthRecvAcceptV4,
            DataGuardWfpLayer.AleAuthRecvAcceptV6
        };

        private static readonly DataGuardWfpLayer[] ConnectLayers =
        {
            DataGuardWfpLayer.AleAuthConnectV4,
            DataGuardWfpLayer.AleAuthConnectV6
        };

        public static IReadOnlyList<DataGuardWfpFilterDescriptor> GetEssentialBaseFilters()
        {
            var filters = new List<DataGuardWfpFilterDescriptor>(8);

            // 1. Loopback PERMIT on Connect V4/V6 and RecvAccept V4/V6.
            for (int i = 0; i < AllAleLayers.Length; i++)
            {
                filters.Add(new DataGuardWfpFilterDescriptor
                {
                    Name = "IslandOS Data Guard: Allow Loopback",
                    Description = "Permits loopback traffic required for local IPC and browser internals.",
                    Layer = AllAleLayers[i],
                    Weight = DataGuardWfpEngine.WeightEssentials,
                    RequiresSvchostAppId = false,
                    Conditions = new[]
                    {
                        DataGuardWfpConditionDescriptor.FlagsAllSet(DataGuardWfpEngine.LoopbackConditionFlag)
                    }
                });
            }

            // 2. ICMPv4 Path MTU Discovery (Destination Unreachable type 3, Fragmentation Needed code 4) inbound only.
            filters.Add(new DataGuardWfpFilterDescriptor
            {
                Name = "IslandOS Data Guard: Allow ICMPv4 PMTUD Inbound",
                Description = "Permits inbound ICMPv4 Fragmentation Needed (type 3, code 4) for Path MTU discovery.",
                Layer = DataGuardWfpLayer.AleAuthRecvAcceptV4,
                Weight = DataGuardWfpEngine.WeightEssentials,
                RequiresSvchostAppId = false,
                Conditions = new[]
                {
                    DataGuardWfpConditionDescriptor.IpProtocol(DataGuardWfpEngine.IPPROTO_ICMP),
                    DataGuardWfpConditionDescriptor.IcmpType(3),
                    DataGuardWfpConditionDescriptor.IcmpCode(4)
                }
            });

            // 3. ICMPv6 NDP/RA/SLAAC (types 133-136) restricted to non-routable link-local unicast (fe80::/10)
            // and link-local multicast (ff02::/16) addresses.
            DataGuardWfpConditionDescriptor[] icmpV6NdpConditions =
            {
                DataGuardWfpConditionDescriptor.IpProtocol(DataGuardWfpEngine.IPPROTO_ICMPV6),
                DataGuardWfpConditionDescriptor.IcmpType(133),
                DataGuardWfpConditionDescriptor.IcmpType(134),
                DataGuardWfpConditionDescriptor.IcmpType(135),
                DataGuardWfpConditionDescriptor.IcmpType(136),
                DataGuardWfpConditionDescriptor.RemoteIpv6Prefix("fe80::", 10),
                DataGuardWfpConditionDescriptor.RemoteIpv6Prefix("ff02::", 16)
            };

            filters.Add(new DataGuardWfpFilterDescriptor
            {
                Name = "IslandOS Data Guard: Allow ICMPv6 NDP Outbound",
                Description = "Permits outbound ICMPv6 NDP/RA/SLAAC (types 133-136) on link-local addresses only.",
                Layer = DataGuardWfpLayer.AleAuthConnectV6,
                Weight = DataGuardWfpEngine.WeightEssentials,
                RequiresSvchostAppId = false,
                Conditions = icmpV6NdpConditions
            });

            filters.Add(new DataGuardWfpFilterDescriptor
            {
                Name = "IslandOS Data Guard: Allow ICMPv6 NDP Inbound",
                Description = "Permits inbound ICMPv6 NDP/RA/SLAAC (types 133-136) on link-local addresses only.",
                Layer = DataGuardWfpLayer.AleAuthRecvAcceptV6,
                Weight = DataGuardWfpEngine.WeightEssentials,
                RequiresSvchostAppId = false,
                Conditions = icmpV6NdpConditions
            });

            // 4. ICMPv6 Path MTU Discovery (Packet Too Big type 2, code 0) inbound only.
            filters.Add(new DataGuardWfpFilterDescriptor
            {
                Name = "IslandOS Data Guard: Allow ICMPv6 PMTUD Inbound",
                Description = "Permits inbound ICMPv6 Packet Too Big (type 2, code 0) for Path MTU discovery.",
                Layer = DataGuardWfpLayer.AleAuthRecvAcceptV6,
                Weight = DataGuardWfpEngine.WeightEssentials,
                RequiresSvchostAppId = false,
                Conditions = new[]
                {
                    DataGuardWfpConditionDescriptor.IpProtocol(DataGuardWfpEngine.IPPROTO_ICMPV6),
                    DataGuardWfpConditionDescriptor.IcmpType(2),
                    DataGuardWfpConditionDescriptor.IcmpCode(0)
                }
            });

            return filters;
        }

        public static IReadOnlyList<DataGuardWfpFilterDescriptor> GetEssentialSvchostFilters()
        {
            var filters = new List<DataGuardWfpFilterDescriptor>(8);

            // 1. DHCPv4 PERMIT scoped to svchost.exe (UDP local 68 <-> remote 67; permits broadcast and unicast renewal).
            filters.Add(new DataGuardWfpFilterDescriptor
            {
                Name = "IslandOS Data Guard: Allow DHCPv4 Outbound",
                Description = "Permits svchost.exe DHCPv4 client requests and unicast renewals.",
                Layer = DataGuardWfpLayer.AleAuthConnectV4,
                Weight = DataGuardWfpEngine.WeightEssentials,
                RequiresSvchostAppId = true,
                Conditions = new[]
                {
                    DataGuardWfpConditionDescriptor.AppIdSvchost(),
                    DataGuardWfpConditionDescriptor.IpProtocol(DataGuardWfpEngine.IPPROTO_UDP),
                    DataGuardWfpConditionDescriptor.LocalPort(68),
                    DataGuardWfpConditionDescriptor.RemotePort(67)
                }
            });

            filters.Add(new DataGuardWfpFilterDescriptor
            {
                Name = "IslandOS Data Guard: Allow DHCPv4 Inbound",
                Description = "Permits svchost.exe DHCPv4 server replies from remote port 67.",
                Layer = DataGuardWfpLayer.AleAuthRecvAcceptV4,
                Weight = DataGuardWfpEngine.WeightEssentials,
                RequiresSvchostAppId = true,
                Conditions = new[]
                {
                    DataGuardWfpConditionDescriptor.AppIdSvchost(),
                    DataGuardWfpConditionDescriptor.IpProtocol(DataGuardWfpEngine.IPPROTO_UDP),
                    DataGuardWfpConditionDescriptor.LocalPort(68),
                    DataGuardWfpConditionDescriptor.RemotePort(67)
                }
            });

            // 2. DHCPv6 PERMIT scoped to svchost.exe (UDP local 546 <-> remote 547; outbound restricted to multicast or link-local).
            filters.Add(new DataGuardWfpFilterDescriptor
            {
                Name = "IslandOS Data Guard: Allow DHCPv6 Outbound",
                Description = "Permits svchost.exe DHCPv6 client requests to multicast or link-local addresses.",
                Layer = DataGuardWfpLayer.AleAuthConnectV6,
                Weight = DataGuardWfpEngine.WeightEssentials,
                RequiresSvchostAppId = true,
                Conditions = new[]
                {
                    DataGuardWfpConditionDescriptor.AppIdSvchost(),
                    DataGuardWfpConditionDescriptor.IpProtocol(DataGuardWfpEngine.IPPROTO_UDP),
                    DataGuardWfpConditionDescriptor.LocalPort(546),
                    DataGuardWfpConditionDescriptor.RemotePort(547),
                    DataGuardWfpConditionDescriptor.RemoteIpv6Prefix("ff00::", 8),
                    DataGuardWfpConditionDescriptor.RemoteIpv6Prefix("fe80::", 10)
                }
            });

            filters.Add(new DataGuardWfpFilterDescriptor
            {
                Name = "IslandOS Data Guard: Allow DHCPv6 Inbound",
                Description = "Permits svchost.exe DHCPv6 server replies from remote port 547.",
                Layer = DataGuardWfpLayer.AleAuthRecvAcceptV6,
                Weight = DataGuardWfpEngine.WeightEssentials,
                RequiresSvchostAppId = true,
                Conditions = new[]
                {
                    DataGuardWfpConditionDescriptor.AppIdSvchost(),
                    DataGuardWfpConditionDescriptor.IpProtocol(DataGuardWfpEngine.IPPROTO_UDP),
                    DataGuardWfpConditionDescriptor.LocalPort(546),
                    DataGuardWfpConditionDescriptor.RemotePort(547)
                }
            });

            // 3. DNS PERMIT for svchost.exe ONLY on remote port 53 (UDP/TCP) Connect V4/V6.
            for (int i = 0; i < ConnectLayers.Length; i++)
            {
                filters.Add(new DataGuardWfpFilterDescriptor
                {
                    Name = "IslandOS Data Guard: Allow DNS (UDP 53)",
                    Description = "Permits system DNS resolution over UDP port 53 only.",
                    Layer = ConnectLayers[i],
                    Weight = DataGuardWfpEngine.WeightEssentials,
                    RequiresSvchostAppId = true,
                    Conditions = new[]
                    {
                        DataGuardWfpConditionDescriptor.AppIdSvchost(),
                        DataGuardWfpConditionDescriptor.IpProtocol(DataGuardWfpEngine.IPPROTO_UDP),
                        DataGuardWfpConditionDescriptor.RemotePort(53)
                    }
                });

                filters.Add(new DataGuardWfpFilterDescriptor
                {
                    Name = "IslandOS Data Guard: Allow DNS (TCP 53)",
                    Description = "Permits system DNS resolution over TCP port 53 only.",
                    Layer = ConnectLayers[i],
                    Weight = DataGuardWfpEngine.WeightEssentials,
                    RequiresSvchostAppId = true,
                    Conditions = new[]
                    {
                        DataGuardWfpConditionDescriptor.AppIdSvchost(),
                        DataGuardWfpConditionDescriptor.IpProtocol(DataGuardWfpEngine.IPPROTO_TCP),
                        DataGuardWfpConditionDescriptor.RemotePort(53)
                    }
                });
            }

            return filters;
        }

        public static IReadOnlyList<DataGuardWfpFilterDescriptor> GetAllEssentialFilters()
        {
            IReadOnlyList<DataGuardWfpFilterDescriptor> baseFilters = GetEssentialBaseFilters();
            IReadOnlyList<DataGuardWfpFilterDescriptor> svchostFilters = GetEssentialSvchostFilters();
            var all = new List<DataGuardWfpFilterDescriptor>(baseFilters.Count + svchostFilters.Count);
            all.AddRange(baseFilters);
            all.AddRange(svchostFilters);
            return all;
        }
    }
}
