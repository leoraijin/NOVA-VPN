using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace NovaVpn;

// Only the upstream is replaced. TCP identity, request parsing, relaying,
// cancellation, and policy projection use the production implementations.
internal sealed class ClaudeProxySession
{
    private readonly TaskCompletionSource<uint> completion = new TaskCompletionSource<uint>();
    internal Task<uint> Completion => completion.Task;
    internal Func<string, int, CancellationToken, Task<Socket>> Dial { get; set; }
    internal void DemandLive() { if (Completion.IsCompleted) throw new IOException("Core stopped."); }
    internal Task<Socket> ConnectAsync(string host, int port, ClaudeExitPin pin, CancellationToken token)
    {
        DemandLive();
        return Dial(host, port, token);
    }
    internal void Stop() => completion.TrySetResult(1);
}

internal static class TrafficGuardServiceIdentity
{
    internal static void Demand() => throw new NotSupportedException("No service or WFP authorization in this test.");
}

internal static class ClaudeConnectProxyTests
{
    private static int checks;
    private static void Check(bool success, string scenario)
    {
        if (!success) throw new InvalidOperationException(scenario);
        checks++;
    }

    private static async Task<T> Bounded<T>(Task<T> task)
    {
        if (await Task.WhenAny(task, Task.Delay(3500)) != task) throw new TimeoutException();
        return await task;
    }

    private static Task<ClaudeConnectRequest> Read(string request) =>
        ClaudeConnectRequest.ReadAsync(new MemoryStream(Encoding.ASCII.GetBytes(request)), CancellationToken.None);

    private static async Task CheckRequests()
    {
        var request = await Read("CONNECT Claude.AI:443 HTTP/1.1\r\nHost: claude.ai:443\r\n\r\nhello");
        Check(request.Host == "claude.ai" && request.Port == 443 && Encoding.ASCII.GetString(request.Buffered) == "hello",
            "normalize and preserve buffered TLS bytes");
        request = await Read("CONNECT [2606:4700:4700::1111]:8443 HTTP/1.0\r\n\r\n");
        Check(request.Host == "2606:4700:4700::1111" && request.Port == 8443, "bracketed IPv6");
        foreach (var line in new[]
        {
            "GET https://claude.ai/ HTTP/1.1", "CONNECT 127.0.0.1:443 HTTP/1.1", "CONNECT 169.254.169.254:80 HTTP/1.1",
            "CONNECT [::ffff:8.8.8.8]:443 HTTP/1.1", "CONNECT 2606:4700:4700::1111:443 HTTP/1.1",
            "CONNECT claude.ai:0 HTTP/1.1", "CONNECT user@claude.ai:443 HTTP/1.1", "CONNECT claude.ai/abc:443 HTTP/1.1",
            "CONNECT claude.ai:443 HTTP/1.1\r\nTransfer-Encoding: chunked",
            "CONNECT claude.ai:443 HTTP/1.1\r\nContent-Length: 1", new string('A', 8192)
        })
        {
            try { await Read(line + "\r\n\r\n"); throw new InvalidOperationException("Accepted invalid request: " + line.Substring(0, Math.Min(50, line.Length))); }
            catch (InvalidDataException) { checks++; }
        }
        try { await Read("CONNECT claude.ai:443 HTTP/1.1\r\n"); throw new InvalidOperationException("Accepted truncated request."); }
        catch (EndOfStreamException) { checks++; }
    }

    private static async Task<Socket> Client(int port)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await Task.Factory.FromAsync(socket.BeginConnect, socket.EndConnect, new IPEndPoint(IPAddress.Loopback, port), null);
        return socket;
    }

    private static async Task Write(NetworkStream stream, string value)
    {
        var bytes = Encoding.ASCII.GetBytes(value);
        await stream.WriteAsync(bytes, 0, bytes.Length);
    }

    private static async Task<string> Receive(NetworkStream stream, int size)
    {
        var bytes = new byte[size];
        int read = 0;
        while (read < size)
        {
            int count = await stream.ReadAsync(bytes, read, size - read);
            if (count == 0) break;
            read += count;
        }
        return Encoding.ASCII.GetString(bytes, 0, read);
    }

    private static async Task CheckClosed(NetworkStream stream, string scenario)
    {
        try { Check(await Bounded(Receive(stream, 1)) == "", scenario); }
        catch (IOException) { checks++; }
    }

    private static ClaudeExitPin Pin() =>
        new ClaudeExitPin(Guid.NewGuid(), new ClaudeExitAddress("8.8.8.8", "US", AddressFamily.InterNetwork), null);

    private static async Task CheckRelay(VpnOnlyAppPolicy policy)
    {
        using var relay = new ClaudeConnectProxy(policy);
        var allow = policy.ClaudeProxyPermits(relay.Port).Single();
        Check(allow.Permit && allow.Layer == GuardLayer.ConnectV4, "only IPv4 loopback connect may be permitted");
        Check(allow.Conditions.Any(c => c.Field == GuardField.RemotePort && c.Value == relay.Port.ToString()) &&
              allow.Conditions.Any(c => c.Field == GuardField.RemoteAddress && c.Value == "127.0.0.1") &&
              allow.Conditions.Any(c => c.Field == GuardField.Protocol && c.Value == "6") &&
              allow.Conditions.Any(c => c.Field == GuardField.Loopback), "permission matches exact TCP loopback endpoint");
        Check(policy.Denials.Count == 8 && policy.Denials.All(x => !x.Permit), "persistent IPv4/IPv6 rules stay after withdrawal");

        using (var socket = await Client(relay.Port))
        using (var disconnected = new NetworkStream(socket))
            await CheckClosed(disconnected, "no data before approval");

        var upstreamListener = new TcpListener(IPAddress.Loopback, 0);
        upstreamListener.Start();
        try
        {
            int upstreamPort = ((IPEndPoint)upstreamListener.LocalEndpoint).Port;
            int attempts = 0;
            var session = new ClaudeProxySession
            {
                Dial = (host, port, _) =>
                {
                    if (host != "claude.ai" || port != 443) throw new IOException("Unexpected CONNECT destination.");
                    Interlocked.Increment(ref attempts);
                    return Client(upstreamPort);
                }
            };
            relay.Authorize(session, Pin(), TimeSpan.FromSeconds(12));
            Check(relay.IsAuthorized, "state becomes ready");
            using var protectedSocket = await Client(relay.Port);
            using var protectedStream = new NetworkStream(protectedSocket);
            await Write(protectedStream, "CONNECT claude.ai:443 HTTP/1.1\r\nHost: claude.ai:443\r\n\r\n");
            var pendingUpstream = upstreamListener.AcceptSocketAsync();
            using var upstream = await Bounded(pendingUpstream);
            using var upstreamStream = new NetworkStream(upstream);
            Check((await Bounded(Receive(protectedStream, ClaudeConnectRequest.Established.Length))).Contains("200 Connection Established"),
                "authenticated same-user client receives CONNECT reply");
            await Write(protectedStream, "from client");
            Check(await Bounded(Receive(upstreamStream, 11)) == "from client", "forward client bytes");
            await Write(upstreamStream, "from vpn");
            Check(await Bounded(Receive(protectedStream, 8)) == "from vpn", "forward response bytes");

            using var unrelated = await Client(upstreamPort);
            using var unrelatedPeer = await Bounded(upstreamListener.AcceptSocketAsync());
            using var unrelatedStream = new NetworkStream(unrelated);
            using var unrelatedPeerStream = new NetworkStream(unrelatedPeer);
            session.Stop();
            Check(!relay.IsAuthorized, "core exit withdraws admission without waiting for a health check");
            await CheckClosed(protectedStream, "core exit closes the client side");
            await CheckClosed(upstreamStream, "core exit closes the upstream side");
            using (var reconnect = await Client(relay.Port))
            using (var blocked = new NetworkStream(reconnect))
                await CheckClosed(blocked, "new calls after core exit are blocked");
            Check(attempts == 1, "failed admission never dials");
            await Write(unrelatedStream, "ok");
            Check(await Bounded(Receive(unrelatedPeerStream, 2)) == "ok", "independent connection survives");

            var replacement = new ClaudeProxySession { Dial = session.Dial };
            relay.Authorize(replacement, Pin(), TimeSpan.FromMilliseconds(120));
            await Task.Delay(400);
            Check(!relay.IsAuthorized, "expired verification closes admission");
            using var expired = await Client(relay.Port);
            using var expiredStream = new NetworkStream(expired);
            await CheckClosed(expiredStream, "same listener fails closed when lease expires");
            Check(attempts == 1, "expired lease never dials");
        }
        finally { upstreamListener.Stop(); }
    }

    private static async Task ObserveClient(string kind, string image, string testData)
    {
        Directory.CreateDirectory(testData);
        using var user = WindowsIdentity.GetCurrent();
        var policy = new VpnOnlyAppPolicy(user.User.Value, new[] { image });
        using var relay = new ClaudeConnectProxy(policy);
        var requestObserved = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        string expected = kind == "site" ? "claude.ai" : "api.anthropic.com";
        var session = new ClaudeProxySession
        {
            Dial = (host, port, _) =>
            {
                if (host == expected && port == 443) requestObserved.TrySetResult(true);
                throw new IOException("Compatibility probe does not forward network traffic.");
            }
        };
        relay.Authorize(session, Pin(), ClaudeExitPolicy.VerificationLifetime);
        string address = "http://127.0.0.1:" + relay.Port;
        string arguments = kind == "site"
            ? "--headless --disable-gpu --disable-background-networking --no-first-run --disable-quic --dns-prefetch-disable " +
                "--user-data-dir=\"" + testData + "\" --proxy-server=" + address +
                " --proxy-bypass-list=<-loopback> --dump-dom https://claude.ai/"
            : "--bare -p \"NOVA connectivity test\" --model sonnet --max-turns 1";
        var start = new ProcessStartInfo(image, arguments)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = testData,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        start.EnvironmentVariables.Remove("NO_PROXY");
        start.EnvironmentVariables.Remove("ALL_PROXY");
        start.EnvironmentVariables["HTTP_PROXY"] = address;
        start.EnvironmentVariables["HTTPS_PROXY"] = address;
        if (kind == "code")
        {
            start.EnvironmentVariables["ANTHROPIC_BASE_URL"] = "https://api.anthropic.com";
            start.EnvironmentVariables["ANTHROPIC_AUTH_TOKEN"] = "nova-probe-placeholder";
            start.EnvironmentVariables.Remove("ANTHROPIC_API_KEY");
            start.EnvironmentVariables["CLAUDE_CONFIG_DIR"] = testData;
            start.EnvironmentVariables["DISABLE_AUTOUPDATER"] = "1";
            start.EnvironmentVariables["DISABLE_TELEMETRY"] = "1";
        }

        using var client = Process.Start(start);
        var stdout = client.StandardOutput.ReadToEndAsync();
        var stderr = client.StandardError.ReadToEndAsync();
        try
        {
            var completed = await Task.WhenAny(requestObserved.Task, Task.Delay(15000));
            if (completed != requestObserved.Task)
            {
                if (client.HasExited && kind == "code")
                {
                    Console.WriteLine("Claude Code exit " + client.ExitCode);
                    string message = (await stderr).Trim();
                    if (message.Length != 0) Console.WriteLine(message);
                }
                throw new TimeoutException("Client did not send expected CONNECT for " + expected);
            }
            Console.WriteLine("PASS " + kind + " sent CONNECT " + expected + ":443 from the selected executable.");
        }
        finally
        {
            if (!client.HasExited) client.Kill();
            client.WaitForExit(3000);
            await Task.WhenAny(Task.WhenAll(stdout, stderr), Task.Delay(3000));
        }
    }

    public static void Main(string[] args)
    {
        if (args.Length != 0)
        {
            if (args.Length != 3 || args[0] != "site" && args[0] != "code")
                throw new ArgumentException("Expected site|code, absolute executable and test data path.");
            ObserveClient(args[0], args[1], args[2]).GetAwaiter().GetResult();
            return;
        }
        using var process = Process.GetCurrentProcess();
        using var user = WindowsIdentity.GetCurrent();
        var policy = new VpnOnlyAppPolicy(user.User.Value, new[] { process.MainModule.FileName });
        CheckRequests().GetAwaiter().GetResult();
        CheckRelay(policy).GetAwaiter().GetResult();
        Console.WriteLine("Passed " + checks + " Claude HTTP CONNECT and revocation checks.");
    }
}
