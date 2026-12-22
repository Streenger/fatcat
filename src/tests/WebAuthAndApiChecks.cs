using System;
using System.IO;
using System.Linq;
using System.Reflection;

class WebAuthAndApiChecks
{
    static int failures;

    static void Check(string name, Func<bool> test)
    {
        try
        {
            if (test()) Console.WriteLine("PASS " + name);
            else { Console.WriteLine("FAIL " + name); failures++; }
        }
        catch (Exception ex)
        {
            Console.WriteLine("FAIL " + name + " (" + ex.Message + ")");
            failures++;
        }
    }

    static int Main(string[] args)
    {
        string guiPath = args[0];
        var asm = Assembly.LoadFrom(guiPath);

        var loader = asm.GetType("TinyOPDS.EmbeddedDllLoader");
        loader.GetMethod("Initialize", BindingFlags.Public | BindingFlags.Static).Invoke(null, null);

        var userRepoType = asm.GetType("TinyOPDS.Data.UserRepository");
        var userSvcType = asm.GetType("TinyOPDS.Server.UserService");
        var rateType = asm.GetType("TinyOPDS.Server.AuthRateLimiter");
        var uploadType = asm.GetType("TinyOPDS.Server.UploadHandler");
        var settingsProp = asm.GetType("TinyOPDS.Properties.Settings").GetProperty("Default");
        var settings = settingsProp.GetValue(null, null);

        string tempDir = Path.Combine(Path.GetTempPath(), "fatcat_checks_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string dbPath = Path.Combine(tempDir, "test_users.sqlite");

        try
        {
            var repo = Activator.CreateInstance(userRepoType, new object[] { dbPath });
            userSvcType.GetMethod("ConfigureRepositoryForTest").Invoke(null, new[] { repo });

            Check("PBKDF2 password hash & verify", () =>
            {
                var hashArgs = new object[] { "StrongPass123!", null };
                string h1 = (string)userSvcType.GetMethod("HashPassword").Invoke(null, hashArgs);
                string s1 = (string)hashArgs[1];
                var ok = (bool)userSvcType.GetMethod("VerifyPassword").Invoke(null, new object[] { "StrongPass123!", h1, s1 });
                var bad = (bool)userSvcType.GetMethod("VerifyPassword").Invoke(null, new object[] { "WrongPass", h1, s1 });
                return ok && !bad && !string.IsNullOrEmpty(h1) && h1 != "StrongPass123!";
            });

            string sessionToken = null;
            long userId = 0;
            Check("Register, login, session lookup, and logout", () =>
            {
                var reg = userSvcType.GetMethod("Register").Invoke(null, new object[] { "reader@example.com", "MySecret99!", "CatLover", "10.0.0.5", "TestUA", "https://example.com" });
                bool regOk = (bool)reg.GetType().GetProperty("Success").GetValue(reg, null);
                var user = reg.GetType().GetProperty("User").GetValue(reg, null);
                userId = (long)user.GetType().GetProperty("Id").GetValue(user, null);

                var login = userSvcType.GetMethod("Login").Invoke(null, new object[] { "reader@example.com", "MySecret99!", "10.0.0.5", "TestUA" });
                bool loginOk = (bool)login.GetType().GetProperty("Success").GetValue(login, null);
                sessionToken = (string)login.GetType().GetProperty("SessionToken").GetValue(login, null);

                var cur = userSvcType.GetMethod("GetCurrentUser").Invoke(null, new object[] { sessionToken });
                userSvcType.GetMethod("Logout").Invoke(null, new object[] { sessionToken });
                var after = userSvcType.GetMethod("GetCurrentUser").Invoke(null, new object[] { sessionToken });
                return regOk && loginOk && cur != null && after == null;
            });

            Check("AuthRateLimiter bans IP after 100 failures in 1 hour", () =>
            {
                rateType.GetMethod("ClearAll").Invoke(null, null);
                bool bannedAt99 = false;
                for (int i = 0; i < 99; i++)
                {
                    var a = new object[] { "203.0.113.42", false };
                    bannedAt99 = (bool)rateType.GetMethod("RecordFailure").Invoke(null, a);
                }
                var a100 = new object[] { "203.0.113.42", false };
                bool bannedAt100 = (bool)rateType.GetMethod("RecordFailure").Invoke(null, a100);
                bool newly = (bool)a100[1];
                var chk = new object[] { "203.0.113.42", TimeSpan.Zero };
                bool isBanned = (bool)rateType.GetMethod("IsBanned").Invoke(null, chk);
                rateType.GetMethod("ClearAll").Invoke(null, null);
                return !bannedAt99 && bannedAt100 && newly && isBanned;
            });

            Check("UserShelf 3 independent tags & filtering", () =>
            {
                userRepoType.GetMethod("SetShelfFlags").Invoke(repo, new object[] { userId, "{BOOK-1}", true, false, true });
                var reading = (System.Collections.ICollection)userRepoType.GetMethod("GetShelf").Invoke(repo, new object[] { userId, "reading" });
                var fav = (System.Collections.ICollection)userRepoType.GetMethod("GetShelf").Invoke(repo, new object[] { userId, "favorite" });
                var dl = (System.Collections.ICollection)userRepoType.GetMethod("GetShelf").Invoke(repo, new object[] { userId, "download" });
                return reading.Count == 1 && fav.Count == 0 && dl.Count == 1;
            });

            Check("UserBookState stores opaque E2EE blob", () =>
            {
                userRepoType.GetMethod("SaveBookState").Invoke(repo, new object[] { userId, "{BOOK-1}", "BASE64_CIPHERTEXT==", "BASE64_IV==" });
                var st = userRepoType.GetMethod("GetBookState").Invoke(repo, new object[] { userId, "{BOOK-1}" });
                string ct = (string)st.GetType().GetProperty("EncryptedPayload").GetValue(st, null);
                string iv = (string)st.GetType().GetProperty("Iv").GetValue(st, null);
                return ct == "BASE64_CIPHERTEXT==" && iv == "BASE64_IV==";
            });

            Check("UploadHandler rejects .exe and queues .pdf as pending", () =>
            {
                settings.GetType().GetProperty("UploadsPath").SetValue(settings, Path.Combine(tempDir, "uploads"), null);
                var user = userRepoType.GetMethod("GetUserById").Invoke(repo, new object[] { userId });

                string badFile = Path.Combine(tempDir, "bad.exe");
                File.WriteAllText(badFile, "MZ");
                var badRes = uploadType.GetMethod("ProcessUploadedFile").Invoke(null, new[] { user, "bad.exe", badFile });
                bool badRejected = !(bool)badRes.GetType().GetProperty("Success").GetValue(badRes, null);

                string pdfFile = Path.Combine(tempDir, "sample.pdf");
                File.WriteAllText(pdfFile, "%PDF-1.4 test");
                var pdfRes = uploadType.GetMethod("ProcessUploadedFile").Invoke(null, new[] { user, "sample.pdf", pdfFile });
                bool pdfOk = (bool)pdfRes.GetType().GetProperty("Success").GetValue(pdfRes, null);
                string pdfStatus = (string)pdfRes.GetType().GetProperty("Status").GetValue(pdfRes, null);
                int pendingCount = (int)userRepoType.GetMethod("CountPendingUploads").Invoke(repo, null);
                return badRejected && pdfOk && pdfStatus == "pending" && pendingCount == 1;
            });

            Check("Embedded FatCatOPDS web assets, logos & reader bookmarks present", () =>
            {
                var names = asm.GetManifestResourceNames();
                bool hasWeb = names.Any(n => n.EndsWith("Resources.web.index.html"))
                    && names.Any(n => n.EndsWith("Resources.web.app.css"))
                    && names.Any(n => n.EndsWith("Resources.web.app.js"))
                    && names.Any(n => n.EndsWith("Resources.fatcat_logo_wide.png"))
                    && names.Any(n => n.EndsWith("Resources.fatcat_logo_square.png"));
                using (var sr = new StreamReader(asm.GetManifestResourceStream(names.First(n => n.EndsWith("reader.html")))))
                {
                    string rHtml = sr.ReadToEnd();
                    return hasWeb && rHtml.Contains("progressTrack") && rHtml.Contains("bookmarkDots");
                }
            });

            ((IDisposable)repo).Dispose();
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }

        Console.WriteLine("Failures: " + failures);
        return failures;
    }
}
