// Creates AutoCount reports as PDF, using AutoCount's own API and report templates.
//
//   AutoCountReports.exe list [words]                     templates AutoCount has
//   AutoCountReports.exe make "Template name" [--from 2026-01-01] [--to 2026-01-31] [--number IV-0001]
//                        [--customer C] [--supplier S] [--item I] [--account A] [--option Name=Value]
//   AutoCountReports.exe test-all [--from ...] [--to ...] tries every template, results in test-results.csv
//   AutoCountReports.exe [--service]                      waits for requests from AutoCountGateway
//
// Separate from AutoCountBridge because AutoCount's API needs a fuller login than the
// bridge's read-only one. Needs the AutoCount API Module, and must run on a machine
// where AutoCount is installed: its libraries are loaded from there, not copied.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using AutoCountCommon;

namespace AutoCountReports
{
    static class Program
    {
        [STAThread] // AutoCount's report components are Windows Forms based.
        static int Main(string[] args)
        {
            try
            {
                string command = args.Length == 0 ? "--console" : args[0];
                switch (command)
                {
                    case "worker": return InAutoCountDomain(args);
                    case "list": return List(string.Join(" ", args.Skip(1)));
                    case "make": return Make(args);
                    case "test-all": return new TestAll(Arguments(args, 1)).Run();
                    case "--console": Server.Run(new ReportServer(), "AutoCountReports", false); return 0;
                    case "--service": Server.Run(new ReportServer(), "AutoCountReports", true); return 0;
                    default: throw new UsageException("Unknown command '" + command + "'. Use list, make or test-all. See README.md.");
                }
            }
            catch (UsageException e) { Console.Error.WriteLine("FAILED: " + e.Message); }
            catch (Exception e)
            {
                File.AppendAllText(App.File("reports-error.log"), DateTime.Now.ToString("s") + " " + e + Environment.NewLine);
                Console.Error.WriteLine("FAILED: " + e.Message + Environment.NewLine + "Details are in " + App.File("reports-error.log"));
            }
            return 1;
        }

        static int InAutoCountDomain(string[] args)
        {
            string folder = AutoCountFolder();
            if (AppDomain.CurrentDomain.IsDefaultAppDomain())
            {
                // AutoCount looks for its files, such as the built-in report templates, in the
                // program's base folder. Run again in a domain whose base is AutoCount's folder.
                var setup = new AppDomainSetup();
                setup.ApplicationBase = folder;
                return AppDomain.CreateDomain("AutoCount", null, setup).ExecuteAssembly(App.ExePath, args);
            }
            // Accepts the installed version of a library when another one asks for a different version.
            AppDomain.CurrentDomain.AssemblyResolve += delegate(object sender, ResolveEventArgs e)
            {
                string dll = Path.Combine(folder, new AssemblyName(e.Name).Name + ".dll");
                return File.Exists(dll) ? Assembly.LoadFrom(dll) : null;
            };
            RunWorker(folder);
            return 0;
        }

        // Not inlined: AutoCount's types must not load until AssemblyResolve is set.
        [MethodImpl(MethodImplOptions.NoInlining)]
        static void RunWorker(string folder) { new WorkerLoop(folder).Run(); }

        // build-reports.cmd records where AutoCount is installed.
        static string AutoCountFolder()
        {
            string file = App.File("autocount-folder.txt");
            string folder = File.Exists(file) ? File.ReadAllText(file).Trim() : "";
            if (!File.Exists(Path.Combine(folder, "AutoCount.MainEntry.dll")))
                throw new UsageException("AutoCount was not found. Run build-reports.cmd again.");
            return folder;
        }

        static int List(string words)
        {
            using (var worker = new Worker())
            {
                object[] all = worker.List();
                foreach (Dictionary<string, object> t in Catalog.Search(all, words))
                    Console.WriteLine(Json.Text(t, "template") + "   [" + Json.Text(t, "type") + "]" + (Catalog.CanMake(t) ? "" : "  only in AutoCount"));
            }
            return 0;
        }

        static int Make(string[] args)
        {
            if (args.Length < 2 || args[1].StartsWith("--")) throw new UsageException("Give the template name in quotes.");
            Dictionary<string, object> request = Arguments(args, 2);
            request["template"] = args[1];
            using (var worker = new Worker())
            {
                Console.WriteLine("Starting AutoCount...");
                Reply r = worker.Make(request);
                if (r.Error != null) throw new UsageException(r.Error);
                foreach (string note in r.Notes) Console.WriteLine("  " + note);
                Console.WriteLine("Created " + r.Pdf);
            }
            return 0;
        }

        public static Dictionary<string, object> Arguments(string[] args, int start)
        {
            var o = new Dictionary<string, object>();
            var options = new Dictionary<string, object>();
            string[] known = { "--from", "--to", "--number", "--customer", "--supplier", "--item", "--account" };
            for (int i = start; i < args.Length; i += 2)
            {
                if (args[i] != "--option" && !known.Contains(args[i])) throw new UsageException("Unknown option: " + args[i]);
                if (i + 1 == args.Length) throw new UsageException(args[i] + " needs a value.");
                if (args[i] != "--option") { o[args[i].Substring(2)] = args[i + 1]; continue; }
                string[] pair = args[i + 1].Split(new[] { '=' }, 2);
                if (pair.Length != 2) throw new UsageException("Write options like --option GroupBy=SalesAgent");
                options[pair[0].Trim()] = pair[1].Trim();
            }
            o["options"] = options;
            return o;
        }
    }

    class Request
    {
        static readonly string[] Known = { "template", "from", "to", "number", "customer", "supplier", "item", "account", "options", "latest" };
        public string Template, Number, Customer, Supplier, Item, Account;
        public DateTime From, To;
        public bool Latest; // for testing: use the newest document when no number is given
        public Dictionary<string, object> Options;

        public static Request Read(Dictionary<string, object> o)
        {
            foreach (string key in o.Keys)
                if (!Known.Contains(key)) throw new UsageException("Unknown setting '" + key + "'.");
            var r = new Request();
            r.Template = Json.Text(o, "template");
            if (string.IsNullOrEmpty(r.Template)) throw new UsageException("Give the template name.");
            r.Number = Text(o, "number"); r.Customer = Text(o, "customer"); r.Supplier = Text(o, "supplier");
            r.Item = Text(o, "item"); r.Account = Text(o, "account");
            r.To = Date(o, "to", DateTime.Today);
            r.From = Date(o, "from", new DateTime(r.To.Year, r.To.Month, 1));
            if (r.From > r.To) throw new UsageException("'from' is after 'to'.");
            r.Latest = Json.Get(o, "latest") is bool && (bool)Json.Get(o, "latest");
            r.Options = Json.Get(o, "options") as Dictionary<string, object> ?? new Dictionary<string, object>();
            return r;
        }

        static string Text(Dictionary<string, object> o, string key)
        {
            string x = Json.Text(o, key);
            return string.IsNullOrEmpty(x) ? null : x;
        }

        static DateTime Date(Dictionary<string, object> o, string key, DateTime otherwise)
        {
            string x = Text(o, key);
            DateTime d;
            if (x == null) return otherwise;
            if (DateTime.TryParseExact(x, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out d) && d.Year >= 1900) return d;
            throw new UsageException("'" + key + "' must be a date like 2026-01-31.");
        }
    }

    class NoDataException : UsageException
    {
        public NoDataException(string message) : base(message) { }
    }

    static class Catalog
    {
        public static bool CanMake(Dictionary<string, object> t)
        {
            string how = Json.Text(t, "how");
            return how != "screen" && how != "unknown";
        }

        public static IEnumerable<Dictionary<string, object>> Search(object[] all, string words)
        {
            string[] w = (words ?? "").Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            return all.Cast<Dictionary<string, object>>()
                .Where(t => w.All(x => (Json.Text(t, "template") + " " + Json.Text(t, "type")).IndexOf(x, StringComparison.OrdinalIgnoreCase) >= 0))
                .OrderBy(t => Json.Text(t, "type")).ThenBy(t => Json.Text(t, "template"));
        }
    }

    class Reply
    {
        public string Pdf, Error;
        public string[] Notes = new string[0];
        public bool NoData, Internal;
    }

    // The separate process that has AutoCount loaded. It is stopped if a report takes too long,
    // so one bad template can't block the rest, and when idle, so it doesn't hold an AutoCount login.
    class Worker : IDisposable
    {
        public const string Mark = "@@AC ";
        const int StartSeconds = 180, ReportSeconds = 180;
        readonly object gate = new object();
        readonly System.Threading.Timer idle;
        Process process;
        BlockingLines lines;
        DateTime lastUsed;
        bool ended; // the process stopped by itself, rather than taking too long

        public Worker() { idle = new System.Threading.Timer(delegate { StopIfIdle(); }, null, 60000, 60000); }

        public object[] List()
        {
            Dictionary<string, object> r = Ask(Json.Of("do", "list"));
            if (r.ContainsKey("error")) throw new UsageException(Json.Text(r, "error"));
            return (object[])r["templates"];
        }

        public Reply Make(Dictionary<string, object> request)
        {
            string folder = App.File("reports");
            Directory.CreateDirectory(folder);
            string name = Regex.Replace(Json.Text(request, "template") ?? "", @"[^\w\- ]", " ").Trim();
            if (name.Length > 80) name = name.Substring(0, 80).Trim();
            string pdf = Path.Combine(folder, name + " " + DateTime.Now.ToString("yyyyMMdd-HHmmss-fff") + ".pdf");
            Dictionary<string, object> r = Ask(Json.Of("do", "make", "request", request, "pdf", pdf));
            var reply = new Reply { Error = Json.Text(r, "error"), NoData = r.ContainsKey("noData"), Internal = r.ContainsKey("internal") };
            if (r.ContainsKey("notes")) reply.Notes = ((object[])r["notes"]).Select(x => (string)x).ToArray();
            if (reply.Error == null) reply.Pdf = pdf;
            else if (File.Exists(pdf)) try { File.Delete(pdf); } catch (IOException) { }
            return reply;
        }

        Dictionary<string, object> Ask(Dictionary<string, object> message)
        {
            lock (gate)
            {
                lastUsed = DateTime.Now;
                try
                {
                    if (process == null || process.HasExited)
                    {
                        Start();
                        Dictionary<string, object> ready = Read(StartSeconds);
                        if (ready == null) { Kill(); return Json.Of("error", ended ? "AutoCount stopped while starting." : "AutoCount did not start within " + StartSeconds + " seconds.", "internal", true); }
                        if (ready.ContainsKey("error")) { Kill(); return ready; }
                    }
                    process.StandardInput.WriteLine(Json.Write(message));
                    Dictionary<string, object> r = Read(ReportSeconds);
                    if (r != null) { if (r.ContainsKey("closing")) Kill(); return r; }
                    Kill();
                    return Json.Of("error", ended ? "AutoCount stopped unexpectedly." : "AutoCount did not finish within " + ReportSeconds + " seconds.", "internal", true);
                }
                catch (IOException e) { Kill(); return Json.Of("error", "AutoCount stopped unexpectedly: " + e.Message, "internal", true); }
                finally { lastUsed = DateTime.Now; }
            }
        }

        void Start()
        {
            Kill();
            var info = new ProcessStartInfo(App.ExePath, "worker");
            info.UseShellExecute = false;
            info.CreateNoWindow = true;
            info.RedirectStandardInput = info.RedirectStandardOutput = info.RedirectStandardError = true;
            info.StandardOutputEncoding = Encoding.UTF8;
            process = Process.Start(info);
            var output = new BlockingLines();
            lines = output;
            process.OutputDataReceived += delegate(object s, DataReceivedEventArgs e) { output.Add(e.Data); };
            process.ErrorDataReceived += delegate { };
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
        }

        // Skips anything AutoCount itself prints. Null on timeout or when the process has ended.
        Dictionary<string, object> Read(int seconds)
        {
            DateTime end = DateTime.Now.AddSeconds(seconds);
            ended = false;
            while (true)
            {
                string line;
                if (!lines.Take(end - DateTime.Now, out line)) return null;
                if (line == null) { ended = true; return null; }
                if (line.StartsWith(Mark)) return Json.ReadObject(line.Substring(Mark.Length));
            }
        }

        void StopIfIdle()
        {
            if (!Monitor.TryEnter(gate)) return;
            try { if (process != null && DateTime.Now - lastUsed > TimeSpan.FromMinutes(5)) Quit(); }
            finally { Monitor.Exit(gate); }
        }

        // Lets AutoCount log out properly.
        void Quit()
        {
            try { process.StandardInput.Close(); process.WaitForExit(15000); }
            catch (Exception) { }
            Kill();
        }

        void Kill()
        {
            if (process == null) return;
            try { if (!process.HasExited) process.Kill(); } catch (Exception) { }
            process.Dispose();
            process = null;
        }

        public void Dispose()
        {
            idle.Dispose();
            lock (gate) if (process != null) Quit();
        }

        class BlockingLines
        {
            readonly Queue<string> q = new Queue<string>();
            public void Add(string s) { lock (q) { q.Enqueue(s); Monitor.PulseAll(q); } }
            public bool Take(TimeSpan wait, out string s)
            {
                DateTime end = DateTime.Now + wait;
                lock (q)
                {
                    while (q.Count == 0)
                    {
                        TimeSpan left = end - DateTime.Now;
                        if (left <= TimeSpan.Zero) { s = null; return false; }
                        Monitor.Wait(q, left);
                    }
                    s = q.Dequeue();
                    return true;
                }
            }
        }
    }

    // Runs inside the worker process: one JSON request per line in, one marked JSON line out.
    class WorkerLoop
    {
        readonly string folder;
        readonly TextWriter output;
        volatile bool busy = true;

        public WorkerLoop(string folder)
        {
            this.folder = folder;
            output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false));
        }

        void Say(object o)
        {
            lock (output) { output.WriteLine(Worker.Mark + Json.Write(o)); output.Flush(); }
        }

        public void Run()
        {
            var watch = new Thread(WatchForDialogs);
            watch.IsBackground = true;
            watch.Start();
            Engine engine;
            try
            {
                var settings = new Ini("reports.ini");
                engine = new Engine(folder);
                engine.Login(settings);
            }
            catch (Exception e) { Say(Failure(e)); return; }
            Say(Json.Of("ready", true));
            busy = false;
            var input = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
            string line;
            while ((line = input.ReadLine()) != null)
            {
                busy = true;
                Say(Answer(engine, Json.ReadObject(line)));
                busy = false;
            }
            engine.Logout();
        }

        static Dictionary<string, object> Answer(Engine engine, Dictionary<string, object> m)
        {
            try
            {
                if (Json.Text(m, "do") == "list") return Json.Of("templates", engine.List());
                return Json.Of("notes", engine.Make(Request.Read((Dictionary<string, object>)m["request"]), (string)m["pdf"]));
            }
            catch (Exception e) { return Failure(e); }
        }

        static Dictionary<string, object> Failure(Exception e)
        {
            Dictionary<string, object> r = Json.Of("error", e.Message);
            if (e is NoDataException) r["noData"] = true;
            else if (!(e is UsageException))
            {
                r["internal"] = true;
                File.AppendAllText(App.File("reports-error.log"), DateTime.Now.ToString("s") + " " + e + Environment.NewLine);
            }
            return r;
        }

        // AutoCount shows some errors in a message box, which nobody here would see or close.
        // Pass its text on and let the parent process start a fresh worker.
        void WatchForDialogs()
        {
            int seen = 0;
            while (true)
            {
                Thread.Sleep(500);
                string text = null;
                try { if (busy) text = DialogText(); }
                catch (Exception) { } // windows come and go while being read; look again next time
                seen = text == null ? 0 : seen + 1;
                if (seen < 6) continue; // on screen for 3 seconds
                Say(Json.Of("error", "AutoCount says: " + text, "internal", true, "closing", true));
                return;
            }
        }

        static string DialogText()
        {
            foreach (Form f in Application.OpenForms.Cast<Form>().ToArray())
                if (f.Modal)
                {
                    PropertyInfo message = f.GetType().GetProperty("Message", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    object m = message != null && message.GetIndexParameters().Length == 0 ? message.GetValue(f, null) : null;
                    return ((f.AccessibleName ?? f.Name) + " " + (m ?? f.AccessibleDescription)).Trim() + " (message box)";
                }

            string found = null;
            uint me = (uint)Process.GetCurrentProcess().Id;
            EnumWindows(delegate(IntPtr w, IntPtr x)
            {
                uint owner;
                GetWindowThreadProcessId(w, out owner);
                var name = new StringBuilder(64);
                GetClassName(w, name, name.Capacity);
                if (owner != me || !IsWindowVisible(w) || name.ToString() != "#32770") return true; // the class of Windows' own message box
                var text = new StringBuilder(2000);
                GetDlgItemText(w, 0xFFFF, text, text.Capacity);
                found = text.Length > 0 ? text.ToString() : "(message box)";
                return false;
            }, IntPtr.Zero);
            return found;
        }

        delegate bool WindowFound(IntPtr window, IntPtr x);
        [DllImport("user32.dll")] static extern bool EnumWindows(WindowFound f, IntPtr x);
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr w, out uint process);
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr w);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr w, StringBuilder s, int n);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetDlgItemText(IntPtr w, int id, StringBuilder s, int n);
    }

    // Answers AutoCountGateway on this machine.
    //   GET /reports?search=words      templates, except those named in hidden-reports.txt
    //   POST /make  {"template": ...}  returns {"file": id, "notes": [...]}
    //   GET /file?id=...               the PDF
    class ReportServer : Server
    {
        readonly string key;
        readonly Worker worker = new Worker();
        object[] templates;

        public ReportServer() : this(new Ini("reports.ini")) { }

        ReportServer(Ini s) : base(s.Address("ListenOn"), new Log("reports"))
        {
            key = s.Key("ApiKey");
            foreach (string name in new[] { "SqlServer", "Database", "AutoCountUser", "AutoCountPassword" }) s.Need(name);
        }

        // Loads AutoCount and the list of templates now, so the first person asking doesn't wait for it.
        public override void Start()
        {
            base.Start();
            ThreadPool.QueueUserWorkItem(delegate
            {
                try { Log.Write(Visible().Count() + " templates available"); }
                catch (Exception e) { Log.Write("ERROR could not list the templates: " + e.Message); }
            });
        }

        public override void Stop() { worker.Dispose(); base.Stop(); }

        // Template names or types to keep from the agent, one per line. Read each time, so no restart is needed.
        static HashSet<string> Hidden()
        {
            string file = App.File("hidden-reports.txt");
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (File.Exists(file))
                foreach (string line in File.ReadAllLines(file))
                    if (line.Trim().Length > 0 && line.Trim()[0] != '#') names.Add(line.Trim());
            return names;
        }

        IEnumerable<object> Visible()
        {
            if (templates == null) templates = worker.List();
            HashSet<string> hidden = Hidden();
            return templates.Cast<Dictionary<string, object>>().Where(t => Catalog.CanMake(t) && !hidden.Contains(Json.Text(t, "template")) && !hidden.Contains(Json.Text(t, "type")));
        }

        protected override void Handle(HttpListenerContext ctx)
        {
            HttpListenerRequest q = ctx.Request;
            string path = q.Url.AbsolutePath;
            if (!SameText(key, q.Headers["X-Api-Key"])) { SendJson(ctx, 401, Json.Of("error", "Wrong or missing X-Api-Key.")); return; }
            try
            {
                if (q.HttpMethod == "GET" && path == "/reports")
                    SendJson(ctx, 200, Json.Of("templates", Catalog.Search(Visible().ToArray(), q.QueryString["search"])
                        .Select(t => Json.Of("template", t["template"], "type", t["type"], "needsNumber", NeedsNumber(t))).ToArray()));
                else if (q.HttpMethod == "POST" && path == "/make") SendJson(ctx, 200, Make(Body(q, 20000)));
                else if (q.HttpMethod == "GET" && path == "/file") SendFile(ctx, q.QueryString["id"]);
                else SendJson(ctx, 404, Json.Of("error", "Not found."));
            }
            catch (UsageException e) { SendJson(ctx, 400, Json.Of("error", e.Message)); }
        }

        static bool NeedsNumber(Dictionary<string, object> t)
        {
            string type = Json.Text(t, "type");
            return Json.Text(t, "how") == "document" && type != "GST Summary" && type != "SST Summary" || type == "Payment Voucher" || type == "Official Receipt";
        }

        object Make(string body)
        {
            Dictionary<string, object> request = body == null ? null : Json.ReadObject(body);
            if (request == null) throw new UsageException("Send JSON like {\"template\": \"...\"}.");
            request.Remove("latest");
            string name = Json.Text(request, "template") ?? "";
            if (!Visible().Any(t => string.Equals(Json.Text((Dictionary<string, object>)t, "template"), name, StringComparison.OrdinalIgnoreCase)))
                throw new UsageException("There is no available template called '" + name + "'. Search the list for the exact name.");
            var time = Stopwatch.StartNew();
            Reply r = worker.Make(request);
            Log.Write(Json.Write(request) + " -> " + (r.Error ?? Path.GetFileName(r.Pdf)) + " (" + time.ElapsedMilliseconds + " ms)");
            if (r.Error != null) throw new UsageException(r.Internal ? "AutoCount could not make this report. " + r.Error : r.Error);
            DeleteOld();
            return Json.Of("file", Path.GetFileNameWithoutExtension(r.Pdf), "notes", r.Notes);
        }

        static void SendFile(HttpListenerContext ctx, string id)
        {
            // Only names this program makes, so the address can't reach other files.
            if (id == null || !Regex.IsMatch(id, @"^[\w\- ]+\d{8}-\d{6}-\d{3}$")) throw new UsageException("Unknown file.");
            string file = Path.Combine(App.File("reports"), id + ".pdf");
            if (!File.Exists(file)) throw new UsageException("Unknown file.");
            Send(ctx, 200, "application/pdf", File.ReadAllBytes(file));
        }

        // Reports hold company data, so they aren't kept for long.
        static void DeleteOld()
        {
            foreach (string f in Directory.GetFiles(App.File("reports"), "*.pdf"))
                if (Regex.IsMatch(Path.GetFileNameWithoutExtension(f), @"\d{8}-\d{6}-\d{3}$") && File.GetLastWriteTime(f) < DateTime.Now.AddDays(-7))
                    try { File.Delete(f); } catch (IOException) { }
        }
    }

    // Tries every template once and records which work. Run it again to retry only those that failed.
    class TestAll
    {
        const string FileName = "test-results.csv";
        readonly Dictionary<string, object> settings;
        readonly SortedDictionary<string, string[]> results = new SortedDictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);

        public TestAll(Dictionary<string, object> settings) { this.settings = settings; }

        public int Run()
        {
            Load();
            using (var worker = new Worker())
            {
                Console.WriteLine("Starting AutoCount...");
                List<Dictionary<string, object>> todo = Catalog.Search(worker.List(), "").Where(t => !Passed(Json.Text(t, "template"))).ToList();
                int n = 0;
                foreach (Dictionary<string, object> t in todo)
                {
                    string name = Json.Text(t, "template"), type = Json.Text(t, "type"), status, message = "";
                    var time = Stopwatch.StartNew();
                    if (!Catalog.CanMake(t)) { status = Json.Text(t, "how") == "screen" ? "ONLY IN AUTOCOUNT" : "UNKNOWN TYPE"; }
                    else
                    {
                        var request = new Dictionary<string, object>(settings);
                        request["template"] = name;
                        request["latest"] = true;
                        Reply r = worker.Make(request);
                        status = r.Error == null ? "OK" : r.NoData ? "NO DATA" : "FAILED";
                        message = r.Error ?? "";
                        if (r.Pdf != null) File.Delete(r.Pdf);
                    }
                    results[name] = new[] { name, type, status, (time.ElapsedMilliseconds / 1000.0).ToString("0.0", CultureInfo.InvariantCulture), message };
                    Console.WriteLine(++n + "/" + todo.Count + "  " + status.PadRight(17) + " " + name + (status == "FAILED" ? "  - " + message : ""));
                    Save();
                }
            }
            Console.WriteLine();
            foreach (IGrouping<string, string[]> g in results.Values.GroupBy(r => r[2]).OrderByDescending(g => g.Count()))
                Console.WriteLine(g.Count().ToString().PadLeft(5) + "  " + g.Key);
            Console.WriteLine("Full list: " + App.File(FileName));
            return 0;
        }

        bool Passed(string template)
        {
            string[] r;
            return results.TryGetValue(template, out r) && r[2] == "OK";
        }

        void Load()
        {
            string file = App.File(FileName);
            if (!File.Exists(file)) return;
            foreach (string line in File.ReadAllLines(file).Skip(1))
            {
                string[] cells = Regex.Matches(line, "\"((?:[^\"]|\"\")*)\"").Cast<Match>().Select(m => m.Groups[1].Value.Replace("\"\"", "\"")).ToArray();
                if (cells.Length == 5) results[cells[0]] = cells;
            }
        }

        void Save()
        {
            var lines = new List<string> { "\"Template\",\"Type\",\"Result\",\"Seconds\",\"Message\"" };
            foreach (string[] r in results.Values)
                lines.Add(string.Join(",", r.Select(c => "\"" + c.Replace("\"", "\"\"").Replace("\r", " ").Replace("\n", " ") + "\"")));
            File.WriteAllLines(App.File(FileName), lines, new UTF8Encoding(true));
        }
    }
}
