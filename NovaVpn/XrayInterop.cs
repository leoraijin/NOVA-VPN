using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Web.Script.Serialization;
using static NovaVpn.ConfigBuilder;

namespace NovaVpn;

internal sealed class XrayInterop : IDisposable
{
    internal const string Protocol = "xray";
    private const string EgressTag = "nova-xray-egress";
    private readonly TcpListener vpn = new TcpListener(IPAddress.Loopback, 0);
    private readonly TcpListener egress = new TcpListener(IPAddress.Loopback, 0);
    private readonly string user = Guid.NewGuid().ToString("N");
    private readonly string password = Guid.NewGuid().ToString("N");
    private readonly string egressUser = Guid.NewGuid().ToString("N");
    private readonly string egressPassword = Guid.NewGuid().ToString("N");
    private readonly int egressPort;
    internal VpnProfile BridgeProfile { get; }
    internal string NativeConfig { get; }
    internal static string Executable => Path.Combine(Path.GetDirectoryName(typeof(XrayInterop).Assembly.Location), "core", "xray.exe");
    private static JavaScriptSerializer Json() => new JavaScriptSerializer { MaxJsonLength = 8 * 1024 * 1024, RecursionLimit = 64 };

    internal XrayInterop(VpnProfile profile)
    {
        if (!File.Exists(Executable)) throw new FileNotFoundException("В комплекте NOVA отсутствует ядро Xray.", Executable);
        var outbound = Json().DeserializeObject(profile.RawJson) as Dictionary<string, object>;
        // Recheck stored archives before admitting an opaque outbound into the worker.
        if (outbound == null || !outbound.TryGetValue("protocol", out var protocol) || !Equals(protocol, "vless") ||
            outbound.Keys.Any(key => key != "tag" && key != "protocol" && key != "settings" && key != "streamSettings") ||
            !outbound.TryGetValue("streamSettings", out var streamValue) || !(streamValue is Dictionary<string, object> stream) || stream.ContainsKey("sockopt") ||
            !outbound.TryGetValue("settings", out var settingsValue) || !(settingsValue is Dictionary<string, object> settings) ||
            !settings.TryGetValue("vnext", out var serversValue) || !(serversValue is object[] servers) || servers.Length != 1 ||
            !(servers[0] is Dictionary<string, object> server) || !server.TryGetValue("address", out var address) || !Equals(address, profile.Server) ||
            !server.TryGetValue("port", out var port) || !Equals(port, profile.Port) ||
            profile.Port < 1 || profile.Port > 65535 || Uri.CheckHostName(profile.Server) == UriHostNameType.Unknown)
            throw new FormatException("Некорректный сохранённый сервер Xray.");

        try
        {
            vpn.ExclusiveAddressUse = egress.ExclusiveAddressUse = true;
            vpn.Start();
            egress.Start();
            int vpnPort = ((IPEndPoint)vpn.LocalEndpoint).Port;
            egressPort = ((IPEndPoint)egress.LocalEndpoint).Port;
            BridgeProfile = new VpnProfile { Name = profile.Name, Protocol = "socks", Server = "127.0.0.1", Port = vpnPort,
                PortableOutboundJson = Json().Serialize(Obj("type", "socks", "server", "127.0.0.1", "server_port", vpnPort,
                    "version", "5", "username", user, "password", password)) };
            outbound["tag"] = "nova-xray-vless";
            stream["sockopt"] = Obj("dialerProxy", EgressTag);
            var ingress = Obj("protocol", "socks", "listen", "127.0.0.1", "port", vpnPort, "settings",
                Obj("auth", "password", "udp", true, "ip", "127.0.0.1", "users", new[] { Obj("user", user, "pass", password) }));
            var upstream = Obj("tag", EgressTag, "protocol", "socks", "settings", Obj("servers", new[]
                { Obj("address", "127.0.0.1", "port", egressPort, "users", new[] { Obj("user", egressUser, "pass", egressPassword) }) }));
            NativeConfig = Json().Serialize(Obj("log", Obj("loglevel", "none"), "inbounds", new[] { ingress },
                "outbounds", new[] { outbound, upstream }));
        }
        catch { Dispose(); throw; }
    }

    internal string AttachPhysicalEgress(string config, VpnProfile profile)
    {
        var root = (Dictionary<string, object>)Json().DeserializeObject(config);
        var inbounds = ((object[])root["inbounds"]).ToList();
        inbounds.Add(Obj("type", "mixed", "tag", EgressTag, "listen", "127.0.0.1", "listen_port", egressPort,
            "users", new[] { Obj("username", egressUser, "password", egressPassword) }));
        root["inbounds"] = inbounds;
        var route = (Dictionary<string, object>)root["route"];
        var rules = route.TryGetValue("rules", out var existing) ? ((object[])existing).ToList() : new List<object>();
        // Allow this authenticated listener to dial only the actual VPN endpoint.
        var direct = Obj("inbound", new[] { EgressTag }, "port", new[] { profile.Port }, "action", "route", "outbound", "direct");
        if (IPAddress.TryParse(profile.Server.Trim('[', ']'), out var ip))
            direct["ip_cidr"] = new[] { ip + (ip.AddressFamily == AddressFamily.InterNetwork ? "/32" : "/128") };
        else
            direct["domain"] = new[] { profile.Server.TrimEnd('.').ToLowerInvariant() };
        rules.Insert(0, Obj("inbound", new[] { EgressTag }, "action", "reject"));
        rules.Insert(0, direct);
        route["rules"] = rules;
        return Json().Serialize(root);
    }

    public void Dispose()
    {
        vpn.Stop();
        egress.Stop();
    }
}
