using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;

namespace NovaVpn;

internal sealed class ClaudeExitAddress : IEquatable<ClaudeExitAddress>
{
    internal string Address { get; }
    internal string Country { get; }

    internal ClaudeExitAddress(string address, string country, AddressFamily family)
    {
        if (!IPAddress.TryParse(address, out var parsed) || parsed.AddressFamily != family ||
            !String.Equals(address, parsed.ToString(), StringComparison.OrdinalIgnoreCase) || !IsPublic(parsed))
            throw new FormatException("Не получен публичный IP ожидаемого семейства.");
        if (country == null || country.Length != 2 || country.Any(letter => letter < 'A' || letter > 'Z') ||
            country == "XX" || country == "ZZ" || country == "T1")
            throw new FormatException("Страна выходного IP не определена.");
        Address = parsed.ToString();
        Country = country;
    }

    internal static bool IsPublic(IPAddress address)
    {
        byte[] bytes = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
            return address.ScopeId == 0 && !address.IsIPv4MappedToIPv6 &&
                (bytes[0] & 0xE0) == 0x20 &&
                !(bytes[0] == 0x20 && bytes[1] == 0x01 && bytes[2] == 0x0D && bytes[3] == 0xB8) &&
                !(bytes[0] == 0x20 && bytes[1] == 0x02) &&
                !(bytes[0] == 0x3F && bytes[1] == 0xFF && (bytes[2] & 0xF0) == 0);

        return bytes[0] > 0 && bytes[0] < 224 && bytes[0] != 10 && bytes[0] != 127 &&
            !(bytes[0] == 100 && bytes[1] >= 64 && bytes[1] <= 127) &&
            !(bytes[0] == 169 && bytes[1] == 254) &&
            !(bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31) &&
            !(bytes[0] == 192 && bytes[1] == 168) &&
            !(bytes[0] == 192 && bytes[1] == 0 && (bytes[2] == 0 || bytes[2] == 2)) &&
            !(bytes[0] == 198 && (bytes[1] == 18 || bytes[1] == 19 || bytes[1] == 51 && bytes[2] == 100)) &&
            !(bytes[0] == 203 && bytes[1] == 0 && bytes[2] == 113);
    }

    public bool Equals(ClaudeExitAddress other) =>
        other != null && Address == other.Address && Country == other.Country;
    public override bool Equals(object obj) => Equals(obj as ClaudeExitAddress);
    public override int GetHashCode() => Address.GetHashCode() ^ Country.GetHashCode();
}

internal sealed class ClaudeExitPin : IEquatable<ClaudeExitPin>
{
    internal Guid ProfileId { get; }
    internal ClaudeExitAddress IPv4 { get; }
    internal ClaudeExitAddress IPv6 { get; }
    internal string Country => (IPv4 ?? IPv6).Country;

    internal ClaudeExitPin(Guid profileId, ClaudeExitAddress ipv4, ClaudeExitAddress ipv6)
    {
        if (profileId == Guid.Empty || ipv4 == null && ipv6 == null)
            throw new ArgumentException("Для проверки требуется сервер и хотя бы один выходной IP.");
        if (ipv4 != null && ipv4.Address.Contains(":") || ipv6 != null && !ipv6.Address.Contains(":"))
            throw new ArgumentException("Семейства выходных IP перепутаны.");
        if (ipv4 != null && ipv6 != null && ipv4.Country != ipv6.Country)
            throw new ArgumentException("IPv4 и IPv6 выходят в разных странах. Выберите семейство адресов.");

        ProfileId = profileId;
        IPv4 = ipv4;
        IPv6 = ipv6;
    }

    internal bool Allows(AddressFamily family) =>
        family == AddressFamily.InterNetwork && IPv4 != null ||
        family == AddressFamily.InterNetworkV6 && IPv6 != null;

    public bool Equals(ClaudeExitPin other) => other != null && ProfileId == other.ProfileId &&
        Equals(IPv4, other.IPv4) && Equals(IPv6, other.IPv6);
    public override bool Equals(object obj) => Equals(obj as ClaudeExitPin);
    public override int GetHashCode() => ProfileId.GetHashCode();
}

internal enum ClaudeExitStatus
{
    Disabled,
    WaitingForVerification,
    ConfirmationRequired,
    AddressChanged,
    Verified
}

// TrafficGuard serializes this policy with proxy admission and session changes.
// The caller supplies monotonic elapsed time (Stopwatch.Elapsed).
internal sealed class ClaudeExitPolicy
{
    internal static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(15);
    internal static readonly TimeSpan VerificationLifetime = TimeSpan.FromSeconds(30);
    internal const int HistoryLimit = 32;

    private readonly List<ClaudeExitPin> history;
    private readonly Func<TimeSpan> clock;
    private Guid selectedProfile;
    private long revision;
    private bool probing;
    private TimeSpan lastVerified;
    private long successfulRevision;
    private ClaudeExitPin observed;

    internal ClaudeExitPin Approved { get; private set; }
    internal ClaudeExitPin Observed => IsFresh ? observed : null;
    internal long Revision => revision;
    internal TimeSpan LeaseRemaining => IsFresh ? VerificationLifetime - (clock() - lastVerified) : TimeSpan.Zero;
    private bool IsFresh => selectedProfile != Guid.Empty && observed != null &&
        clock() - lastVerified < VerificationLifetime;

    internal ClaudeExitStatus Status
    {
        get
        {
            if (selectedProfile == Guid.Empty) return ClaudeExitStatus.Disabled;
            if (!IsFresh) return ClaudeExitStatus.WaitingForVerification;
            if (Approved == null) return ClaudeExitStatus.ConfirmationRequired;
            return Approved.Equals(observed) ? ClaudeExitStatus.Verified : ClaudeExitStatus.AddressChanged;
        }
    }

    internal ClaudeExitPolicy(Func<TimeSpan> clock, ClaudeExitPin approved, IEnumerable<ClaudeExitPin> previous)
    {
        this.clock = clock ?? throw new ArgumentNullException(nameof(clock));
        Approved = approved;
        history = (previous ?? Array.Empty<ClaudeExitPin>()).Take(HistoryLimit)
            .Where(item => item != null).Distinct().ToList();
        if (approved != null) Remember(approved);
    }

    internal IReadOnlyList<ClaudeExitPin> PreviousInApprovedCountry() => Approved == null
        ? Array.Empty<ClaudeExitPin>()
        : history.Where(item => item.Country == Approved.Country && !Approved.Equals(item)).ToArray();

    internal IReadOnlyList<ClaudeExitPin> History => history.ToArray();

    internal void Select(Guid profileId)
    {
        if (profileId == Guid.Empty) throw new ArgumentException("Выберите VPN-сервер.", nameof(profileId));
        selectedProfile = profileId;
        Invalidate();
    }

    internal void Disable()
    {
        selectedProfile = Guid.Empty;
        Invalidate();
    }

    internal void Invalidate()
    {
        revision++;
        probing = false;
        observed = null;
    }

    internal long BeginProbe()
    {
        if (selectedProfile == Guid.Empty || probing)
            throw new InvalidOperationException("Сервер ещё не выбран или проверка уже идёт.");
        probing = true;
        return ++revision;
    }

    internal bool FinishProbe(long probeRevision, ClaudeExitPin result)
    {
        if (!probing || revision != probeRevision) return false;
        if (result != null && result.ProfileId != selectedProfile)
            throw new ArgumentException("Проверка выполнена через другой сервер.", nameof(result));
        probing = false;
        if (result != null)
        {
            successfulRevision = probeRevision;
            observed = result;
            lastVerified = clock();
        }
        return true;
    }

    // A confirmation must reference the result that was shown and agree with
    // a fresh check performed on the same live session before granting access.
    internal bool Confirm(long checkedRevision, ClaudeExitPin shown, Action<ClaudeExitPin, IReadOnlyList<ClaudeExitPin>> save)
    {
        if (save == null) throw new ArgumentNullException(nameof(save));
        if (checkedRevision != revision || checkedRevision != successfulRevision || probing || !IsFresh ||
            shown == null || !shown.Equals(observed)) return false;
        var updatedHistory = new[] { shown }.Concat(history).Distinct().Take(HistoryLimit).ToArray();
        save(shown, Array.AsReadOnly(updatedHistory));
        Approved = shown;
        Remember(shown);
        return true;
    }

    internal bool Allows(AddressFamily family) =>
        Status == ClaudeExitStatus.Verified && Approved.Allows(family);

    private void Remember(ClaudeExitPin pin)
    {
        history.Remove(pin);
        history.Insert(0, pin);
        if (history.Count > HistoryLimit) history.RemoveAt(HistoryLimit);
    }
}
