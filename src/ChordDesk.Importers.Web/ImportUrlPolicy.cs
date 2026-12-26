using System.Net;

namespace ChordDesk.Importers.Web;

/// <summary>
/// Destination policy for sheet fetching: public HTTPS only (HTTP may be
/// requested only to follow its redirect to HTTPS), no credentials, no
/// nonstandard ports, and no private/reserved addresses — applied to the URI,
/// to every redirect, and to every resolved connection address.
/// </summary>
public static class ImportUrlPolicy
{
    /// <summary>Validate a request (or redirect) URI; returns false with a user-facing reason.</summary>
    public static bool TryValidateRequestUri(Uri uri, out string? reason)
    {
        if (uri.Scheme is not ("http" or "https"))
        {
            reason = "Only http(s) URLs can be imported.";
            return false;
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            reason = "URLs with embedded credentials are not allowed.";
            return false;
        }

        if (!uri.IsDefaultPort && uri.Port is not (80 or 443))
        {
            reason = $"Nonstandard port {uri.Port} is not allowed.";
            return false;
        }

        // A literal IP host is checked here; DNS names are validated at
        // connect time against the actually resolved addresses.
        if (uri.HostNameType is UriHostNameType.IPv4 or UriHostNameType.IPv6
            && IPAddress.TryParse(uri.Host, out var literal)
            && !IsPublicAddress(literal))
        {
            reason = "Private or reserved addresses are not allowed.";
            return false;
        }

        reason = null;
        return true;
    }

    /// <summary>True only for globally routable unicast addresses.</summary>
    public static bool IsPublicAddress(IPAddress address)
    {
        if (IPAddress.IsLoopback(address))
            return false;

        var bytes = address.GetAddressBytes();
        if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
        {
            var b0 = bytes[0];
            var b1 = bytes[1];
            return b0 switch
            {
                0 => false,                          // "this" network
                10 => false,                         // private
                100 when b1 is >= 64 and <= 127 => false, // CGNAT
                127 => false,                        // loopback
                169 when b1 == 254 => false,         // link-local
                172 when b1 is >= 16 and <= 31 => false, // private
                192 when b1 == 168 => false,         // private
                192 when b1 == 0 => false,           // IETF assignments
                198 when b1 is 51 or 100 => false,   // TEST-NET-2
                203 when b1 == 0 => false,           // TEST-NET-3
                198 when b1 is 18 or 19 => false,    // benchmarking
                >= 224 => false,                     // multicast + reserved
                _ => true,
            };
        }

        if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
        {
            if (address.Equals(IPAddress.IPv6Any) || address.IsIPv6SiteLocal)
                return false;
            var b0 = bytes[0];
            if ((b0 & 0xFE) == 0xFC) return false;   // fc00::/7 unique-local
            if (b0 == 0xFE && (bytes[1] & 0xC0) == 0x80) return false; // fe80::/10 link-local
            if (b0 == 0xFF) return false;            // multicast
            if (address.IsIPv4MappedToIPv6)
                return IsPublicAddress(address.MapToIPv4());
            // IPv4-compatible ::a.b.c.d — 96 leading zero bits (:: and ::1
            // are already excluded above as any/loopback).
            var v4Compatible = true;
            for (var i = 0; i < 12; i++)
                v4Compatible &= bytes[i] == 0;
            if (v4Compatible)
                return IsPublicAddress(new IPAddress(bytes[^4..]));
            return true;
        }

        return false;
    }
}
