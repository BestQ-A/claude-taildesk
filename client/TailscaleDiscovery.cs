using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace ClaudeTailDesk;

internal sealed record TailscalePeer(
    string HostName, string? DnsName, string? Ipv4, string Os, bool Online, bool IsDirect,
    string Relay, bool Active, DateTimeOffset? LastSeen)
{
    public bool Windows => string.Equals(Os, "windows", StringComparison.OrdinalIgnoreCase);
    public string ConnectionLabel => !Online ? "离线" : IsDirect ? "直连" :
        Relay.Length > 0 ? "中继 " + Relay : "在线";
    public string Endpoints => string.Join("  ·  ", new[] { Ipv4, DnsName }.Where(s => !string.IsNullOrEmpty(s)));

    public bool Matches(string? value) => !string.IsNullOrWhiteSpace(value) &&
        (string.Equals(HostName, value, StringComparison.OrdinalIgnoreCase)
         || string.Equals(DnsName, value.TrimEnd('.'), StringComparison.OrdinalIgnoreCase)
         || string.Equals(Ipv4, value, StringComparison.Ordinal));

    public override string ToString() => HostName;
}

internal sealed record TailscaleStatus(
    string BackendState, string TailnetName, string MagicDnsSuffix, string SelfHostName,
    IReadOnlyList<TailscalePeer> Peers, string? Error=null)
{
    public string StateLabel => Error switch
    {
        "not_installed" => "未安装 Tailscale",
        "timeout" => "读取 Tailscale 状态超时",
        "service_unavailable" => "无法连接 Tailscale 服务",
        "invalid_json" => "Tailscale 返回了无法识别的状态",
        _ => BackendState switch
        {
            "Running" => "Tailscale 已连接",
            "NeedsLogin" => "请登录 Tailscale",
            "Stopped" => "Tailscale 已停止",
            "NeedsMachineAuth" => "等待 Tailnet 管理员批准",
            "Starting" => "Tailscale 正在启动",
            _ => "Tailscale 状态未知"
        }
    };

    internal static TailscaleStatus Unavailable(string error) => new("", "", "", "", [], error);
}

internal static class TailscaleDiscovery
{
    static int starts;
    internal static int ProcessStarts => Volatile.Read(ref starts);

    internal static async Task<TailscaleStatus> DiscoverAsync()
    {
        var exe = Locate();
        if (exe is null) return TailscaleStatus.Unavailable("not_installed");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var process = new Process
        {
            StartInfo = new(exe)
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            }
        };
        process.StartInfo.ArgumentList.Add("status");
        process.StartInfo.ArgumentList.Add("--json");
        try
        {
            if (!process.Start()) return TailscaleStatus.Unavailable("service_unavailable");
            Interlocked.Increment(ref starts);
            var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
            await Task.WhenAll(stdout, stderr, process.WaitForExitAsync(timeout.Token)).ConfigureAwait(false);
            if (stdout.Result.Length == 0) return TailscaleStatus.Unavailable("service_unavailable");
            var status = ParseStatusJson(stdout.Result);
            return process.ExitCode != 0 && status.Error is not null
                ? TailscaleStatus.Unavailable("service_unavailable") : status;
        }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(); }
            catch (Exception error) when (error is Win32Exception or InvalidOperationException) { }
            return TailscaleStatus.Unavailable("timeout");
        }
        catch (Exception error) when (error is Win32Exception or IOException or InvalidOperationException)
        {
            return TailscaleStatus.Unavailable("service_unavailable");
        }
    }

    static string? Locate()
    {
        var installed = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Tailscale", "tailscale.exe");
        if (File.Exists(installed)) return installed;
        foreach (var entry in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            var directory = entry.Trim(' ', '"');
            if (!Path.IsPathFullyQualified(directory)) continue;
            var candidate = Path.Combine(directory, "tailscale.exe");
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    internal static TailscaleStatus ParseStatusJson(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            var state = String(root, "BackendState");
            if (state.Length == 0) return TailscaleStatus.Unavailable("invalid_json");
            var self = Property(root, "Self");
            var net = Property(root, "CurrentTailnet");
            var suffix = String(root, "MagicDNSSuffix");
            if (suffix.Length == 0) suffix = String(net, "MagicDNSSuffix");
            var name = String(net, "Name");
            if (name.Length == 0) name = String(root, "TailnetName");
            var peers = new List<TailscalePeer>();
            var peerMap = Property(root, "Peer");
            if (state == "Running" && peerMap.ValueKind == JsonValueKind.Object)
            {
                foreach (var item in peerMap.EnumerateObject())
                {
                    var node = item.Value;
                    var host = String(node, "HostName");
                    var os = String(node, "OS");
                    if (string.IsNullOrWhiteSpace(host) || string.IsNullOrWhiteSpace(os) ||
                        host.Equals("funnel-ingress-node", StringComparison.OrdinalIgnoreCase) ||
                        Bool(node, "ShareeNode") || SameNode(self, node, item.Name) ||
                        TextItems(node, "Tags").Contains("tag:ingress", StringComparer.OrdinalIgnoreCase)) continue;
                    var dns = String(node, "DNSName").TrimEnd('.');
                    var ips = TextItems(node, "TailscaleIPs").Where(s =>
                        IPAddress.TryParse(s, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork &&
                        ip.ToString() == s).ToArray();
                    var last = Property(node, "LastSeen");
                    peers.Add(new(host, HostProfile.IsName(dns) ? dns : null,
                        ips.FirstOrDefault(s => s.StartsWith("100.", StringComparison.Ordinal)) ?? ips.FirstOrDefault(),
                        os, Bool(node, "Online"), !string.IsNullOrWhiteSpace(String(node, "CurAddr")),
                        String(node, "Relay"), Bool(node, "Active"),
                        last.ValueKind == JsonValueKind.String && last.TryGetDateTimeOffset(out var when) && when.Year > 1
                            ? when : null));
                }
            }
            var sorted = peers.OrderBy(p => p.Windows ? (p.Online ? 0 : 1) : (p.Online ? 2 : 3))
                .ThenByDescending(p => p.Windows && p.Online && p.IsDirect)
                .ThenBy(p => p.HostName, StringComparer.OrdinalIgnoreCase).ToArray();
            return new(state, name, suffix.TrimEnd('.'), String(self, "HostName"), sorted);
        }
        catch (JsonException) { return TailscaleStatus.Unavailable("invalid_json"); }
    }

    static bool SameNode(JsonElement self, JsonElement node, string key)
    {
        var selfId = String(self, "ID");
        var selfKey = String(self, "PublicKey");
        var selfDns = String(self, "DNSName").TrimEnd('.');
        return (selfId.Length > 0 && selfId == String(node, "ID")) ||
            (selfKey.Length > 0 && (selfKey == key || selfKey == String(node, "PublicKey"))) ||
            (selfDns.Length > 0 && selfDns.Equals(String(node, "DNSName").TrimEnd('.'), StringComparison.OrdinalIgnoreCase)) ||
            TextItems(self, "TailscaleIPs").Intersect(TextItems(node, "TailscaleIPs"), StringComparer.Ordinal).Any();
    }

    static JsonElement Property(JsonElement element, string key) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out var value) ? value : default;

    static string String(JsonElement element, string key)
    {
        var value = Property(element, key);
        return value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
    }

    static bool Bool(JsonElement element, string key) => Property(element, key).ValueKind == JsonValueKind.True;

    static IEnumerable<string> TextItems(JsonElement element, string key)
    {
        var array = Property(element, key);
        if (array.ValueKind != JsonValueKind.Array) yield break;
        foreach (var value in array.EnumerateArray())
            if (value.ValueKind == JsonValueKind.String && value.GetString() is { } item) yield return item;
    }
}
