using System;
using System.IO;
using System.Reflection;

// Run against built TinyOPDS.exe or TinyOPDSCLI.exe: CaddyConfigChecks.exe <path-to-exe>
internal static class CaddyConfigChecks
{
    private static Assembly app;
    private static Type managerType;
    private static Type configType;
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

    private static object MakeConfig(
        string domain,
        string extIp = "203.0.113.10",
        string intIp = "192.168.1.50",
        int backendPort = 8080,
        int httpsExt = 443,
        int httpsInt = 60443,
        int acmeExt = 80,
        int acmeInt = 3080)
    {
        object cfg = Activator.CreateInstance(configType);
        configType.GetProperty("Domain").SetValue(cfg, domain, null);
        configType.GetProperty("ExternalIP").SetValue(cfg, extIp, null);
        configType.GetProperty("InternalIP").SetValue(cfg, intIp, null);
        configType.GetProperty("BackendPort").SetValue(cfg, backendPort, null);
        configType.GetProperty("HttpsExternalPort").SetValue(cfg, httpsExt, null);
        configType.GetProperty("HttpsInternalPort").SetValue(cfg, httpsInt, null);
        configType.GetProperty("AcmeExternalPort").SetValue(cfg, acmeExt, null);
        configType.GetProperty("AcmeInternalPort").SetValue(cfg, acmeInt, null);
        return cfg;
    }

    private static bool Validate(object cfg, out string error)
    {
        MethodInfo m = managerType.GetMethod("ValidateConfig", BindingFlags.Static | BindingFlags.Public);
        object[] args = new object[] { cfg, null };
        bool ok = (bool)m.Invoke(null, args);
        error = (string)args[1];
        return ok;
    }

    public static int Main(string[] args)
    {
        if (args.Length == 0)
        {
            Console.Error.WriteLine("Usage: CaddyConfigChecks.exe <path-to-TinyOPDS-exe>");
            return 2;
        }

        app = Assembly.LoadFrom(Path.GetFullPath(args[0]));
        managerType = app.GetType("TinyOPDS.Server.CaddyManager", true);
        configType = app.GetType("TinyOPDS.Server.CaddyConfig", true);

        Check("Valid config passes", () =>
        {
            string err;
            object cfg = MakeConfig("books.example.com");
            AssertTrue(Validate(cfg, out err), "Expected valid config, got: " + err);
        });

        Check("Rejects ports above 65535 and port 0", () =>
        {
            string err;
            AssertTrue(!Validate(MakeConfig("books.example.com", httpsInt: 80443), out err), "80443 must be rejected");
            AssertTrue(!Validate(MakeConfig("books.example.com", acmeInt: 0), out err), "0 must be rejected");
        });

        Check("Rejects colliding internal ports and backend port", () =>
        {
            string err;
            AssertTrue(!Validate(MakeConfig("books.example.com", httpsInt: 3080, acmeInt: 3080), out err), "Same internal ports must fail");
            AssertTrue(!Validate(MakeConfig("books.example.com", backendPort: 8080, acmeInt: 8080), out err), "ACME == Backend must fail");
        });

        Check("Rejects invalid domain and invalid external IP", () =>
        {
            string err;
            AssertTrue(!Validate(MakeConfig("bad domain"), out err), "Spaces in domain must fail");
            AssertTrue(!Validate(MakeConfig("localhost"), out err), "Single label domain must fail");
            AssertTrue(!Validate(MakeConfig("books.example.com", extIp: "999.1.2.3"), out err), "Invalid IP must fail");
        });

        Check("BuildCaddyfile contains ports, domain, backend, proxy headers", () =>
        {
            object cfg = MakeConfig("https://books.example.com/");
            string caddyfile = (string)managerType.GetMethod("BuildCaddyfile", BindingFlags.Static | BindingFlags.Public).Invoke(null, new[] { cfg });
            AssertTrue(caddyfile.Contains("http_port 3080"), "Missing http_port 3080");
            AssertTrue(caddyfile.Contains("https_port 60443"), "Missing https_port 60443");
            AssertTrue(caddyfile.Contains("books.example.com {"), "Missing normalized domain block");
            AssertTrue(caddyfile.Contains("reverse_proxy http://127.0.0.1:8080"), "Missing backend reverse_proxy");
            AssertTrue(caddyfile.Contains("header_up X-Real-IP {remote_host}"), "Missing X-Real-IP");
            AssertTrue(caddyfile.Contains("header_up X-Forwarded-For {remote_host}"), "Missing X-Forwarded-For");
            AssertTrue(caddyfile.Contains("header_up X-Forwarded-Proto {scheme}"), "Missing X-Forwarded-Proto");
        });

        Check("BuildPublicHttpsUrl omits 443 and keeps custom port", () =>
        {
            MethodInfo m = managerType.GetMethod("BuildPublicHttpsUrl", BindingFlags.Static | BindingFlags.Public);
            string url443 = (string)m.Invoke(null, new[] { MakeConfig("books.example.com", httpsExt: 443) });
            string urlCustom = (string)m.Invoke(null, new[] { MakeConfig("books.example.com", httpsExt: 8443) });
            AssertEqual("https://books.example.com", url443, "URL 443");
            AssertEqual("https://books.example.com:8443", urlCustom, "URL 8443");
        });

        Console.WriteLine("Failures: " + failures);
        return failures == 0 ? 0 : 1;
    }
}
