using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace NovaVpn;

internal static class ClaudeExitProbe
{
    private const string TraceHost = "one.one.one.one";
    private const int ResponseLimit = 8192;

    internal static async Task<ClaudeExitPin> MeasureAsync(Guid profileId, bool ipv4, bool ipv6,
        Func<IPAddress, int, CancellationToken, Task<Socket>> connectViaVpn, CancellationToken token)
    {
        if (!ipv4 && !ipv6) throw new ArgumentException("Выберите семейство проверяемого IP.");
        using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            deadline.CancelAfter(TimeSpan.FromSeconds(8));
            var checkV4 = ipv4 ? ReadAsync(IPAddress.Parse("1.1.1.1"), connectViaVpn, deadline.Token) :
                Task.FromResult<ClaudeExitAddress>(null);
            var checkV6 = ipv6 ? ReadAsync(IPAddress.Parse("2606:4700:4700::1111"), connectViaVpn, deadline.Token) :
                Task.FromResult<ClaudeExitAddress>(null);
            await Task.WhenAll(checkV4, checkV6).ConfigureAwait(false);
            return new ClaudeExitPin(profileId, checkV4.Result, checkV6.Result);
        }
    }

    private static async Task<ClaudeExitAddress> ReadAsync(IPAddress target,
        Func<IPAddress, int, CancellationToken, Task<Socket>> dial, CancellationToken token) =>
        ParseResponse(await RequestAsync(target, TraceHost, "/cdn-cgi/trace", "text/plain", dial, token)
            .ConfigureAwait(false), target.AddressFamily);

    internal static async Task<string> RequestAsync(IPAddress target, string host, string path, string accept,
        Func<IPAddress, int, CancellationToken, Task<Socket>> dial, CancellationToken token)
    {
        using (var socket = await dial(target, 443, token).ConfigureAwait(false))
        using (token.Register(socket.Dispose))
        using (var stream = new NetworkStream(socket, false))
        using (var tls = new SslStream(stream))
        {
            // The desktop and service can run under the legacy .NET Framework target,
            // which rejects SslProtocols.None before starting the handshake.
            await tls.AuthenticateAsClientAsync(host, null, SslProtocols.Tls12, false).ConfigureAwait(false);
            byte[] request = Encoding.ASCII.GetBytes("GET " + path + " HTTP/1.0\r\nHost: " + host +
                "\r\nAccept: " + accept + "\r\nCache-Control: no-cache\r\nConnection: close\r\n\r\n");
            await tls.WriteAsync(request, 0, request.Length, token).ConfigureAwait(false);

            using (var response = new MemoryStream())
            {
                var buffer = new byte[2048];
                while (true)
                {
                    int read = await tls.ReadAsync(buffer, 0, buffer.Length, token).ConfigureAwait(false);
                    if (read == 0) break;
                    if (response.Length + read > ResponseLimit) throw new InvalidDataException("Слишком длинный ответ проверки IP.");
                    response.Write(buffer, 0, read);
                }
                token.ThrowIfCancellationRequested();
                return Encoding.ASCII.GetString(response.ToArray());
            }
        }
    }

    internal static ClaudeExitAddress ParseResponse(string response, AddressFamily expectedFamily)
    {
        var lines = ReadResponseBody(response).Split('\n').Select(line => line.TrimEnd('\r')).ToArray();
        return new ClaudeExitAddress(Value(lines, "ip="), Value(lines, "loc="), expectedFamily);
    }

    internal static string ReadResponseBody(string response)
    {
        if (response == null || response.Length > ResponseLimit) throw new InvalidDataException("Недопустимый ответ проверки IP.");
        int endOfHeaders = response.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        if (endOfHeaders < 0) throw new InvalidDataException("Неполный ответ проверки IP.");
        var headers = response.Substring(0, endOfHeaders).Split(new[] { "\r\n" }, StringSplitOptions.None);
        string status = headers[0];
        if ((!status.StartsWith("HTTP/1.0 200 ", StringComparison.Ordinal) &&
             !status.StartsWith("HTTP/1.1 200 ", StringComparison.Ordinal)) ||
            headers.Skip(1).Any(line => line.StartsWith("Transfer-Encoding:", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("Content-Encoding:", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith(" ", StringComparison.Ordinal) || line.StartsWith("\t", StringComparison.Ordinal)))
            throw new InvalidDataException("Не удалось получить ответ проверки IP.");

        string body = response.Substring(endOfHeaders + 4);
        var lengths = headers.Skip(1).Where(line => line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (lengths.Length > 1 || lengths.Length == 1 &&
            (!int.TryParse(lengths[0].Substring("Content-Length:".Length).Trim(), out int length) || length != body.Length))
            throw new InvalidDataException("Неверная длина ответа проверки IP.");

        return body;
    }

    private static string Value(string[] lines, string key)
    {
        var matching = lines.Where(line => line.StartsWith(key, StringComparison.Ordinal)).ToArray();
        if (matching.Length != 1) throw new InvalidDataException("Отсутствует однозначный результат проверки IP.");
        return matching[0].Substring(key.Length);
    }
}
