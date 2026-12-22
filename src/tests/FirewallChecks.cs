using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Reflection;

// Run against built TinyOPDS.exe or TinyOPDSCLI.exe: FirewallChecks.exe <path-to-exe>
internal static class FirewallChecks
{
    private static Assembly app;
    private static Type firewallType;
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

    private static void AssertTrue(bool condition, string message)
    {
        if (!condition)
            throw new Exception(message);
    }

    private static void AssertEqual(object expected, object actual, string label)
    {
        if (!object.Equals(expected, actual))
            throw new Exception(label + ": expected [" + expected + "], got [" + actual + "]");
    }

    private static object Call(string method, params object[] args)
    {
        return firewallType.GetMethod(method, BindingFlags.Static | BindingFlags.Public).Invoke(null, args);
    }

    private static bool IsBlocked(string ipText)
    {
        return (bool)Call("IsBlocked", IPAddress.Parse(ipText));
    }

    public static int Main(string[] args)
    {
        if (args.Length == 0)
        {
            Console.Error.WriteLine("Usage: FirewallChecks.exe <path-to-TinyOPDS-exe>");
            return 2;
        }

        string exePath = Path.GetFullPath(args[0]);
        app = Assembly.LoadFrom(exePath);
        firewallType = app.GetType("TinyOPDS.Server.IpFirewall", true);

        string tempDir = Path.Combine(Path.GetTempPath(), "tinyopds-fw-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string blacklistPath = Path.Combine(tempDir, "blacklist.txt");
        string importPath = Path.Combine(tempDir, "import.txt");

        try
        {
            File.WriteAllText(blacklistPath, string.Join(Environment.NewLine, new[]
            {
                "# Comment line",
                "",
                "203.0.113.10",
                "198.51.100.0/24",
                "10.20.0.0/16 # inline comment",
                "2001:db8:abcd::1",
                "2001:db8:1234::/48",
                "127.0.0.1",
                "::1",
                "not-an-ip",
                "999.1.2.3"
            }));

            Call("Configure", blacklistPath);

            Check("Single IPv4 match", () =>
            {
                AssertTrue(IsBlocked("203.0.113.10"), "203.0.113.10 should be blocked");
                AssertTrue(!IsBlocked("203.0.113.11"), "203.0.113.11 should be allowed");
            });

            Check("IPv4 CIDR /24 and /16", () =>
            {
                AssertTrue(IsBlocked("198.51.100.1"), "198.51.100.1 should be blocked");
                AssertTrue(IsBlocked("198.51.100.254"), "198.51.100.254 should be blocked");
                AssertTrue(!IsBlocked("198.51.101.1"), "198.51.101.1 should be allowed");
                AssertTrue(IsBlocked("10.20.55.99"), "10.20.55.99 should be blocked");
                AssertTrue(!IsBlocked("10.21.0.1"), "10.21.0.1 should be allowed");
            });

            Check("IPv6 exact and CIDR", () =>
            {
                AssertTrue(IsBlocked("2001:db8:abcd::1"), "2001:db8:abcd::1 should be blocked");
                AssertTrue(!IsBlocked("2001:db8:abcd::2"), "2001:db8:abcd::2 should be allowed");
                AssertTrue(IsBlocked("2001:db8:1234:beef::5"), "2001:db8:1234:beef::5 should be blocked");
                AssertTrue(!IsBlocked("2001:db8:1235::1"), "2001:db8:1235::1 should be allowed");
            });

            Check("IPv4-mapped IPv6 normalization", () =>
            {
                AssertTrue(IsBlocked("::ffff:203.0.113.10"), "::ffff:203.0.113.10 should be blocked");
                AssertTrue(IsBlocked("::ffff:198.51.100.42"), "::ffff:198.51.100.42 should be blocked");
            });

            Check("Localhost never blocked", () =>
            {
                AssertTrue(!IsBlocked("127.0.0.1"), "127.0.0.1 must never be blocked");
                AssertTrue(!IsBlocked("::1"), "::1 must never be blocked");
                AssertTrue(!IsBlocked("::ffff:127.0.0.1"), "::ffff:127.0.0.1 must never be blocked");
            });

            Check("ParseEntriesFromText arbitrary IPv4 separators", () =>
            {
                MethodInfo parseMethod = firewallType.GetMethod("ParseEntriesFromText", BindingFlags.Static | BindingFlags.Public);
                object[] callArgs = new object[]
                {
                    "1.2.3.4\n5.6.7.8, [9.10.11.12]; ip=13.14.15.16\t17.18.19.0/24\n# comment\n999.1.1.1\n1.2.3",
                    0
                };
                List<string> parsed = (List<string>)parseMethod.Invoke(null, callArgs);
                int skipped = (int)callArgs[1];

                AssertEqual(5, parsed.Count, "parsed count");
                AssertEqual("1.2.3.4", parsed[0], "entry 0");
                AssertEqual("5.6.7.8", parsed[1], "entry 1");
                AssertEqual("9.10.11.12", parsed[2], "entry 2");
                AssertEqual("13.14.15.16", parsed[3], "entry 3");
                AssertEqual("17.18.19.0/24", parsed[4], "entry 4");
                AssertEqual(2, skipped, "skipped invalid tokens");
            });

            Check("AppendEntriesFromText and ImportFromFile deduplication", () =>
            {
                object res1 = Call("AppendEntriesFromText", "203.0.113.10\n45.33.32.156\n45.33.32.156", blacklistPath);
                Type resType = res1.GetType();
                AssertEqual(1, (int)resType.GetProperty("Added").GetValue(res1), "Added 1");
                AssertEqual(2, (int)resType.GetProperty("Duplicates").GetValue(res1), "Duplicates 1");
                AssertTrue(IsBlocked("45.33.32.156"), "45.33.32.156 should be blocked after append");

                File.WriteAllText(importPath, "45.33.32.156; 91.198.174.192\n");
                object res2 = Call("ImportFromFile", importPath, blacklistPath);
                AssertEqual(1, (int)resType.GetProperty("Added").GetValue(res2), "Added 2");
                AssertEqual(1, (int)resType.GetProperty("Duplicates").GetValue(res2), "Duplicates 2");
                AssertTrue(IsBlocked("91.198.174.192"), "91.198.174.192 should be blocked after import");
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
