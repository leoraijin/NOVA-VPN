using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace NovaVpn;

// The ordinary multi-VPN core can return synthetic addresses in DNS replies.
// Explicit proxy requests resolve their original hostname through the approved exit.
internal static class ClaudeFakeIp
{
    private static readonly IPAddress dnsV4 = IPAddress.Parse("1.1.1.1");
    private static readonly IPAddress dnsV6 = IPAddress.Parse("2606:4700:4700::1111");

    internal static bool IsSynthetic(IPAddress address)
    {
        byte[] bytes = address.GetAddressBytes();
        return bytes.Length == 4 ? bytes[0] == 198 && (bytes[1] == 18 || bytes[1] == 19) :
            bytes[0] == 0xfc && bytes[1] == 0 && (bytes[2] & 0xc0) == 0;
    }

    internal static async Task<IPAddress> QueryAddressAsync(string hostname, AddressFamily family,
        Func<IPAddress, int, CancellationToken, Task<Socket>> connect, CancellationToken token)
    {
        string name = NormalizeDomain(hostname);
        if (name == null || name.EndsWith(".local", StringComparison.Ordinal))
            throw new InvalidDataException("Для защищённого DNS требуется публичное доменное имя.");
        bool ipv4 = family == AddressFamily.InterNetwork;
        string query = "/dns-query?name=" + Uri.EscapeDataString(name) + "&type=" + (ipv4 ? "A" : "AAAA");
        string reply = await ClaudeExitProbe.RequestAsync(ipv4 ? dnsV4 : dnsV6, "cloudflare-dns.com", query,
            "application/dns-json", connect, token).ConfigureAwait(false);
        return ReadAnswer(ClaudeExitProbe.ReadResponseBody(reply), family);
    }

    private static string NormalizeDomain(string value)
    {
        if (String.IsNullOrWhiteSpace(value)) return null;
        try
        {
            string name = new IdnMapping { UseStd3AsciiRules = true }.GetAscii(value.TrimEnd('.')).ToLowerInvariant();
            return name.Length <= 253 && name.Contains(".") && Uri.CheckHostName(name) == UriHostNameType.Dns
                ? name : null;
        }
        catch (ArgumentException) { return null; }
    }

    internal static IPAddress ReadAnswer(string json, AddressFamily family)
    {
        try
        {
            var response = new JavaScriptSerializer { MaxJsonLength = 8192, RecursionLimit = 12 }
                .Deserialize<DnsReply>(json);
            if (response?.Status != 0 || response.TC || response.Answer == null)
                throw new InvalidDataException("Защищённый DNS не вернул полный ответ.");
            int type = family == AddressFamily.InterNetwork ? 1 : 28;
            foreach (var answer in response.Answer)
                if (answer != null && answer.type == type && IPAddress.TryParse(answer.data, out var parsed) &&
                    parsed.AddressFamily == family && ClaudeExitAddress.IsPublic(parsed)) return parsed;
        }
        catch (ArgumentException error)
        {
            throw new InvalidDataException("Некорректный ответ защищённого DNS.", error);
        }
        throw new InvalidDataException("Защищённый DNS не вернул публичный адрес нужного семейства.");
    }

    private sealed class DnsReply
    {
        public int? Status { get; set; }
        public bool TC { get; set; }
        public DnsRecord[] Answer { get; set; }
    }

    private sealed class DnsRecord
    {
        public int type { get; set; }
        public string data { get; set; }
    }
}
