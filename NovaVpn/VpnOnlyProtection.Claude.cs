using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;

namespace NovaVpn;

internal sealed partial class VpnOnlyProtection
{
    private ClaudeProtectedSession claudeSession;
    private bool observingNetwork, claudeSuspended;

    internal ClaudeControlState ClaudeSnapshot()
    {
        lock (sync)
        {
            DemandOpen();
            bool active = intent?.IsClaude == true && intent.Phase != VpnOnlyPhase.Disabled;
            var saved = active && claudeSession != null ? null : journal.ReadClaudeExits(owner);
            return new ClaudeControlState(true, active,
                active ? Snapshot(true) : new VpnOnlySnapshot(VpnOnlyStatus.Disabled, "", null, 0, false),
                claudeSession?.ExitStatus ?? ClaudeExitStatus.Disabled,
                claudeSession?.Approved ?? (saved?.Count > 0 ? saved[0] : null),
                claudeSession?.Observed, claudeSession?.History ?? Array.Empty<ClaudeExitPin>(),
                claudeSession?.LastCheckedUtc, status == VpnOnlyStatus.Protected ? claudeSession?.ProxyPort ?? 0 : 0);
        }
    }

    internal void SelectClaude(IEnumerable<string> applications, Guid profileId, GuardServiceConnection connection,
        RoutingSettings dns, bool ipv4, bool ipv6)
    {
        lock (sync)
        {
            DemandOpen();
            if (!legacyGuardDisabled() || intent?.IsClaude != true && status != VpnOnlyStatus.Disabled)
                throw new InvalidOperationException("Сначала выключите отдельную защиту «Только через VPN».");
            var selection = VpnOnlyAppPolicy.NormalizeApplications(applications);
            if (selection.Length == 0) throw new ArgumentException("Выберите хотя бы одну программу.");
            if (profileId == Guid.Empty || connection == null || !ipv4 && !ipv6)
                throw new ArgumentException("Выберите VPN-сервер и семейство выходного IP.");
            connection.RenderVpnOnlyTunnel(49151, "validation", "validation", Guid.NewGuid(), "validation", dns, false);

            if (claudeSession == null) claudeSession = new ClaudeProtectedSession(owner, journal, filters);
            bool applicationsChanged = intent?.IsClaude != true || intent.Phase != VpnOnlyPhase.Armed ||
                !intent.Applications.SequenceEqual(selection, StringComparer.OrdinalIgnoreCase);
            if (applicationsChanged)
            {
                claudeSession.StopCore();
                Apply(selection, true);
            }
            claudeSession.Select(profileId, connection, dns, ipv4, ipv6, applicationsChanged);
            ReportWaiting("Проверяем выходной IP.");
            if (!observingNetwork)
            {
                NetworkChange.NetworkAddressChanged += OnClaudeNetworkChanged;
                observingNetwork = true;
            }
        }
    }

    internal void ConfirmClaude(ClaudeExitPin shown)
    {
        lock (sync)
        {
            DemandOpen();
            if (intent?.IsClaude != true || claudeSession == null)
                throw new InvalidOperationException("Сначала выберите сервер режима Claude.");
            claudeSession.Confirm(shown);
            ReportWaiting("Повторно проверяем выбранный IP.");
        }
    }

    private void DemandOrdinaryMode()
    {
        if (intent?.IsClaude == true && intent.Phase != VpnOnlyPhase.Disabled)
            throw new InvalidOperationException("Управляйте активной защитой в карточке «Режим Claude».");
    }

    internal void SetClaudeSuspended(bool suspended)
    {
        lock (sync)
        {
            if (disposed || claudeSuspended == suspended) return;
            claudeSuspended = suspended;
            ResetClaudeNetwork(suspended ? "Компьютер переходит в сон." : "Проверяем выходной IP после сна.");
        }
    }

    private void OnClaudeNetworkChanged(object sender, EventArgs args)
    {
        lock (sync) ResetClaudeNetwork("Сеть изменилась. Проверяем выходной IP.");
    }

    private void ResetClaudeNetwork(string explanation)
    {
        if (disposed || intent?.IsClaude != true || claudeSession == null) return;
        try
        {
            claudeSession.NetworkChanged();
            if (status == VpnOnlyStatus.Protected) outage++;
            ReportWaiting(explanation);
        }
        catch (Exception error) when (Operational(error)) { SetUnverified("Не удалось проверить правила защиты."); }
    }

    private void StopClaudeNetworkObserver()
    {
        if (!observingNetwork) return;
        NetworkChange.NetworkAddressChanged -= OnClaudeNetworkChanged;
        observingNetwork = false;
    }

    private void UpdateClaude()
    {
        if (claudeSuspended) return;
        bool wasProtected = status == VpnOnlyStatus.Protected;
        try
        {
            if (!legacyGuardDisabled()) throw new IOException("Обнаружена общесистемная защита Windows.");
            claudeSession?.Update(policy, stopping.Token);
            if (claudeSession?.TrafficAuthorized == true)
            {
                status = VpnOnlyStatus.Protected;
                reason = "Выходной IP подтверждён.";
                return;
            }

            if (wasProtected) outage++;
            switch (claudeSession?.ExitStatus)
            {
                case ClaudeExitStatus.ConfirmationRequired:
                    ReportWaiting("Подтвердите выходной IP.");
                    break;
                case ClaudeExitStatus.AddressChanged:
                    ReportWaiting("Выходной IP изменился.");
                    break;
                default:
                    ReportWaiting("Ждём подтверждения VPN.");
                    break;
            }
        }
        catch (Exception error) when (Operational(error) || error is InvalidDataException || error is System.Security.Authentication.AuthenticationException)
        {
            if (wasProtected) outage++;
            try
            {
                claudeSession?.StopCore();
                ReportWaiting("VPN недоступен. Повторяем проверку.");
            }
            catch (Exception cleanup) when (Operational(cleanup)) { SetUnverified("Не удалось подтвердить защиту после обрыва."); }
        }
    }
}

internal sealed class ClaudeControlState
{
    internal bool Available { get; }
    internal int ProxyPort { get; }
    internal bool Active { get; }
    internal VpnOnlySnapshot Protection { get; }
    internal ClaudeExitStatus ExitStatus { get; }
    internal ClaudeExitPin Approved { get; }
    internal ClaudeExitPin Observed { get; }
    internal IReadOnlyList<ClaudeExitPin> History { get; }
    internal DateTime? LastCheckedUtc { get; }

    internal ClaudeControlState(bool available, bool active, VpnOnlySnapshot protection,
        ClaudeExitStatus exitStatus, ClaudeExitPin approved, ClaudeExitPin observed, IReadOnlyList<ClaudeExitPin> history,
        DateTime? lastCheckedUtc, int proxyPort)
    {
        Available = available;
        ProxyPort = proxyPort;
        Active = active;
        Protection = protection;
        ExitStatus = exitStatus;
        Approved = approved;
        Observed = observed;
        History = history;
        LastCheckedUtc = lastCheckedUtc;
    }
}
