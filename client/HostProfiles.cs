using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace ClaudeTailDesk;

public sealed record HostSourceInfo(bool Exists, int Count);

internal sealed record HostProfile(
    string Id, string DisplayName, string SshTarget, string? User=null, int? Port=null,
    string? ExpectedComputerName=null, string SessionSource="auto", string Transport="ssh",
    string? TailscaleDnsName=null, string? TailscaleIp=null, string[]? AllowedDesktopVersions=null)
{
    static readonly Regex SlugPattern = new(@"\A[a-z0-9][a-z0-9-]{0,63}\z", RegexOptions.CultureInvariant);
    static readonly Regex UserPattern = new(@"\A[A-Za-z0-9_][A-Za-z0-9_.-]{0,63}\z", RegexOptions.CultureInvariant);
    static readonly Regex NamePattern = new(@"\A[A-Za-z0-9_][A-Za-z0-9_.-]{0,252}\z", RegexOptions.CultureInvariant);
    static readonly Regex ComputerPattern = new(@"\A[A-Za-z0-9][A-Za-z0-9-]{0,62}\z", RegexOptions.CultureInvariant);
    static readonly Regex VersionPattern = new(@"\A[0-9]+(\.[0-9]+){1,3}\z", RegexOptions.CultureInvariant);
    internal const string DefaultDesktopVersion = "20.3155.2";

    internal static readonly string[] DefaultDesktopVersions = ["20.3155.2", "20.10192.1"];
    internal static bool IsVersion(string? value) => value is not null && value.Length <= 40 && VersionPattern.IsMatch(value);

    [JsonIgnore] public string[] EffectiveVersions =>
        AllowedDesktopVersions is { Length: > 0 } configured ? (string[])configured.Clone() : (string[])DefaultDesktopVersions.Clone();
    [JsonIgnore] public string Destination => User is null ? SshTarget : User + "@" + SshTarget;
    [JsonIgnore] public string TransportLabel => Transport switch
    {
        "tailscale" => "Tailscale",
        "lan" => "局域网",
        _ => "SSH"
    };
    [JsonIgnore] public string SourceLabel => SourceName(SessionSource);

    public override string ToString() => DisplayName;

    internal static string SourceName(string? source) => source switch
    {
        "claude-3p" => "第三方 Code",
        "claude-official" => "官方 Code",
        _ => "自动检测"
    };

    internal static bool IsTarget(string? value)
    {
        if (value is null || value.Length > 318) return false;
        int at = value.IndexOf('@');
        return at < 0 ? IsName(value) : UserPattern.IsMatch(value[..at]) && IsName(value[(at + 1)..]);
    }

    internal static bool IsName(string? value) => value is not null && NamePattern.IsMatch(value);
    internal static bool IsUser(string? value) => value is not null && UserPattern.IsMatch(value);
    internal static bool IsComputerName(string? value) => value is not null && ComputerPattern.IsMatch(value);

    public void Validate()
    {
        if (Id is null || !SlugPattern.IsMatch(Id))
            throw new ArgumentException("主机 ID 必须由小写字母、数字和连字符组成。");
        if (DisplayName is null || DisplayName.Length is < 1 or > 48 ||
            string.IsNullOrWhiteSpace(DisplayName) || DisplayName.Any(char.IsControl))
            throw new ArgumentException("显示名称须为 1 至 48 个可显示字符。");
        if (!IsTarget(SshTarget))
            throw new ArgumentException("SSH 目标无效。请输入 SSH 别名、IPv4 地址、DNS 名称或 user@host。");
        if (User is not null && (!IsUser(User) || SshTarget.Contains('@')))
            throw new ArgumentException("SSH 用户名无效，或已在 SSH 目标中指定用户名。");
        if (Port is < 1 or > 65535)
            throw new ArgumentException("SSH 端口须为 1 至 65535。");
        if (ExpectedComputerName is not null && ExpectedComputerName != "" && !IsComputerName(ExpectedComputerName))
            throw new ArgumentException("预期计算机名仅允许字母、数字和连字符。");
        if (SessionSource is not ("auto" or "claude-3p" or "claude-official"))
            throw new ArgumentException("会话来源无效。");
        if (Transport is not ("tailscale" or "ssh" or "lan"))
            throw new ArgumentException("传输类型无效。");
        if (TailscaleDnsName is not null && !IsName(TailscaleDnsName))
            throw new ArgumentException("Tailscale DNS 名称无效。");
        if (TailscaleIp is not null && (!IPAddress.TryParse(TailscaleIp, out var address) ||
            address.AddressFamily != AddressFamily.InterNetwork || address.ToString() != TailscaleIp))
            throw new ArgumentException("Tailscale IPv4 地址无效。");
        if (AllowedDesktopVersions is not null && (AllowedDesktopVersions.Length > 64 ||
            AllowedDesktopVersions.Any(v => !IsVersion(v))))
            throw new ArgumentException("允许的桌面版本须为 2 至 4 段数字，每段用点分隔。");
    }

    internal static string NewId(string name, IEnumerable<string> taken)
    {
        var head = Regex.Replace(name.ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        if (head.Length == 0) head = "host";
        if (head.Length > 48) head = head[..48].TrimEnd('-');
        var existing = taken.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var candidate = head;
        for (int i = 2; existing.Contains(candidate); i++) candidate = head + "-" + i;
        return candidate;
    }
}

internal sealed record HostProfiles
{
    static readonly JsonSerializerOptions Format = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    sealed record FileModel(string? DefaultHostId, HostProfile[]? Hosts);

    internal HostProfiles(IEnumerable<HostProfile>? hosts=null, string? defaultHostId=null, string? filePath=null)
    {
        Hosts = Array.AsReadOnly((hosts ?? []).ToArray());
        FilePath = filePath ?? DefaultPath;
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var host in Hosts)
        {
            if (host is null) throw new ArgumentException("主机配置存在空条目。");
            host.Validate();
            if (!ids.Add(host.Id)) throw new ArgumentException("主机 ID 重复。");
        }
        if (defaultHostId is not null && !ids.Contains(defaultHostId))
            throw new ArgumentException("默认主机不在主机列表中。");
        DefaultHostId = defaultHostId is null ? Hosts.FirstOrDefault()?.Id :
            Hosts.First(h => string.Equals(h.Id, defaultHostId, StringComparison.OrdinalIgnoreCase)).Id;
    }

    internal IReadOnlyList<HostProfile> Hosts { get; }
    internal string? DefaultHostId { get; }
    internal string FilePath { get; }
    internal TailscaleStatus? Status { get; init; }
    internal static string DefaultPath => ClientDataPaths.HostsFile;

    internal HostProfile? Resolve(string? selector)
    {
        if (selector is null) return Hosts.FirstOrDefault(h => string.Equals(h.Id, DefaultHostId, StringComparison.OrdinalIgnoreCase));
        var id = Hosts.FirstOrDefault(h => string.Equals(h.Id, selector, StringComparison.OrdinalIgnoreCase));
        if (id is not null) return id;
        var matching = Hosts.Where(h => string.Equals(h.SshTarget, selector, StringComparison.OrdinalIgnoreCase)
            || string.Equals(h.Destination, selector, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (matching.Length > 1) throw new ArgumentException("该 SSH 目标对应多份配置，请改用主机 ID。");
        return matching.FirstOrDefault();
    }

    internal HostProfiles With(IEnumerable<HostProfile> hosts, string? defaultId) =>
        new(hosts, defaultId, FilePath) { Status = Status };

    internal static async Task<HostProfiles> LoadAsync(string? path=null)
    {
        path ??= DefaultPath;
        if (File.Exists(path)) return LoadFile(path);
        var sshConfig = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh", "config");
        string text;
        try { text = File.Exists(sshConfig) ? await File.ReadAllTextAsync(sshConfig).ConfigureAwait(false) : ""; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { text = ""; }
        var aliases = SshConfigParser.Parse(text);
        var status = await TailscaleDiscovery.DiscoverAsync().ConfigureAwait(false);
        var profiles = SshConfigParser.ToProfiles(aliases, status);
        var best = profiles.Select(profile => (Profile:profile, Peer:status.Peers.FirstOrDefault(p =>
                p.Windows && p.Online && (p.Matches(profile.TailscaleDnsName) || p.Matches(profile.TailscaleIp)
                    || p.Matches(profile.SshTarget)))))
            .Where(candidate => candidate.Peer is not null)
            .OrderByDescending(candidate => candidate.Peer!.IsDirect)
            .Select(candidate => candidate.Profile)
            .FirstOrDefault();
        return new(profiles, best?.Id, path) { Status = status };
    }

    internal static HostProfiles LoadFile(string path)
    {
        var content = JsonSerializer.Deserialize<FileModel>(File.ReadAllText(path), Format)
            ?? throw new JsonException("主机配置为空。");
        if (content.Hosts is null) throw new JsonException("主机配置缺少 hosts 列表。");
        return new(content.Hosts, content.DefaultHostId, path);
    }

    internal void Save(string? path=null)
    {
        var destination = Path.GetFullPath(path ?? FilePath);
        var directory = Path.GetDirectoryName(destination)!;
        Directory.CreateDirectory(directory);
        var temp = Path.Combine(directory, "." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(output, new FileModel(DefaultHostId, Hosts.ToArray()), Format);
                output.Flush(flushToDisk:true);
            }
            File.Move(temp, destination, overwrite:true);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    internal static IReadOnlyList<string> BuildSshArguments(HostProfile host, string command)
    {
        host.Validate();
        List<string> args = [
            "-T", "-o", "BatchMode=yes", "-o", "ConnectTimeout=10",
            "-o", "ServerAliveInterval=10", "-o", "ServerAliveCountMax=2",
            "-o", "StrictHostKeyChecking=yes", "-o", "ClearAllForwardings=yes",
            "-o", "ForwardAgent=no", "-o", "ForwardX11=no"
        ];
        if (host.Port is int port)
        {
            args.Add("-p");
            args.Add(port.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        args.AddRange(["--", host.Destination, command]);
        return args;
    }
}
