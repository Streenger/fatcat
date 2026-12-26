/*
 * This file is part of FatCatOPDS server project (based on TinyOPDS)
 * Copyright (c) 2026 Rid Streenger (rid@streenger.net)
 * SPDX-License-Identifier: MIT
 */

using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using TinyOPDS.Data;

namespace TinyOPDS.Server
{
    public sealed class AuthResult
    {
        public bool Success { get; set; }
        public string Error { get; set; }
        public int StatusCode { get; set; } = 200;
        public UserRecord User { get; set; }
        public string SessionToken { get; set; }
        public bool VerificationEmailSent { get; set; }
    }

    public static class UserService
    {
        public const string SessionCookieName = "TinyOPDS_UserSession";
        public const int Pbkdf2Iterations = 100000;
        private static readonly TimeSpan SessionTtl = TimeSpan.FromDays(30);
        private static readonly TimeSpan VerifyTokenTtl = TimeSpan.FromHours(24);
        private static readonly TimeSpan ResetTokenTtl = TimeSpan.FromHours(1);
        private static readonly Regex EmailRegex = new Regex(@"^[^@\s]+@[^@\s]+\.[^@\s]+$", RegexOptions.Compiled);

        private static readonly object RepoLock = new object();
        private static UserRepository repository;

        public static UserRepository Repository
        {
            get
            {
                lock (RepoLock)
                {
                    if (repository == null)
                    {
                        string dbPath = Path.Combine(Utils.ServiceFilesLocation, "users.sqlite");
                        repository = new UserRepository(dbPath);
                        string legacyCatalogDb = Path.Combine(Utils.ServiceFilesLocation, "books.sqlite");
                        repository.MigrateLegacyTablesIfNeeded(legacyCatalogDb);
                    }
                    return repository;
                }
            }
        }

        public static void ConfigureRepositoryForTest(UserRepository repo)
        {
            lock (RepoLock)
            {
                repository = repo;
            }
        }

        public static string HashPassword(string password, out string saltBase64)
        {
            byte[] salt = RandomBytes(16);
            saltBase64 = Convert.ToBase64String(salt);
            return DerivePbkdf2Sha256(password, salt, Pbkdf2Iterations, 32);
        }

        public static bool VerifyPassword(string password, string storedHashBase64, string storedSaltBase64)
        {
            if (string.IsNullOrEmpty(password) || string.IsNullOrEmpty(storedHashBase64) || string.IsNullOrEmpty(storedSaltBase64))
                return false;
            try
            {
                byte[] salt = Convert.FromBase64String(storedSaltBase64);
                byte[] expected = Convert.FromBase64String(storedHashBase64);
                byte[] actual = DerivePbkdf2Sha256Bytes(password, salt, Pbkdf2Iterations, expected.Length);
                return FixedTimeEquals(expected, actual);
            }
            catch
            {
                return false;
            }
        }

        public static string GenerateRandomToken()
        {
            return Convert.ToBase64String(RandomBytes(32))
                .Replace("+", "-").Replace("/", "_").TrimEnd('=');
        }

        public static string Sha256Hex(string input)
        {
            using (var sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(input ?? string.Empty));
                var sb = new StringBuilder(hash.Length * 2);
                for (int i = 0; i < hash.Length; i++) sb.Append(hash[i].ToString("x2"));
                return sb.ToString();
            }
        }

        public static AuthResult Register(string email, string password, string displayName, string ip, string userAgent, string baseUrl)
        {
            email = (email ?? string.Empty).Trim().ToLowerInvariant();
            displayName = (displayName ?? string.Empty).Trim();

            if (!EmailRegex.IsMatch(email))
                return Fail(400, "Invalid email address.");
            if (string.IsNullOrEmpty(password) || password.Length < 8)
                return Fail(400, "Password must be at least 8 characters long.");
            if (string.IsNullOrWhiteSpace(displayName))
                displayName = email.Split('@')[0];
            if (displayName.Length > 64)
                displayName = displayName.Substring(0, 64);

            if (Repository.GetUserByEmail(email) != null)
                return Fail(409, "An account with this email already exists.");

            string salt;
            string hash = HashPassword(password, out salt);
            string kdfSalt = Convert.ToBase64String(RandomBytes(16));

            SmtpSettings smtp = SmtpSettings.FromAppSettings();
            bool smtpReady = smtp.IsConfigured;
            UserRecord user = Repository.CreateUser(email, displayName, hash, salt, kdfSalt, !smtpReady);

            bool emailSent = false;
            if (smtpReady && AuthRateLimiter.TryAllowEmailSend(ip))
            {
                string verifyToken = GenerateRandomToken();
                Repository.CreateToken(Sha256Hex(verifyToken), user.Id, "verify", VerifyTokenTtl);
                string link = string.Format("{0}/api/auth/verify?token={1}", (baseUrl ?? "").TrimEnd('/'), Uri.EscapeDataString(verifyToken));
                string smtpErr;
                emailSent = SmtpMailer.SendEmail(
                    smtp,
                    user.Email,
                    "FatCatOPDS — Confirm your email",
                    string.Format("Hello, {0}!\n\nPlease confirm your email address by opening this link:\n{1}\n\nThe link is valid for 24 hours.", user.DisplayName, link),
                    out smtpErr);
            }

            string sessionToken = GenerateRandomToken();
            Repository.CreateSession(Sha256Hex(sessionToken), user.Id, ip, userAgent, SessionTtl);
            AuthRateLimiter.RecordSuccess(ip);

            return new AuthResult
            {
                Success = true,
                User = user,
                SessionToken = sessionToken,
                VerificationEmailSent = emailSent
            };
        }

        public static AuthResult Login(string email, string password, string ip, string userAgent)
        {
            TimeSpan retryAfter;
            if (AuthRateLimiter.IsBanned(ip, out retryAfter))
                return Fail(429, string.Format("Too many failed attempts. Try again in {0} min.", Math.Max(1, (int)Math.Ceiling(retryAfter.TotalMinutes))));

            email = (email ?? string.Empty).Trim().ToLowerInvariant();
            UserRecord user = Repository.GetUserByEmail(email);

            if (user == null || !VerifyPassword(password, user.PasswordHash, user.PasswordSalt))
            {
                bool newlyBanned;
                AuthRateLimiter.RecordFailure(ip, out newlyBanned);
                HttpServer.ServerStatistics.IncrementWrongLoginAttempts();
                if (newlyBanned)
                    Log.WriteLine(LogLevel.Authentication, "AuthRateLimiter banned IP {0} after {1} failed attempts", ip, AuthRateLimiter.MaxFailuresPerWindow);
                return Fail(401, "Invalid email or password.");
            }

            AuthRateLimiter.RecordSuccess(ip);
            Repository.UpdateLastLogin(user.Id);
            HttpServer.ServerStatistics.IncrementSuccessfulLoginAttempts();

            string sessionToken = GenerateRandomToken();
            Repository.CreateSession(Sha256Hex(sessionToken), user.Id, ip, userAgent, SessionTtl);

            return new AuthResult { Success = true, User = user, SessionToken = sessionToken };
        }

        public static UserRecord GetCurrentUser(string rawSessionToken)
        {
            if (string.IsNullOrWhiteSpace(rawSessionToken)) return null;
            return Repository.GetUserBySessionHash(Sha256Hex(rawSessionToken));
        }

        public static void Logout(string rawSessionToken)
        {
            if (string.IsNullOrWhiteSpace(rawSessionToken)) return;
            Repository.DeleteSession(Sha256Hex(rawSessionToken));
        }

        public static bool VerifyEmailToken(string rawToken)
        {
            long? userId = Repository.ConsumeToken(Sha256Hex(rawToken), "verify");
            if (!userId.HasValue) return false;
            Repository.MarkEmailVerified(userId.Value);
            return true;
        }

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> ResetEmailCooldowns =
            new System.Collections.Concurrent.ConcurrentDictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        private static readonly TimeSpan ResetEmailCooldown = TimeSpan.FromSeconds(60);

        public static bool RequestPasswordReset(string email, string ip, string baseUrl, out string error)
        {
            error = null;
            SmtpSettings smtp = SmtpSettings.FromAppSettings();
            if (!smtp.IsConfigured)
            {
                error = "SMTP is not configured by the server administrator.";
                return false;
            }
            if (!AuthRateLimiter.TryAllowEmailSend(ip))
                return true; // Do not leak rate-limit details

            string normEmail = (email ?? string.Empty).Trim().ToLowerInvariant();
            if (normEmail.Length > 0)
            {
                DateTime now = DateTime.UtcNow;
                if (ResetEmailCooldowns.TryGetValue(normEmail, out DateTime prev) && (now - prev) < ResetEmailCooldown)
                    return true; // Suppress rapid duplicate clicks
                if (ResetEmailCooldowns.Count > 2048)
                    ResetEmailCooldowns.Clear();
                ResetEmailCooldowns[normEmail] = now;
            }

            UserRecord user = Repository.GetUserByEmail(email);
            if (user == null)
                return true; // Do not leak account existence

            string token = GenerateRandomToken();
            Repository.CreateToken(Sha256Hex(token), user.Id, "reset", ResetTokenTtl);
            string link = string.Format("{0}/?reset={1}", (baseUrl ?? "").TrimEnd('/'), Uri.EscapeDataString(token));
            string targetEmail = user.Email;
            string displayName = user.DisplayName;

            // Send asynchronously so slow/failing SMTP never blocks the HTTP response or causes browser timeouts
            System.Threading.Tasks.Task.Run(() =>
            {
                string smtpErr;
                SmtpMailer.SendEmail(
                    smtp,
                    targetEmail,
                    "FatCatOPDS — Password reset",
                    string.Format("Hello, {0}!\n\nTo reset your password open:\n{1}\n\nWarning: resetting your password will clear previously encrypted reading progress and bookmarks.\nThis link expires in 1 hour.", displayName, link),
                    out smtpErr);
            });
            return true;
        }

        public static AuthResult ResetPassword(string rawToken, string newPassword)
        {
            if (string.IsNullOrEmpty(newPassword) || newPassword.Length < 8)
                return Fail(400, "Password must be at least 8 characters long.");

            long? userId = Repository.ConsumeToken(Sha256Hex(rawToken), "reset");
            if (!userId.HasValue)
                return Fail(400, "Reset link is invalid or expired.");

            return AdminSetPassword(userId.Value, newPassword, true);
        }

        public static AuthResult AdminSetPassword(long userId, string newPassword, bool clearEncryptedState)
        {
            if (Repository == null)
                return Fail(503, "User database is not initialized.");
            if (string.IsNullOrEmpty(newPassword) || newPassword.Length < 8)
                return Fail(400, "Пароль должен содержать не менее 8 символов.");

            var user = Repository.GetUserById(userId);
            if (user == null)
                return Fail(404, "Пользователь не найден.");

            string salt;
            string hash = HashPassword(newPassword, out salt);
            string newKdfSalt = Convert.ToBase64String(RandomBytes(16));
            Repository.ResetUserPassword(userId, hash, salt, newKdfSalt, clearEncryptedState);
            user.PasswordHash = hash;
            user.PasswordSalt = salt;
            user.KdfSalt = newKdfSalt;
            return new AuthResult { Success = true, StatusCode = 200, User = user };
        }

        private static AuthResult Fail(int status, string msg)
        {
            return new AuthResult { Success = false, StatusCode = status, Error = msg };
        }

        private static byte[] RandomBytes(int length)
        {
            byte[] buf = new byte[length];
            using (var rng = new RNGCryptoServiceProvider())
                rng.GetBytes(buf);
            return buf;
        }

        private static string DerivePbkdf2Sha256(string password, byte[] salt, int iterations, int length)
        {
            return Convert.ToBase64String(DerivePbkdf2Sha256Bytes(password, salt, iterations, length));
        }

        private static byte[] DerivePbkdf2Sha256Bytes(string password, byte[] salt, int iterations, int length)
        {
            using (var kdf = new Rfc2898DeriveBytes(password, salt, iterations, HashAlgorithmName.SHA256))
                return kdf.GetBytes(length);
        }

        private static bool FixedTimeEquals(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            int diff = 0;
            for (int i = 0; i < a.Length; i++) diff |= a[i] ^ b[i];
            return diff == 0;
        }
    }
}
