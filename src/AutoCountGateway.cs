// The only part the internet reaches, through a tunnel. Gemini signs a person in with Google and
// calls this as an MCP server; it checks who is asking and passes the request on.
//
//   AutoCountGateway.exe --check     checks the settings and the programs behind it
//   AutoCountGateway.exe [--service]
//
// It holds no AutoCount or database password, only the keys of the two local programs:
//   AutoCountBridge  (figures, read-only)     AutoCountReports  (PDF reports)
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using AutoCountCommon;

namespace AutoCountGateway
{
    static class Program
    {
        static int Main(string[] args)
        {
            try
            {
                // Without this, .NET may offer Google only old encryption.
                ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
                ServicePointManager.DefaultConnectionLimit = 20;
                var gateway = new Gateway(new Ini("gateway.ini"));
                if (args.Contains("--check")) return gateway.Check() ? 0 : 1;
                Server.Run(gateway, "AutoCountGateway", args.Contains("--service"));
                return 0;
            }
            catch (Exception e)
            {
                Console.Error.WriteLine("FAILED: " + e.Message);
                return 1;
            }
        }
    }

    // One of the local programs, called with its key.
    class Backend
    {
        readonly string url, key;

        public Backend(string url, string key) { this.url = url; this.key = key; }

        // Returns the answer. A refusal becomes a UsageException with the program's own message.
        public byte[] Call(string path, object post)
        {
            var q = (HttpWebRequest)WebRequest.Create(url + path);
            q.Proxy = null;
            q.Timeout = q.ReadWriteTimeout = 900000; // reports wait their turn, one at a time
            q.Headers["X-Api-Key"] = key;
            try
            {
                if (post != null)
                {
                    byte[] body = Encoding.UTF8.GetBytes(Json.Write(post));
                    q.Method = "POST";
                    q.ContentType = "application/json";
                    using (Stream s = q.GetRequestStream()) s.Write(body, 0, body.Length);
                }
                using (var r = (HttpWebResponse)q.GetResponse()) return Http.Read(r);
            }
            catch (WebException e)
            {
                var r = e.Response as HttpWebResponse;
                if (r == null) throw new Exception("No answer from " + url + " (" + e.Status + ")");
                using (r)
                {
                    string error = Json.Text(Json.ReadObject(Encoding.UTF8.GetString(Http.Read(r))), "error");
                    if (r.StatusCode == HttpStatusCode.Unauthorized) throw new Exception(url + " did not accept its key");
                    throw new UsageException(error ?? "The request failed (" + (int)r.StatusCode + ").");
                }
            }
        }

        public string Text(string path, object post) { return Encoding.UTF8.GetString(Call(path, post)); }
    }

    static class Http
    {
        public static byte[] Read(HttpWebResponse r)
        {
            using (var m = new MemoryStream())
            using (Stream s = r.GetResponseStream()) { s.CopyTo(m); return m.ToArray(); }
        }
    }

    // Asks Google whose access token this is.
    class GoogleSignIn
    {
        class Known { public string Email; public DateTime Until; }

        readonly string address, clientId;
        readonly Dictionary<string, Known> cache = new Dictionary<string, Known>();
        readonly Limit lookups = new Limit(120);

        public GoogleSignIn(string address, string clientId) { this.address = address; this.clientId = clientId; }

        // The person's verified email, or null if the token isn't a valid one issued for this gateway.
        public string Email(string token)
        {
            if (token.Length > 4096) return null;
            string id;
            using (SHA256 sha = SHA256.Create()) id = Convert.ToBase64String(sha.ComputeHash(Encoding.UTF8.GetBytes(token)));
            lock (cache)
            {
                Known k;
                if (cache.TryGetValue(id, out k) && k.Until > DateTime.UtcNow) return k.Email;
            }
            if (!lookups.Allow("")) throw new UsageException("Too many sign-ins at once. Try again in a minute.");
            var found = new Known { Until = DateTime.UtcNow.AddMinutes(1) };
            Dictionary<string, object> t = Ask(token);
            int seconds;
            // aud matters: without it, a token that some other app got from its user would be accepted here.
            if (t != null && Json.Text(t, "aud") == clientId && string.Equals(Json.Text(t, "email_verified"), "true", StringComparison.OrdinalIgnoreCase)
                && int.TryParse(Json.Text(t, "expires_in"), out seconds) && seconds > 0)
            {
                found.Email = Json.Text(t, "email");
                found.Until = DateTime.UtcNow.AddSeconds(Math.Min(seconds, 300));
            }
            lock (cache)
            {
                foreach (string old in cache.Where(c => c.Value.Until < DateTime.UtcNow).Select(c => c.Key).ToArray()) cache.Remove(old);
                cache[id] = found;
            }
            return found.Email;
        }

        // Null when Google says the token is not valid.
        public Dictionary<string, object> Ask(string token)
        {
            var q = (HttpWebRequest)WebRequest.Create(address + "?access_token=" + Uri.EscapeDataString(token));
            q.Timeout = q.ReadWriteTimeout = 10000;
            try { using (var r = (HttpWebResponse)q.GetResponse()) return Json.ReadObject(Encoding.UTF8.GetString(Http.Read(r))); }
            catch (WebException e)
            {
                var r = e.Response as HttpWebResponse;
                if (r != null && (int)r.StatusCode >= 400 && (int)r.StatusCode < 500) { r.Close(); return null; }
                throw new Exception("Google sign-in could not be checked (" + e.Status + ")");
            }
        }
    }

    // At most this many per minute for each name.
    class Limit
    {
        readonly int max;
        readonly Dictionary<string, int> counts = new Dictionary<string, int>();
        long minute;

        public Limit(int max) { this.max = max; }

        public bool Allow(string name)
        {
            lock (counts)
            {
                long now = DateTime.UtcNow.Ticks / TimeSpan.TicksPerMinute;
                if (now != minute) { minute = now; counts.Clear(); }
                int n;
                counts.TryGetValue(name, out n);
                counts[name] = n + 1;
                return n < max;
            }
        }
    }

    class Gateway : Server
    {
        class Link { public string File; public DateTime Until; }

        static readonly string[] Versions = { "2025-11-25", "2025-06-18", "2025-03-26" };
        static readonly string[] ReportSettings = { "template", "from", "to", "number", "customer", "supplier", "item", "account", "options" };

        readonly string publicUrl, guide;
        readonly HashSet<string> allowed;
        readonly GoogleSignIn google;
        readonly Backend bridge, reports;
        readonly Limit calls = new Limit(60);
        readonly int waitSeconds, linkMinutes;
        readonly Dictionary<string, Link> links = new Dictionary<string, Link>();
        readonly Dictionary<string, Task<string>> making = new Dictionary<string, Task<string>>();

        public Gateway(Ini s) : base(s.Address("ListenOn"), new Log("gateway"))
        {
            publicUrl = s.Address("PublicUrl").TrimEnd('/');
            if (!publicUrl.StartsWith("https://")) throw new UsageException("PublicUrl must start with https://");
            allowed = new HashSet<string>(s.Need("AllowedUsers").Split(',').Select(x => x.Trim()).Where(x => x.Length > 0), StringComparer.OrdinalIgnoreCase);
            if (allowed.Any(x => x.IndexOf('@') < 1 || x.Contains("*"))) throw new UsageException("AllowedUsers must be full email addresses separated by commas.");
            string check = s.Get("TokenCheckUrl", "https://oauth2.googleapis.com/tokeninfo"); // changed only by the tests
            if (!check.StartsWith("https://") && !check.StartsWith("http://localhost:")) throw new UsageException("TokenCheckUrl must start with https://");
            google = new GoogleSignIn(check, s.Need("GoogleClientId"));
            bridge = new Backend(s.Address("BridgeUrl"), s.Key("BridgeKey"));
            reports = new Backend(s.Address("ReportsUrl"), s.Key("ReportsKey"));
            waitSeconds = int.Parse(s.Get("WaitSeconds", "50"));
            linkMinutes = int.Parse(s.Get("LinkMinutes", "15"));
            guide = File.ReadAllText(App.File("agent-guide.txt"));
        }

        public bool Check()
        {
            bool ok = true;
            Action<string, Action> test = delegate(string name, Action a)
            {
                try { a(); Console.WriteLine("OK    " + name); }
                catch (Exception e) { ok = false; Console.WriteLine("FAIL  " + name + ": " + e.Message); }
            };
            test("AutoCountBridge", delegate { bridge.Call("queries", null); });
            test("Any question (AllowAnySelect)", delegate { bridge.Call("schema", null); });
            test("AutoCountReports (may take a minute)", delegate { reports.Call("reports?search=debtor", null); });
            test("Google sign-in check", delegate { google.Ask("not-a-token"); });
            Console.WriteLine("People allowed: " + string.Join(", ", allowed));
            return ok;
        }

        protected override void Handle(HttpListenerContext ctx)
        {
            HttpListenerRequest q = ctx.Request;
            string path = q.Url.AbsolutePath;
            if (q.HttpMethod == "GET" && path.StartsWith("/.well-known/oauth-protected-resource"))
            {
                SendJson(ctx, 200, Json.Of("resource", publicUrl + "/mcp", "authorization_servers", new[] { "https://accounts.google.com" },
                    "scopes_supported", new[] { "openid", "email" }, "bearer_methods_supported", new[] { "header" }));
                return;
            }
            if (q.HttpMethod == "GET" && path.StartsWith("/files/")) { SendFile(ctx, path.Substring(7)); return; }
            if (path != "/mcp") { SendJson(ctx, 404, Json.Of("error", "Not found.")); return; }

            // Gemini calls from Google's servers. An Origin means some web page is trying.
            if (q.Headers["Origin"] != null) { SendJson(ctx, 403, Json.Of("error", "Browsers can't use this address.")); return; }
            string auth = q.Headers["Authorization"] ?? "", email;
            try { email = auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? google.Email(auth.Substring(7).Trim()) : null; }
            catch (Exception e)
            {
                Log.Write("sign-in check failed: " + e.Message);
                SendJson(ctx, 503, Json.Of("error", "Sign-in could not be checked. Try again shortly."));
                return;
            }
            if (email == null)
            {
                ctx.Response.Headers["WWW-Authenticate"] = "Bearer resource_metadata=\"" + publicUrl + "/.well-known/oauth-protected-resource\"";
                SendJson(ctx, 401, Json.Of("error", "Sign in with Google."));
                return;
            }
            if (!allowed.Contains(email))
            {
                Log.Write("REFUSED " + email);
                SendJson(ctx, 403, Json.Of("error", "This account is not allowed to use AutoCount."));
                return;
            }
            if (q.HttpMethod != "POST") { ctx.Response.Headers["Allow"] = "POST"; SendJson(ctx, 405, Json.Of("error", "Use POST.")); return; }
            if (!calls.Allow(email)) { SendJson(ctx, 429, Json.Of("error", "Too many requests. Wait a minute.")); return; }

            string body = Body(q, 100000);
            Dictionary<string, object> m = body == null ? null : Json.ReadObject(body);
            string method = Json.Text(m, "method");
            if (method == null) { SendJson(ctx, 400, Fail(null, -32600, "Send one JSON-RPC request.")); return; }
            if (!m.ContainsKey("id")) { Send(ctx, 202, null, new byte[0]); return; } // a notification needs no answer
            SendJson(ctx, 200, Answer(email, m["id"], method, Json.Get(m, "params") as Dictionary<string, object>));
        }

        static object Fail(object id, int code, string message)
        {
            return Json.Of("jsonrpc", "2.0", "id", id, "error", Json.Of("code", code, "message", message));
        }

        object Answer(string email, object id, string method, Dictionary<string, object> p)
        {
            object result;
            switch (method)
            {
                case "initialize":
                    string asked = Json.Text(p, "protocolVersion");
                    result = Json.Of("protocolVersion", Versions.Contains(asked) ? asked : Versions[0], "capabilities", Json.Of("tools", Json.Of()),
                        "serverInfo", Json.Of("name", "autocount", "title", "AutoCount", "version", "1.0"), "instructions", guide);
                    break;
                case "ping": result = Json.Of(); break;
                case "tools/list": result = Json.Of("tools", Tools()); break;
                case "tools/call":
                    string name = Json.Text(p, "name");
                    if (!Tools().Any(t => (string)t["name"] == name)) return Fail(id, -32602, "Unknown tool: " + name);
                    result = CallTool(email, name, Json.Get(p, "arguments") as Dictionary<string, object> ?? new Dictionary<string, object>());
                    break;
                default: return Fail(id, -32601, "Unknown method: " + method);
            }
            return Json.Of("jsonrpc", "2.0", "id", id, "result", result);
        }

        object CallTool(string email, string name, Dictionary<string, object> a)
        {
            string text, outcome = "ok";
            bool error = false;
            try { text = Run(email, name, a); }
            catch (UsageException e) { text = e.Message; error = true; outcome = "refused: " + text; }
            catch (Exception e)
            {
                error = true;
                outcome = "ERROR " + e.Message;
                text = "This is not working at the moment. Tell the person who looks after the AutoCount connection.";
            }
            Log.Write(email + " " + name + " " + Json.Write(a) + " -> " + outcome);
            return Json.Of("content", new[] { Json.Of("type", "text", "text", text) }, "isError", error);
        }

        static string Need(Dictionary<string, object> a, string key)
        {
            string x = Json.Text(a, key);
            if (string.IsNullOrEmpty(x)) throw new UsageException("Give '" + key + "'.");
            return x;
        }

        string Run(string email, string name, Dictionary<string, object> a)
        {
            switch (name)
            {
                case "how_to_answer": return guide;
                case "list_tables": return bridge.Text("schema", null);
                case "describe_table": return bridge.Text("schema?table=" + Uri.EscapeDataString(Need(a, "table")), null);
                case "run_select": return bridge.Text("sql", Json.Of("sql", Need(a, "sql")));
                case "list_checked_queries": return bridge.Text("queries", null);
                case "run_checked_query":
                    var values = Json.Get(a, "parameters") as Dictionary<string, object> ?? new Dictionary<string, object>();
                    string query = Need(a, "name");
                    if (!query.All(c => char.IsLetterOrDigit(c) || c == '_')) throw new UsageException("Unknown query. Use a name from list_checked_queries.");
                    return bridge.Text("query/" + query + "?"
                        + string.Join("&", values.Keys.Select(k => Uri.EscapeDataString(k) + "=" + Uri.EscapeDataString(Json.Text(values, k) ?? ""))), null);
                case "find_reports": return FindReports(Json.Text(a, "search") ?? "");
                default: return MakeReport(email, a);
            }
        }

        string FindReports(string search)
        {
            var all = (object[])Json.ReadObject(reports.Text("reports?search=" + Uri.EscapeDataString(search), null))["templates"];
            const int most = 100;
            var answer = Json.Of("found", all.Length, "templates", all.Take(most).ToArray());
            if (all.Length > most) answer["note"] = "Only the first " + most + " are shown. Search for more specific words.";
            if (all.Length == 0) answer["note"] = "Nothing matches all of these words. Try fewer words.";
            return Json.Write(answer);
        }

        // A tunnel gives up on an answer after a minute or two, so a slow report is finished in the
        // background and collected by asking again with the same settings.
        string MakeReport(string email, Dictionary<string, object> a)
        {
            foreach (string k in a.Keys)
                if (!ReportSettings.Contains(k)) throw new UsageException("Unknown setting '" + k + "'.");
            Need(a, "template");
            string id = email + " " + string.Join("|", ReportSettings.Select(k => Json.Write(Json.Get(a, k))));
            Task<string> task;
            lock (making)
            {
                if (!making.TryGetValue(id, out task))
                {
                    if (making.Count(x => x.Key.StartsWith(email + " ") && !x.Value.IsCompleted) >= 3) throw new UsageException("Three reports are already being made. Wait for one to finish.");
                    making[id] = task = Task.Factory.StartNew(delegate { return reports.Text("make", a); }, TaskCreationOptions.LongRunning);
                    task.ContinueWith(t => Forget(id, t), TaskContinuationOptions.ExecuteSynchronously);
                }
            }
            try
            {
                if (!task.Wait(waitSeconds * 1000)) return "The report is still being made. Call make_report again with exactly the same settings to collect it.";
            }
            catch (AggregateException e)
            {
                lock (making) making.Remove(id);
                if (e.InnerException is UsageException) throw new UsageException(e.InnerException.Message);
                throw e.InnerException;
            }
            lock (making) making.Remove(id);

            Dictionary<string, object> made = Json.ReadObject(task.Result);
            string token;
            using (var random = RandomNumberGenerator.Create())
            {
                var b = new byte[32];
                random.GetBytes(b);
                token = BitConverter.ToString(b).Replace("-", "").ToLowerInvariant();
            }
            lock (links)
            {
                foreach (string old in links.Where(l => l.Value.Until < DateTime.UtcNow).Select(l => l.Key).ToArray()) links.Remove(old);
                links[token] = new Link { File = Json.Text(made, "file"), Until = DateTime.UtcNow.AddMinutes(linkMinutes) };
            }
            return Json.Write(Json.Of("pdf", publicUrl + "/files/" + token, "linkWorksForMinutes", linkMinutes, "covers", made["notes"],
                "tellThePerson", "Give this link and what the report covers. Anyone who has the link can open it until it expires."));
        }

        // Drops a finished report that nobody came back for.
        void Forget(string id, Task<string> task)
        {
            Exception seen = task.Exception; // marks a failure as handled
            var timer = new System.Timers.Timer(600000);
            timer.AutoReset = false;
            timer.Elapsed += delegate
            {
                timer.Dispose();
                Task<string> now;
                lock (making) if (making.TryGetValue(id, out now) && now == task) making.Remove(id);
            };
            timer.Start();
        }

        void SendFile(HttpListenerContext ctx, string token)
        {
            Link link;
            lock (links) if (!links.TryGetValue(token, out link) || link.Until < DateTime.UtcNow) link = null;
            byte[] pdf = null;
            if (link != null)
                try { pdf = reports.Call("file?id=" + Uri.EscapeDataString(link.File), null); }
                catch (Exception e) { Log.Write("ERROR file: " + e.Message); }
            if (pdf == null)
            {
                Send(ctx, 404, "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("This link has expired. Ask for the report again."));
                return;
            }
            Log.Write("opened " + link.File);
            ctx.Response.Headers["Content-Disposition"] = "inline; filename=\"" + new string(link.File.Select(c => c < 127 ? c : '_').ToArray()) + ".pdf\"";
            ctx.Response.Headers["Referrer-Policy"] = "no-referrer";
            Send(ctx, 200, "application/pdf", pdf);
        }

        static Dictionary<string, object> Tool(string name, string title, string description, Dictionary<string, object> settings, params string[] required)
        {
            return Json.Of("name", name, "title", title, "description", description,
                "inputSchema", required.Length == 0 ? Json.Of("type", "object", "properties", settings) : Json.Of("type", "object", "properties", settings, "required", required),
                "annotations", Json.Of("readOnlyHint", true, "destructiveHint", false, "openWorldHint", false));
        }

        static object Text(string description) { return Json.Of("type", "string", "description", description); }

        static Dictionary<string, object>[] Tools()
        {
            return new[]
            {
                Tool("how_to_answer", "How to answer", "Rules for getting correct figures from this AutoCount account book: voids, tax, currency, which tables to use. Read this once before using the other tools.", Json.Of()),
                Tool("list_checked_queries", "List checked queries", "Ready-made questions whose answers were checked against AutoCount, with their parameters. Prefer these.", Json.Of()),
                Tool("run_checked_query", "Run a checked query", "Runs one of the ready-made questions from list_checked_queries.",
                    Json.Of("name", Text("Name, such as monthly_sales"), "parameters", Json.Of("type", "object", "description", "Values by parameter name. Dates like 2026-01-31.")), "name"),
                Tool("list_tables", "List tables", "The AutoCount tables and views that can be read.", Json.Of()),
                Tool("describe_table", "Describe a table", "The columns of one table or view. Use before writing SQL; never guess column names.", Json.Of("table", Text("Table or view name")), "table"),
                Tool("run_select", "Run a SELECT", "Runs one read-only SELECT statement (SQL Server 2008 syntax) on AutoCount and returns the rows.", Json.Of("sql", Text("One SELECT statement")), "sql"),
                Tool("find_reports", "Find reports", "Searches AutoCount's report templates by words in their name or type, for example 'debtor aging' or 'invoice'. Use the exact template name in make_report.",
                    Json.Of("search", Text("Words that must all appear")), "search"),
                Tool("make_report", "Make a report", "Makes a PDF from an AutoCount report template and returns a link. Use when the person asks for a report or document rather than a figure.",
                    Json.Of("template", Text("Exact template name from find_reports"),
                        "from", Text("First day, like 2026-01-01. Default: first day of the month of 'to'."),
                        "to", Text("Last day, or the 'as at' day for aging and balances. Default: today."),
                        "number", Text("Document number, such as IV-00001. Only for templates with needsNumber true, which print one document."),
                        "customer", Text("Limit to one customer code"), "supplier", Text("Limit to one supplier code"),
                        "item", Text("Limit to one item code"), "account", Text("Limit to one ledger account"),
                        "options", Json.Of("type", "object", "description", "Extra settings by name. If a name is wrong the answer lists the ones this report has.")), "template")
            };
        }
    }
}
