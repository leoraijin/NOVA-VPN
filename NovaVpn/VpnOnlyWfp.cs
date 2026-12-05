using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace NovaVpn;

public sealed partial class TrafficGuardNativeStore
{
    internal sealed partial class VpnOnlyWfp : IDisposable
    {
        private const string DisplayName = "NOVA VPN / Apps only";
        private const string Annotation = "NOVA-VPN-ONLY-1";
        private readonly TrafficGuardNativeStore native;
        private IntPtr permits;
        private GuardCoreEndpointBinding binding;
        private int claudeProxyPort;

        private VpnOnlyWfp(TrafficGuardNativeStore native) { this.native = native; }

        internal static VpnOnlyWfp ForService() => new VpnOnlyWfp(OpenForService());

        internal bool HasFilters() => native.HasVpnOnlyFilters();

        internal void SetDenials(VpnOnlyAppPolicy policy)
        {
            native.DemandWrite(true);
            using var paths = new LocalApplicationLease(policy.Applications);
            native.ValidateFilterLayers(policy.Denials);
            RevokePermits();

            IntPtr engine = native.engine;
            WriteTransaction(engine, () =>
            {
                using (var arena = new GuardNativeArena())
                {
                    // The lifetime of these denials does not depend on SCM
                    // enabling the service again or the core restarting.
                    native.EnsureProvider(arena, VpnOnlyAppPolicy.ProviderKey, VpnOnlyAppPolicy.SublayerKey, null, DisplayName, VpnOnlyAppPolicy.SublayerWeight);
                    var expected = Project(arena, policy.Denials);
                    if (Conflicts(engine, expected))
                        throw new InvalidOperationException("Обнаружено несовместимое правило сетевого фильтра Windows.");

                    // Replace the exact app policy atomically. The protected
                    // apps never switch through an empty intermediate policy.
                    native.DeleteVpnOnlyFilters();
                    AddFilters(engine, arena, expected);
                }
            });
            if (!Verify(policy)) throw new IOException("Подтверждение запрета прямого выхода не прошло.");
        }

        internal bool Verify(VpnOnlyAppPolicy policy)
        {
            if (binding != null && binding.Tunnel == null) return false;
            using var paths = new LocalApplicationLease(policy.Applications);
            IEnumerable<GuardFilter> rules = policy.Denials;
            if (binding != null) rules = rules.Concat(policy.TunnelPermits(binding));
            if (claudeProxyPort != 0) rules = rules.Concat(policy.ClaudeProxyPermits(claudeProxyPort));
            return ReadTransaction(native.engine, () =>
            {
                using var arena = new GuardNativeArena();
                return VerifyCore(native.engine, Project(arena, rules));
            });
        }

        internal void AllowAttestedTunnel(VpnOnlyAppPolicy policy, GuardCoreEndpointBinding tunnelBinding) =>
            AllowTemporarily(policy, policy.TunnelPermits(tunnelBinding), () => tunnelBinding.Read(),
                () => binding = tunnelBinding);

        internal void AllowClaudeProxy(VpnOnlyAppPolicy policy, int port, Func<bool> listenerReady) =>
            AllowTemporarily(policy, policy.ClaudeProxyPermits(port), () =>
            {
                if (!listenerReady()) throw new IOException("Локальный прокси Claude недоступен.");
            }, () => claudeProxyPort = port);

        private void AllowTemporarily(VpnOnlyAppPolicy policy, IReadOnlyCollection<GuardFilter> allowed,
            Action validateEndpoint, Action rememberGrant)
        {
            native.DemandWrite(true);
            if (permits != IntPtr.Zero) throw new InvalidOperationException("A dynamic permission session already exists.");
            using var paths = new LocalApplicationLease(policy.Applications);
            native.ValidateFilterLayers(allowed);

            var session = new GuardWfp.Session { Key = Guid.NewGuid(), Flags = 1, Timeout = 10000 };
            GuardWfp.Check(GuardWfp.FwpmEngineOpen0(null, 10, IntPtr.Zero, ref session, out permits));
            try
            {
                WriteTransaction(permits, () =>
                {
                    validateEndpoint();
                    using (var arena = new GuardNativeArena())
                    {
                        // Verify the persistent protection in the same native
                        // transaction that creates the bounded permissions.
                        if (!VerifyCore(permits, Project(arena, policy.Denials)))
                            throw new IOException("Защита приложений в Windows не подтверждена.");
                        AddFilters(permits, arena, Project(arena, allowed));
                    }
                });
                rememberGrant();
                if (!Verify(policy)) throw new IOException("Windows не подтвердила временное разрешение.");
            }
            catch
            {
                RevokePermits();
                throw;
            }
        }

        internal void RevokePermits()
        {
            if (permits == IntPtr.Zero) return;
            // Also available in service STOP_PENDING. Closing this session
            // can only remove permissions, and runs before core teardown.
            TrafficGuardServiceIdentity.DemandProcess();
            GuardWfp.Check(GuardWfp.FwpmEngineClose0(permits));
            permits = IntPtr.Zero;
            binding = null;
            claudeProxyPort = 0;
        }

        internal void Remove()
        {
            RevokePermits();
            native.RemoveVpnOnlyFilters();
        }

        public void Dispose()
        {
            try { RevokePermits(); }
            finally { native.Dispose(); }
        }

        private static GuardWfp.Filter[] Project(GuardNativeArena arena, IEnumerable<GuardFilter> rules) =>
            rules.Select(rule => arena.Filter(rule, Annotation, VpnOnlyAppPolicy.ProviderKey,
                VpnOnlyAppPolicy.SublayerKey, DisplayName)).ToArray();

        private static void AddFilters(IntPtr engine, GuardNativeArena arena, IEnumerable<GuardWfp.Filter> filters)
        {
            IntPtr security = arena.Security();
            foreach (var value in filters)
            {
                var filter = value;
                GuardWfp.Check(GuardWfp.FwpmFilterAdd0(engine, ref filter, security, out _));
            }
        }

        private bool VerifyCore(IntPtr engine, GuardWfp.Filter[] expected)
        {
            if (!VerifyRegistration(engine, VpnOnlyAppPolicy.ProviderKey, VpnOnlyAppPolicy.SublayerKey, null, VpnOnlyAppPolicy.SublayerWeight)) return false;
            var readback = new GuardNativeReadbackSet(expected);
            bool conflict = Conflicts(engine, expected, readback);
            return readback.Complete && !conflict;
        }

        private bool Conflicts(IntPtr engine, GuardWfp.Filter[] expected, GuardNativeReadbackSet readback = null)
        {
            bool conflict = false;
            var appValues = expected.SelectMany(NativeConditions).Where(condition => condition.Field == GuardWfp.App)
                .Select(condition => condition.Value).GroupBy(value => value.Data.Pointer).Select(group => group.First()).ToArray();
            var layers = new HashSet<Guid>(expected.Select(filter => filter.Layer));
            var priorities = new Dictionary<Guid, ushort>();

            native.VisitFilters(filter =>
            {
                if (IsVpnOnlyFilter(filter))
                {
                    readback?.Accept(filter);
                    return;
                }
                if (conflict || !layers.Contains(filter.Layer) || (filter.Flags & 2u) != 0) return;
                bool same = filter.Sublayer == VpnOnlyAppPolicy.SublayerKey;
                if (same)
                {
                    conflict = true;
                    return;
                }

                bool unknownCallout = (filter.Action.Type & 0x4000u) != 0;
                bool hardPermit = filter.Action.Type == 0x1002u && (filter.Flags & 8u) != 0;
                if ((!unknownCallout && !hardPermit) || (filter.Flags & 0x20u) != 0) return;

                // A foreign priority tie is unsafe unless its exact image
                // conditions exclude every selected application.
                if (!priorities.TryGetValue(filter.Sublayer, out ushort weight))
                {
                    Guid key = filter.Sublayer;
                    IntPtr pointer = IntPtr.Zero;
                    try
                    {
                        GuardWfp.Check(GuardWfp.FwpmSubLayerGetByKey0(engine, ref key, out pointer));
                        if (pointer == IntPtr.Zero) throw new InvalidDataException("Empty WFP sublayer.");
                        weight = Marshal.PtrToStructure<GuardWfp.Sublayer>(pointer).Weight;
                        priorities.Add(key, weight);
                    }
                    finally { if (pointer != IntPtr.Zero) GuardWfp.FwpmFreeMemory0(ref pointer); }
                }
                if (weight < VpnOnlyAppPolicy.SublayerWeight) return;
                var appConditions = NativeConditions(filter).Where(condition => condition.Field == GuardWfp.App).ToArray();
                conflict = appConditions.Length == 0 || appConditions.Any(condition => condition.Match != 0 ||
                    condition.Value.Type != 12 || appValues.Any(app => GuardNativeReadback.ValueEqual(condition.Value, app)));
            }, engine);
            return conflict;
        }

        private static IEnumerable<GuardWfp.Condition> NativeConditions(GuardWfp.Filter filter)
        {
            if (filter.Count > 1024 || (filter.Count != 0 && filter.Conditions == IntPtr.Zero))
                throw new InvalidDataException("Invalid WFP filter condition list.");
            int size = Marshal.SizeOf<GuardWfp.Condition>();
            for (int i = 0; i < filter.Count; i++)
                yield return Marshal.PtrToStructure<GuardWfp.Condition>(IntPtr.Add(filter.Conditions, i * size));
        }

        private static T ReadTransaction<T>(IntPtr engine, Func<T> read)
        {
            GuardWfp.Check(GuardWfp.FwpmTransactionBegin0(engine, 1));
            try { return read(); }
            finally { GuardWfp.FwpmTransactionAbort0(engine); }
        }

        internal static void WriteTransaction(IntPtr engine, Action write)
        {
            GuardWfp.Check(GuardWfp.FwpmTransactionBegin0(engine, 0));
            bool committed = false;
            try
            {
                write();
                GuardWfp.Check(GuardWfp.FwpmTransactionCommit0(engine));
                committed = true;
            }
            finally { if (!committed) GuardWfp.FwpmTransactionAbort0(engine); }
        }
    }

    private static bool IsVpnOnlyFilter(GuardWfp.Filter filter) =>
        filter.Provider != IntPtr.Zero && Marshal.PtrToStructure<Guid>(filter.Provider) == VpnOnlyAppPolicy.ProviderKey;

    internal bool HasVpnOnlyFilters()
    {
        bool present = false;
        VisitFilters(filter => { if (IsVpnOnlyFilter(filter)) present = true; });
        return present;
    }

    private void DeleteVpnOnlyFilters()
    {
        var keys = new List<Guid>();
        VisitFilters(filter => { if (IsVpnOnlyFilter(filter)) keys.Add(filter.Key); });
        foreach (Guid filterKey in keys)
        {
            Guid key = filterKey;
            GuardWfp.Check(GuardWfp.FwpmFilterDeleteByKey0(engine, ref key));
        }
    }

    internal void RemoveVpnOnlyFilters()
    {
        DemandWrite();
        VpnOnlyWfp.WriteTransaction(engine, DeleteVpnOnlyFilters);
        if (HasVpnOnlyFilters()) throw new IOException("Проверка снятия защиты приложений не прошла.");
    }

    // Pin local components before resolving their native image IDs so a
    // writable junction cannot send a SYSTEM image lookup over the network.
    private sealed class LocalApplicationLease : IDisposable
    {
        private readonly Dictionary<string, SafeFileHandle> handles =
            new Dictionary<string, SafeFileHandle>(StringComparer.OrdinalIgnoreCase);

        internal LocalApplicationLease(IEnumerable<string> applications)
        {
            try
            {
                foreach (string path in applications)
                {
                    string root = Path.GetPathRoot(path);
                    if (new DriveInfo(root).DriveType != DriveType.Fixed)
                        throw new IOException("Для защиты приложений нужен файл на локальном диске.");
                    string parent = root;
                    string[] components = path.Substring(root.Length).Split('\\');
                    for (int i = 0; i < components.Length; i++)
                    {
                        parent = Path.Combine(parent, components[i]);
                        Pin(parent, i + 1 < components.Length);
                    }
                }
            }
            catch { Dispose(); throw; }
        }

        private void Pin(string path, bool directory)
        {
            if (handles.ContainsKey(path)) return;
            const uint ReadAttributes = 0x80, ShareRead = 1, OpenExisting = 3,
                OpenReparsePoint = 0x00200000, BackupSemantics = 0x02000000;
            var handle = CreateFile(path, ReadAttributes, ShareRead, IntPtr.Zero, OpenExisting,
                OpenReparsePoint | (directory ? BackupSemantics : 0u), IntPtr.Zero);
            try
            {
                if (handle.IsInvalid || !GetFileInformationByHandleEx(handle, 9, out var attributes, 8))
                    throw new IOException("Не удалось проверить путь приложения.", new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()));
                if ((attributes.Flags & 0x400u) != 0 || ((attributes.Flags & 0x10u) != 0) != directory)
                    throw new IOException("Выберите исходный .exe на локальном диске.");
                handles.Add(path, handle);
                handle = null;
            }
            finally { handle?.Dispose(); }
        }

        public void Dispose()
        {
            foreach (var handle in handles.Values) handle.Dispose();
            handles.Clear();
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct AttributeTag { public uint Flags, Tag; }
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFile(string fileName, uint access, uint share, IntPtr security,
            uint disposition, uint flags, IntPtr template);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int informationClass,
            out AttributeTag information, uint size);
    }
}
