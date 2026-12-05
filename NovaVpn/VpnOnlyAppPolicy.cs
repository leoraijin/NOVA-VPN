using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace NovaVpn;

internal sealed class VpnOnlyAppPolicy
{
    internal const int MaxApplications = 64;
    // Windows 11 BFE returns 0xFFFE for a custom sublayer requested
    // at 0xFFFF. Register the effective priority explicitly and inspect
    // potential overrides at that priority and above.
    internal const ushort SublayerWeight = 0xfffe;

    // A distinct namespace keeps per-app protection out of the independent
    // system-wide guard's replacement and emergency cleanup transactions.
    internal static readonly Guid ProviderKey = new Guid("9752f769-08e3-4342-ac12-ca5fa58d18e2");
    internal static readonly Guid SublayerKey = new Guid("debf648e-677f-4ae4-937c-077f011c7542");

    private const uint Persistent = 1;
    private const ulong DefaultDenyWeight = 1;
    private const ulong TunnelPermitWeight = 10000;
    private const ulong LoopbackDenyWeight = 20000;
    private static readonly GuardLayer[] Layers =
    {
        GuardLayer.ConnectV4, GuardLayer.ConnectV6, GuardLayer.AcceptV4, GuardLayer.AcceptV6
    };

    internal string OwnerSid { get; }
    internal ReadOnlyCollection<string> Applications { get; }
    internal ReadOnlyCollection<GuardFilter> Denials { get; }

    internal VpnOnlyAppPolicy(string authenticatedOwnerSid, IEnumerable<string> applications)
    {
        var owner = new SecurityIdentifier(authenticatedOwnerSid);
        if (!owner.IsAccountSid()) throw new FormatException("Требуется SID пользователя Windows.");
        OwnerSid = owner.Value;

        Applications = Array.AsReadOnly(NormalizeApplications(applications));
        if (Applications.Count == 0) throw new FormatException("Выберите хотя бы одно приложение.");

        var filters = new List<GuardFilter>();
        foreach (string path in Applications)
        {
            foreach (GuardLayer layer in Layers)
            {
                filters.Add(Rule(path, layer, "app-deny", false, Persistent, DefaultDenyWeight));
                filters.Add(Rule(path, layer, "loopback-deny", false, Persistent, LoopbackDenyWeight,
                    new GuardCondition(GuardField.Loopback, "1")));
            }
        }
        Denials = filters.AsReadOnly();
    }

    internal static string[] NormalizeApplications(IEnumerable<string> applications)
    {
        if (applications == null) throw new ArgumentNullException(nameof(applications));
        var paths = applications.Take(MaxApplications + 1).ToArray();
        if (paths.Length > MaxApplications || paths.Any(path => path == null || path.Length > 1024) ||
            paths.Sum(path => Encoding.UTF8.GetByteCount(path)) > 32768)
            throw new FormatException("Список приложений превышает допустимый размер.");
        return paths.Select(TrafficGuardCompiler.LocalExecutable).Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    internal ReadOnlyCollection<GuardFilter> TunnelPermits(GuardCoreEndpointBinding binding)
    {
        if (binding == null) throw new ArgumentNullException(nameof(binding));
        var tunnel = binding.Tunnel;
        if (tunnel == null) throw new InvalidOperationException("Туннель NOVA ещё не подтверждён.");
        binding.Read();
        var filters = new List<GuardFilter>();
        string luid = tunnel.Luid.ToString(CultureInfo.InvariantCulture);
        foreach (string path in Applications)
        {
            foreach (GuardLayer layer in Layers)
            {
                // LocalInterface associates the source address with an adapter.
                // NextHopInterface identifies the interface chosen for egress.
                var field = layer == GuardLayer.ConnectV4 || layer == GuardLayer.ConnectV6
                    ? GuardField.NextHopInterface : GuardField.ArrivalInterface;
                filters.Add(Rule(path, layer, "tunnel-permit", true, 0, TunnelPermitWeight, new GuardCondition(field, luid)));
            }
        }
        return filters.AsReadOnly();
    }

    internal GuardFilter[] ClaudeProxyPermits(int port)
    {
        if (port < 1 || port > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        return Applications.Select(path => Rule(path, GuardLayer.ConnectV4, "claude-proxy", true,
            0, LoopbackDenyWeight + 1, new GuardCondition(GuardField.Loopback, "1"),
            new GuardCondition(GuardField.RemoteAddress, "127.0.0.1"),
            new GuardCondition(GuardField.RemotePort, port.ToString(CultureInfo.InvariantCulture)),
            new GuardCondition(GuardField.Protocol, "6"))).ToArray();
    }

    private GuardFilter Rule(string path, GuardLayer layer, string role, bool permit, uint flags, ulong weight,
        params GuardCondition[] limits)
    {
        var identity = new[]
        {
            new GuardCondition(GuardField.Application, path),
            new GuardCondition(GuardField.OwnerUser, OwnerSid)
        };
        return GuardFilter.WithKey(FilterKey(path, layer, role), role, layer, permit, flags, weight,
            identity.Concat(limits).ToArray());
    }

    private Guid FilterKey(string path, GuardLayer layer, string role)
    {
        // Stable across a service restart, including differences in path case
        // and list order. No admin-provided native IDs enter this policy.
        using (var data = new MemoryStream())
        {
            using (var writer = new BinaryWriter(data, Encoding.UTF8, true))
            {
                writer.Write(ProviderKey.ToByteArray());
                writer.Write(OwnerSid);
                writer.Write(path.ToUpperInvariant());
                writer.Write((int)layer);
                writer.Write(role);
            }
            using (var hash = SHA256.Create())
                return new Guid(hash.ComputeHash(data.ToArray()).Take(16).ToArray());
        }
    }
}
