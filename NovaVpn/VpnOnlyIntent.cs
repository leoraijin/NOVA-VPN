using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text;

namespace NovaVpn;

internal enum VpnOnlyPhase : byte { Disabled, Applying, Armed, Disabling }

// Stores selection and intent, never connection credentials or a live permit.
internal sealed class VpnOnlyIntent
{
    internal const int MaxBytes = 40960;
    private static readonly byte[] Magic = Encoding.ASCII.GetBytes("NOVAPP01");
    private static readonly byte[] ClaudeMagic = Encoding.ASCII.GetBytes("NOVAPP02");
    private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);

    internal GuardOwnerPolicy Owner { get; }
    internal VpnOnlyPhase Phase { get; }
    internal ReadOnlyCollection<string> Applications { get; }

    internal bool IsClaude { get; }

    internal VpnOnlyIntent(GuardOwnerPolicy owner, VpnOnlyPhase phase, IEnumerable<string> applications, bool isClaude = false)
    {
        Owner = owner ?? throw new ArgumentNullException(nameof(owner));
        if (!Enum.IsDefined(typeof(VpnOnlyPhase), phase)) throw new FormatException("Invalid application protection phase.");
        Phase = phase;
        IsClaude = isClaude;
        Applications = Array.AsReadOnly(VpnOnlyAppPolicy.NormalizeApplications(applications));
        if (Phase != VpnOnlyPhase.Disabled && Applications.Count == 0)
            throw new FormatException("Application protection needs at least one executable.");
    }

    internal bool BelongsTo(GuardOwnerPolicy owner) =>
        owner != null && Owner.OwnerSid == owner.OwnerSid && Owner.InstallationId == owner.InstallationId;

    internal byte[] Encode()
    {
        using (var stream = new MemoryStream())
        using (var writer = new BinaryWriter(stream, StrictUtf8, true))
        {
            writer.Write(IsClaude ? ClaudeMagic : Magic);
            var owner = Owner.Encode();
            writer.Write((byte)owner.Length);
            writer.Write(owner);
            writer.Write((byte)Phase);
            writer.Write((byte)Applications.Count);
            foreach (string path in Applications) writer.Write(path);
            if (stream.Length > MaxBytes) throw new InvalidDataException("Application protection intent is too large.");
            return stream.ToArray();
        }
    }

    internal static VpnOnlyIntent Decode(byte[] data)
    {
        if (data == null || data.Length > MaxBytes)
            throw new InvalidDataException("Invalid application protection intent size.");
        using (var stream = new MemoryStream(data, false))
        using (var reader = new BinaryReader(stream, StrictUtf8))
        {
            byte[] identifier = reader.ReadBytes(Magic.Length);
            bool isClaude = identifier.SequenceEqual(ClaudeMagic);
            if (!isClaude && !identifier.SequenceEqual(Magic))
                throw new InvalidDataException("Invalid application protection intent header.");
            var owner = GuardOwnerPolicy.Decode(reader.ReadBytes(reader.ReadByte()));
            var phase = (VpnOnlyPhase)reader.ReadByte();
            int count = reader.ReadByte();
            if (count > VpnOnlyAppPolicy.MaxApplications) throw new InvalidDataException("Invalid application count.");
            var paths = new string[count];
            for (int i = 0; i < paths.Length; i++) paths[i] = reader.ReadString();
            if (stream.Position != stream.Length) throw new InvalidDataException("Trailing application protection intent data.");
            var intent = new VpnOnlyIntent(owner, phase, paths, isClaude);
            if (!intent.Applications.SequenceEqual(paths))
                throw new InvalidDataException("Noncanonical application protection intent.");
            return intent;
        }
    }
}
