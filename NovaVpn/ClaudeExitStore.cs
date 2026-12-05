using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Text;

namespace NovaVpn;

public sealed partial class GuardFileRecoveryJournal
{
    private const int ClaudeExitStoreLimit = 8192;
    private static readonly byte[] ClaudeExitStoreMagic = Encoding.ASCII.GetBytes("NOVACLD1");

    internal IReadOnlyList<ClaudeExitPin> ReadClaudeExits(GuardOwnerPolicy owner)
    {
        string directory = Path.GetDirectoryName(path);
        DemandMachineLease(directory);
        string file = Path.Combine(directory, ClaudeExitHistoryName);
        CheckFile(file);
        if (!File.Exists(file)) return Array.Empty<ClaudeExitPin>();
        GuardMachineJournalSecurity.Validate(file, false);
        using (var stream = GuardMachineJournalSecurity.Open(file, FileMode.Open, FileShare.Read, FileOptions.None))
        {
            if (stream.Length < ClaudeExitStoreMagic.Length || stream.Length > ClaudeExitStoreLimit)
                throw new InvalidDataException("Неверный размер истории режима Claude.");
            using (var reader = new BinaryReader(stream, new UTF8Encoding(false, true)))
            {
                if (!reader.ReadBytes(ClaudeExitStoreMagic.Length).SequenceEqual(ClaudeExitStoreMagic))
                    throw new InvalidDataException("Неверная версия истории режима Claude.");
                var storedOwner = GuardOwnerPolicy.Decode(reader.ReadBytes(reader.ReadByte()));
                if (owner == null || storedOwner.OwnerSid != owner.OwnerSid || storedOwner.InstallationId != owner.InstallationId)
                    throw new UnauthorizedAccessException("История выходов относится к другой установке NOVA.");
                int count = reader.ReadByte();
                if (count < 1 || count > ClaudeExitPolicy.HistoryLimit)
                    throw new InvalidDataException("Неверное количество подтверждённых выходов.");
                var pins = new ClaudeExitPin[count];
                for (int i = 0; i < pins.Length; i++) pins[i] = ClaudeExitWire.ReadPin(reader);
                if (stream.Position != stream.Length || pins.Distinct().Count() != pins.Length)
                    throw new InvalidDataException("История выходов Claude повреждена.");
                return Array.AsReadOnly(pins);
            }
        }
    }

    internal void WriteClaudeExits(GuardOwnerPolicy owner, ClaudeExitPin approved, IReadOnlyList<ClaudeExitPin> history)
    {
        string directory = Path.GetDirectoryName(path);
        DemandMachineLease(directory);
        if (owner == null || approved == null || history == null || history.Count < 1 ||
            history.Count > ClaudeExitPolicy.HistoryLimit || !approved.Equals(history[0]) ||
            history.Any(pin => pin == null) || history.Distinct().Count() != history.Count)
            throw new InvalidDataException("Не удалось сохранить подтверждённый выход режима Claude.");
        using (var stream = new MemoryStream())
        using (var writer = new BinaryWriter(stream, new UTF8Encoding(false, true), true))
        {
            writer.Write(ClaudeExitStoreMagic);
            byte[] binding = owner.Encode();
            writer.Write(checked((byte)binding.Length));
            writer.Write(binding);
            writer.Write(checked((byte)history.Count));
            foreach (var pin in history) ClaudeExitWire.WritePin(writer, pin);
            if (stream.Length > ClaudeExitStoreLimit) throw new InvalidDataException("История выходов Claude слишком велика.");
            WriteAtomically(Path.Combine(directory, ClaudeExitHistoryName), "claude-exit-pending-", stream.ToArray());
        }
    }
}

internal static class ClaudeExitWire
{
    internal static void WritePin(BinaryWriter writer, ClaudeExitPin pin)
    {
        writer.Write(pin.ProfileId.ToByteArray());
        WriteAddress(writer, pin.IPv4);
        WriteAddress(writer, pin.IPv6);
    }

    internal static ClaudeExitPin ReadPin(BinaryReader reader) => new ClaudeExitPin(new Guid(reader.ReadBytes(16)),
        ReadAddress(reader, AddressFamily.InterNetwork), ReadAddress(reader, AddressFamily.InterNetworkV6));

    private static void WriteAddress(BinaryWriter writer, ClaudeExitAddress address)
    {
        writer.Write(address != null);
        if (address == null) return;
        writer.Write(address.Address);
        writer.Write(address.Country);
    }

    private static ClaudeExitAddress ReadAddress(BinaryReader reader, AddressFamily family) =>
        reader.ReadBoolean() ? new ClaudeExitAddress(reader.ReadString(), reader.ReadString(), family) : null;
}
