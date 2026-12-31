// Creates AutoCount reports as PDF, using AutoCount's own API and report templates.
//
//   AutoCountReports.exe debtor-aging [--date 2026-12-31] [--customer 300-A001] [--details]
//
// Separate from AutoCountBridge because AutoCount's API needs a fuller login than the
// bridge's read-only one. Needs the AutoCount API Module, and must run on a machine
// where AutoCount is installed: its libraries are loaded from there, not copied.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using AutoCount.ARAP.DebtorAging;
using AutoCount.Authentication;
using AutoCount.Data;
using AutoCount.MainEntry;
using AutoCount.Report;

namespace AutoCountReports
{
    class UsageException : Exception
    {
        public UsageException(string message) : base(message) { }
    }

    class Options
    {
        public DateTime Date = DateTime.Today;
        public string Customer;
        public bool Details;

        public static Options Parse(string[] args)
        {
            if (args.Length == 0 || args[0] != "debtor-aging")
                throw new UsageException("Usage: AutoCountReports.exe debtor-aging [--date 2026-12-31] [--customer 300-A001] [--details]");
            var o = new Options();
            for (int i = 1; i < args.Length; i++)
            {
                if (args[i] == "--details") { o.Details = true; continue; }
                if (args[i] != "--date" && args[i] != "--customer") throw new UsageException("Unknown option: " + args[i]);
                if (i + 1 == args.Length) throw new UsageException(args[i] + " needs a value.");
                if (args[i] == "--customer") { o.Customer = args[++i]; continue; }
                if (!DateTime.TryParseExact(args[++i], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out o.Date))
                    throw new UsageException("--date must look like 2026-12-31.");
            }
            return o;
        }
    }

    static class Program
    {
        static readonly string ExePath = Assembly.GetExecutingAssembly().Location;
        static readonly string Root = Path.GetDirectoryName(ExePath);

        [STAThread] // AutoCount's report components are Windows Forms based.
        static int Main(string[] args)
        {
            try
            {
                Options o = Options.Parse(args);
                Dictionary<string, string> settings = LoadSettings(Path.Combine(Root, "reports.ini"));
                string folder = AutoCountFolder(Path.Combine(Root, "autocount-folder.txt"));
                if (AppDomain.CurrentDomain.IsDefaultAppDomain())
                {
                    // AutoCount looks for its files, such as the built-in report templates, in the
                    // program's base folder. Run again in a domain whose base is AutoCount's folder.
                    var setup = new AppDomainSetup();
                    setup.ApplicationBase = folder;
                    return AppDomain.CreateDomain("AutoCount", null, setup).ExecuteAssembly(ExePath, args);
                }
                UseLibrariesFrom(folder);
                Console.WriteLine("Created " + DebtorAgingPdf(settings, o));
                return 0;
            }
            catch (Exception e)
            {
                Console.Error.WriteLine("FAILED: " + e.Message);
                if (!(e is UsageException))
                {
                    string log = Path.Combine(Root, "reports-error.log");
                    File.AppendAllText(log, DateTime.Now.ToString("s") + " " + e + Environment.NewLine);
                    Console.Error.WriteLine("Details are in " + log);
                }
                return 1;
            }
        }

        static Dictionary<string, string> LoadSettings(string path)
        {
            if (!File.Exists(path)) throw new UsageException("Missing " + path + ". Copy reports.ini.example to reports.ini and fill it in.");
            var v = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string raw in File.ReadAllLines(path))
            {
                string line = raw.Trim();
                int eq = line.IndexOf('=');
                if (line.Length == 0 || line[0] == '#' || eq < 1) continue;
                v[line.Substring(0, eq).Trim()] = line.Substring(eq + 1).Trim();
            }
            foreach (string key in new[] { "SqlServer", "Database", "AutoCountUser", "AutoCountPassword", "DebtorAgingTemplate" })
                if (!v.ContainsKey(key) || v[key].Length == 0 || v[key].StartsWith("CHANGE_ME"))
                    throw new UsageException(key + " is not set in reports.ini.");
            return v;
        }

        // build-reports.cmd records where AutoCount is installed.
        static string AutoCountFolder(string file)
        {
            string folder = File.Exists(file) ? File.ReadAllText(file).Trim() : "";
            if (!File.Exists(Path.Combine(folder, "AutoCount.MainEntry.dll")))
                throw new UsageException("AutoCount was not found. Run build-reports.cmd again.");
            return folder;
        }

        // Accepts the installed version of a library when another one asks for a different version.
        static void UseLibrariesFrom(string folder)
        {
            AppDomain.CurrentDomain.AssemblyResolve += delegate(object sender, ResolveEventArgs e)
            {
                string dll = Path.Combine(folder, new AssemblyName(e.Name).Name + ".dll");
                return File.Exists(dll) ? Assembly.LoadFrom(dll) : null;
            };
        }

        // Not inlined: AutoCount's types must not load until UseLibrariesFrom has run.
        [MethodImpl(MethodImplOptions.NoInlining)]
        static string DebtorAgingPdf(Dictionary<string, string> s, Options o)
        {
            DBSetting db = s.ContainsKey("SqlUser") && s["SqlUser"].Length > 0
                ? new DBSetting(DBServerType.SQL2000, s["SqlServer"], s["SqlUser"], s["SqlPassword"], s["Database"])
                : new DBSetting(DBServerType.SQL2000, s["SqlServer"], s["Database"]);
            Console.WriteLine("Logging in to " + s["Database"] + " as " + s["AutoCountUser"] + "...");
            var session = new UserSession(db);
            if (!session.Login(s["AutoCountUser"], s["AutoCountPassword"]))
                throw new UsageException("AutoCount did not accept AutoCountUser and AutoCountPassword.");
            try
            {
                Console.WriteLine("Starting AutoCount...");
                MainStartup.Default.SubProjectStartup(session, StartupPlugInOption.NoLoad);

                Console.WriteLine("Calculating debtor aging at " + o.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "...");
                var criteria = new DebtorAgingCriteria();
                criteria.ReportDate = o.Date;
                if (o.Customer != null) criteria.DebtorFilter.ByOne(o.Customer);
                DebtorAging aging = DebtorAging.Create(session);
                aging.Inquire(criteria);
                int customers = aging.ResultDataSet.Tables["Master"].Rows.Count;
                if (customers == 0) throw new UsageException("No customer has a balance for this date and filter.");
                aging.LastInquiredCriteria.WithDetails = o.Details;
                aging.LastInquiredCriteria.IsShowCriteria = true;

                Console.WriteLine("Filling the template for " + customers + " customers...");
                string folder = Path.Combine(Root, "reports");
                Directory.CreateDirectory(folder);
                string pdf = Path.Combine(folder, "Debtor Aging " + o.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                    + " created " + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + ".pdf");
                var info = new ReportInfo("Debtor Aging", "AR_REPORT_AGING_PRINT", "AR_REPORT_AGING_EXPORT", "");
                object data = new DebtorAgingReport(aging, session).GetReportDataSource();
                ReportTool.ExportReportByName(s["DebtorAgingTemplate"], data, session, new BasicReportOption(), info, pdf, ExportFormat.Pdf);

                // AutoCount returns without an error when the template name isn't found.
                if (!File.Exists(pdf) || new FileInfo(pdf).Length == 0)
                    throw new UsageException("AutoCount did not create the PDF. Check that DebtorAgingTemplate is exactly a report name in AutoCount: " + s["DebtorAgingTemplate"]);
                return pdf;
            }
            finally { session.Logout(); }
        }
    }
}
