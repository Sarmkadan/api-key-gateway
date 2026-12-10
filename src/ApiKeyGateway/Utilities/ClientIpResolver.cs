// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Http;

namespace ApiKeyGateway.Utilities;

/// <summary>
/// Resolves the client IP address of a request. The <c>X-Forwarded-For</c> header is honoured only
/// when the direct peer is a configured trusted proxy; otherwise the peer address is used.
/// </summary>
public static class ClientIpResolver
{
    private const string ForwardedForHeaderName = "X-Forwarded-For";

    /// <summary>
    /// Parses trusted proxy entries into networks. Each entry is either a single IP address or a CIDR range.
    /// IPv4-mapped IPv6 addresses are normalised to IPv4. Blank and unparsable entries are skipped.
    /// </summary>
    /// <param name="entries">The configured entries; <c>null</c> yields no trusted proxies.</param>
    /// <returns>The parsed networks in configuration order; empty if nothing parsed.</returns>
    public static IReadOnlyList<IPNetwork> ParseTrustedProxies(IEnumerable<string>? entries)
    {
        var networks = new List<IPNetwork>();
        if (entries is null)
        {
            return networks;
        }

        foreach (var entry in entries)
        {
            if (string.IsNullOrWhiteSpace(entry))
            {
                continue;
            }

            var value = entry.Trim();
            if (value.Contains('/'))
            {
                if (IPNetwork.TryParse(value, out var network))
                {
                    networks.Add(network);
                }

                continue;
            }

            if (TryParseAddress(value, out var address))
            {
                var prefixLength = address.AddressFamily == AddressFamily.InterNetwork ? 32 : 128;
                networks.Add(new IPNetwork(address, prefixLength));
            }
        }

        return networks;
    }

    /// <summary>
    /// Returns the client IP address for a request.
    /// </summary>
    /// <param name="request">The HTTP request.</param>
    /// <param name="trustedProxies">Networks whose <c>X-Forwarded-For</c> header is trusted; empty trusts none.</param>
    /// <returns>
    /// The peer address when the peer is not a trusted proxy, the header is absent, or it holds no parsable entry.
    /// Otherwise the right-most <c>X-Forwarded-For</c> entry that is not a trusted proxy, or the left-most
    /// parsable entry when every hop is trusted. Returns <c>"unknown"</c> when the peer address is missing.
    /// </returns>
    /// <exception cref="ArgumentNullException">Thrown if <paramref name="request"/> or <paramref name="trustedProxies"/> is null.</exception>
    public static string Resolve(HttpRequest request, IReadOnlyList<IPNetwork> trustedProxies)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(trustedProxies);

        var peerAddress = request.HttpContext.Connection.RemoteIpAddress;
        if (peerAddress is null)
        {
            return "unknown";
        }

        var peer = Normalize(peerAddress);
        if (trustedProxies.Count == 0 || !IsTrusted(peer, trustedProxies))
        {
            return peer.ToString();
        }

        if (!request.Headers.TryGetValue(ForwardedForHeaderName, out var headerValues))
        {
            return peer.ToString();
        }

        var hops = string.Join(',', headerValues.ToArray()).Split(',');
        IPAddress? leftmostParsed = null;
        for (var index = hops.Length - 1; index >= 0; index--)
        {
            if (!TryParseAddress(hops[index].Trim(), out var hop))
            {
                continue;
            }

            leftmostParsed = hop;
            if (!IsTrusted(hop, trustedProxies))
            {
                return hop.ToString();
            }
        }

        return (leftmostParsed ?? peer).ToString();
    }

    private static bool IsTrusted(IPAddress address, IReadOnlyList<IPNetwork> trustedProxies)
    {
        foreach (var network in trustedProxies)
        {
            if (network.BaseAddress.AddressFamily == address.AddressFamily && network.Contains(address))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryParseAddress(string value, out IPAddress address)
    {
        if (IPAddress.TryParse(value, out var parsed))
        {
            address = Normalize(parsed);
            return true;
        }

        address = IPAddress.None;
        return false;
    }

    private static IPAddress Normalize(IPAddress address) =>
        address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
}
