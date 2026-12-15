using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.ServiceProcess;
using B1ReportSecurity.Core;

namespace B1ReportSecurity.Broker
{
    internal static class Program
    {
        private static int Main(string[] args)
        {
            if (args.Length > 0 && args[0] == "--selftest") return SelfTest();
            if (Environment.UserInteractive)
            {
                var host = new BrokerHost(); host.Start();
                Console.WriteLine("Broker running (phase B3: report-password login, catalog, admin, schema/render, print gate). Enter = stop.");
                Console.ReadLine(); host.Stop(); return 0;
            }
            ServiceBase.Run(new BrokerService()); return 0;
        }

        // No database, no SAP: checks the cryptographic building blocks only.
        private static int SelfTest()
        {
            int bad = 0;
            Action<string, bool> t = (n, ok) => { Console.WriteLine((ok ? "PASS  " : "FAIL  ") + n); if (!ok) bad++; };

            var salt = PasswordHasher.NewSalt(); var h = PasswordHasher.Hash("correct horse battery", salt, 1000);
            t("password hash verifies", PasswordHasher.SlowEquals(h, PasswordHasher.Hash("correct horse battery", salt, 1000)));
            t("wrong password rejected", !PasswordHasher.SlowEquals(h, PasswordHasher.Hash("correct horse batterz", salt, 1000)));
            t("salts differ", !PasswordHasher.SlowEquals(salt, PasswordHasher.NewSalt()));

            var key = new byte[32]; using (var r = RandomNumberGenerator.Create()) r.GetBytes(key);
            var ts = new TokenService(key); string co, us;
            string tok = ts.Issue("CompA", "manager", TimeSpan.FromMinutes(5));
            t("token roundtrip", ts.TryValidate(tok, out co, out us) && co == "CompA" && us == "manager");
            t("tampered token rejected", !ts.TryValidate(tok.Substring(0, tok.Length - 2) + "AA", out co, out us));
            t("payload swap rejected", !ts.TryValidate(Convert.ToBase64String(new byte[] { 1, 2, 3 }) + "." + tok.Split('.')[1], out co, out us));
            t("expired token rejected", !ts.TryValidate(ts.Issue("CompA", "manager", TimeSpan.FromSeconds(-5)), out co, out us));
            var other = new byte[32]; using (var r = RandomNumberGenerator.Create()) r.GetBytes(other);
            t("token from another key rejected", !new TokenService(other).TryValidate(tok, out co, out us));
            t("LIKE pattern escapes wildcards", ReportCatalog.LikePattern("50%_[x]\\") == "%50\\%\\_\\[x]\\\\%");
            t("empty search -> no filter", ReportCatalog.LikePattern("  ") == null);
            var dt = new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase) { "D1" }; var sa = new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase) { "S1" };
            t("mapped doc type -> DocumentLayout", ReportCatalog.Classify("d1", dt, sa) == ReportKind.DocumentLayout);
            t("configured standalone -> Standalone", ReportCatalog.Classify("S1", dt, sa) == ReportKind.Standalone);
            t("unmapped type -> Unknown (never inferred)", ReportCatalog.Classify("X9", dt, sa) == ReportKind.Unknown && ReportCatalog.Classify(null, dt, sa) == ReportKind.Unknown);
            B2Tests.Run(t);

            // Report password policy (user-chosen passwords): no database needed
            t("password: 'pass231' accepted at the default minimum of 6", CredentialService.PolicyError("jesse", "pass231", 6) == null);
            t("password: 'password123' accepted", CredentialService.PolicyError("jomar", "password123", 6) == null);
            t("password: too short refused", CredentialService.PolicyError("jesse", "abc12", 6) != null);
            t("password: empty or spaces refused", CredentialService.PolicyError("jesse", "", 6) != null && CredentialService.PolicyError("jesse", "        ", 6) != null);
            t("password: same as user code refused", CredentialService.PolicyError("jesse", "JESSE ", 4) != null);
            t("password: over 128 characters refused", CredentialService.PolicyError("jesse", new string('x', 129), 6) != null);
            Console.WriteLine(bad == 0 ? "ALL PASSED" : bad + " FAILED"); return bad == 0 ? 0 : 1;
        }
    }

    internal static class B2Tests
    {
        public static void Run(Action<string, bool> t)
        {
            var schema = new List<ParamDef>
            {
                new ParamDef { Name = "FromDate", Label = "From date", Type = PValueType.Date, Mode = PMode.Discrete, Required = true },
                new ParamDef { Name = "Items", Label = "Items", Type = PValueType.Number, Mode = PMode.Discrete, Multi = true },
                new ParamDef { Name = "Amount", Label = "Amount", Type = PValueType.Number, Mode = PMode.Range },
                new ParamDef { Name = "Note", Label = "Note", Type = PValueType.Text, Mode = PMode.Discrete, SubReport = "Sub1" }
            };
            Func<string, object> vals = s => new Dictionary<string, object> { { "values", new object[] { s } } };
            List<NormalizedParam> r; List<string> e;
            t("validator: good input accepted", ParameterValidator.TryValidate(schema, new Dictionary<string, object> { { "FromDate", vals("2026-12-15") } }, out r, out e));
            t("validator: impossible date rejected", !ParameterValidator.TryValidate(schema, new Dictionary<string, object> { { "FromDate", vals("2026-13-45") } }, out r, out e));
            t("validator: required value missing rejected", !ParameterValidator.TryValidate(schema, new Dictionary<string, object>(), out r, out e));
            t("validator: unknown parameter rejected", !ParameterValidator.TryValidate(schema, new Dictionary<string, object> { { "FromDate", vals("2026-12-15") }, { "Evil", vals("x") } }, out r, out e));
            t("validator: exponent number rejected", !ParameterValidator.TryValidate(schema, new Dictionary<string, object> { { "FromDate", vals("2026-12-15") }, { "Items", vals("1e5") } }, out r, out e));
            t("validator: two values for single-value parameter rejected", !ParameterValidator.TryValidate(schema, new Dictionary<string, object> { { "FromDate", new Dictionary<string, object> { { "values", new object[] { "2026-12-15", "2026-12-16" } } } } }, out r, out e));
            t("validator: multi-value parameter accepts several", ParameterValidator.TryValidate(schema, new Dictionary<string, object> { { "FromDate", vals("2026-12-15") }, { "Items", new Dictionary<string, object> { { "values", new object[] { "1", "2.5" } } } } }, out r, out e));
            var rng = new Func<string, string, object>((lo, hi) => new Dictionary<string, object> { { "ranges", new object[] { new Dictionary<string, object> { { "from", lo }, { "to", hi } } } } });
            t("validator: range accepted", ParameterValidator.TryValidate(schema, new Dictionary<string, object> { { "FromDate", vals("2026-12-15") }, { "Amount", rng("1", "9") } }, out r, out e));
            t("validator: reversed range rejected", !ParameterValidator.TryValidate(schema, new Dictionary<string, object> { { "FromDate", vals("2026-12-15") }, { "Amount", rng("9", "1") } }, out r, out e));
            t("validator: subreport parameter keyed Sub|Name", ParameterValidator.TryValidate(schema, new Dictionary<string, object> { { "FromDate", vals("2026-12-15") }, { "Sub1|Note", vals("hi") } }, out r, out e));
            List<NormalizedParam> a1, a2; List<string> ee;
            ParameterValidator.TryValidate(schema, new Dictionary<string, object> { { "FromDate", vals("2026-12-15") }, { "Items", new Dictionary<string, object> { { "values", new object[] { "1", "2" } } } } }, out a1, out ee);
            ParameterValidator.TryValidate(schema, new Dictionary<string, object> { { "Items", new Dictionary<string, object> { { "values", new object[] { "2", "1" } } } }, { "FromDate", vals("2026-12-15") } }, out a2, out ee);
            ParameterValidator.TryValidate(schema, new Dictionary<string, object> { { "FromDate", vals("2026-12-16") } }, out r, out ee);
            t("fingerprint: stable for same values in any order", ParameterValidator.Fingerprint(a1).SequenceEqual(ParameterValidator.Fingerprint(a2)));
            t("fingerprint: changes when a value changes", !ParameterValidator.Fingerprint(a1).SequenceEqual(ParameterValidator.Fingerprint(r)));
            t("template magic check", TemplateStore.LooksLikeRpt(new byte[] { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1, 0 }) && !TemplateStore.LooksLikeRpt(new byte[] { 1, 2, 3 }));

            var q = new ExecutionQueue(8, 5, TimeSpan.FromSeconds(10));      // 8 is clamped to 3
            var gate = new ManualResetEventSlim(false);
            var tasks = Enumerable.Range(0, 4).Select(i => q.RunAsync(() => { gate.Wait(); return i; })).ToArray();
            Thread.Sleep(300);
            t("queue: 3 run at once, 4th waits", q.Running == 3 && q.Waiting == 1);
            gate.Set(); Task.WaitAll(tasks);
            t("queue: all finish, slots free", tasks.All(x => x.IsCompleted) && q.Running == 0 && q.Waiting == 0);
            var q2 = new ExecutionQueue(1, 1, TimeSpan.FromSeconds(10)); var g2 = new ManualResetEventSlim(false);
            var a = q2.RunAsync(() => { g2.Wait(); return 1; }); var b = q2.RunAsync(() => { g2.Wait(); return 2; }); Thread.Sleep(200);
            bool full = false; try { q2.RunAsync(() => 3).GetAwaiter().GetResult(); } catch (QueueFullException) { full = true; }
            g2.Set(); Task.WaitAll(a, b);
            t("queue: full queue rejects", full);
            var q3 = new ExecutionQueue(1, 5, TimeSpan.FromMilliseconds(150)); var g3 = new ManualResetEventSlim(false);
            var c = q3.RunAsync(() => { g3.Wait(); return 1; }); Thread.Sleep(100);
            bool timedOut = false; try { q3.RunAsync(() => 2).GetAwaiter().GetResult(); } catch (QueueTimeoutException) { timedOut = true; }
            g3.Set(); c.Wait();
            t("queue: wait timeout rejects", timedOut);

            // Phase B3: instance key and printer allow-list (no database, no printer needed)
            var fa = new byte[32]; fa[0] = 1; var fb = new byte[32]; fb[0] = 2;
            t("print: same instance gives same key", PrintService.InstanceKey("CoA", "RCR1", fa).SequenceEqual(PrintService.InstanceKey("CoA", "RCR1", fa)));
            t("print: key ignores case of company and report code", PrintService.InstanceKey("CoA", "RCR1", fa).SequenceEqual(PrintService.InstanceKey("COA", "rcr1", fa)));
            t("print: other parameters give another key", !PrintService.InstanceKey("CoA", "RCR1", fa).SequenceEqual(PrintService.InstanceKey("CoA", "RCR1", fb)));
            t("print: other company gives another key", !PrintService.InstanceKey("CoA", "RCR1", fa).SequenceEqual(PrintService.InstanceKey("CoB", "RCR1", fa)));
            t("print: other report gives another key", !PrintService.InstanceKey("CoA", "RCR1", fa).SequenceEqual(PrintService.InstanceKey("CoA", "RCR2", fa)));
            bool noFp = false; try { PrintService.InstanceKey("CoA", "RCR1", null); } catch (ArgumentException) { noFp = true; }
            t("print: key refuses a missing fingerprint", noFp);
            var inst = new[] { "HP LaserJet", "Office PDF" };
            t("printer: allowed and installed is accepted", PrintService.ResolvePrinter("hp laserjet", "HP LaserJet;Other", "", inst) == "HP LaserJet");
            t("printer: not on allow-list is refused", PrintService.ResolvePrinter("Office PDF", "HP LaserJet", "", inst) == null);
            t("printer: on allow-list but not installed is refused", PrintService.ResolvePrinter("Other", "HP LaserJet;Other", "", inst) == null);
            t("printer: empty allow-list turns printing off", PrintService.ResolvePrinter("HP LaserJet", "", "HP LaserJet", inst) == null);
            t("printer: empty request uses the default", PrintService.ResolvePrinter(null, "HP LaserJet", "HP LaserJet", inst) == "HP LaserJet");
            t("printer: default outside the allow-list is refused", PrintService.ResolvePrinter(null, "HP LaserJet", "Office PDF", inst) == null);

        }
    }

    // Composition root
    internal sealed class BrokerHost
    {
        public LoginService Login; public IAuthorizationEngine Auth; public ICredentialService Credentials; public IAuditWriter Audit;
        public IReportCatalog Catalog; public AdminService Admin; public RenderService Render; public PrintService Print; private ApiHost _api;

        public void Start()
        {
            var db = new SqlDb(Settings.RsmConnection);
            Audit = new AuditWriter(db);
            Auth = new AuthorizationEngine(db, Audit);
            Credentials = new CredentialService(db, Auth, Audit);
            var dir = new SapUserDirectory();
            Login = new LoginService(new DiIdentityVerifier(dir), new TokenService(LoadOrCreateKey()), dir, Audit, Credentials);
            Catalog = new ReportCatalog(db, Audit);
            Admin = new AdminService(db, Auth, Audit, dir);
            var raster = new DocnetRasterizer();
            Render = new RenderService(db, Auth, Audit, new TemplateStore(), new CrystalRenderer(), raster,
                new ExecutionQueue(Settings.GetInt("MaxConcurrentCrystal", 3), Settings.GetInt("MaxQueuedReports", 10), TimeSpan.FromSeconds(Settings.GetInt("QueueWaitSeconds", 60))), Credentials);
            // printing has its own small queue: rasterizing at print resolution + the spooler call must not starve previews
            Print = new PrintService(db, Auth, Credentials, Audit, Render, raster, new WindowsSpooler(),
                new ExecutionQueue(Settings.GetInt("MaxConcurrentPrints", 2), Settings.GetInt("MaxQueuedPrints", 10), TimeSpan.FromSeconds(Settings.GetInt("PrintQueueWaitSeconds", 60))));
            _api = new ApiHost(Login, Catalog, Admin, Auth, Render, Print, Credentials); _api.Start();
        }

        public void Stop() { if (_api != null) _api.Stop(); }

        private static byte[] LoadOrCreateKey()
        {
            string path = Settings.Get("TokenKeyFile", @"C:\ProgramData\B1ReportSecurity\token.key");
            if (File.Exists(path)) return File.ReadAllBytes(path);
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            var k = new byte[32]; using (var r = RandomNumberGenerator.Create()) r.GetBytes(k);
            File.WriteAllBytes(path, k);       // restrict NTFS permissions of this file to the service account
            return k;
        }
    }

    internal sealed class BrokerService : ServiceBase
    {
        private BrokerHost _host;
        public BrokerService() { ServiceName = "B1ReportSecurityBroker"; }
        protected override void OnStart(string[] args) { _host = new BrokerHost(); _host.Start(); }
        protected override void OnStop() { if (_host != null) _host.Stop(); }
    }
}
