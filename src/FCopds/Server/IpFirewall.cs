using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace TinyOPDS.Server
{
    public sealed class FirewallImportResult
    {
        public int Added { get; set; }
        public int Duplicates { get; set; }
        public int Skipped { get; set; }
        public List<string> NormalizedEntries { get; } = new List<string>();
    }

    public static class IpFirewall
    {
        private sealed class FirewallRuleSet
        {
            public static readonly FirewallRuleSet Empty = new FirewallRuleSet();

            public readonly HashSet<uint> ExactV4 = new HashSet<uint>();
            public readonly List<CidrV4> CidrsV4 = new List<CidrV4>();
            public readonly HashSet<IPAddress> ExactV6 = new HashSet<IPAddress>();
            public readonly List<CidrV6> CidrsV6 = new List<CidrV6>();
            public int Count { get; set; }

            public bool Contains(IPAddress address)
            {
                if (address.AddressFamily == AddressFamily.InterNetwork)
                {
                    uint ip = ToUInt32(address);
                    if (ExactV4.Contains(ip))
                        return true;

                    for (int i = 0; i < CidrsV4.Count; i++)
                    {
                        if ((ip & CidrsV4[i].Mask) == CidrsV4[i].Network)
                            return true;
                    }
                    return false;
                }

                if (address.AddressFamily == AddressFamily.InterNetworkV6)
                {
                    if (ExactV6.Contains(address))
                        return true;

                    byte[] bytes = address.GetAddressBytes();
                    for (int i = 0; i < CidrsV6.Count; i++)
                    {
                        if (CidrsV6[i].Matches(bytes))
                            return true;
                    }
                }

                return false;
            }
        }

        private struct CidrV4
        {
            public uint Network;
            public uint Mask;
        }

        private struct CidrV6
        {
            public byte[] NetworkBytes;
            public int PrefixLength;

            public bool Matches(byte[] addressBytes)
            {
                int fullBytes = PrefixLength / 8;
                for (int i = 0; i < fullBytes; i++)
                {
                    if (addressBytes[i] != NetworkBytes[i])
                        return false;
                }

                int remainingBits = PrefixLength % 8;
                if (remainingBits > 0)
                {
                    byte mask = (byte)(0xFF << (8 - remainingBits));
                    if ((addressBytes[fullBytes] & mask) != (NetworkBytes[fullBytes] & mask))
                        return false;
                }

                return true;
            }
        }

        private static readonly object configLock = new object();
        private static readonly object logThrottleLock = new object();
        private static readonly Dictionary<string, DateTime> lastBlockLogUtc =
            new Dictionary<string, DateTime>(StringComparer.Ordinal);
        private static readonly TimeSpan logThrottleInterval = TimeSpan.FromSeconds(5);

        private static volatile FirewallRuleSet currentRules = FirewallRuleSet.Empty;
        private static string configuredBlacklistPath;
        private static FileSystemWatcher watcher;
        private static Timer reloadDebounceTimer;

        public static event EventHandler RulesReloaded;

        public static string BlacklistFilePath
        {
            get
            {
                string path = configuredBlacklistPath;
                if (!string.IsNullOrWhiteSpace(path))
                    return Path.GetFullPath(path.Trim());
                return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "blacklist.txt");
            }
        }

        public static int RulesCount
        {
            get { return currentRules.Count; }
        }

        public static void Configure(string configuredPath = null)
        {
            lock (configLock)
            {
                configuredBlacklistPath = configuredPath;
                SetupWatcher(BlacklistFilePath);
            }
            Reload();
        }

        public static void Reload()
        {
            string path = BlacklistFilePath;
            FirewallRuleSet next = new FirewallRuleSet();

            try
            {
                if (File.Exists(path))
                {
                    string content = ReadAllTextShared(path);
                    int skipped;
                    List<string> entries = ParseEntriesFromText(content, out skipped);
                    foreach (string entry in entries)
                    {
                        AddParsedRule(next, entry);
                    }
                }
            }
            catch (Exception ex)
            {
                Log.WriteLine(LogLevel.Warning, "IpFirewall.Reload() failed for {0}: {1}", path, ex.Message);
            }

            currentRules = next;
            RulesReloaded?.Invoke(null, EventArgs.Empty);
        }

        private static int autoBannedCount;
        private static readonly object autoBanFileLock = new object();

        public static int AutoBannedCount => Volatile.Read(ref autoBannedCount);

        private static readonly string[] ExploitExtensions =
        {
            ".php", ".php3", ".php4", ".php5", ".php7", ".phtml",
            ".asp", ".aspx", ".jsp", ".sql", ".bak", ".old", ".ini", ".env"
        };

        private static readonly string[] ExploitMarkers =
        {
            "/wp-", "/wordpress", "/xmlrpc", "/.env", "/.git", "/.svn", "/.npmrc",
            "/.htaccess", "/.htpasswd", "/phpmyadmin", "/pma/", "/cgi-bin",
            "/vendor/", "/actuator", "/solr/", "/wlwmanifest", "/eval-stdin",
            "/boaform", "/hnap1", "/setup.cgi", "/api/mcp", "etc/passwd", "cmd=",
            "../", "..\\", "%2e%2e", "/tinyfilemanager", "/wp_filemanager",
            "/@vite/", "/@id/__vite", "/.vite/", "/config.json", "/openapi.json",
            "/_ping", "/v1/status/leader", "/enhancecp"
        };

        private static readonly string[] BlockedBotTokens =
        {
            "petalbot", "bytespider", "semrushbot", "ahrefsbot", "mj12bot",
            "dotbot", "blexbot", "dataforseobot", "megaindex", "seznambot",
            "facebookbot",
            "gptbot", "claudebot", "anthropic-ai", "ccbot",
            "scrapy", "nikto", "sqlmap", "nmap", "masscan", "zgrab",
            "nuclei", "wpscan", "gobuster", "dirbuster"
        };

        public static bool IsPrivateOrLoopback(IPAddress address)
        {
            if (address == null) return true;
            if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
            if (IPAddress.IsLoopback(address)) return true;

            byte[] b = address.GetAddressBytes();
            if (b.Length == 4)
            {
                if (b[0] == 10) return true;
                if (b[0] == 127) return true;
                if (b[0] == 169 && b[1] == 254) return true;
                if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return true;
                if (b[0] == 192 && b[1] == 168) return true;
                return false;
            }
            if (b.Length == 16)
            {
                if (address.IsIPv6LinkLocal || address.IsIPv6SiteLocal) return true;
                if ((b[0] & 0xFE) == 0xFC) return true; // fc00::/7 ULA
            }
            return false;
        }

        public static bool IsWhitelistedPath(string rawUrl)
        {
            if (string.IsNullOrEmpty(rawUrl)) return false;
            string path = rawUrl.Split('?')[0].Trim().ToLowerInvariant();
            if (path.StartsWith("/.well-known/acme-challenge/", StringComparison.Ordinal)) return true;
            if (path == "/robots.txt" || path == "/sitemap.xml" || path == "/sitemap-core.xml") return true;
            if (path.StartsWith("/sitemap-books-", StringComparison.Ordinal) && path.EndsWith(".xml", StringComparison.Ordinal)) return true;
            return false;
        }

        public static bool IsExploitRequest(string rawUrl, out string reason)
        {
            reason = null;
            if (string.IsNullOrWhiteSpace(rawUrl)) return false;
            if (IsWhitelistedPath(rawUrl)) return false;

            string decoded;
            try { decoded = Uri.UnescapeDataString(rawUrl); }
            catch { decoded = rawUrl; }
            string lower = decoded.ToLowerInvariant();
            string pathOnly = lower.Split('?')[0];

            for (int i = 0; i < ExploitMarkers.Length; i++)
            {
                if (lower.Contains(ExploitMarkers[i]))
                {
                    reason = "exploit:" + ExploitMarkers[i];
                    return true;
                }
            }
            for (int i = 0; i < ExploitExtensions.Length; i++)
            {
                if (pathOnly.EndsWith(ExploitExtensions[i], StringComparison.Ordinal))
                {
                    reason = "ext:" + ExploitExtensions[i];
                    return true;
                }
            }
            if (pathOnly == "/mcp" || pathOnly.StartsWith("/mcp/", StringComparison.Ordinal) ||
                pathOnly == "/sse" || pathOnly.StartsWith("/sse/", StringComparison.Ordinal) ||
                pathOnly == "/admin" || pathOnly.StartsWith("/admin/", StringComparison.Ordinal) ||
                pathOnly == "/dashboard" || pathOnly.StartsWith("/dashboard/", StringComparison.Ordinal))
            {
                reason = "exploit:" + pathOnly;
                return true;
            }
            return false;
        }

        public static bool IsBlockedBotUserAgent(string userAgent, out string reason)
        {
            reason = null;
            if (string.IsNullOrWhiteSpace(userAgent)) return false;
            string lower = userAgent.ToLowerInvariant();
            for (int i = 0; i < BlockedBotTokens.Length; i++)
            {
                if (lower.Contains(BlockedBotTokens[i]))
                {
                    reason = "bot:" + BlockedBotTokens[i];
                    return true;
                }
            }
            return false;
        }

        public const int AutoBanSubnetThreshold = 3;
        public const int AutoBanSubnet16Threshold = 3;

        public static bool TryAutoBan(IPAddress address, string reason)
        {
            if (address == null || IsPrivateOrLoopback(address)) return false;
            if (IsBlocked(address)) return false;

            string ipText = NormalizeIpString(address);
            if (string.IsNullOrEmpty(ipText)) return false;

            lock (autoBanFileLock)
            {
                if (IsBlocked(address)) return false;
                try
                {
                    string path = EnsureBlacklistFileExists();
                    string line = $"{ipText} # auto-ban ({reason}) {DateTime.UtcNow:yyyy-MM-dd HH:mm}Z" + Environment.NewLine;
                    File.AppendAllText(path, line, Encoding.UTF8);
                    Interlocked.Increment(ref autoBannedCount);
                    Log.WriteLine(LogLevel.Authentication, "Firewall AUTO-BAN {0}: {1}", ipText, reason);

                    IPAddress ipv4 = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
                    if (ipv4.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                    {
                        if (TryEscalateSubnetLocked(path, ipv4))
                            TryEscalateSubnet16Locked(path, ipv4);
                    }

                    Reload();
                    return true;
                }
                catch (Exception ex)
                {
                    Log.WriteLine(LogLevel.Warning, "Firewall auto-ban failed for {0}: {1}", ipText, ex.Message);
                    return false;
                }
            }
        }

        private static bool TryEscalateSubnet16Locked(string path, IPAddress ipv4)
        {
            if (ipv4 == null || IsPrivateOrLoopback(ipv4)) return false;
            byte[] b = ipv4.GetAddressBytes();
            if (b.Length != 4) return false;

            string prefix16 = b[0] + "." + b[1] + ".";
            string cidr16 = prefix16 + "0.0/16";
            IPAddress netAddr;
            if (IPAddress.TryParse(prefix16 + "0.0", out netAddr) && IsPrivateOrLoopback(netAddr))
                return false;

            string[] lines = File.ReadAllLines(path, Encoding.UTF8);
            var matchedIndices = new HashSet<int>();
            var distinct24s = new HashSet<string>(StringComparer.Ordinal);

            for (int i = 0; i < lines.Length; i++)
            {
                string raw = lines[i].Trim();
                if (raw.Length == 0 || raw.StartsWith("#", StringComparison.Ordinal))
                    continue;

                int hashIdx = raw.IndexOf('#');
                string rule = (hashIdx >= 0 ? raw.Substring(0, hashIdx) : raw).Trim();
                if (string.Equals(rule, cidr16, StringComparison.OrdinalIgnoreCase))
                    return false;

                if (rule.EndsWith("/24", StringComparison.Ordinal) && rule.StartsWith(prefix16, StringComparison.Ordinal))
                {
                    matchedIndices.Add(i);
                    distinct24s.Add(rule);
                }
            }

            if (distinct24s.Count < AutoBanSubnet16Threshold)
                return false;

            var newLines = new List<string>(lines.Length - matchedIndices.Count + 1);
            for (int i = 0; i < lines.Length; i++)
            {
                if (!matchedIndices.Contains(i))
                    newLines.Add(lines[i]);
            }
            newLines.Add($"{cidr16} # auto-ban /16 subnet ({distinct24s.Count} /24s) {DateTime.UtcNow:yyyy-MM-dd HH:mm}Z");
            File.WriteAllLines(path, newLines, new UTF8Encoding(false));
            Log.WriteLine(LogLevel.Authentication, "Firewall AUTO-BAN /16 SUBNET {0} (escalated from {1} /24 subnets)", cidr16, distinct24s.Count);
            return true;
        }

        private static bool TryEscalateSubnetLocked(string path, IPAddress ipv4)
        {
            if (ipv4 == null || IsPrivateOrLoopback(ipv4)) return false;
            byte[] b = ipv4.GetAddressBytes();
            if (b.Length != 4) return false;

            string prefix = b[0] + "." + b[1] + "." + b[2] + ".";
            string cidr = prefix + "0/24";
            IPAddress netAddr;
            if (IPAddress.TryParse(prefix + "0", out netAddr) && IsPrivateOrLoopback(netAddr))
                return false;

            string[] lines = File.ReadAllLines(path, Encoding.UTF8);
            var matchedIndices = new HashSet<int>();
            var distinctIps = new HashSet<string>(StringComparer.Ordinal);

            for (int i = 0; i < lines.Length; i++)
            {
                string raw = lines[i].Trim();
                if (raw.Length == 0 || raw.StartsWith("#", StringComparison.Ordinal))
                    continue;

                int hashIdx = raw.IndexOf('#');
                string rule = (hashIdx >= 0 ? raw.Substring(0, hashIdx) : raw).Trim();
                if (string.Equals(rule, cidr, StringComparison.OrdinalIgnoreCase))
                    return false;

                if (rule.IndexOf('/') < 0 && rule.StartsWith(prefix, StringComparison.Ordinal))
                {
                    IPAddress parsed;
                    if (IPAddress.TryParse(rule, out parsed) && parsed.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                    {
                        matchedIndices.Add(i);
                        distinctIps.Add(parsed.ToString());
                    }
                }
            }

            if (distinctIps.Count < AutoBanSubnetThreshold)
                return false;

            var newLines = new List<string>(lines.Length - matchedIndices.Count + 1);
            for (int i = 0; i < lines.Length; i++)
            {
                if (!matchedIndices.Contains(i))
                    newLines.Add(lines[i]);
            }
            newLines.Add($"{cidr} # auto-ban subnet ({distinctIps.Count} hosts) {DateTime.UtcNow:yyyy-MM-dd HH:mm}Z");
            File.WriteAllLines(path, newLines, new UTF8Encoding(false));
            Log.WriteLine(LogLevel.Authentication, "Firewall AUTO-BAN SUBNET {0} (escalated from {1} IPs)", cidr, distinctIps.Count);
            return true;
        }

        public static bool IsBlocked(IPAddress address)
        {
            if (address == null)
                return false;

            if (address.IsIPv4MappedToIPv6)
                address = address.MapToIPv4();

            if (IPAddress.IsLoopback(address))
                return false;

            return currentRules.Contains(address);
        }

        public static string NormalizeIpString(IPAddress address)
        {
            if (address == null)
                return string.Empty;
            if (address.IsIPv4MappedToIPv6)
                address = address.MapToIPv4();
            return address.ToString();
        }

        public static bool ShouldLogBlock(string ipKey)
        {
            if (string.IsNullOrEmpty(ipKey))
                return false;

            DateTime now = DateTime.UtcNow;
            lock (logThrottleLock)
            {
                DateTime prev;
                if (lastBlockLogUtc.TryGetValue(ipKey, out prev) && (now - prev) < logThrottleInterval)
                    return false;

                if (lastBlockLogUtc.Count > 4096)
                    lastBlockLogUtc.Clear();

                lastBlockLogUtc[ipKey] = now;
                return true;
            }
        }

        public static string EnsureBlacklistFileExists(string path = null)
        {
            string target = string.IsNullOrWhiteSpace(path) ? BlacklistFilePath : Path.GetFullPath(path.Trim());
            string dir = Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);

            if (!File.Exists(target))
            {
                string template =
                    "# FatCatOPDS IP Firewall Blacklist" + Environment.NewLine +
                    "# One IPv4, IPv6, or CIDR range per line. Lines starting with # are comments." + Environment.NewLine +
                    "# Localhost (127.0.0.1, ::1) is never blocked." + Environment.NewLine +
                    "# Examples:" + Environment.NewLine +
                    "# 203.0.113.45" + Environment.NewLine +
                    "# 198.51.100.0/24" + Environment.NewLine +
                    "# 2001:db8::/32" + Environment.NewLine;
                File.WriteAllText(target, template, new UTF8Encoding(false));
            }

            return target;
        }

        public static List<string> ParseEntriesFromText(string text, out int skippedTokens)
        {
            skippedTokens = 0;
            List<string> result = new List<string>();
            if (string.IsNullOrWhiteSpace(text))
                return result;

            string[] lines = text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (string rawLine in lines)
            {
                int commentIdx = rawLine.IndexOf('#');
                string line = (commentIdx >= 0 ? rawLine.Substring(0, commentIdx) : rawLine).Trim();
                if (line.Length == 0)
                    continue;

                string singleCanonical;
                if (TryNormalizeRule(line, out singleCanonical))
                {
                    result.Add(singleCanonical);
                    continue;
                }

                if (line.IndexOf(':') >= 0)
                {
                    string[] parts = line.Split(new[] { ' ', '\t', ',', ';', '|', '[', ']' }, StringSplitOptions.RemoveEmptyEntries);
                    foreach (string part in parts)
                    {
                        string token = part.Trim();
                        if (token.Length == 0)
                            continue;

                        string canonical;
                        if (TryNormalizeRule(token, out canonical))
                            result.Add(canonical);
                        else if (token.IndexOf('.') >= 0)
                            ExtractIpv4TokensFromSegment(token, result, ref skippedTokens);
                        else
                            skippedTokens++;
                    }
                }
                else
                {
                    ExtractIpv4TokensFromSegment(line, result, ref skippedTokens);
                }
            }

            return result;
        }

        public static FirewallImportResult AppendEntriesFromText(string text, string targetPath = null)
        {
            FirewallImportResult importResult = new FirewallImportResult();
            string target = EnsureBlacklistFileExists(targetPath);

            int skipped;
            List<string> parsed = ParseEntriesFromText(text, out skipped);
            importResult.Skipped = skipped;

            string existingContent = File.Exists(target) ? ReadAllTextShared(target) : string.Empty;
            int unusedSkipped;
            HashSet<string> existingSet = new HashSet<string>(
                ParseEntriesFromText(existingContent, out unusedSkipped),
                StringComparer.OrdinalIgnoreCase);

            List<string> toAppend = new List<string>();
            foreach (string entry in parsed)
            {
                if (existingSet.Add(entry))
                {
                    toAppend.Add(entry);
                    importResult.NormalizedEntries.Add(entry);
                }
                else
                {
                    importResult.Duplicates++;
                }
            }

            if (toAppend.Count > 0)
            {
                StringBuilder sb = new StringBuilder();
                if (existingContent.Length > 0 && !existingContent.EndsWith("\n") && !existingContent.EndsWith("\r"))
                    sb.Append(Environment.NewLine);

                foreach (string entry in toAppend)
                    sb.Append(entry).Append(Environment.NewLine);

                File.AppendAllText(target, sb.ToString(), new UTF8Encoding(false));
                importResult.Added = toAppend.Count;
            }

            Reload();
            return importResult;
        }

        public static FirewallImportResult ImportFromFile(string sourceFilePath, string targetPath = null)
        {
            if (string.IsNullOrWhiteSpace(sourceFilePath) || !File.Exists(sourceFilePath))
                throw new FileNotFoundException("Blacklist import file not found.", sourceFilePath);

            string content = ReadAllTextShared(sourceFilePath);
            return AppendEntriesFromText(content, targetPath);
        }

        private static void ExtractIpv4TokensFromSegment(string segment, List<string> output, ref int skippedTokens)
        {
            StringBuilder current = new StringBuilder();
            for (int i = 0; i <= segment.Length; i++)
            {
                char ch = i < segment.Length ? segment[i] : '\0';
                bool isAllowed = i < segment.Length && ((ch >= '0' && ch <= '9') || ch == '.' || ch == '/');
                if (isAllowed)
                {
                    current.Append(ch);
                }
                else if (current.Length > 0)
                {
                    string token = current.ToString().Trim('.', '/');
                    current.Clear();
                    if (token.Length == 0)
                        continue;

                    string canonical;
                    if (TryNormalizeIpv4Rule(token, out canonical))
                        output.Add(canonical);
                    else
                        skippedTokens++;
                }
            }
        }

        private static bool TryNormalizeRule(string input, out string canonical)
        {
            canonical = null;
            if (string.IsNullOrWhiteSpace(input))
                return false;

            string trimmed = input.Trim();
            if (TryNormalizeIpv4Rule(trimmed, out canonical))
                return true;

            int slashIdx = trimmed.IndexOf('/');
            string addrPart = slashIdx >= 0 ? trimmed.Substring(0, slashIdx) : trimmed;
            IPAddress ip;
            if (!IPAddress.TryParse(addrPart, out ip) || ip.AddressFamily != AddressFamily.InterNetworkV6)
                return false;

            if (ip.IsIPv4MappedToIPv6)
                ip = ip.MapToIPv4();

            if (slashIdx < 0)
            {
                canonical = ip.ToString();
                return true;
            }

            int maxPrefix = ip.AddressFamily == AddressFamily.InterNetwork ? 32 : 128;
            int prefix;
            if (!int.TryParse(trimmed.Substring(slashIdx + 1), out prefix) || prefix < 0 || prefix > maxPrefix)
                return false;

            canonical = ip.ToString() + "/" + prefix;
            return true;
        }

        private static bool TryNormalizeIpv4Rule(string token, out string canonical)
        {
            canonical = null;
            if (string.IsNullOrEmpty(token))
                return false;

            int slashIdx = token.IndexOf('/');
            if (slashIdx >= 0 && token.IndexOf('/', slashIdx + 1) >= 0)
                return false;

            string ipPart = slashIdx >= 0 ? token.Substring(0, slashIdx) : token;
            string[] octets = ipPart.Split('.');
            if (octets.Length != 4)
                return false;

            byte[] bytes = new byte[4];
            for (int i = 0; i < 4; i++)
            {
                if (octets[i].Length == 0 || octets[i].Length > 3)
                    return false;
                int val;
                if (!int.TryParse(octets[i], out val) || val < 0 || val > 255)
                    return false;
                bytes[i] = (byte)val;
            }

            IPAddress ip = new IPAddress(bytes);
            if (slashIdx < 0)
            {
                canonical = ip.ToString();
                return true;
            }

            string prefixPart = token.Substring(slashIdx + 1);
            int prefix;
            if (prefixPart.Length == 0 || !int.TryParse(prefixPart, out prefix) || prefix < 0 || prefix > 32)
                return false;

            canonical = ip.ToString() + "/" + prefix;
            return true;
        }

        private static void AddParsedRule(FirewallRuleSet target, string rule)
        {
            int slashIdx = rule.IndexOf('/');
            string addrStr = slashIdx >= 0 ? rule.Substring(0, slashIdx) : rule;
            IPAddress ip;
            if (!IPAddress.TryParse(addrStr, out ip))
                return;

            if (ip.IsIPv4MappedToIPv6)
                ip = ip.MapToIPv4();

            if (slashIdx < 0)
            {
                if (ip.AddressFamily == AddressFamily.InterNetwork)
                    target.ExactV4.Add(ToUInt32(ip));
                else if (ip.AddressFamily == AddressFamily.InterNetworkV6)
                    target.ExactV6.Add(ip);
                target.Count++;
                return;
            }

            int prefix = int.Parse(rule.Substring(slashIdx + 1));
            if (ip.AddressFamily == AddressFamily.InterNetwork)
            {
                uint mask = prefix == 0 ? 0u : (0xFFFFFFFFu << (32 - prefix));
                uint network = ToUInt32(ip) & mask;
                target.CidrsV4.Add(new CidrV4 { Network = network, Mask = mask });
                target.Count++;
            }
            else if (ip.AddressFamily == AddressFamily.InterNetworkV6)
            {
                byte[] bytes = ip.GetAddressBytes();
                byte[] netBytes = new byte[16];
                int fullBytes = prefix / 8;
                for (int i = 0; i < fullBytes; i++)
                    netBytes[i] = bytes[i];
                int remBits = prefix % 8;
                if (remBits > 0)
                    netBytes[fullBytes] = (byte)(bytes[fullBytes] & (0xFF << (8 - remBits)));
                target.CidrsV6.Add(new CidrV6 { NetworkBytes = netBytes, PrefixLength = prefix });
                target.Count++;
            }
        }

        private static uint ToUInt32(IPAddress address)
        {
            byte[] b = address.GetAddressBytes();
            return ((uint)b[0] << 24) | ((uint)b[1] << 16) | ((uint)b[2] << 8) | b[3];
        }

        private static string ReadAllTextShared(string path)
        {
            for (int attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    using (StreamReader sr = new StreamReader(fs, Encoding.UTF8, true))
                    {
                        return sr.ReadToEnd();
                    }
                }
                catch (IOException) when (attempt < 2)
                {
                    Thread.Sleep(50);
                }
            }
            return string.Empty;
        }

        private static void SetupWatcher(string filePath)
        {
            try
            {
                if (watcher != null)
                {
                    watcher.EnableRaisingEvents = false;
                    watcher.Dispose();
                    watcher = null;
                }

                string dir = Path.GetDirectoryName(filePath);
                string fileName = Path.GetFileName(filePath);
                if (string.IsNullOrEmpty(dir) || string.IsNullOrEmpty(fileName) || !Directory.Exists(dir))
                    return;

                if (reloadDebounceTimer == null)
                    reloadDebounceTimer = new Timer(_ => Reload(), null, Timeout.Infinite, Timeout.Infinite);

                watcher = new FileSystemWatcher(dir, fileName)
                {
                    NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.CreationTime
                };
                FileSystemEventHandler onChanged = (_, __) => ScheduleReload();
                RenamedEventHandler onRenamed = (_, __) => ScheduleReload();
                watcher.Changed += onChanged;
                watcher.Created += onChanged;
                watcher.Deleted += onChanged;
                watcher.Renamed += onRenamed;
                watcher.EnableRaisingEvents = true;
            }
            catch
            {
                // Ignore watcher setup failures; manual Reload() still works.
            }
        }

        private static void ScheduleReload()
        {
            try
            {
                reloadDebounceTimer?.Change(300, Timeout.Infinite);
            }
            catch
            {
            }
        }
    }
}
