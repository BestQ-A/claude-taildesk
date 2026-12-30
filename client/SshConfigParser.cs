using System.Globalization;
using System.Text.RegularExpressions;

namespace ClaudeTailDesk;

internal sealed record SshConfigHost(string Alias, string? HostName, string? User, int? Port);

internal static class SshConfigParser
{
    internal static IReadOnlyList<SshConfigHost> Parse(string text)
    {
        Dictionary<string, SshConfigHost> results = new(StringComparer.OrdinalIgnoreCase);
        var active = Array.Empty<string>();
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Split('#', 2)[0].Trim();
            if (line.Length == 0) continue;
            var boundary = line.IndexOfAny([' ', '\t', '=']);
            if (boundary < 0) continue;
            var keyword = line[..boundary].ToLowerInvariant();
            var argument = line[(boundary + 1)..].TrimStart(' ', '\t', '=').Trim();
            if (keyword == "match")
            {
                active = [];
                continue;
            }
            if (keyword == "host")
            {
                var names = Regex.Split(argument, @"\s+").Select(Unquote).ToArray();
                active = names.Any(n => n.IndexOfAny(['*', '?', '!']) >= 0)
                    ? [] : names.Where(HostProfile.IsName).ToArray();
                foreach (var alias in active) results.TryAdd(alias, new(alias, null, null, null));
                continue;
            }
            argument = Unquote(argument);
            foreach (var alias in active)
            {
                var result = results[alias];
                results[alias] = keyword switch
                {
                    "hostname" when result.HostName is null && HostProfile.IsName(argument) => result with { HostName = argument },
                    "user" when result.User is null && HostProfile.IsUser(argument) => result with { User = argument },
                    "port" when result.Port is null &&
                        int.TryParse(argument, NumberStyles.None, CultureInfo.InvariantCulture, out int port) &&
                        port is >= 1 and <= 65535 => result with { Port = port },
                    _ => result
                };
            }
        }
        return results.Values.ToArray();
    }

    static string Unquote(string value) =>
        value.Length >= 2 && value[0] == '"' && value[^1] == '"' ? value[1..^1] : value;

    internal static IReadOnlyList<HostProfile> ToProfiles(IReadOnlyList<SshConfigHost> aliases, TailscaleStatus status)
    {
        List<HostProfile> hosts = [];
        foreach (var alias in aliases)
        {
            var peer = status.Peers.FirstOrDefault(peer => peer.Matches(alias.Alias) || peer.Matches(alias.HostName));
            var display = alias.Alias.Length <= 48 ? alias.Alias : alias.Alias[..48];
            hosts.Add(new(HostProfile.NewId(alias.Alias, hosts.Select(h => h.Id)), display, alias.Alias,
                alias.User, alias.Port, Transport:peer is null ? "ssh" : "tailscale",
                TailscaleDnsName:peer?.DnsName, TailscaleIp:peer?.Ipv4));
        }
        return hosts;
    }
}
