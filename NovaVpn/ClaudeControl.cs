using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

namespace NovaVpn;

internal enum ClaudeCommand : byte { Status, Select, Confirm, Disable }

internal sealed class ClaudeControlReply
{
    internal Guid Epoch { get; }
    internal long Revision { get; }
    internal ClaudeControlState State { get; }
    internal string Error { get; }

    internal ClaudeControlReply(Guid epoch, long revision, ClaudeControlState state, string error)
    {
        Epoch = epoch;
        Revision = revision;
        State = state;
        Error = error;
    }
}

internal static class ClaudeControl
{
    internal static async Task<ClaudeControlReply> SendAsync(ClaudeCommand command, ClaudeControlReply current,
        CancellationToken token, IEnumerable<string> applications = null, VpnProfile profile = null,
        string endpoint = null, RoutingSettings dns = null, bool ipv4 = true, bool ipv6 = false, ClaudeExitPin pin = null)
    {
        bool nativeXray = command == ClaudeCommand.Select && profile?.Protocol == XrayInterop.Protocol;
        byte[] body = VpnOnlyControl.Encode(writer =>
        {
            writer.Write(nativeXray ? (byte)3 : (byte)2);
            writer.Write((byte)command);
            if (command == ClaudeCommand.Status) return;
            if (current == null) throw new InvalidOperationException("Сначала получите состояние TrafficGuard.");
            writer.Write(current.Epoch.ToByteArray());
            writer.Write(current.Revision);
            if (command == ClaudeCommand.Select)
            {
                if (profile == null || !Guid.TryParse(profile.Id, out var id) || !IPAddress.TryParse(endpoint, out _))
                    throw new ArgumentException("Выберите сервер с определённым адресом.");
                writer.Write(id.ToByteArray());
                writer.Write(ipv4);
                writer.Write(ipv6);
                writer.Write(endpoint);
                VpnOnlyControl.WritePaths(writer, VpnOnlyAppPolicy.NormalizeApplications(applications));
                if (nativeXray)
                {
                    if (!ClaudeXrayConnection.Supports(profile))
                        throw new NotSupportedException("Этот Xray-профиль недоступен в режиме Claude.");
                    writer.Write(profile.Server);
                    writer.Write(profile.Port);
                    writer.Write(profile.RawJson);
                }
                else VpnOnlyControl.WriteConnection(writer, profile, dns, endpoint);
            }
            if (command == ClaudeCommand.Confirm)
                ClaudeExitWire.WritePin(writer, pin ?? throw new ArgumentNullException(nameof(pin)));
        });

        var request = new GuardControlFrame((byte)GuardControlCommand.Claude, Guid.NewGuid(), body);
        var reply = await GuardControlPipe.ExchangeForServiceAsync(request, token, 10000).ConfigureAwait(false);
        if (reply.Body.Length == 0) throw new IOException("Служба NOVA не подтвердила состояние режима Claude.");
        return VpnOnlyControl.Decode(reply.Body, DecodeState);
    }

    private static ClaudeControlReply DecodeState(BinaryReader reader)
    {
        var epoch = new Guid(reader.ReadBytes(16));
        long revision = reader.ReadInt64();
        bool available = reader.ReadBoolean(), active = reader.ReadBoolean();
        var status = (VpnOnlyStatus)reader.ReadByte();
        var exitStatus = (ClaudeExitStatus)reader.ReadByte();
        int outage = reader.ReadInt32();
        bool wantsConnection = reader.ReadBoolean();
        string reason = reader.ReadString(), error = reader.ReadString();
        if (epoch == Guid.Empty || revision < 0 || !Enum.IsDefined(typeof(VpnOnlyStatus), status) ||
            !Enum.IsDefined(typeof(ClaudeExitStatus), exitStatus) || outage < 0 || reason.Length > 512 || error.Length > 512)
            throw new InvalidDataException("Служба прислала неверное состояние режима Claude.");
        var paths = VpnOnlyControl.ReadPaths(reader);
        var approved = reader.ReadBoolean() ? ClaudeExitWire.ReadPin(reader) : null;
        var observed = reader.ReadBoolean() ? ClaudeExitWire.ReadPin(reader) : null;
        int count = reader.ReadByte();
        if (count > ClaudeExitPolicy.HistoryLimit) throw new InvalidDataException("Слишком много сохранённых IP.");
        var history = new ClaudeExitPin[count];
        for (int i = 0; i < count; i++) history[i] = ClaudeExitWire.ReadPin(reader);
        DateTime? lastChecked = reader.ReadBoolean() ? new DateTime(reader.ReadInt64(), DateTimeKind.Utc) : (DateTime?)null;
        int port = reader.ReadUInt16();
        if (port != 0 && (!active || status != VpnOnlyStatus.Protected))
            throw new InvalidDataException("Служба прислала неверное разрешение прокси Claude.");
        var protection = new VpnOnlySnapshot(status, reason, paths, outage, wantsConnection);
        return new ClaudeControlReply(epoch, revision,
            new ClaudeControlState(available, active, protection, exitStatus, approved, observed, history, lastChecked, port), error);
    }
}

internal sealed class ClaudeControlDispatcher
{
    private readonly object sync = new object();
    private readonly GuardOwnerPolicy owner;
    private readonly VpnOnlyProtection protection;
    private readonly Guid epoch = Guid.NewGuid();
    private long revision;

    internal ClaudeControlDispatcher(GuardOwnerPolicy owner, VpnOnlyProtection protection)
    {
        this.owner = owner;
        this.protection = protection;
    }

    internal GuardControlFrame Execute(GuardControlFrame request, GuardControlPeer peer)
    {
        if (peer == null || peer.ProcessId == 0 || peer.UserSid != owner.OwnerSid)
            return Empty(request, GuardControlResult.Denied);
        if (protection == null) return Empty(request, GuardControlResult.NotReady);

        lock (sync)
        {
            string error = "";
            var result = GuardControlResult.Success;
            try
            {
                var action = VpnOnlyControl.Decode(request.Body, Parse);
                if (action != null)
                {
                    revision = checked(revision + 1);
                    action();
                }
            }
            catch (Exception invalid) when (invalid is ArgumentException || invalid is FormatException ||
                invalid is EndOfStreamException || invalid is InvalidDataException)
            {
                result = GuardControlResult.Invalid;
                error = "Не удалось применить выбранные приложения или сервер.";
            }
            catch (Exception invalid) when (invalid is InvalidOperationException || invalid is NotSupportedException)
            {
                result = GuardControlResult.NotReady;
                error = invalid.Message;
            }
            catch (Exception failed) when (failed is IOException || failed is UnauthorizedAccessException ||
                failed is System.ComponentModel.Win32Exception || failed is System.Net.NetworkInformation.NetworkInformationException)
            {
                result = GuardControlResult.Failed;
                error = "Служба NOVA не смогла применить настройки режима Claude.";
            }

            try
            {
                var state = protection.ClaudeSnapshot();
                return new GuardControlFrame((byte)result, request.RequestId,
                    VpnOnlyControl.Encode(writer => EncodeState(writer, state, error)));
            }
            catch (Exception failed) when (failed is IOException || failed is UnauthorizedAccessException || failed is FormatException)
            {
                return Empty(request, GuardControlResult.Failed);
            }
        }
    }

    private static GuardControlFrame Empty(GuardControlFrame request, GuardControlResult result) =>
        new GuardControlFrame((byte)result, request.RequestId, Array.Empty<byte>());

    private Action Parse(BinaryReader reader)
    {
        byte version = reader.ReadByte();
        var command = (ClaudeCommand)reader.ReadByte();
        if (version != 2 && (version != 3 || command != ClaudeCommand.Select))
            throw new FormatException("Invalid Claude control protocol version.");
        if (command == ClaudeCommand.Status) return null;
        var expectedEpoch = new Guid(reader.ReadBytes(16));
        long expectedRevision = reader.ReadInt64();
        if (expectedEpoch != epoch || expectedRevision != revision)
            throw new InvalidOperationException("Состояние режима Claude изменилось. Повторите действие.");
        switch (command)
        {
            case ClaudeCommand.Select:
                var profile = new Guid(reader.ReadBytes(16));
                bool ipv4 = reader.ReadBoolean(), ipv6 = reader.ReadBoolean();
                string address = reader.ReadString();
                var paths = VpnOnlyControl.ReadPaths(reader);
                GuardServiceConnection connection;
                RoutingSettings dns;
                if (version == 3)
                {
                    connection = GuardServiceConnection.FromClaudeXray(reader.ReadString(), reader.ReadInt32(), reader.ReadString(), address);
                    dns = new RoutingSettings { DnsMode = "Secure", DnsProvider = "Cloudflare" };
                }
                else connection = VpnOnlyControl.ReadTypedConnection(reader, address, out dns);
                return () => protection.SelectClaude(paths, profile, connection, dns, ipv4, ipv6);
            case ClaudeCommand.Confirm:
                var pin = ClaudeExitWire.ReadPin(reader);
                return () => protection.ConfirmClaude(pin);
            case ClaudeCommand.Disable:
                return () => protection.Disable(true);
            default:
                throw new FormatException("Invalid Claude control command.");
        }
    }

    private void EncodeState(BinaryWriter writer, ClaudeControlState state, string error)
    {
        writer.Write(epoch.ToByteArray());
        writer.Write(revision);
        writer.Write(state.Available);
        writer.Write(state.Active);
        writer.Write((byte)state.Protection.Status);
        writer.Write((byte)state.ExitStatus);
        writer.Write(state.Protection.Outage);
        writer.Write(state.Protection.WantsConnection);
        writer.Write(state.Protection.Reason);
        writer.Write(error);
        VpnOnlyControl.WritePaths(writer, state.Protection.Applications ?? Array.Empty<string>());
        writer.Write(state.Approved != null);
        if (state.Approved != null) ClaudeExitWire.WritePin(writer, state.Approved);
        writer.Write(state.Observed != null);
        if (state.Observed != null) ClaudeExitWire.WritePin(writer, state.Observed);
        writer.Write(checked((byte)state.History.Count));
        foreach (var pin in state.History) ClaudeExitWire.WritePin(writer, pin);
        writer.Write(state.LastCheckedUtc.HasValue);
        if (state.LastCheckedUtc.HasValue) writer.Write(state.LastCheckedUtc.Value.Ticks);
        writer.Write(checked((ushort)state.ProxyPort));
    }
}
