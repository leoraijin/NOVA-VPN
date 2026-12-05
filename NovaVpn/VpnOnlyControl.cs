using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace NovaVpn;

internal static class VpnOnlyBeta
{
    internal static bool UsePublicUpdates => true;

#if NOVA_VPN_ONLY_BETA
    internal const bool Included = true;
    private static readonly Lazy<bool> supported = new Lazy<bool>(DetectWindows11);

    internal static bool Available => supported.Value;

    private static bool DetectWindows11()
    {
        if (!Environment.Is64BitProcess || Environment.GetEnvironmentVariable("PROCESSOR_ARCHITECTURE") != "AMD64" ||
            Environment.GetEnvironmentVariable("PROCESSOR_ARCHITEW6432") == "ARM64") return false;
        // The separate SCM entry may lack the desktop's supportedOS manifest.
        // Query the system build directly instead of using a version-lied API.
        try
        {
            using (var registry = Microsoft.Win32.RegistryKey.OpenBaseKey(
                Microsoft.Win32.RegistryHive.LocalMachine, Microsoft.Win32.RegistryView.Registry64))
            using (var key = registry.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion"))
                return string.Equals(key?.GetValue("InstallationType") as string, "Client", StringComparison.Ordinal) &&
                    int.TryParse(key?.GetValue("CurrentBuildNumber") as string, out var build) && build >= 22000;
        }
        catch (Exception error) when (error is IOException || error is UnauthorizedAccessException ||
            error is System.Security.SecurityException) { return false; }
    }
#else
    internal const bool Included = false;
    internal static bool Available => false;
#endif
}


internal enum VpnOnlyCommand : byte { Status, SelectApplications, Enable, Connect, Disconnect, Disable }

internal sealed class VpnOnlyControlReply
{
    internal GuardControlResult Result { get; }
    internal Guid Epoch { get; }
    internal long Revision { get; }
    internal VpnOnlySnapshot Snapshot { get; }

    internal VpnOnlyControlReply(GuardControlResult result, Guid epoch, long revision, VpnOnlySnapshot snapshot)
    {
        Result = result;
        Epoch = epoch;
        Revision = revision;
        Snapshot = snapshot;
    }
}

internal static class VpnOnlyControl
{
    internal static async Task<VpnOnlyControlReply> SendAsync(VpnOnlyCommand command, VpnOnlyControlReply current,
        CancellationToken token, IEnumerable<string> paths = null, VpnProfile profile = null, RoutingSettings dns = null)
    {
        if (command != VpnOnlyCommand.Status && current == null)
            throw new InvalidOperationException("Сначала получите состояние службы NOVA.");
        byte[] body = Encode(writer =>
        {
            writer.Write((byte)1);
            writer.Write((byte)command);
            if (command == VpnOnlyCommand.Status) return;
            writer.Write(current.Epoch.ToByteArray());
            writer.Write(current.Revision);
            if (command == VpnOnlyCommand.SelectApplications)
                WritePaths(writer, VpnOnlyAppPolicy.NormalizeApplications(paths));
            if (command == VpnOnlyCommand.Connect)
                WriteConnection(writer, profile, dns);
        });
        var request = new GuardControlFrame((byte)GuardControlCommand.VpnOnly, Guid.NewGuid(), body);
        var reply = await GuardControlPipe.ExchangeForServiceAsync(request, token, command == VpnOnlyCommand.Status ? 10000 : 28000).ConfigureAwait(false);
        var result = (GuardControlResult)reply.Kind;
        if (reply.Body.Length == 0)
            throw new IOException(result == GuardControlResult.NotReady ? "Защита приложений недоступна в этой сборке." : "Служба NOVA не подтвердила состояние защиты.");
        return Decode(reply.Body, reader =>
        {
            Guid epoch = new Guid(reader.ReadBytes(16));
            long revision = reader.ReadInt64();
            var state = (VpnOnlyStatus)reader.ReadByte();
            int outage = reader.ReadInt32();
            bool wantsConnection = reader.ReadBoolean();
            string reason = reader.ReadString();
            if (epoch == Guid.Empty || revision < 0 || !Enum.IsDefined(typeof(VpnOnlyStatus), state) ||
                outage < 0 || reason.Length > 512) throw new InvalidDataException("Invalid app-protection status.");
            return new VpnOnlyControlReply(result, epoch, revision, new VpnOnlySnapshot(state, reason, ReadPaths(reader), outage, wantsConnection));
        });
    }

    internal static byte[] Encode(Action<BinaryWriter> write)
    {
        using (var stream = new MemoryStream())
        using (var writer = new BinaryWriter(stream, new UTF8Encoding(false, true), true))
        {
            write(writer);
            return stream.ToArray();
        }
    }

    internal static T Decode<T>(byte[] body, Func<BinaryReader, T> read)
    {
        using (var stream = new MemoryStream(body, false))
        using (var reader = new BinaryReader(stream, new UTF8Encoding(false, true)))
        {
            T result = read(reader);
            if (stream.Position != stream.Length) throw new InvalidDataException("Trailing app-protection control data.");
            return result;
        }
    }

    internal static void WritePaths(BinaryWriter writer, IReadOnlyCollection<string> paths)
    {
        writer.Write((byte)paths.Count);
        foreach (string path in paths) writer.Write(path);
    }

    internal static string[] ReadPaths(BinaryReader reader)
    {
        int count = reader.ReadByte();
        if (count > VpnOnlyAppPolicy.MaxApplications) throw new InvalidDataException("Invalid protected application count.");
        var applications = new string[count];
        for (int i = 0; i < applications.Length; i++) applications[i] = reader.ReadString();
        return VpnOnlyAppPolicy.NormalizeApplications(applications);
    }

    internal static void WriteConnection(BinaryWriter writer, VpnProfile profile, RoutingSettings dns, string resolvedAddress = null)
    {
        if (profile == null || dns == null) throw new ArgumentException("Выберите сервер и защищённый DNS.");
        GuardServiceConnection.FromProfile(profile, resolvedAddress ?? profile.Server);
        writer.Write(profile.Port);
        foreach (string field in new[] { profile.Server, profile.Protocol, profile.UserId, profile.Password,
            profile.Method, profile.Transport, profile.Security, profile.Flow, profile.Sni, profile.Host,
            profile.Path, profile.PublicKey, profile.ShortId, profile.Fingerprint, profile.Obfs, profile.ObfsPassword,
            dns.DnsMode, dns.DnsProvider, dns.CustomDnsEndpoint })
            writer.Write(field ?? "");
    }

    internal static Action ReadConnection(BinaryReader reader, VpnOnlyProtection protection)
    {
        var connection = ReadTypedConnection(reader, null, out var dns);
        return () => protection.Connect(connection, dns);
    }

    internal static GuardServiceConnection ReadTypedConnection(BinaryReader reader, string resolvedAddress, out RoutingSettings dns)
    {
        var profile = new VpnProfile
        {
            Port = reader.ReadInt32(),
            Server = reader.ReadString(),
            Protocol = reader.ReadString(),
            UserId = reader.ReadString(),
            Password = reader.ReadString(),
            Method = reader.ReadString(),
            Transport = reader.ReadString(),
            Security = reader.ReadString(),
            Flow = reader.ReadString(),
            Sni = reader.ReadString(),
            Host = reader.ReadString(),
            Path = reader.ReadString(),
            PublicKey = reader.ReadString(),
            ShortId = reader.ReadString(),
            Fingerprint = reader.ReadString(),
            Obfs = reader.ReadString(),
            ObfsPassword = reader.ReadString()
        };
        dns = new RoutingSettings { DnsMode = reader.ReadString(), DnsProvider = reader.ReadString(), CustomDnsEndpoint = reader.ReadString() };
        return GuardServiceConnection.FromProfile(profile, resolvedAddress ?? profile.Server);
    }
}

// The existing pipe authenticates the installed account and specific SCM
// process. Mutations also require the current service epoch and revision.
internal sealed class VpnOnlyControlDispatcher
{
    private readonly GuardOwnerPolicy owner;
    private readonly VpnOnlyProtection protection;
    private readonly Guid epoch = Guid.NewGuid();
    private long revision;

    internal VpnOnlyControlDispatcher(GuardOwnerPolicy owner, VpnOnlyProtection protection)
    {
        this.owner = owner;
        this.protection = protection;
    }

    internal GuardControlFrame Execute(GuardControlFrame request, GuardControlPeer peer)
    {
        if (peer == null || peer.ProcessId == 0 || peer.UserSid != owner.OwnerSid)
            return Empty(request, GuardControlResult.Denied);
        if (protection == null) return Empty(request, GuardControlResult.NotReady);
        GuardControlResult result = GuardControlResult.Success;
        string error = null;
        Action changed = null;
        try
        {
            changed = VpnOnlyControl.Decode(request.Body, reader => Parse(reader));
            if (changed != null)
            {
                revision = checked(revision + 1);
                changed();
            }
        }
        catch (Exception invalid) when (invalid is ArgumentException || invalid is FormatException ||
            invalid is EndOfStreamException || invalid is InvalidDataException)
        {
            result = GuardControlResult.Invalid;
            error = "В запросе защиты приложений есть недопустимые данные.";
        }
        catch (NotSupportedException unsupported)
        {
            result = GuardControlResult.NotReady;
            error = unsupported.Message;
        }
        catch (InvalidOperationException state)
        {
            result = GuardControlResult.NotReady;
            error = state.Message;
        }
        catch (Exception failed) when (failed is IOException || failed is UnauthorizedAccessException ||
            failed is System.ComponentModel.Win32Exception)
        {
            result = GuardControlResult.Failed;
            error = "Не удалось применить изменения в службе NOVA.";
        }

        var snapshot = protection.Snapshot();
        return new GuardControlFrame((byte)result, request.RequestId, VpnOnlyControl.Encode(writer =>
        {
            writer.Write(epoch.ToByteArray());
            writer.Write(revision);
            writer.Write((byte)snapshot.Status);
            writer.Write(snapshot.Outage);
            writer.Write(snapshot.WantsConnection);
            writer.Write(error ?? snapshot.Reason);
            VpnOnlyControl.WritePaths(writer, snapshot.Applications ?? Array.Empty<string>());
        }));
    }

    private Action Parse(BinaryReader reader)
    {
        if (reader.ReadByte() != 1) throw new FormatException("Invalid app-protection protocol version.");
        var command = (VpnOnlyCommand)reader.ReadByte();
        if (command == VpnOnlyCommand.Status) return null;
        if (!Enum.IsDefined(typeof(VpnOnlyCommand), command)) throw new FormatException("Invalid app-protection command.");
        var expectedEpoch = new Guid(reader.ReadBytes(16));
        long expectedRevision = reader.ReadInt64();
        if (expectedEpoch != epoch || expectedRevision != revision)
            throw new InvalidOperationException("Состояние защиты изменилось. Повторите действие.");
        switch (command)
        {
            case VpnOnlyCommand.SelectApplications:
                var paths = VpnOnlyControl.ReadPaths(reader);
                return () => protection.SelectApplications(paths);
            case VpnOnlyCommand.Enable: return protection.Enable;
            case VpnOnlyCommand.Connect: return VpnOnlyControl.ReadConnection(reader, protection);
            case VpnOnlyCommand.Disconnect: return protection.Disconnect;
            case VpnOnlyCommand.Disable: return () => protection.Disable();
            default: throw new FormatException("Invalid app-protection command.");
        }
    }

    private static GuardControlFrame Empty(GuardControlFrame request, GuardControlResult result) =>
        new GuardControlFrame((byte)result, request.RequestId, Array.Empty<byte>());
}
