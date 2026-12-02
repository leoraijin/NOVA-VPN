using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace NovaVpn;

internal sealed class VpnOnlyTunnelSession : IDisposable
{
    private readonly GuardServiceProxyConfiguration configuration;
    private readonly GuardOwnedCoreSession core;
    private readonly GuardCoreEndpointBinding binding;
    private readonly GuardOwnerPolicy owner;

    private VpnOnlyTunnelSession(GuardServiceProxyConfiguration configuration, GuardOwnedCoreSession core, GuardOwnerPolicy owner)
    {
        this.configuration = configuration;
        this.core = core;
        this.owner = owner;
        binding = GuardCoreEndpointBinding.FromOwnedCore(core);
    }

    internal static VpnOnlyTunnelSession Start(GuardOwnerPolicy owner, GuardServiceConnection connection, RoutingSettings dns,
        TrafficGuardNativeStore.VpnOnlyWfp filters, VpnOnlyAppPolicy policy, bool fullTunnel)
    {
        TrafficGuardServiceIdentity.Demand();
        if (owner.OwnerSid != policy.OwnerSid || !filters.Verify(policy))
            throw new IOException("Сначала подтвердите блокировку прямого соединения.");

        var configuration = GuardServiceProxyConfiguration.CreateVpnOnlyTunnel(owner, connection, dns, fullTunnel);
        GuardOwnedCoreSession core = null;
        try
        {
            core = GuardOwnedCoreSession.PrepareGenerated(configuration, owner);
            var session = new VpnOnlyTunnelSession(configuration, core, owner);
            if (!filters.Verify(policy)) throw new IOException("Защита приложений изменилась до запуска VPN.");
            core.Resume();
            return session;
        }
        catch
        {
            try { core?.Dispose(); }
            finally { configuration.Dispose(); }
            throw;
        }
    }

    internal bool HasExited => core.Completion.IsCompleted;
    internal bool IsProbe => configuration.Tunnel == null;

    internal void DemandLive()
    {
        if (HasExited) throw new IOException("Ядро VPN завершилось.");
        configuration.DemandCurrent(owner);
        configuration.UpstreamRoute.DemandCurrent();
        binding.Read();
    }

    internal bool TryAttest()
    {
        DemandLive();
        if (binding.Tunnel != null) return true;
        try { binding.AttachTunnel(core, configuration, owner); }
        catch (UnauthorizedAccessException) when (!HasExited && binding.Tunnel == null) { return false; }
        return true;
    }

    internal void Grant(TrafficGuardNativeStore.VpnOnlyWfp filters, VpnOnlyAppPolicy policy)
    {
        DemandLive();
        filters.AllowAttestedTunnel(policy, binding);
    }

    // Authenticated loopback is private to the service. The targets use
    // ordinary TLS validation and the single egress of the running session.
    internal async Task<bool> CheckHttpsAsync(CancellationToken token)
    {
        var proxy = new WebProxy("http://127.0.0.1:" + configuration.LoopbackPort)
        {
            BypassProxyOnLocal = false,
            Credentials = new NetworkCredential(configuration.ProxyUser, configuration.ProxyPassword)
        };
        using (var handler = new HttpClientHandler { UseProxy = true, Proxy = proxy, AllowAutoRedirect = false })
        using (var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(4) })
        {
            foreach (string target in new[] { "https://cp.cloudflare.com/generate_204", "https://www.gstatic.com/generate_204" })
            {
                try
                {
                    using (var response = await client.GetAsync(target, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false))
                        if (response.StatusCode == HttpStatusCode.NoContent) return true;
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
                catch (HttpRequestException) { }
            }
        }
        return false;
    }

    public void Dispose()
    {
        try { core.Dispose(); }
        finally { configuration.Dispose(); }
    }
}
