using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace RedditMediaDownloader.Core.Services;

public enum NetworkEndpointKind
{
    VpnMesh,
    Lan,
    Loopback,
    Virtual,
    Public
}

public sealed record DiscoveredNetworkEndpoint(
    string InterfaceName,
    string Description,
    string IpAddress,
    NetworkEndpointKind Kind,
    string ProviderLabel)
{
    public string BindToken => Kind == NetworkEndpointKind.Loopback ? "127.0.0.1" : $"iface:{InterfaceName}";

    public string DisplayLabel => Kind switch
    {
        NetworkEndpointKind.VpnMesh => $"[VPN/Mesh] {InterfaceName} — {IpAddress} ({ProviderLabel})",
        NetworkEndpointKind.Lan => $"[LAN] {InterfaceName} — {IpAddress}",
        NetworkEndpointKind.Public => $"[Public/WAN] {InterfaceName} — {IpAddress}",
        NetworkEndpointKind.Virtual => $"[Virtual] {InterfaceName} — {IpAddress}",
        _ => $"[Localhost] {IpAddress}"
    };
}

public sealed record AccessibleWebEndpoint(
    string Url,
    string IpAddress,
    string InterfaceName,
    string Description,
    NetworkEndpointKind Kind,
    string ProviderLabel);

/// <summary>
/// Cross-platform network adapter discovery & classification with first-class support for
/// VPN & mesh networks (NetBird, WireGuard, Tailscale, ZeroTier, OpenVPN, Nebula, Cloudflare WARP)
/// across Windows, Linux, and macOS.
/// </summary>
public static class NetworkInterfaceDiscovery
{
    private const int IfTypePropVirtual = 53;

    public static IReadOnlyList<DiscoveredNetworkEndpoint> DiscoverEndpoints()
    {
        var results = new List<DiscoveredNetworkEndpoint>();
        var seenIps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up)
                    continue;

                IPInterfaceProperties props;
                try { props = ni.GetIPProperties(); }
                catch { continue; }

                foreach (var ua in props.UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork)
                        continue;

                    var ipStr = ua.Address.ToString();
                    if (IsApipaOrUnspecified(ua.Address) || !seenIps.Add(ipStr))
                        continue;

                    var (kind, provider) = ClassifyEndpoint(ni.Name, ni.Description, ni.NetworkInterfaceType, ua.Address);
                    results.Add(new DiscoveredNetworkEndpoint(ni.Name, ni.Description, ipStr, kind, provider));
                }
            }
        }
        catch
        {
            // Ignore platform-specific NIC enumeration errors
        }

        return results
            .OrderBy(e => GetSortRank(e.Kind))
            .ThenBy(e => e.InterfaceName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static (NetworkEndpointKind Kind, string ProviderLabel) ClassifyEndpoint(
        string? interfaceName,
        string? description,
        NetworkInterfaceType interfaceType,
        IPAddress address)
    {
        if (IPAddress.IsLoopback(address) || interfaceType == NetworkInterfaceType.Loopback)
            return (NetworkEndpointKind.Loopback, "Localhost");

        var name = (interfaceName ?? string.Empty).Trim();
        var desc = (description ?? string.Empty).Trim();
        var nameLower = name.ToLowerInvariant();
        var descLower = desc.ToLowerInvariant();

        var isCgnat = IsCarrierGradeNat(address); // 100.64.0.0/10 (NetBird, Tailscale, Headscale, CGNAT mesh)
        var isVirtualProp = (int)interfaceType == IfTypePropVirtual;
        var isTunnel = interfaceType == NetworkInterfaceType.Tunnel;

        // 1. VPN & Mesh detection (checked BEFORE generic virtual so WireGuard/NetBird/Tailscale/ZeroTier always rank as VPN/Mesh!)
        if (TryDetectVpnMeshProvider(nameLower, descLower, isTunnel, isVirtualProp, isCgnat, out var vpnProvider))
            return (NetworkEndpointKind.VpnMesh, vpnProvider);

        // 2. Local hypervisor / container virtual switches (WSL, Hyper-V, VirtualBox, VMware, Docker)
        if (IsLocalHypervisorAdapter(nameLower, descLower))
            return (NetworkEndpointKind.Virtual, "Virtual / WSL");

        // 3. RFC 1918 Private LAN
        if (IsPrivateLan(address))
            return (NetworkEndpointKind.Lan, "LAN");

        // 4. Routable / Public WAN address
        return (NetworkEndpointKind.Public, "Public / WAN");
    }

    /// <summary>
    /// Resolves a bind specification into concrete Kestrel listen IPAddress(es).
    /// Supports: "0.0.0.0", "127.0.0.1", "vpn", "lan", "lan+vpn", "iface:&lt;name&gt;", raw interface name (e.g. "wt0"), or IPv4 address.
    /// Non-wildcard targeted bindings automatically include 127.0.0.1 so local desktop handoff always works.
    /// </summary>
    public static IReadOnlyList<IPAddress> ResolveBindAddresses(
        string? bindSpec,
        IReadOnlyList<DiscoveredNetworkEndpoint>? endpoints = null)
    {
        var spec = string.IsNullOrWhiteSpace(bindSpec) ? "0.0.0.0" : bindSpec.Trim();

        if (spec is "0.0.0.0" or "*")
            return [IPAddress.Any];
        if (spec is "::" or "[::]")
            return [IPAddress.IPv6Any];
        if (spec.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
            spec.Equals("localhost", StringComparison.OrdinalIgnoreCase))
        {
            return [IPAddress.Loopback];
        }

        var list = endpoints ?? DiscoverEndpoints();
        var targets = new List<IPAddress> { IPAddress.Loopback };

        void AddUnique(string ipStr)
        {
            if (IPAddress.TryParse(ipStr, out var ip) && !targets.Contains(ip))
                targets.Add(ip);
        }

        if (spec.Equals("vpn", StringComparison.OrdinalIgnoreCase) ||
            spec.Equals("mesh", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var ep in list.Where(e => e.Kind == NetworkEndpointKind.VpnMesh))
                AddUnique(ep.IpAddress);
            return targets;
        }

        if (spec.Equals("lan", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var ep in list.Where(e => e.Kind == NetworkEndpointKind.Lan))
                AddUnique(ep.IpAddress);
            return targets;
        }

        if (spec.Equals("lan+vpn", StringComparison.OrdinalIgnoreCase) ||
            spec.Equals("vpn+lan", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var ep in list.Where(e => e.Kind is NetworkEndpointKind.VpnMesh or NetworkEndpointKind.Lan))
                AddUnique(ep.IpAddress);
            return targets;
        }

        if (spec.StartsWith("iface:", StringComparison.OrdinalIgnoreCase))
        {
            var ifaceName = spec["iface:".Length..].Trim();
            foreach (var ep in list.Where(e => string.Equals(e.InterfaceName, ifaceName, StringComparison.OrdinalIgnoreCase)))
                AddUnique(ep.IpAddress);
            return targets;
        }

        if (IPAddress.TryParse(spec, out var parsedIp))
        {
            if (!IPAddress.IsLoopback(parsedIp))
                targets.Add(parsedIp);
            return targets;
        }

        // Fallback: allow passing raw interface name directly (e.g. --bind wt0 or --bind tailscale0)
        var byName = list.Where(e => string.Equals(e.InterfaceName, spec, StringComparison.OrdinalIgnoreCase)).ToList();
        if (byName.Count > 0)
        {
            foreach (var ep in byName)
                AddUnique(ep.IpAddress);
            return targets;
        }

        return [IPAddress.Any];
    }

    public static IReadOnlyList<AccessibleWebEndpoint> BuildAccessibleEndpoints(
        string? bindSpec,
        int port,
        IReadOnlyList<DiscoveredNetworkEndpoint>? endpoints = null)
    {
        var list = endpoints ?? DiscoverEndpoints();
        var boundIps = ResolveBindAddresses(bindSpec, list);
        var isWildcard = boundIps.Any(ip => ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any));
        var boundSet = new HashSet<string>(boundIps.Select(ip => ip.ToString()), StringComparer.OrdinalIgnoreCase);

        var results = new List<AccessibleWebEndpoint>();

        foreach (var ep in list)
        {
            if (ep.Kind == NetworkEndpointKind.Loopback)
                continue;

            if (isWildcard || boundSet.Contains(ep.IpAddress))
            {
                results.Add(new AccessibleWebEndpoint(
                    Url: $"http://{ep.IpAddress}:{port}",
                    IpAddress: ep.IpAddress,
                    InterfaceName: ep.InterfaceName,
                    Description: ep.Description,
                    Kind: ep.Kind,
                    ProviderLabel: ep.ProviderLabel));
            }
        }

        // Always include clean localhost URL when bound to wildcard or loopback
        if (isWildcard || boundIps.Any(IPAddress.IsLoopback))
        {
            results.Add(new AccessibleWebEndpoint(
                Url: $"http://localhost:{port}",
                IpAddress: "127.0.0.1",
                InterfaceName: "localhost",
                Description: "Loopback",
                Kind: NetworkEndpointKind.Loopback,
                ProviderLabel: "Localhost"));
        }

        return results
            .OrderBy(e => GetSortRank(e.Kind))
            .ThenBy(e => e.InterfaceName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static bool TryDetectVpnMeshProvider(
        string nameLower,
        string descLower,
        bool isTunnel,
        bool isVirtualProp,
        bool isCgnat,
        out string provider)
    {
        // NetBird (uses wt0/wt* + WireGuard Tunnel + 100.64.0.0/10)
        if (descLower.Contains("netbird") || nameLower.StartsWith("netbird") ||
            (IsIndexedPrefix(nameLower, "wt") && (descLower.Contains("wireguard") || isCgnat || isVirtualProp || isTunnel)))
        {
            provider = "NetBird / WireGuard";
            return true;
        }

        if (nameLower.Contains("tailscale") || descLower.Contains("tailscale") || nameLower == "ts0")
        {
            provider = "Tailscale";
            return true;
        }

        if (nameLower.StartsWith("zt") || descLower.Contains("zerotier"))
        {
            provider = "ZeroTier";
            return true;
        }

        if (IsIndexedPrefix(nameLower, "wg") || descLower.Contains("wireguard") || descLower.Contains("wintun"))
        {
            provider = isCgnat ? "Mesh / WireGuard" : "WireGuard";
            return true;
        }

        if (descLower.Contains("openvpn") || descLower.Contains("tap-windows") || descLower.Contains("tap-win"))
        {
            provider = "OpenVPN";
            return true;
        }

        if (nameLower.Contains("nebula") || descLower.Contains("nebula"))
        {
            provider = "Nebula Mesh";
            return true;
        }

        if (nameLower.Contains("warp") || descLower.Contains("cloudflare") || descLower.Contains("warp"))
        {
            provider = "Cloudflare WARP";
            return true;
        }

        if (nameLower.Contains("mullvad") || descLower.Contains("mullvad"))
        {
            provider = "Mullvad VPN";
            return true;
        }

        if (nameLower.Contains("nordlynx") || descLower.Contains("nordlynx") || descLower.Contains("nordvpn"))
        {
            provider = "NordVPN";
            return true;
        }

        if (nameLower.Contains("proton") || descLower.Contains("protonvpn"))
        {
            provider = "Proton VPN";
            return true;
        }

        if (descLower.Contains("vpn") || descLower.Contains("anyconnect") || descLower.Contains("globalprotect") ||
            descLower.Contains("fortinet") || descLower.Contains("headscale") ||
            IsIndexedPrefix(nameLower, "tun") || IsIndexedPrefix(nameLower, "tap") || IsIndexedPrefix(nameLower, "utun"))
        {
            provider = isCgnat ? "VPN / Mesh" : "VPN";
            return true;
        }

        // RFC 6598 CGNAT (100.64.0.0/10) on any tunnel or virtual adapter is almost always a mesh VPN
        if (isCgnat && (isTunnel || isVirtualProp))
        {
            provider = "VPN / Mesh";
            return true;
        }

        if (isTunnel)
        {
            provider = "VPN Tunnel";
            return true;
        }

        provider = string.Empty;
        return false;
    }

    private static bool IsIndexedPrefix(string value, string prefix)
    {
        if (!value.StartsWith(prefix, StringComparison.Ordinal))
            return false;
        if (value.Length == prefix.Length)
            return true;
        return char.IsDigit(value[prefix.Length]) || value[prefix.Length] is '-' or '_';
    }

    private static bool IsLocalHypervisorAdapter(string nameLower, string descLower) =>
        descLower.Contains("virtualbox") ||
        descLower.Contains("vmware") ||
        descLower.Contains("hyper-v") ||
        nameLower.Contains("vethernet") ||
        nameLower.Contains("wsl") ||
        nameLower.StartsWith("docker") ||
        nameLower.StartsWith("br-") ||
        nameLower.StartsWith("virbr") ||
        nameLower.StartsWith("veth") ||
        nameLower.StartsWith("cni") ||
        nameLower.StartsWith("podman");

    private static bool IsCarrierGradeNat(IPAddress address)
    {
        var b = address.GetAddressBytes();
        return b.Length == 4 && b[0] == 100 && b[1] >= 64 && b[1] <= 127;
    }

    private static bool IsPrivateLan(IPAddress address)
    {
        var b = address.GetAddressBytes();
        if (b.Length != 4) return false;
        if (b[0] == 10) return true;
        if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return true;
        if (b[0] == 192 && b[1] == 168) return true;
        return false;
    }

    private static bool IsApipaOrUnspecified(IPAddress address)
    {
        var b = address.GetAddressBytes();
        if (b.Length != 4) return true;
        if (b[0] == 0) return true;
        if (b[0] == 169 && b[1] == 254) return true;
        return false;
    }

    private static int GetSortRank(NetworkEndpointKind kind) => kind switch
    {
        NetworkEndpointKind.VpnMesh => 0,
        NetworkEndpointKind.Lan => 1,
        NetworkEndpointKind.Loopback => 2,
        NetworkEndpointKind.Public => 3,
        NetworkEndpointKind.Virtual => 4,
        _ => 5
    };
}
