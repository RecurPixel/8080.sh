using System.Net;
using Microsoft.AspNetCore.HttpOverrides;

namespace Eighty80.Web.Security;

public static class ForwardedHeadersConfigurator
{
    public static void Configure(ForwardedHeadersOptions options, string? trustedProxyNetworks)
    {
        options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;

        if (string.IsNullOrWhiteSpace(trustedProxyNetworks))
        {
            return;
        }

        var entries = trustedProxyNetworks.Split(
            [',', ';', ' ', '\t', '\r', '\n'],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        foreach (var entry in entries)
        {
            if (entry.Contains('/'))
            {
                if (!System.Net.IPNetwork.TryParse(entry, out var network))
                {
                    throw new InvalidOperationException(
                        $"Invalid EIGHTY80_TRUSTED_PROXY_NETWORKS entry '{entry}'. Expected IP address or CIDR (e.g. 172.16.0.0/12).");
                }

                options.KnownIPNetworks.Add(network);
            }
            else
            {
                if (!IPAddress.TryParse(entry, out var ip))
                {
                    throw new InvalidOperationException(
                        $"Invalid EIGHTY80_TRUSTED_PROXY_NETWORKS entry '{entry}'. Expected IP address or CIDR (e.g. 172.16.0.0/12).");
                }

                options.KnownProxies.Add(ip);
            }
        }
    }
}
