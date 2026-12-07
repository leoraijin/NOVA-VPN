using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text;
using System.Web.Script.Serialization;
using static NovaVpn.ConfigBuilder;

namespace NovaVpn;

// Accept only the VLESS TCP fields needed by Claude's service-owned worker.
// The pipe cannot provide a full Xray config, socket options or any egress path.
internal sealed class ClaudeXrayConnection
{
    private const int MaxConfigSize = 16384;
    private const string Invalid = "Этот профиль Xray использует параметры, недоступные в режиме Claude.";
    private readonly Dictionary<string, object> user, transport;

    private ClaudeXrayConnection(Dictionary<string, object> user, Dictionary<string, object> transport)
    {
        this.user = user;
        this.transport = transport;
    }

    internal static bool Supports(VpnProfile profile)
    {
        if (profile?.Protocol != XrayInterop.Protocol || profile.CorporateProxy?.Enabled == true ||
            profile.HasMissingCorporateBase || !String.IsNullOrEmpty(profile.EffectivePortableOutboundJson)) return false;
        try { Parse(profile.RawJson, profile.Server, profile.Port); return true; }
        catch (FormatException) { return false; }
    }

    internal static ClaudeXrayConnection Parse(string json, string host, int port)
    {
        if (String.IsNullOrEmpty(json) || json.Length > MaxConfigSize || Encoding.UTF8.GetByteCount(json) > MaxConfigSize ||
            String.IsNullOrEmpty(host) || host.Length > 253 || Uri.CheckHostName(host) == UriHostNameType.Unknown ||
            port < 1 || port > 65535) throw new FormatException(Invalid);
        object parsed;
        try
        {
            parsed = new JavaScriptSerializer { MaxJsonLength = MaxConfigSize, RecursionLimit = 16 }.DeserializeObject(json);
        }
        catch (Exception error) when (error is ArgumentException || error is InvalidOperationException)
        {
            throw new FormatException(Invalid);
        }

        var outbound = Map(parsed, "protocol", "settings", "streamSettings");
        if (Text(outbound, "protocol", 5) != "vless") throw new FormatException(Invalid);
        var settings = Map(Field(outbound, "settings"), "vnext");
        var server = Map(Array(Field(settings, "vnext"), 1, 1)[0], "address", "port", "users");
        if (Text(server, "address", 253) != host || Number(Field(server, "port"), 1, 65535) != port)
            throw new FormatException(Invalid);
        var user = Map(Array(Field(server, "users"), 1, 1)[0], "id", "flow", "encryption");
        if (!Guid.TryParseExact(Text(user, "id", 36), "D", out var id) || id == Guid.Empty)
            throw new FormatException(Invalid);
        string flow = Text(user, "flow", 16, ""), encryption = Text(user, "encryption", 1700, "none");
        if (flow != "" && flow != "xtls-rprx-vision" || !ValidEncryption(encryption)) throw new FormatException(Invalid);

        var options = Map(Field(outbound, "streamSettings"), "network", "security", "realitySettings", "finalmask",
            "tcpSettings", "rawSettings");
        if (options.TryGetValue("tcpSettings", out var tcpSettings)) Map(tcpSettings);
        if (options.TryGetValue("rawSettings", out var rawSettings)) Map(rawSettings);
        string network = Text(options, "network", 3, "tcp"), security = Text(options, "security", 7, "none");
        if (network != "tcp" && network != "raw" || security != "none" && security != "reality" ||
            flow != "" && security == "none" && encryption == "none") throw new FormatException(Invalid);
        var stream = Obj("network", network, "security", security);
        if (security == "reality")
        {
            var reality = Map(Field(options, "realitySettings"), "serverName", "publicKey", "password", "shortId", "fingerprint");
            string name = Text(reality, "serverName", 253), fingerprint = Text(reality, "fingerprint", 32);
            string key = Text(reality, "publicKey", 43, ""), password = Text(reality, "password", 43, "");
            string shortId = Text(reality, "shortId", 16, "");
            if (Uri.CheckHostName(name) != UriHostNameType.Dns || (key.Length == 0) == (password.Length == 0) ||
                !Base64Url(key + password, 43) || shortId.Length % 2 != 0 || !shortId.All(Uri.IsHexDigit) ||
                fingerprint.Length == 0 || !fingerprint.All(TokenCharacter))
                throw new FormatException(Invalid);
            stream["realitySettings"] = Obj("serverName", name, "password", key + password, "shortId", shortId,
                "fingerprint", fingerprint, "show", false);
        }
        else if (options.ContainsKey("realitySettings")) throw new FormatException(Invalid);

        if (options.TryGetValue("finalmask", out var masks))
        {
            var finalmask = Map(masks, "tcp");
            stream["finalmask"] = Obj("tcp", Array(Field(finalmask, "tcp"), 0, 4).Select(ReadMask).ToArray());
        }
        return new ClaudeXrayConnection(Obj("id", id.ToString("D"), "flow", flow, "encryption", encryption), stream);
    }

    private static Dictionary<string, object> ReadMask(object value)
    {
        var mask = Map(value, "type", "settings");
        string type = Text(mask, "type", 20);
        if (type == "fragment")
        {
            var settings = Map(Field(mask, "settings"), "packets", "lengths", "delays", "maxSplit");
            string packets = Text(settings, "packets", 16);
            var lengths = Array(Field(settings, "lengths"), 1, 8);
            var delays = Array(Field(settings, "delays"), 1, 8);
            return Obj("type", type, "settings", Obj(
                "packets", packets == "tlshello" ? packets : Range(packets, 1, 128),
                "lengths", lengths.Select((item, index) => Range(item, index == lengths.Length - 1 ? 1 : 0, 65535)).ToArray(),
                "delays", delays.Select(item => Range(item, 0, 1000)).ToArray(),
                "maxSplit", Range(Text(settings, "maxSplit", 16, "0"), 0, 128)));
        }
        if (type == "header-custom")
        {
            var settings = Map(Field(mask, "settings"), "clients", "servers");
            return Obj("type", type, "settings", Obj("clients", ReadHeaders(Field(settings, "clients")),
                "servers", ReadHeaders(Field(settings, "servers"))));
        }
        throw new FormatException(Invalid);
    }

    private static object ReadHeaders(object value) =>
        Array(value, 1, 8).Select(sequence => Array(sequence, 1, 8).Select(item =>
        {
            var header = Map(item, "type", "delay", "packet", "rand", "randRange");
            string type = Text(header, "type", 8);
            int delay = header.TryGetValue("delay", out var valueDelay) ? Number(valueDelay, 0, 1000) : 0;
            if (type == "hex" && !header.ContainsKey("rand") && !header.ContainsKey("randRange"))
            {
                string packet = Text(header, "packet", 2048);
                if (packet.Length == 0 || packet.Length % 2 != 0 || !packet.All(Uri.IsHexDigit))
                    throw new FormatException(Invalid);
                return Obj("type", type, "delay", delay, "packet", packet);
            }
            if (type == "array" && !header.ContainsKey("packet"))
                return Obj("type", type, "delay", delay, "rand", Number(Field(header, "rand"), 1, 1024),
                    "randRange", Range(Text(header, "randRange", 8, "0-255"), 0, 255));
            throw new FormatException(Invalid);
        }).ToArray()).ToArray();

    internal string Render(string address, int upstreamPort, int port, string userName, string password, string interfaceName)
    {
        var stream = new Dictionary<string, object>(transport) { ["sockopt"] = Obj("interface", interfaceName) };
        var outbound = Obj("protocol", "vless", "tag", "protected-vpn", "streamSettings", stream,
            "settings", Obj("vnext", new[] { Obj("address", address, "port", upstreamPort, "users", new[] { user }) }));
        var inbound = Obj("protocol", "socks", "listen", "127.0.0.1", "port", port, "settings",
            Obj("auth", "password", "udp", false, "users", new[] { Obj("user", userName, "pass", password) }));
        return new JavaScriptSerializer().Serialize(Obj("log", Obj("loglevel", "none"), "inbounds", new[] { inbound },
            "outbounds", new[] { outbound }));
    }

    private static bool ValidEncryption(string value)
    {
        if (value == "none") return true;
        string[] fields = value.Split('.');
        return fields.Length == 4 && fields[0] == "mlkem768x25519plus" &&
            (fields[1] == "native" || fields[1] == "xorpub" || fields[1] == "random") &&
            (fields[2] == "0rtt" || fields[2] == "1rtt") &&
            (Base64Url(fields[3], 1579) || Base64Url(fields[3], 43));
    }

    private static bool Base64Url(string value, int length) => value.Length == length && value.All(TokenCharacter);
    private static bool TokenCharacter(char c) =>
        (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '_' || c == '-';

    private static string Range(object value, int minimum, int maximum)
    {
        if (!(value is string text) || text.Length > 16) throw new FormatException(Invalid);
        var elements = text.Split('-');
        if (elements.Length > 2) throw new FormatException(Invalid);
        int previous = minimum;
        foreach (var element in elements)
        {
            if (!Int32.TryParse(element, NumberStyles.None, CultureInfo.InvariantCulture, out int number) ||
                number < previous || number > maximum) throw new FormatException(Invalid);
            previous = number;
        }
        return text;
    }

    private static object Field(Dictionary<string, object> map, string name) =>
        map.TryGetValue(name, out var result) ? result : throw new FormatException(Invalid);

    private static string Text(Dictionary<string, object> map, string name, int maximum, string fallback = null)
    {
        if (!map.TryGetValue(name, out var value) && fallback != null) return fallback;
        return value is string text && text.Length <= maximum && !text.Any(Char.IsControl) ? text : throw new FormatException(Invalid);
    }

    private static int Number(object value, int minimum, int maximum) =>
        value is int number && number >= minimum && number <= maximum ? number : throw new FormatException(Invalid);

    private static Dictionary<string, object> Map(object value, params string[] keys) =>
        value is Dictionary<string, object> map && map.Keys.All(keys.Contains) ? map : throw new FormatException(Invalid);

    private static object[] Array(object value, int minimum, int maximum) =>
        value is object[] items && items.Length >= minimum && items.Length <= maximum ? items : throw new FormatException(Invalid);
}
