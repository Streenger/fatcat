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
    /// Неблокирующая фоновая проверка репутации новых внешних IP через AbuseIPDB API v2 (/api/v2/check).
    /// Результаты кэшируются на 24 часа, чтобы не превышать лимиты API (1000/день на бесплатном тарифе) и не тормозить HTTP-ответы.
    /// </summary>
    public static class IpReputationChecker
    {
        public const int MaliciousScoreThreshold = 50;
        private const int MaxAgeInDays = 90;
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
                        string url = "https://api.abuseipdb.com/api/v2/check?ipAddress=" +
                                     Uri.EscapeDataString(ipText) +
                                     "&maxAgeInDays=" + MaxAgeInDays;

                        using (var req = new HttpRequestMessage(HttpMethod.Get, url))
                        {
                            req.Headers.TryAddWithoutValidation("Key", apiKey.Trim());
                            req.Headers.TryAddWithoutValidation("Accept", "application/json");

                            using (var resp = await Client.SendAsync(req).ConfigureAwait(false))
                            {
                                string body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                                if (!resp.IsSuccessStatusCode)
                                {
                                    throw new InvalidOperationException("AbuseIPDB HTTP " + (int)resp.StatusCode + ": " + TruncateForLog(body, 180));
                                }

                                CheckedCache[ipText] = DateTime.UtcNow;

                                if (IsListedAsMalicious(body, out string detail))
                                {
                                    IpFirewall.TryAutoBan(ip, "abuseipdb:" + detail);
                                }
                            }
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
            if (obj["errors"] is JArray errs && errs.Count > 0)
            {
                string msg = errs[0]["detail"] != null ? errs[0]["detail"].ToString() : errs[0].ToString();
                throw new InvalidOperationException("AbuseIPDB API error: " + msg);
            }

            JObject data = obj["data"] as JObject;
            if (data == null) return false;

            if (data["isWhitelisted"] != null && data["isWhitelisted"].Type == JTokenType.Boolean && data["isWhitelisted"].Value<bool>())
                return false;

            int score = 0;
            if (data["abuseConfidenceScore"] != null && int.TryParse(data["abuseConfidenceScore"].ToString(), out int s))
                score = s;

            int reports = 0;
            if (data["totalReports"] != null && int.TryParse(data["totalReports"].ToString(), out int r))
                reports = r;

            if (score >= MaliciousScoreThreshold)
            {
                detail = "score=" + score + ",reports=" + reports;
                return true;
            }
            return false;
        }

        private static string TruncateForLog(string s, int maxLen)
        {
            if (string.IsNullOrEmpty(s)) return string.Empty;
            s = s.Replace("\r", " ").Replace("\n", " ").Trim();
            return s.Length <= maxLen ? s : s.Substring(0, maxLen) + "...";
        }
    }
}
