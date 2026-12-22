using System;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

// Run against built TinyOPDS.exe or TinyOPDSCLI.exe: HttpsNativeChecks.exe <path-to-exe>
internal static class HttpsNativeChecks
{
    private static Assembly app;
    private static int failures;

    private static void Check(string name, Action test)
    {
        try
        {
            test();
            Console.WriteLine("PASS " + name);
        }
        catch (Exception ex)
        {
            failures++;
            Console.WriteLine("FAIL " + name + ": " + ex.GetBaseException().Message);
        }
    }

    private static void AssertTrue(bool cond, string msg)
    {
        if (!cond) throw new Exception(msg);
    }

    private static void AssertEqual(object expected, object actual, string label)
    {
        if (!object.Equals(expected, actual))
            throw new Exception(label + ": expected [" + expected + "], got [" + actual + "]");
    }

    private static byte[] CreateSelfSignedPfx(string dnsName, DateTimeOffset notBefore, DateTimeOffset notAfter, string password)
    {
        using (ECDsa ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256))
        {
            CertificateRequest req = new CertificateRequest(
                "CN=" + dnsName,
                ecdsa,
                HashAlgorithmName.SHA256);

            SubjectAlternativeNameBuilder san = new SubjectAlternativeNameBuilder();
            san.AddDnsName(dnsName);
            req.CertificateExtensions.Add(san.Build());

            using (X509Certificate2 cert = req.CreateSelfSigned(notBefore, notAfter))
            {
                return cert.Export(X509ContentType.Pfx, password);
            }
        }
    }

    public static int Main(string[] args)
    {
        if (args.Length == 0)
        {
            Console.Error.WriteLine("Usage: HttpsNativeChecks.exe <path-to-TinyOPDS-exe>");
            return 2;
        }

        string exePath = Path.GetFullPath(args[0]);
        app = Assembly.LoadFrom(exePath);

        // Initialize EmbeddedDllLoader inside the target assembly
        Type loaderType = app.GetType("TinyOPDS.EmbeddedDllLoader", true);
        loaderType.GetMethod("Initialize", BindingFlags.Static | BindingFlags.Public).Invoke(null, null);

        Check("EmbeddedDllLoader resolves Certes, Newtonsoft.Json, BouncyCastle.Crypto", () =>
        {
            Type acmeType = app.GetType("TinyOPDS.Server.AcmeCertificateManager", true);
            AssertTrue(acmeType != null, "AcmeCertificateManager missing");
            Assembly certesAsm = Assembly.Load("Certes");
            Assembly jsonAsm = Assembly.Load("Newtonsoft.Json");
            Assembly bcAsm = Assembly.Load("BouncyCastle.Crypto");
            AssertTrue(certesAsm != null && jsonAsm != null && bcAsm != null, "Failed to load embedded assemblies");
            AssertTrue(certesAsm.GetType("Certes.AcmeContext") != null, "Certes.AcmeContext missing");
            AssertTrue(jsonAsm.GetType("Newtonsoft.Json.JsonConvert") != null, "JsonConvert missing");
            AssertTrue(bcAsm.GetType("Org.BouncyCastle.Crypto.AsymmetricCipherKeyPair") != null, "BouncyCastle missing");
        });

        Type storeType = app.GetType("TinyOPDS.Server.CertificateStore", true);

        Check("CertificateStore DPAPI ProtectString / UnprotectString round-trip", () =>
        {
            string secret = "P@ssw0rd-TinyOPDS-2026!";
            string enc = (string)storeType.GetMethod("ProtectString").Invoke(null, new object[] { secret });
            AssertTrue(!string.IsNullOrEmpty(enc) && enc != secret, "String was not encrypted");
            string dec = (string)storeType.GetMethod("UnprotectString").Invoke(null, new object[] { enc });
            AssertEqual(secret, dec, "DPAPI round-trip");
        });

        Check("CertificateStore staging vs prod paths are isolated", () =>
        {
            string stagingDir = (string)storeType.GetMethod("GetCertsDir").Invoke(null, new object[] { true });
            string prodDir = (string)storeType.GetMethod("GetCertsDir").Invoke(null, new object[] { false });
            AssertTrue(!string.Equals(stagingDir, prodDir, StringComparison.OrdinalIgnoreCase), "Staging and prod dirs must differ");
            AssertTrue(stagingDir.EndsWith("staging", StringComparison.OrdinalIgnoreCase), "Expected staging dir");
            AssertTrue(prodDir.EndsWith("prod", StringComparison.OrdinalIgnoreCase), "Expected prod dir");
        });

        string tempDir = Path.Combine(Path.GetTempPath(), "tinyopds-https-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string validPfxPath = Path.Combine(tempDir, "valid.pfx");
        string expiredPfxPath = Path.Combine(tempDir, "expired.pfx");

        try
        {
            byte[] validPfx = CreateSelfSignedPfx(
                "books.example.com",
                DateTimeOffset.UtcNow.AddDays(-1),
                DateTimeOffset.UtcNow.AddDays(30),
                "test123");
            File.WriteAllBytes(validPfxPath, validPfx);

            byte[] expiredPfx = CreateSelfSignedPfx(
                "books.example.com",
                DateTimeOffset.UtcNow.AddDays(-10),
                DateTimeOffset.UtcNow.AddDays(-1),
                "test123");
            File.WriteAllBytes(expiredPfxPath, expiredPfx);

            Check("ValidateAndLoadManualPfx accepts valid cert and rejects wrong domain or expired", () =>
            {
                MethodInfo validate = storeType.GetMethod("ValidateAndLoadManualPfx", BindingFlags.Static | BindingFlags.Public);

                object[] okArgs = new object[] { validPfxPath, "test123", "books.example.com", null };
                X509Certificate2 cert = (X509Certificate2)validate.Invoke(null, okArgs);
                AssertTrue(cert != null && cert.HasPrivateKey, "Valid PFX should load: " + okArgs[3]);
                cert.Dispose();

                object[] wrongDomainArgs = new object[] { validPfxPath, "test123", "other.example.com", null };
                AssertTrue(validate.Invoke(null, wrongDomainArgs) == null, "Wrong domain must fail");
                AssertTrue(!string.IsNullOrEmpty((string)wrongDomainArgs[3]), "Expected diagnostic error");

                object[] expiredArgs = new object[] { expiredPfxPath, "test123", "books.example.com", null };
                AssertTrue(validate.Invoke(null, expiredArgs) == null, "Expired cert must fail");
                AssertTrue(((string)expiredArgs[3]).IndexOf("expired", StringComparison.OrdinalIgnoreCase) >= 0, "Expected expired error");
            });

            Check("Http01ChallengeListener serves token and returns 404 for other paths", () =>
            {
                Type listenerType = app.GetType("TinyOPDS.Server.Http01ChallengeListener", true);
                using (IDisposable listener = (IDisposable)Activator.CreateInstance(listenerType, new object[] { 0, "tok123", "tok123.thumb456" }))
                {
                    int port = (int)listenerType.GetProperty("Port").GetValue(listener, null);
                    using (WebClient wc = new WebClient())
                    {
                        string body = wc.DownloadString("http://127.0.0.1:" + port + "/.well-known/acme-challenge/tok123");
                        AssertEqual("tok123.thumb456", body, "HTTP-01 keyAuth");

                        bool got404 = false;
                        try
                        {
                            wc.DownloadString("http://127.0.0.1:" + port + "/other");
                        }
                        catch (WebException wex)
                        {
                            HttpWebResponse resp = wex.Response as HttpWebResponse;
                            got404 = resp != null && resp.StatusCode == HttpStatusCode.NotFound;
                        }
                        AssertTrue(got404, "Expected 404 for non-challenge path");
                    }
                }
            });

            Check("Native SslStream HTTPS server handles TLS request and stops cleanly", () =>
            {
                Type serverType = app.GetType("TinyOPDS.Server.OPDSServer", true);
                object srv = Activator.CreateInstance(serverType, new object[] { IPAddress.Loopback, 0, 5000 });
                X509Certificate2 cert = new X509Certificate2(validPfxPath, "test123", X509KeyStorageFlags.Exportable);
                try
                {
                    serverType.GetMethod("StartHttps").Invoke(srv, new object[] { 0, cert });
                    int port = (int)serverType.GetProperty("HttpsPort").GetValue(srv, null);
                    AssertTrue(port > 0, "Expected bound HTTPS port");

                    using (TcpClient client = new TcpClient("127.0.0.1", port))
                    using (SslStream ssl = new SslStream(client.GetStream(), false, (s, c, ch, err) => true))
                    {
                        ssl.AuthenticateAsClient("books.example.com", null, SslProtocols.Tls12, false);
                        AssertTrue(ssl.IsAuthenticated, "TLS handshake failed");

                        byte[] req = Encoding.ASCII.GetBytes("GET /unknown-test-route HTTP/1.1\r\nHost: books.example.com\r\nConnection: close\r\n\r\n");
                        ssl.Write(req, 0, req.Length);
                        ssl.Flush();

                        using (StreamReader sr = new StreamReader(ssl, Encoding.ASCII))
                        {
                            string statusLine = sr.ReadLine();
                            AssertTrue(!string.IsNullOrEmpty(statusLine) && statusLine.StartsWith("HTTP/1."), "Expected HTTP response over TLS, got: " + statusLine);
                        }
                    }

                    serverType.GetMethod("StopHttps").Invoke(srv, null);
                    bool active = (bool)serverType.GetProperty("IsHttpsActive").GetValue(srv, null);
                    AssertTrue(!active, "HTTPS server should be inactive after StopHttps");
                }
                finally
                {
                    serverType.GetMethod("StopServer").Invoke(srv, null);
                    cert.Dispose();
                }
            });
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }

        Console.WriteLine("Failures: " + failures);
        return failures == 0 ? 0 : 1;
    }
}
