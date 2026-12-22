using System;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using TinyOPDS.Properties;

namespace TinyOPDS.Server
{
    /// <summary>
    /// Неблокирующая фоновая проверка репутации новых внешних IP через htmlweb.ru.
    /// Результаты кэшируются на 24 часа, чтобы не превышать лимиты API и не тормозить HTTP-ответы.
    /// </summary>
    public static class IpReputationChecker
    {
        private const int MaxQueueSize = 256;
        private const int MinIntervalMs = 2000;
        private static readonly TimeSpan CacheTtl = TimeSpan.FromHours(24);
        private static readonly TimeSpan ErrorBackoff = TimeSpan.FromMinutes(15);

        private static readonly ConcurrentQueue<string> Queue = new ConcurrentQueue<string>();
        private static readonly ConcurrentDictionary<string, byte> Queued = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        private static readonly ConcurrentDictionary<string, DateTime> CheckedCache = new ConcurrentDictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);

        private static readonly HttpClient Client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        private static readonly object WorkerLock = new object();
        private static bool workerRunning;
        private static DateTime backoffUntilUtc = DateTime.MinValue;
        private static DateTime lastRequestUtc = DateTime.MinValue;

        public static void EnqueueCheck(IPAddress address)
        {
            if (address == null) return;
            if (!Settings.Default.FirewallEnabled || !Settings.Default.FirewallHtmlWebEnabled) return;
            if (IpFirewall.IsPrivateOrLoopback(address) || IpFirewall.IsBlocked(address)) return;
            if (DateTime.UtcNow < backoffUntilUtc) return;

            string apiKey = CertificateStore.UnprotectString(Settings.Default.FirewallHtmlWebApiKey);
            if (string.IsNullOrWhiteSpace(apiKey)) return;

            string ipText = IpFirewall.NormalizeIpString(address);
            if (string.IsNullOrEmpty(ipText)) return;

            if (CheckedCache.TryGetValue(ipText, out DateTime checkedAt) && (DateTime.UtcNow - checkedAt) < CacheTtl)
                return;

            if (Queued.Count >= MaxQueueSize) return;
            if (!Queued.TryAdd(ipText, 0)) return;

            Queue.Enqueue(ipText);
            EnsureWorkerStarted();
        }

        private static void EnsureWorkerStarted()
        {
            lock (WorkerLock)
            {
                if (workerRunning) return;
                workerRunning = true;
            }
            Task.Run(ProcessQueueAsync);
        }

        private static async Task ProcessQueueAsync()
        {
            try
            {
                while (Queue.TryDequeue(out string ipText))
                {
                    try
                    {
                        if (!Settings.Default.FirewallEnabled || !Settings.Default.FirewallHtmlWebEnabled)
                            continue;
                        if (DateTime.UtcNow < backoffUntilUtc)
                            continue;

                        string apiKey = CertificateStore.UnprotectString(Settings.Default.FirewallHtmlWebApiKey);
                        if (string.IsNullOrWhiteSpace(apiKey))
                            continue;

                        if (!IPAddress.TryParse(ipText, out IPAddress ip) || IpFirewall.IsBlocked(ip))
                            continue;

                        int waitMs = MinIntervalMs - (int)(DateTime.UtcNow - lastRequestUtc).TotalMilliseconds;
                        if (waitMs > 0)
                            await Task.Delay(waitMs).ConfigureAwait(false);

                        lastRequestUtc = DateTime.UtcNow;
                        string url = "https://htmlweb.ru/json/mail/ip_spam_check?ip=" +
                                     Uri.EscapeDataString(ipText) +
                                     "&api_key=" + Uri.EscapeDataString(apiKey.Trim());

                        string body = await Client.GetStringAsync(url).ConfigureAwait(false);
                        CheckedCache[ipText] = DateTime.UtcNow;

                        if (IsListedAsMalicious(body, out string detail))
                        {
                            IpFirewall.TryAutoBan(ip, "htmlweb.ru: " + detail);
                        }
                    }
                    catch (Exception ex)
                    {
                        backoffUntilUtc = DateTime.UtcNow.Add(ErrorBackoff);
                        Log.WriteLine(LogLevel.Warning, "IpReputationChecker ({0}): {1} (backoff 15m)", ipText, ex.Message);
                    }
                    finally
                    {
                        Queued.TryRemove(ipText, out _);
                    }
                }
            }
            finally
            {
                lock (WorkerLock)
                {
                    workerRunning = false;
                }
                if (!Queue.IsEmpty)
                    EnsureWorkerStarted();
            }
        }

        internal static bool IsListedAsMalicious(string json, out string detail)
        {
            detail = null;
            if (string.IsNullOrWhiteSpace(json)) return false;

            JObject obj = JObject.Parse(json);
            if (obj["error"] != null && obj["error"].Type != JTokenType.Null)
            {
                int errCode = 0;
                if (int.TryParse(obj["error"].ToString(), out errCode) && errCode != 0)
                    throw new InvalidOperationException("htmlweb.ru API error " + errCode);
            }

            if (IsPositiveCount(obj["count"]) || IsPositiveCount(obj["found"]) || IsPositiveCount(obj["spam"]))
            {
                detail = "spam/dnsbl hit";
                return true;
            }
            if (obj["in_blacklist"] != null && obj["in_blacklist"].Type == JTokenType.Boolean && obj["in_blacklist"].Value<bool>())
            {
                detail = "blacklist";
                return true;
            }
            if (obj["hacker"] != null && obj["hacker"].Type == JTokenType.Boolean && obj["hacker"].Value<bool>())
            {
                detail = "hacker flag";
                return true;
            }
            string status = obj["status"] != null ? obj["status"].ToString() : "";
            if (string.Equals(status, "bad", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(status, "spam", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(status, "blocked", StringComparison.OrdinalIgnoreCase))
            {
                detail = "status=" + status;
                return true;
            }
            return false;
        }

        private static bool IsPositiveCount(JToken token)
        {
            if (token == null || token.Type == JTokenType.Null) return false;
            if (token.Type == JTokenType.Boolean) return token.Value<bool>();
            if (int.TryParse(token.ToString(), out int val)) return val > 0;
            return false;
        }
    }
}
