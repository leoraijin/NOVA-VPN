using System;
using System.IO;
using System.Linq;
using System.Net.Sockets;

namespace NovaVpn;

internal static class ClaudeExitTests
{
    private static int checks;

    private static void Check(bool success, string scenario)
    {
        if (!success) throw new InvalidOperationException(scenario);
        checks++;
    }

    private static void Reject<T>(Action action, string scenario) where T : Exception
    {
        try { action(); }
        catch (T) { checks++; return; }
        throw new InvalidOperationException(scenario);
    }

    private static string Response(string body) =>
        "HTTP/1.1 200 OK\r\nContent-Length: " + body.Length + "\r\n\r\n" + body;

    private static void CheckTrace()
    {
        var ipv4 = Address("8.8.8.8", "US");
        Check(ClaudeExitProbe.ParseResponse(Response("fl=123\nip=8.8.8.8\nloc=US\n"), AddressFamily.InterNetwork).Equals(ipv4),
            "IPv4 address and caller country came from the trace");
        Check(ClaudeExitProbe.ParseResponse(Response("ip=2001:4860:4860::8888\nloc=US\n"), AddressFamily.InterNetworkV6)
            .Address == "2001:4860:4860::8888", "IPv6 address accepted");
        Reject<FormatException>(() => ClaudeExitProbe.ParseResponse(Response("ip=8.8.8.8\nloc=US\n"),
            AddressFamily.InterNetworkV6), "wrong family must fail closed");
        Reject<InvalidDataException>(() => ClaudeExitProbe.ParseResponse(Response("ip=8.8.8.8\nip=8.8.4.4\nloc=US\n"),
            AddressFamily.InterNetwork), "duplicate IP");
        Reject<InvalidDataException>(() => ClaudeExitProbe.ParseResponse(Response("ip=8.8.8.8\ncolo=AMS\n"),
            AddressFamily.InterNetwork), "data center is not country evidence");
        Reject<InvalidDataException>(() => ClaudeExitProbe.ParseResponse(Response("ip=8.8.8.8\nloc=US\n") + "x",
            AddressFamily.InterNetwork), "incomplete or malformed HTTP length");
        Reject<InvalidDataException>(() => ClaudeExitProbe.ParseResponse("HTTP/1.1 302 Redirect\r\n\r\nip=8.8.8.8\nloc=US\n",
            AddressFamily.InterNetwork), "redirect forbidden");
        Reject<FormatException>(() => Address("10.0.0.1", "US"), "private address forbidden");
        Reject<FormatException>(() => Address("127.0.0.1", "US"), "loopback forbidden");
        Reject<FormatException>(() => Address("198.51.100.1", "US"), "documentation address forbidden");
        Reject<FormatException>(() => Address("100.64.0.1", "US"), "CGNAT private address forbidden");
        Reject<FormatException>(() => Address("008.008.008.008", "US"), "legacy IP syntax forbidden");
        Reject<FormatException>(() => Address("8.8.8.8", "XX"), "unknown country forbidden");
    }

    private static void CheckFakeIp()
    {
        var ipv4 = System.Net.IPAddress.Parse("198.19.12.29");
        var ipv6 = System.Net.IPAddress.Parse("fc00:0:1::12");
        Check(ClaudeFakeIp.IsSynthetic(ipv4) && ClaudeFakeIp.IsSynthetic(ipv6), "identify both NOVA synthetic address ranges");
        Check(!ClaudeFakeIp.IsSynthetic(System.Net.IPAddress.Parse("fc00:4000::1")), "unrelated IPv6 ranges are not translated");
        Check(ClaudeFakeIp.ReadAnswer("{\"Status\":0,\"TC\":false,\"Answer\":[{\"type\":1,\"data\":\"1.0.0.1\"}]}",
            AddressFamily.InterNetwork).ToString() == "1.0.0.1", "resolve a corresponding public IPv4 target");
        Check(ClaudeFakeIp.ReadAnswer("{\"Status\":0,\"TC\":false,\"Answer\":[{\"type\":28,\"data\":\"2606:4700:4700::1111\"}]}",
            AddressFamily.InterNetworkV6).ToString() == "2606:4700:4700::1111", "resolve a corresponding public IPv6 target");
        Reject<InvalidDataException>(() => ClaudeFakeIp.ReadAnswer("{\"Status\":0,\"Answer\":[{\"type\":1,\"data\":\"198.19.0.1\"}]}",
            AddressFamily.InterNetwork), "reject synthetic answers from protected DNS");
        Reject<InvalidDataException>(() => ClaudeFakeIp.ReadAnswer("{\"Status\":0,\"Answer\":[{\"type\":1,\"data\":\"1.0.0.1\"}]}",
            AddressFamily.InterNetworkV6), "reject a DNS reply of the other address family");
        Reject<InvalidDataException>(() => ClaudeFakeIp.ReadAnswer("{\"Status\":0,\"TC\":true,\"Answer\":[{\"type\":1,\"data\":\"1.0.0.1\"}]}",
            AddressFamily.InterNetwork), "reject partial DNS replies");
    }

    private static ClaudeExitAddress Address(string ip, string country) =>
        new ClaudeExitAddress(ip, country, AddressFamily.InterNetwork);

    private static void CheckPolicy()
    {
        var firstProfile = Guid.NewGuid();
        var secondProfile = Guid.NewGuid();
        var first = new ClaudeExitPin(firstProfile, Address("8.8.8.8", "US"), null);
        var second = new ClaudeExitPin(secondProfile, Address("8.8.4.4", "US"), null);
        var changed = new ClaudeExitPin(firstProfile, Address("1.1.1.1", "AU"), null);
        var ipv6 = new ClaudeExitAddress("2001:4860:4860::8888", "US", AddressFamily.InterNetworkV6);
        Reject<ArgumentException>(() => new ClaudeExitPin(firstProfile, changed.IPv4, ipv6), "approval cannot assume one country");

        TimeSpan time = TimeSpan.Zero;
        var policy = new ClaudeExitPolicy(() => time, null, new[] { second });
        Action<ClaudeExitPin, System.Collections.Generic.IReadOnlyList<ClaudeExitPin>> save = (pin, history) =>
            Check(pin.Equals(history.First()), "approved address first in persistent history");
        Check(policy.Status == ClaudeExitStatus.Disabled, "disabled initially");
        policy.Select(firstProfile);
        Check(policy.Status == ClaudeExitStatus.WaitingForVerification, "blocked before probe");
        long revision = policy.BeginProbe();
        policy.FinishProbe(revision, first);
        Check(policy.Status == ClaudeExitStatus.ConfirmationRequired, "first activation needs confirmation");
        Check(!policy.Allows(AddressFamily.InterNetwork), "no admission before confirmation");

        long failedRevision = policy.BeginProbe();
        policy.FinishProbe(failedRevision, null);
        Check(!policy.Confirm(failedRevision, first, save), "failed recheck cannot approve older evidence");
        revision = policy.BeginProbe();
        policy.FinishProbe(revision, first);
        Reject<IOException>(() => policy.Confirm(revision, first, (_, __) => throw new IOException()), "durable write must succeed");
        Check(policy.Status == ClaudeExitStatus.ConfirmationRequired, "failed persistence must not open traffic");
        Check(policy.Confirm(revision, first, save), "matching fresh result can be approved");
        Check(policy.Allows(AddressFamily.InterNetwork) && !policy.Allows(AddressFamily.InterNetworkV6), "family-specific admission");
        Check(policy.PreviousInApprovedCountry().SequenceEqual(new[] { second }), "same-country confirmed server history");

        long oldRevision = policy.BeginProbe();
        policy.Invalidate();
        Check(!policy.FinishProbe(oldRevision, first), "network-change probe cannot reopen");
        Check(!policy.Allows(AddressFamily.InterNetwork), "network change blocks immediately");
        revision = policy.BeginProbe();
        policy.FinishProbe(revision, changed);
        Check(policy.Status == ClaudeExitStatus.AddressChanged && !policy.Allows(AddressFamily.InterNetwork), "changed IP closes admission");
        Check(!policy.Confirm(revision, first, save), "stale dialog cannot approve new IP");
        Check(policy.Approved.Equals(first), "probe never replaces saved selection");

        revision = policy.BeginProbe();
        policy.FinishProbe(revision, first);
        Check(policy.Allows(AddressFamily.InterNetwork), "same address restores access");
        time += TimeSpan.FromSeconds(29);
        Check(policy.Allows(AddressFamily.InterNetwork), "last successful check remains valid within lease");
        time += TimeSpan.FromSeconds(1);
        Check(!policy.Allows(AddressFamily.InterNetwork), "no admission after lease");

        policy.Select(secondProfile);
        revision = policy.BeginProbe();
        Reject<ArgumentException>(() => policy.FinishProbe(revision, first), "wrong server cannot provide evidence");
        policy.FinishProbe(revision, second);
        Check(!policy.Allows(AddressFamily.InterNetwork), "history does not auto-approve");
        Check(policy.Confirm(revision, second, save), "same-country history can be reconfirmed");
        policy.Disable();
        Check(policy.Approved.Equals(second) && policy.Status == ClaudeExitStatus.Disabled, "disable retains selected IP");
    }

    public static void Main()
    {
        CheckTrace();
        CheckPolicy();
        CheckFakeIp();
        Console.WriteLine("Passed " + checks + " Claude exit policy and trace checks.");
    }
}
