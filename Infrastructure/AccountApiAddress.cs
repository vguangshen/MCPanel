using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace MCPanel;

/// <summary>
/// Display address for the Account API. IsPublic describes the address range only.
/// Only addresses assigned to this machine can be picked for a wildcard listener.
/// </summary>
internal readonly record struct AccountApiAddress(string Host, bool IsPublic)
{
    private enum Scope { Unusable, Local, Public }

    internal bool IsIPv6 => Host.IndexOf(':') >= 0;

    internal static bool IsWildcard(string host) =>
        host.Trim().Trim('[', ']') is "*" or "+" or "0.0.0.0" or "::";

    internal readonly record struct Candidate(
        IPAddress Address,
        bool HasGateway = false,
        NetworkInterfaceType Type = NetworkInterfaceType.Ethernet,
        string Adapter = "",
        OperationalStatus Status = OperationalStatus.Up,
        DuplicateAddressDetectionState State = DuplicateAddressDetectionState.Preferred,
        bool Transient = false);

    private static readonly string[] VirtualAdapterMarkers =
    {
        "vEthernet", "Virtual", "VMware", "VMnet", "Docker", "WSL", "Loopback",
        "TAP-Windows", "Wintun", "WireGuard", "Tailscale", "ZeroTier", "VPN", "虚拟"
    };

    internal static AccountApiAddress Resolve(string bindAddress) => Resolve(bindAddress, ReadLocalAddresses);

    internal static AccountApiAddress Resolve(string bindAddress, Func<IEnumerable<Candidate>> getAddresses)
    {
        var host = (bindAddress ?? string.Empty).Trim().Trim('[', ']');
        var fallback = new AccountApiAddress("127.0.0.1", false);
        if (host.Length == 0) return fallback;
        if (!IsWildcard(host))
            return new AccountApiAddress(host, IPAddress.TryParse(host, out var ip) && Classify(ip) == Scope.Public);

        // Enumeration can fail after a lazy address source has been returned.
        try { return Choose(getAddresses(), fallback); }
        catch (Exception error) when (IsAdapterError(error))
        {
            SuppressedErrorLog.Record("读取账号 API 网卡", error);
            return fallback;
        }
    }

    private static AccountApiAddress Choose(IEnumerable<Candidate> addresses, AccountApiAddress fallback)
    {
        return addresses
            .Where(IsUsable)
            .Select(item => item.Address.IsIPv4MappedToIPv6
                ? item with { Address = item.Address.MapToIPv4() } : item)
            .Select(item => new { Item = item, Scope = Classify(item.Address) })
            .Where(entry => entry.Scope != Scope.Unusable)
            // A cloud desktop can have global IPv6 alongside its only usable LAN IPv4.
            // Prefer IPv4 first, even when only the IPv6 interface has a gateway.
            .OrderByDescending(entry => entry.Item.Address.AddressFamily == AddressFamily.InterNetwork)
            .ThenByDescending(entry => entry.Scope)
            .ThenByDescending(entry => entry.Item.HasGateway)
            // Cloud VMs and Hyper-V hosts may have only a virtual network adapter.
            // Treat the name as a tie-breaker, never as evidence of reachability.
            .ThenBy(entry => VirtualAdapterMarkers.Any(marker =>
                entry.Item.Adapter.IndexOf(marker, StringComparison.OrdinalIgnoreCase) >= 0))
            .ThenByDescending(entry => entry.Item.Type is NetworkInterfaceType.Ethernet
                or NetworkInterfaceType.Wireless80211 or NetworkInterfaceType.GigabitEthernet
                or NetworkInterfaceType.FastEthernetFx or NetworkInterfaceType.FastEthernetT)
            .ThenBy(entry => entry.Item.Address.ToString(), StringComparer.Ordinal)
            .Select(entry => new AccountApiAddress(entry.Item.Address.ToString(), entry.Scope == Scope.Public))
            .DefaultIfEmpty(fallback)
            .First();
    }

    private static bool IsUsable(Candidate item) =>
        item.Status == OperationalStatus.Up && !item.Transient &&
        item.State == DuplicateAddressDetectionState.Preferred &&
        item.Type is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel);

    private static Scope Classify(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        var b = ip.GetAddressBytes();
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            // Skip loopback, link-local, protocol, documentation, benchmark and multicast/reserved blocks.
            if (b[0] is 0 or 127 or >= 224 ||
                b[0] == 169 && b[1] == 254 ||
                b[0] == 192 && b[1] == 0 && b[2] is 0 or 2 ||
                b[0] == 192 && b[1] == 88 && b[2] == 99 ||
                b[0] == 198 && b[1] is 18 or 19 ||
                b[0] == 198 && b[1] == 51 && b[2] == 100 ||
                b[0] == 203 && b[1] == 0 && b[2] == 113) return Scope.Unusable;

            if (b[0] == 10 ||
                b[0] == 172 && b[1] is >= 16 and <= 31 ||
                b[0] == 192 && b[1] == 168 ||
                b[0] == 100 && b[1] is >= 64 and <= 127) return Scope.Local;
            return Scope.Public;
        }

        if ((b[0] & 0xfe) == 0xfc) return Scope.Local; // Unique local addresses, fc00::/7.
        // Global unicast 2000::/3, excluding special assignments, 6to4, 6bone and documentation.
        if ((b[0] & 0xe0) != 0x20 ||
            b[0] == 0x20 && b[1] == 0x01 && (b[2] < 2 || b[2] == 0x0d && b[3] == 0xb8) ||
            b[0] == 0x20 && b[1] == 0x02 ||
            b[0] == 0x3f && (b[1] == 0xfe || b[1] == 0xff && b[2] < 0x10)) return Scope.Unusable;
        return Scope.Public;
    }

    private static IEnumerable<Candidate> ReadLocalAddresses()
    {
        var result = new List<Candidate>();
        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            try
            {
                var properties = adapter.GetIPProperties();
                foreach (var unicast in properties.UnicastAddresses)
                {
                    var address = unicast.Address;
                    var hasGateway = properties.GatewayAddresses.Any(gateway =>
                        gateway.Address.AddressFamily == address.AddressFamily &&
                        !gateway.Address.Equals(IPAddress.Any) && !gateway.Address.Equals(IPAddress.IPv6Any));
                    result.Add(new Candidate(address, hasGateway, adapter.NetworkInterfaceType,
                        adapter.Name + " " + adapter.Description, adapter.OperationalStatus,
                        unicast.DuplicateAddressDetectionState, unicast.IsTransient));
                }
            }
            catch (Exception error) when (IsAdapterError(error))
            {
                // A disappearing adapter must not hide addresses on the remaining adapters.
                SuppressedErrorLog.Record("读取账号 API 网卡地址", error);
            }
        }
        return result;
    }

    private static bool IsAdapterError(Exception error) =>
        error is NetworkInformationException or NotSupportedException or System.Security.SecurityException
            or UnauthorizedAccessException;
}
