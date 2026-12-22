using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Certes;
using Certes.Acme;
using Certes.Acme.Resource;

namespace TinyOPDS.Server
{
    public sealed class Http01ChallengeListener : IDisposable
    {
        private readonly TcpListener listener;
        private readonly string expectedPath;
        private readonly string keyAuthorization;
        private readonly Thread thread;
        private volatile bool running;

        public int Port { get; private set; }

        public Http01ChallengeListener(int port, string token, string keyAuthorization)
        {
            this.expectedPath = "/.well-known/acme-challenge/" + token;
            this.keyAuthorization = keyAuthorization ?? string.Empty;
            this.listener = new TcpListener(IPAddress.Any, port);
            this.listener.Start();
            this.Port = ((IPEndPoint)this.listener.LocalEndpoint).Port;
            this.running = true;
            this.thread = new Thread(ListenLoop) { IsBackground = true, Name = "FatCatOPDS-HTTP01" };
            this.thread.Start();
        }

        private void ListenLoop()
        {
            while (running)
            {
                TcpClient client = null;
                try
                {
                    client = listener.AcceptTcpClient();
                }
                catch (SocketException) when (!running)
                {
                    break;
                }
                catch (ObjectDisposedException) when (!running)
                {
                    break;
                }
                catch
                {
                    if (!running) break;
                    continue;
                }

                ThreadPool.QueueUserWorkItem(_ => HandleClient(client));
            }
        }

        private void HandleClient(TcpClient client)
        {
            try
            {
                client.ReceiveTimeout = 5000;
                client.SendTimeout = 5000;
                using (client)
                using (NetworkStream stream = client.GetStream())
                using (StreamReader reader = new StreamReader(stream, Encoding.ASCII, false, 1024, true))
                {
                    string requestLine = reader.ReadLine();
                    string path = string.Empty;
                    if (!string.IsNullOrEmpty(requestLine))
                    {
                        string[] parts = requestLine.Split(' ');
                        if (parts.Length >= 2)
                            path = parts[1];
                    }

                    // Drain headers
                    string headerLine;
                    while (!string.IsNullOrEmpty(headerLine = reader.ReadLine())) { }

                    byte[] responseBytes;
                    if (string.Equals(path, expectedPath, StringComparison.Ordinal))
                    {
                        byte[] body = Encoding.UTF8.GetBytes(keyAuthorization);
                        string headers =
                            "HTTP/1.1 200 OK\r\n" +
                            "Content-Type: text/plain; charset=utf-8\r\n" +
                            "Content-Length: " + body.Length + "\r\n" +
                            "Connection: close\r\n\r\n";
                        byte[] headerBytes = Encoding.ASCII.GetBytes(headers);
                        responseBytes = new byte[headerBytes.Length + body.Length];
                        Buffer.BlockCopy(headerBytes, 0, responseBytes, 0, headerBytes.Length);
                        Buffer.BlockCopy(body, 0, responseBytes, headerBytes.Length, body.Length);
                    }
                    else
                    {
                        responseBytes = Encoding.ASCII.GetBytes(
                            "HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                    }

                    stream.Write(responseBytes, 0, responseBytes.Length);
                    stream.Flush();
                }
            }
            catch
            {
            }
        }

        public void Dispose()
        {
            running = false;
            try { listener.Stop(); } catch { }
        }
    }

    public static class AcmeCertificateManager
    {
        private static readonly object renewalLock = new object();
        private static Timer renewalTimer;
        private static DateTime nextRetryUtc = DateTime.MinValue;
        private static string activeDomain;
        private static string activeEmail;
        private static int activeAcmeInternalPort;
        private static bool activeStaging;
        private static bool renewalInProgress;

        public static event Action<X509Certificate2> CertificateRenewed;

        public static X509Certificate2 ObtainOrRenewCertificate(
            string domain,
            string email,
            int acmeInternalPort,
            bool staging,
            out string error)
        {
            error = null;
            string normalizedDomain = CaddyManager.NormalizeDomain(domain);
            if (string.IsNullOrEmpty(normalizedDomain) || normalizedDomain.IndexOf('.') <= 0)
            {
                error = "Invalid domain name for SSL certificate.";
                return null;
            }

            if (acmeInternalPort < 1 || acmeInternalPort > 65535)
            {
                error = "HTTP ACME internal port must be in range 1..65535.";
                return null;
            }

            try
            {
                return ObtainOrRenewAsync(normalizedDomain, email, acmeInternalPort, staging)
                    .GetAwaiter()
                    .GetResult();
            }
            catch (Exception ex)
            {
                Exception baseEx = ex.GetBaseException();
                if (baseEx is SocketException sex && (sex.SocketErrorCode == SocketError.AccessDenied || sex.SocketErrorCode == SocketError.AddressAlreadyInUse))
                {
                    error = string.Format("Порт HTTP ACME {0} уже занят другим процессом (например, caddy.exe) или заблокирован правами доступа. Освободите порт {0} или смените его в настройках.", acmeInternalPort);
                }
                else
                {
                    error = baseEx.Message;
                }
                Log.WriteLine(LogLevel.Error, "ACME certificate error for {0}: {1}", normalizedDomain, error);
                return null;
            }
        }

        private static async Task<X509Certificate2> ObtainOrRenewAsync(
            string domain,
            string email,
            int acmeInternalPort,
            bool staging)
        {
            Uri serverUri = staging
                ? WellKnownServers.LetsEncryptStagingV2
                : WellKnownServers.LetsEncryptV2;

            AcmeContext acme;
            string savedPem = CertificateStore.LoadAccountKeyPem(staging);
            if (!string.IsNullOrEmpty(savedPem))
            {
                IKey accountKey = KeyFactory.FromPem(savedPem);
                acme = new AcmeContext(serverUri, accountKey);
                await acme.Account().ConfigureAwait(false);
            }
            else
            {
                acme = new AcmeContext(serverUri);
                string cleanEmail = string.IsNullOrWhiteSpace(email) ? null : email.Trim();
                await acme.NewAccount(cleanEmail, true).ConfigureAwait(false);
                CertificateStore.SaveAccountKeyPem(staging, acme.AccountKey.ToPem());
            }

            IOrderContext order = await acme.NewOrder(new[] { domain }).ConfigureAwait(false);
            var authzs = await order.Authorizations().ConfigureAwait(false);
            foreach (IAuthorizationContext authz in authzs)
            {
                IChallengeContext httpChallenge = await authz.Http().ConfigureAwait(false);
                if (httpChallenge == null)
                    throw new InvalidOperationException("ACME server did not offer an HTTP-01 challenge.");

                using (var challengeServer = new Http01ChallengeListener(
                    acmeInternalPort,
                    httpChallenge.Token,
                    httpChallenge.KeyAuthz))
                {
                    Challenge status = await httpChallenge.Validate().ConfigureAwait(false);
                    int delayMs = 2000;
                    for (int attempt = 0; attempt < 20; attempt++)
                    {
                        if (status.Status == ChallengeStatus.Valid)
                            break;

                        if (status.Status == ChallengeStatus.Invalid)
                        {
                            string detail = status.Error != null ? status.Error.Detail : "unknown validation failure";
                            throw new InvalidOperationException(
                                "Port 80 is unreachable for Let's Encrypt HTTP-01 validation (" + detail + "). " +
                                "Check router NAT TCP 80 -> <internal_IP>:" + acmeInternalPort +
                                " and ISP port 80 access, or use a manual .pfx certificate.");
                        }

                        await Task.Delay(delayMs).ConfigureAwait(false);
                        delayMs = Math.Min(delayMs + 1000, 5000);
                        status = await httpChallenge.Resource().ConfigureAwait(false);
                    }

                    if (status.Status != ChallengeStatus.Valid)
                    {
                        throw new TimeoutException(
                            "Port 80 validation timed out for Let's Encrypt HTTP-01. " +
                            "Check router NAT TCP 80 -> <internal_IP>:" + acmeInternalPort +
                            " or use a manual .pfx certificate.");
                    }
                }
            }

            IKey privateKey = KeyFactory.NewKey(KeyAlgorithm.ES256);
            CertificateChain certChain = await order.Generate(
                new CsrInfo { CommonName = domain },
                privateKey).ConfigureAwait(false);

            string pfxPassword = GenerateRandomPassword();
            var pfxBuilder = certChain.ToPfx(privateKey);
            byte[] pfxBytes = pfxBuilder.Build(domain, pfxPassword);

            CertificateStore.SaveDomainPfx(domain, staging, pfxBytes, pfxPassword);
            Log.WriteLine(LogLevel.Info, "ACME certificate issued for {0} ({1})",
                domain, staging ? "Staging" : "Production");

            return CertificateStore.LoadDomainCertificate(domain, staging);
        }

        private static string GenerateRandomPassword()
        {
            byte[] bytes = new byte[24];
            using (var rng = RandomNumberGenerator.Create())
            {
                rng.GetBytes(bytes);
            }
            return Convert.ToBase64String(bytes);
        }

        public static void StartAutoRenewal(string domain, string email, int acmeInternalPort, bool staging)
        {
            lock (renewalLock)
            {
                activeDomain = domain;
                activeEmail = email;
                activeAcmeInternalPort = acmeInternalPort;
                activeStaging = staging;
                nextRetryUtc = DateTime.MinValue;

                // Randomize initial delay by 1..180 min jitter so multiple instances never hit LE simultaneously
                int jitterMinutes = new Random().Next(1, 181);
                TimeSpan firstDue = TimeSpan.FromMinutes(jitterMinutes);
                TimeSpan period = TimeSpan.FromHours(12);

                if (renewalTimer == null)
                    renewalTimer = new Timer(_ => CheckAndRenew(), null, firstDue, period);
                else
                    renewalTimer.Change(firstDue, period);
            }
        }

        public static void StopAutoRenewal()
        {
            lock (renewalLock)
            {
                if (renewalTimer != null)
                {
                    renewalTimer.Dispose();
                    renewalTimer = null;
                }
                activeDomain = null;
            }
        }

        private static void CheckAndRenew()
        {
            string domain;
            string email;
            int acmePort;
            bool staging;

            lock (renewalLock)
            {
                if (renewalInProgress || string.IsNullOrWhiteSpace(activeDomain))
                    return;
                if (DateTime.UtcNow < nextRetryUtc)
                    return;

                domain = activeDomain;
                email = activeEmail;
                acmePort = activeAcmeInternalPort;
                staging = activeStaging;
                renewalInProgress = true;
            }

            try
            {
                X509Certificate2 existing = CertificateStore.LoadDomainCertificate(domain, staging);
                bool needsRenewal = existing == null || (existing.NotAfter.ToUniversalTime() - DateTime.UtcNow) < TimeSpan.FromDays(30);
                existing?.Dispose();

                if (!needsRenewal)
                    return;

                string err;
                X509Certificate2 renewed = ObtainOrRenewCertificate(domain, email, acmePort, staging, out err);
                if (renewed != null)
                {
                    CertificateRenewed?.Invoke(renewed);
                }
                else
                {
                    lock (renewalLock)
                    {
                        nextRetryUtc = DateTime.UtcNow.AddHours(6);
                    }
                    Log.WriteLine(LogLevel.Warning, "Background ACME renewal failed (next retry in 6h): {0}", err);
                }
            }
            catch (Exception ex)
            {
                lock (renewalLock)
                {
                    nextRetryUtc = DateTime.UtcNow.AddHours(6);
                }
                Log.WriteLine(LogLevel.Warning, "Background ACME renewal exception (next retry in 6h): {0}", ex.Message);
            }
            finally
            {
                lock (renewalLock)
                {
                    renewalInProgress = false;
                }
            }
        }
    }
}
