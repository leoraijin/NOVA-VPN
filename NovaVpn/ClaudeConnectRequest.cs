using System;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace NovaVpn;

internal sealed class ClaudeConnectRequest
{
    private const int HeaderLimit = 8192;
    internal static readonly byte[] Established = Encoding.ASCII.GetBytes("HTTP/1.1 200 Connection Established\r\n\r\n");

    internal string Host { get; }
    internal int Port { get; }
    internal byte[] Buffered { get; }

    private ClaudeConnectRequest(string host, int port, byte[] buffered)
    {
        Host = host;
        Port = port;
        Buffered = buffered;
    }

    internal static async Task<ClaudeConnectRequest> ReadAsync(Stream stream, CancellationToken token)
    {
        var buffer = new byte[HeaderLimit];
        int length = 0;
        while (length < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer, length, buffer.Length - length, token).ConfigureAwait(false);
            if (read == 0) throw new EndOfStreamException();
            int previous = length;
            length += read;
            for (int i = Math.Max(0, previous - 3); i <= length - 4; i++)
            {
                if (buffer[i] != 13 || buffer[i + 1] != 10 || buffer[i + 2] != 13 || buffer[i + 3] != 10) continue;
                var buffered = new byte[length - i - 4];
                Buffer.BlockCopy(buffer, i + 4, buffered, 0, buffered.Length);
                return Parse(Encoding.ASCII.GetString(buffer, 0, i), buffered);
            }
        }
        throw new InvalidDataException("Слишком длинный запрос CONNECT.");
    }

    private static ClaudeConnectRequest Parse(string header, byte[] buffered)
    {
        var lines = header.Split(new[] { "\r\n" }, StringSplitOptions.None);
        var request = lines[0].Split(' ');
        if (request.Length != 3 || request[0] != "CONNECT" ||
            (request[2] != "HTTP/1.1" && request[2] != "HTTP/1.0"))
            throw new InvalidDataException("Ожидался HTTP CONNECT.");
        foreach (var line in lines)
        {
            foreach (char character in line)
                if (character < ' ' && character != '\t' || character == '\u007f')
                    throw new InvalidDataException("Некорректный заголовок CONNECT.");
        }
        for (int i = 1; i < lines.Length; i++)
        {
            int colon = lines[i].IndexOf(':');
            if (colon < 1 || lines[i][0] == ' ' || lines[i][0] == '\t')
                throw new InvalidDataException("Некорректный заголовок CONNECT.");
            string name = lines[i].Substring(0, colon).TrimEnd();
            if (name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase) && lines[i].Substring(colon + 1).Trim() != "0")
                throw new InvalidDataException("CONNECT с телом запроса не поддерживается.");
        }

        string authority = request[1];
        int separator = authority.LastIndexOf(':');
        if (separator <= 0 ||
            !int.TryParse(authority.Substring(separator + 1), NumberStyles.None, CultureInfo.InvariantCulture, out int port) ||
            port < 1 || port > 65535)
            throw new InvalidDataException("Некорректный порт назначения CONNECT.");
        string host = authority.Substring(0, separator);
        bool literalV6 = host.StartsWith("[", StringComparison.Ordinal) && host.EndsWith("]", StringComparison.Ordinal);
        if (literalV6) host = host.Substring(1, host.Length - 2);

        if (IPAddress.TryParse(host, out var address))
        {
            bool isV6 = address.AddressFamily == AddressFamily.InterNetworkV6;
            if (literalV6 != isV6 || !ClaudeExitAddress.IsPublic(address))
                throw new InvalidDataException("CONNECT требует публичный IP.");
            return new ClaudeConnectRequest(address.ToString(), port, buffered);
        }

        host = host.TrimEnd('.').ToLowerInvariant();
        if (literalV6 || host.Length > 253 || host.IndexOf('.') < 1 ||
            Uri.CheckHostName(host) != UriHostNameType.Dns || host.EndsWith(".localhost", StringComparison.Ordinal) ||
            host.EndsWith(".local", StringComparison.Ordinal))
            throw new InvalidDataException("CONNECT требует публичное доменное имя.");
        foreach (char character in host)
            if ((character < 'a' || character > 'z') && (character < '0' || character > '9') &&
                character != '-' && character != '.')
                throw new InvalidDataException("Некорректное доменное имя CONNECT.");
        return new ClaudeConnectRequest(host, port, buffered);
    }
}
