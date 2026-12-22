using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace TinyOPDS.Server
{
    public static class CertificateStore
    {
        public static string ProtectString(string plainText)
        {
            if (string.IsNullOrEmpty(plainText))
                return string.Empty;

            byte[] plainBytes = Encoding.UTF8.GetBytes(plainText);
            byte[] protectedBytes = ProtectBytes(plainBytes);
            return Convert.ToBase64String(protectedBytes);
        }

        public static string UnprotectString(string cipherBase64)
        {
            if (string.IsNullOrWhiteSpace(cipherBase64))
                return string.Empty;

            try
            {
                byte[] cipherBytes = Convert.FromBase64String(cipherBase64.Trim());
                byte[] plainBytes = UnprotectBytes(cipherBytes);
                return Encoding.UTF8.GetString(plainBytes);
            }
            catch
            {
                return string.Empty;
            }
        }

        public static byte[] ProtectBytes(byte[] plainBytes)
        {
            if (plainBytes == null || plainBytes.Length == 0)
                return new byte[0];

            return ProtectedData.Protect(plainBytes, null, DataProtectionScope.CurrentUser);
        }

        public static byte[] UnprotectBytes(byte[] cipherBytes)
        {
            if (cipherBytes == null || cipherBytes.Length == 0)
                return new byte[0];

            return ProtectedData.Unprotect(cipherBytes, null, DataProtectionScope.CurrentUser);
        }

        public static string GetCertsDir(bool staging)
        {
            return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "certs", staging ? "staging" : "prod");
        }

        public static string GetAccountKeyPath(bool staging)
        {
            return Path.Combine(GetCertsDir(staging), "account.key.dpapi");
        }

        public static void SaveAccountKeyPem(bool staging, string pem)
        {
            if (string.IsNullOrWhiteSpace(pem))
                throw new ArgumentException("Account key PEM cannot be empty.", nameof(pem));

            string dir = GetCertsDir(staging);
            Directory.CreateDirectory(dir);
            byte[] encrypted = ProtectBytes(Encoding.UTF8.GetBytes(pem));
            File.WriteAllBytes(GetAccountKeyPath(staging), encrypted);
        }

        public static string LoadAccountKeyPem(bool staging)
        {
            string path = GetAccountKeyPath(staging);
            if (!File.Exists(path))
                return null;

            byte[] encrypted = File.ReadAllBytes(path);
            byte[] plain = UnprotectBytes(encrypted);
            return Encoding.UTF8.GetString(plain);
        }

        private static string SanitizeDomainFileName(string domain)
        {
            string d = CaddyManager.NormalizeDomain(domain).ToLowerInvariant();
            foreach (char c in Path.GetInvalidFileNameChars())
                d = d.Replace(c, '_');
            return d;
        }

        public static string GetDomainPfxPath(string domain, bool staging)
        {
            return Path.Combine(GetCertsDir(staging), SanitizeDomainFileName(domain) + ".pfx");
        }

        public static string GetDomainPasswordPath(string domain, bool staging)
        {
            return Path.Combine(GetCertsDir(staging), SanitizeDomainFileName(domain) + ".pwd.dpapi");
        }

        public static void SaveDomainPfx(string domain, bool staging, byte[] pfxBytes, string password)
        {
            if (pfxBytes == null || pfxBytes.Length == 0)
                throw new ArgumentException("PFX bytes cannot be empty.", nameof(pfxBytes));

            string dir = GetCertsDir(staging);
            Directory.CreateDirectory(dir);
            File.WriteAllBytes(GetDomainPfxPath(domain, staging), pfxBytes);
            File.WriteAllText(GetDomainPasswordPath(domain, staging), ProtectString(password ?? string.Empty), new UTF8Encoding(false));
        }

        public static X509Certificate2 LoadDomainCertificate(string domain, bool staging)
        {
            string pfxPath = GetDomainPfxPath(domain, staging);
            if (!File.Exists(pfxPath))
                return null;

            string pwdPath = GetDomainPasswordPath(domain, staging);
            string password = File.Exists(pwdPath)
                ? UnprotectString(File.ReadAllText(pwdPath, Encoding.UTF8))
                : string.Empty;

            return new X509Certificate2(
                pfxPath,
                password,
                X509KeyStorageFlags.Exportable | X509KeyStorageFlags.PersistKeySet);
        }

        public static X509Certificate2 ValidateAndLoadManualPfx(string pfxPath, string password, string expectedDomain, out string error)
        {
            error = null;
            if (string.IsNullOrWhiteSpace(pfxPath) || !File.Exists(pfxPath))
            {
                error = "PFX certificate file not found.";
                return null;
            }

            X509Certificate2 cert;
            try
            {
                cert = new X509Certificate2(
                    pfxPath.Trim(),
                    password ?? string.Empty,
                    X509KeyStorageFlags.Exportable | X509KeyStorageFlags.PersistKeySet);
            }
            catch (Exception ex)
            {
                error = "Failed to load PFX certificate: " + ex.Message;
                return null;
            }

            if (!cert.HasPrivateKey)
            {
                cert.Dispose();
                error = "PFX certificate does not contain a private key.";
                return null;
            }

            DateTime now = DateTime.UtcNow;
            if (cert.NotAfter.ToUniversalTime() <= now)
            {
                string exp = cert.NotAfter.ToString("yyyy-MM-dd");
                cert.Dispose();
                error = "PFX certificate expired on " + exp + ".";
                return null;
            }

            string normalizedExpected = CaddyManager.NormalizeDomain(expectedDomain);
            if (!string.IsNullOrEmpty(normalizedExpected) && !CertificateMatchesDomain(cert, normalizedExpected))
            {
                cert.Dispose();
                error = "PFX certificate SAN/CN does not match domain '" + normalizedExpected + "'.";
                return null;
            }

            return cert;
        }

        public static bool CertificateMatchesDomain(X509Certificate2 cert, string domain)
        {
            if (cert == null || string.IsNullOrWhiteSpace(domain))
                return false;

            string target = domain.Trim().ToLowerInvariant();
            List<string> dnsNames = ExtractDnsNames(cert);
            if (dnsNames.Count == 0)
            {
                string cn = cert.GetNameInfo(X509NameType.DnsName, false);
                if (!string.IsNullOrWhiteSpace(cn))
                    dnsNames.Add(cn.Trim());
            }

            foreach (string name in dnsNames)
            {
                if (DomainMatchesPattern(target, name.Trim().ToLowerInvariant()))
                    return true;
            }
            return false;
        }

        private static List<string> ExtractDnsNames(X509Certificate2 cert)
        {
            List<string> names = new List<string>();
            foreach (X509Extension ext in cert.Extensions)
            {
                if (ext.Oid != null && ext.Oid.Value == "2.5.29.17")
                {
                    string formatted = ext.Format(true);
                    string[] lines = formatted.Split(new[] { '\r', '\n', ',' }, StringSplitOptions.RemoveEmptyEntries);
                    foreach (string line in lines)
                    {
                        string trimmed = line.Trim();
                        int eq = trimmed.IndexOf('=');
                        if (eq > 0 && trimmed.Substring(0, eq).IndexOf("DNS", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            names.Add(trimmed.Substring(eq + 1).Trim());
                        }
                    }
                }
            }
            return names;
        }

        private static bool DomainMatchesPattern(string domain, string pattern)
        {
            if (string.Equals(domain, pattern, StringComparison.OrdinalIgnoreCase))
                return true;

            if (pattern.StartsWith("*.", StringComparison.Ordinal))
            {
                string suffix = pattern.Substring(1); // ".example.com"
                if (domain.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                {
                    string prefix = domain.Substring(0, domain.Length - suffix.Length);
                    return prefix.Length > 0 && prefix.IndexOf('.') < 0;
                }
            }
            return false;
        }
    }
}
