using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace NovaVpn;

// Only a selected executable of the installation owner may use this listener.
// Closing the admission closes both ends of all streams from that admission.
internal sealed class ClaudeConnectProxy : IDisposable
{
    private readonly object sync = new object();
    private readonly TcpListener listener = new TcpListener(IPAddress.Loopback, 0) { ExclusiveAddressUse = true };
    private readonly HashSet<string> applications;
    private readonly string ownerSid;
    private readonly SemaphoreSlim capacity = new SemaphoreSlim(128);
    private Admission admission;
    private bool disposed, failed;

    internal int Port { get; }

    internal ClaudeConnectProxy(VpnOnlyAppPolicy policy)
    {
        ownerSid = policy.OwnerSid;
        applications = new HashSet<string>(policy.Applications, StringComparer.OrdinalIgnoreCase);
        try
        {
            listener.Start(32);
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            _ = AcceptAsync();
        }
        catch
        {
            listener.Stop();
            throw;
        }
    }

    private sealed class Admission : IDisposable
    {
        internal readonly ClaudeProxySession Session;
        internal readonly ClaudeExitPin Pin;
        private readonly CancellationTokenSource expiration = new CancellationTokenSource();
        internal CancellationToken Token { get; }

        internal Admission(ClaudeProxySession session, ClaudeExitPin pin)
        {
            Session = session;
            Pin = pin;
            Token = expiration.Token;
            _ = session.Completion.ContinueWith(_ => Cancel(), CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }

        private void Cancel()
        {
            try { expiration.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        internal void Renew(TimeSpan duration) => expiration.CancelAfter(duration);

        public void Dispose()
        {
            Cancel();
            expiration.Dispose();
        }
    }

    internal bool IsListening
    {
        get { lock (sync) return !disposed && !failed; }
    }

    internal bool IsAuthorized
    {
        get { lock (sync) return !failed && admission != null && !admission.Token.IsCancellationRequested; }
    }

    internal void Authorize(ClaudeProxySession session, ClaudeExitPin verified, TimeSpan duration)
    {
        if (session == null || verified == null || duration <= TimeSpan.Zero ||
            duration > ClaudeExitPolicy.VerificationLifetime)
            throw new ArgumentException("Для прокси требуется действующая проверка закреплённого выхода.");
        lock (sync)
        {
            if (disposed || failed) throw new IOException("Локальный прокси Claude недоступен.");
            session.DemandLive();
            if (admission == null || !ReferenceEquals(admission.Session, session) ||
                !admission.Pin.Equals(verified) || admission.Token.IsCancellationRequested)
            {
                Revoke();
                admission = new Admission(session, verified);
            }
            admission.Renew(duration);
        }
    }

    internal void Revoke()
    {
        lock (sync)
        {
            var previous = admission;
            admission = null;
            previous?.Dispose();
        }
    }

    private async Task AcceptAsync()
    {
        while (true)
        {
            Socket client;
            try { client = await listener.AcceptSocketAsync().ConfigureAwait(false); }
            catch (Exception error) when (error is InvalidOperationException || error is SocketException)
            {
                lock (sync)
                {
                    failed = true;
                    // Keep the exclusive bind until TrafficGuard removes its grant.
                    Revoke();
                }
                return;
            }

            Admission current;
            lock (sync) current = admission;
            if (current == null || current.Token.IsCancellationRequested || !capacity.Wait(0))
            {
                Abort(client);
                continue;
            }
            _ = ForwardAsync(client, current);
        }
    }

    private async Task ForwardAsync(Socket client, Admission selected)
    {
        try
        {
            using (client)
            using (selected.Token.Register(() => Abort(client)))
            using (var incoming = new NetworkStream(client, false))
            using (var peer = LocalTcpPeerObservation.TryObserve(client))
            {
                if (peer == null || peer.Identity.UserSid != ownerSid ||
                    !applications.Contains(peer.Identity.ExecutablePath) || !peer.IsCurrent()) return;

                ClaudeConnectRequest request;
                using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(selected.Token))
                using (deadline.Token.Register(() => Abort(client)))
                {
                    deadline.CancelAfter(TimeSpan.FromSeconds(5));
                    request = await ClaudeConnectRequest.ReadAsync(incoming, deadline.Token).ConfigureAwait(false);
                }
                if (!peer.IsCurrent()) return;

                using (var upstream = await selected.Session.ConnectAsync(request.Host, request.Port,
                    selected.Pin, selected.Token).ConfigureAwait(false))
                using (selected.Token.Register(() => Abort(upstream)))
                using (var outgoing = new NetworkStream(upstream, false))
                {
                    if (!peer.IsCurrent()) return;
                    selected.Token.ThrowIfCancellationRequested();
                    await incoming.WriteAsync(ClaudeConnectRequest.Established, 0,
                        ClaudeConnectRequest.Established.Length, selected.Token).ConfigureAwait(false);
                    if (request.Buffered.Length != 0)
                        await outgoing.WriteAsync(request.Buffered, 0, request.Buffered.Length, selected.Token).ConfigureAwait(false);
                    await RelayAsync(incoming, outgoing, client, upstream, selected.Token).ConfigureAwait(false);
                }
            }
        }
        catch (Exception error) when (error is IOException || error is SocketException ||
            error is InvalidDataException || error is UnauthorizedAccessException || error is OperationCanceledException ||
            error is InvalidOperationException || error is ArgumentException || error is System.ComponentModel.Win32Exception ||
            error is System.Security.Authentication.AuthenticationException)
        {
            // Abort rather than retrying outside the approved session.
        }
        finally { capacity.Release(); }
    }

    private static async Task RelayAsync(NetworkStream client, NetworkStream upstream, Socket clientSocket,
        Socket upstreamSocket, CancellationToken token)
    {
        var upload = CopyAsync(client, upstream, upstreamSocket, token);
        var download = CopyAsync(upstream, client, clientSocket, token);
        var first = await Task.WhenAny(upload, download).ConfigureAwait(false);
        if (first.IsFaulted || first.IsCanceled)
        {
            Abort(clientSocket);
            Abort(upstreamSocket);
        }
        await Task.WhenAll(upload, download).ConfigureAwait(false);
    }

    private static async Task CopyAsync(NetworkStream from, NetworkStream to, Socket destination, CancellationToken token)
    {
        await from.CopyToAsync(to, 16384, token).ConfigureAwait(false);
        destination.Shutdown(SocketShutdown.Send);
    }

    private static void Abort(Socket socket)
    {
        try { socket.Close(0); }
        catch (ObjectDisposedException) { }
        catch (SocketException) { }
    }

    public void Dispose()
    {
        lock (sync)
        {
            if (disposed) return;
            disposed = true;
            Revoke();
            listener.Stop();
        }
    }
}
