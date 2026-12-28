// AutoCount read-only bridge.
//
// Serves a fixed list of SELECT queries (queries\*.sql) as JSON over HTTP, so an AI agent
// can ask questions about AutoCount data without a database login or its own SQL.
//
// Kept to C# 5 and the .NET Framework's own libraries, so the compiler that ships
// with Windows can build it (see build.cmd).
using System;
using System.Collections.Generic;
using System.Data;
using System.Data.SqlClient;
using System.Globalization;
using System.IO;
using System.Net;
using System.ServiceProcess;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace AutoCountBridge
{
    class BadRequestException : Exception
    {
        public BadRequestException(string message) : base(message) { }
    }

    class Settings
    {
        public string Prefix, SqlServer, Database, SqlUser, SqlPassword, ApiKey;
        public int MaxRows, TimeoutSeconds;

        public static Settings Load(string path)
        {
            if (!File.Exists(path))
                throw new Exception("Missing " + path + ". Copy bridge.ini.example to bridge.ini and fill it in.");
            var v = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string raw in File.ReadAllLines(path))
            {
                string line = raw.Trim();
                int eq = line.IndexOf('=');
                if (line.Length == 0 || line[0] == '#' || eq < 1) continue;
                v[line.Substring(0, eq).Trim()] = line.Substring(eq + 1).Trim();
            }
            var s = new Settings();
            s.Prefix = Need(v, "ListenOn");
            if (!s.Prefix.EndsWith("/")) s.Prefix += "/";
            s.SqlServer = Need(v, "SqlServer");
            s.Database = Need(v, "Database");
            s.SqlUser = Need(v, "SqlUser");
            s.SqlPassword = Need(v, "SqlPassword");
            s.ApiKey = Need(v, "ApiKey");
            if (s.ApiKey.Length < 32) throw new Exception("ApiKey in bridge.ini must be at least 32 characters.");
            s.MaxRows = PositiveInt(v, "MaxRows");
            s.TimeoutSeconds = PositiveInt(v, "TimeoutSeconds");
            return s;
        }

        static string Need(Dictionary<string, string> v, string key)
        {
            string x;
            if (!v.TryGetValue(key, out x) || x.Length == 0 || x.StartsWith("CHANGE_ME"))
                throw new Exception(key + " is not set in bridge.ini.");
            return x;
        }

        static int PositiveInt(Dictionary<string, string> v, string key)
        {
            int n;
            if (!int.TryParse(Need(v, key), out n) || n < 1) throw new Exception(key + " in bridge.ini must be a positive number.");
            return n;
        }

        public string ConnectionString()
        {
            var b = new SqlConnectionStringBuilder();
            b.DataSource = SqlServer;
            b.InitialCatalog = Database;
            b.UserID = SqlUser;
            b.Password = SqlPassword;
            b.ApplicationName = "AutoCountBridge";
            b.ConnectTimeout = 10;
            return b.ConnectionString;
        }
    }

    class QueryParam
    {
        public string Name, Type, Default;

        public object Parse(string text)
        {
            if (Type == "text")
            {
                if (text.Length > 100) throw new BadRequestException("'" + Name + "' is too long.");
                return text;
            }
            if (text == "today") return DateTime.Today;
            int days;
            if (text.StartsWith("today-") && int.TryParse(text.Substring(6), NumberStyles.None, CultureInfo.InvariantCulture, out days) && days <= 36500)
                return DateTime.Today.AddDays(-days);
            DateTime d;
            if (DateTime.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out d) && d.Year >= 1900)
                return d;
            throw new BadRequestException("'" + Name + "' must be a date like 2026-01-31.");
        }
    }

    class Query
    {
        public string Name, Description, Sql;
        public List<QueryParam> Params = new List<QueryParam>();

        // Header lines:  -- description: text
        //                -- param: name date|text = default
        public static Query Load(string file)
        {
            var q = new Query();
            q.Name = Path.GetFileNameWithoutExtension(file).ToLowerInvariant();
            q.Sql = File.ReadAllText(file);
            q.Description = "";
            foreach (string raw in q.Sql.Split('\n'))
            {
                string line = raw.Trim();
                if (line.StartsWith("-- description:")) q.Description = line.Substring(15).Trim();
                if (!line.StartsWith("-- param:")) continue;
                string body = line.Substring(9);
                int eq = body.IndexOf('=');
                string[] words = (eq < 0 ? body : body.Substring(0, eq)).Trim().Split(' ');
                if (eq < 0 || words.Length != 2 || (words[1] != "date" && words[1] != "text"))
                    throw new Exception(file + ": bad line: " + line);
                var p = new QueryParam();
                p.Name = words[0];
                p.Type = words[1];
                p.Default = body.Substring(eq + 1).Trim();
                p.Parse(p.Default);
                q.Params.Add(p);
            }
            return q;
        }
    }

    class Bridge
    {
        readonly string root;
        readonly Settings settings;
        readonly SortedDictionary<string, Query> queries = new SortedDictionary<string, Query>();
        readonly SemaphoreSlim slots = new SemaphoreSlim(4);
        readonly object logLock = new object();
        HttpListener listener;

        public Bridge(string root)
        {
            this.root = root;
            settings = Settings.Load(Path.Combine(root, "bridge.ini"));
            foreach (string f in Directory.GetFiles(Path.Combine(root, "queries"), "*.sql"))
            {
                Query q = Query.Load(f);
                queries[q.Name] = q;
            }
            if (queries.Count == 0) throw new Exception("No .sql files found in the queries folder.");
        }

        public string Address { get { return settings.Prefix; } }

        SqlConnection Open()
        {
            var c = new SqlConnection(settings.ConnectionString());
            try { c.Open(); return c; }
            catch { c.Dispose(); throw; }
        }

        // The database login is what really guarantees read-only, so refuse one that can write.
        void RequireReadOnlyLogin()
        {
            const string sql = @"
SELECT CASE WHEN IS_SRVROLEMEMBER('sysadmin') = 1
  OR HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'INSERT') = 1
  OR HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'UPDATE') = 1
  OR HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'DELETE') = 1
  OR HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'ALTER') = 1
  OR HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'EXECUTE') = 1
  OR EXISTS (SELECT 1 FROM sys.objects o WHERE o.type IN ('U', 'V') AND o.is_ms_shipped = 0 AND (
       HAS_PERMS_BY_NAME(QUOTENAME(SCHEMA_NAME(o.schema_id)) + '.' + QUOTENAME(o.name), 'OBJECT', 'INSERT') = 1
    OR HAS_PERMS_BY_NAME(QUOTENAME(SCHEMA_NAME(o.schema_id)) + '.' + QUOTENAME(o.name), 'OBJECT', 'UPDATE') = 1
    OR HAS_PERMS_BY_NAME(QUOTENAME(SCHEMA_NAME(o.schema_id)) + '.' + QUOTENAME(o.name), 'OBJECT', 'DELETE') = 1))
THEN 1 ELSE 0 END";
            using (SqlConnection c = Open())
            using (var cmd = new SqlCommand(sql, c))
                if (Convert.ToInt32(cmd.ExecuteScalar()) != 0)
                    throw new Exception("SqlUser '" + settings.SqlUser + "' can change data. Use the read-only login from sql\\create-readonly-login.sql.");
        }

        Dictionary<string, object> Run(Query q, Dictionary<string, string> args)
        {
            foreach (string name in args.Keys)
                if (!q.Params.Exists(delegate(QueryParam p) { return p.Name == name; }))
                    throw new BadRequestException("Unknown parameter '" + name + "'.");

            var used = new Dictionary<string, object>();
            var rows = new List<Dictionary<string, object>>();
            bool truncated = false;
            using (SqlConnection c = Open())
            using (var cmd = new SqlCommand("SET LOCK_TIMEOUT 5000;\n" + q.Sql, c))
            {
                cmd.CommandTimeout = settings.TimeoutSeconds;
                foreach (QueryParam p in q.Params)
                {
                    object value = p.Parse(args.ContainsKey(p.Name) ? args[p.Name] : p.Default);
                    cmd.Parameters.Add("@" + p.Name, p.Type == "date" ? SqlDbType.DateTime : SqlDbType.NVarChar, p.Type == "date" ? 0 : 100).Value = value;
                    used[p.Name] = Plain(value);
                }
                using (SqlDataReader r = cmd.ExecuteReader())
                {
                    while (r.Read())
                    {
                        if (rows.Count == settings.MaxRows) { truncated = true; cmd.Cancel(); break; }
                        var row = new Dictionary<string, object>();
                        for (int i = 0; i < r.FieldCount; i++) row[r.GetName(i)] = Plain(r.GetValue(i));
                        rows.Add(row);
                    }
                }
            }
            var result = new Dictionary<string, object>();
            result["query"] = q.Name;
            result["description"] = q.Description;
            result["parameters"] = used;
            result["rowCount"] = rows.Count;
            result["truncated"] = truncated;
            result["rows"] = rows;
            return result;
        }

        static object Plain(object v)
        {
            if (v == DBNull.Value) return null;
            if (v is DateTime)
            {
                var d = (DateTime)v;
                return d.ToString(d.TimeOfDay == TimeSpan.Zero ? "yyyy-MM-dd" : "yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture);
            }
            return v;
        }

        // Runs every query once with its defaults. Prints row counts only, never data.
        public bool Check()
        {
            RequireReadOnlyLogin();
            Console.WriteLine("OK    connected to " + settings.Database + ", login is read-only");
            bool ok = true;
            foreach (Query q in queries.Values)
            {
                try
                {
                    Dictionary<string, object> r = Run(q, new Dictionary<string, string>());
                    Console.WriteLine("OK    " + q.Name + " (" + r["rowCount"] + " rows" + ((bool)r["truncated"] ? ", truncated" : "") + ")");
                }
                catch (SqlException e)
                {
                    ok = false;
                    Console.WriteLine("FAIL  " + q.Name + ": " + e.Message);
                }
            }
            return ok;
        }

        public void Start()
        {
            RequireReadOnlyLogin();
            listener = new HttpListener();
            listener.Prefixes.Add(settings.Prefix);
            listener.Start();
            var t = new Thread(AcceptLoop);
            t.IsBackground = true;
            t.Start();
            Log("started on " + settings.Prefix);
        }

        public void Stop()
        {
            if (listener != null) listener.Close();
            Log("stopped");
        }

        void AcceptLoop()
        {
            while (true)
            {
                HttpListenerContext ctx;
                try { ctx = listener.GetContext(); }
                catch (HttpListenerException) { if (!listener.IsListening) return; continue; }
                catch (ObjectDisposedException) { return; }
                catch (InvalidOperationException) { return; }
                ThreadPool.QueueUserWorkItem(delegate { Handle(ctx); });
            }
        }

        void Handle(HttpListenerContext ctx)
        {
            int status = 500;
            object body = Error("Internal error. See the log on the server.");
            try
            {
                body = Route(ctx.Request, out status);
            }
            catch (BadRequestException e) { status = 400; body = Error(e.Message); }
            catch (Exception e)
            {
                status = 500;
                Log("ERROR " + e.GetType().Name + ": " + e.Message);
            }
            try
            {
                Log(ctx.Request.RemoteEndPoint.Address + " " + ctx.Request.HttpMethod + " " + ctx.Request.RawUrl + " -> " + status);
                var json = new JavaScriptSerializer();
                json.MaxJsonLength = int.MaxValue;
                byte[] bytes = Encoding.UTF8.GetBytes(json.Serialize(body));
                ctx.Response.StatusCode = status;
                ctx.Response.ContentType = "application/json; charset=utf-8";
                ctx.Response.Headers["Cache-Control"] = "no-store";
                ctx.Response.ContentLength64 = bytes.Length;
                ctx.Response.OutputStream.Write(bytes, 0, bytes.Length);
                ctx.Response.Close();
            }
            catch (Exception e)
            {
                Log("ERROR sending reply: " + e.Message);
                ctx.Response.Abort();
            }
        }

        object Route(HttpListenerRequest req, out int status)
        {
            if (!SameKey(req.Headers["X-Api-Key"], settings.ApiKey)) { status = 401; return Error("Missing or wrong X-Api-Key header."); }
            if (req.HttpMethod != "GET") { status = 405; return Error("This bridge is read-only. Use GET."); }

            string path = req.Url.AbsolutePath.Trim('/').ToLowerInvariant();
            if (path == "queries") { status = 200; return ListQueries(); }
            Query q;
            if (!path.StartsWith("query/") || !queries.TryGetValue(path.Substring(6), out q))
            {
                status = 404;
                return Error("Not found. GET /queries lists what is available.");
            }

            var args = new Dictionary<string, string>();
            foreach (string pair in req.Url.Query.TrimStart('?').Split(new[] { '&' }, StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = pair.IndexOf('=');
                string name = WebUtility.UrlDecode(eq < 0 ? pair : pair.Substring(0, eq));
                if (args.ContainsKey(name)) throw new BadRequestException("Parameter '" + name + "' was given twice.");
                args[name] = eq < 0 ? "" : WebUtility.UrlDecode(pair.Substring(eq + 1));
            }

            // Cap concurrent queries so an over-eager agent can't slow AutoCount down.
            if (!slots.Wait(TimeSpan.FromSeconds(10))) { status = 503; return Error("Busy. Try again shortly."); }
            try { status = 200; return Run(q, args); }
            finally { slots.Release(); }
        }

        object ListQueries()
        {
            var list = new List<object>();
            foreach (Query q in queries.Values)
            {
                var ps = new List<object>();
                foreach (QueryParam p in q.Params)
                    ps.Add(new Dictionary<string, object> { { "name", p.Name }, { "type", p.Type }, { "default", p.Default } });
                list.Add(new Dictionary<string, object> { { "path", "/query/" + q.Name }, { "description", q.Description }, { "parameters", ps } });
            }
            return new Dictionary<string, object> { { "queries", list } };
        }

        static object Error(string message)
        {
            return new Dictionary<string, object> { { "error", message } };
        }

        static bool SameKey(string given, string expected)
        {
            if (given == null || given.Length != expected.Length) return false;
            int diff = 0;
            for (int i = 0; i < expected.Length; i++) diff |= given[i] ^ expected[i];
            return diff == 0;
        }

        void Log(string message)
        {
            string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss ", CultureInfo.InvariantCulture) + message.Replace('\r', ' ').Replace('\n', ' ');
            lock (logLock)
            {
                string dir = Path.Combine(root, "logs");
                Directory.CreateDirectory(dir);
                File.AppendAllText(Path.Combine(dir, DateTime.Now.ToString("yyyy-MM", CultureInfo.InvariantCulture) + ".log"), line + Environment.NewLine);
            }
        }
    }

    class BridgeService : ServiceBase
    {
        Bridge bridge;
        public BridgeService() { ServiceName = "AutoCountBridge"; }
        protected override void OnStart(string[] args)
        {
            bridge = new Bridge(AppDomain.CurrentDomain.BaseDirectory);
            bridge.Start();
        }
        protected override void OnStop() { bridge.Stop(); }
    }

    static class Program
    {
        static int Main(string[] args)
        {
            string mode = args.Length == 0 ? "" : args[0];
            if (mode == "--service") { ServiceBase.Run(new BridgeService()); return 0; }
            try
            {
                var bridge = new Bridge(AppDomain.CurrentDomain.BaseDirectory);
                if (mode == "--check") return bridge.Check() ? 0 : 1;
                bridge.Start();
                Console.WriteLine("AutoCount read-only bridge is running on " + bridge.Address);
                Console.WriteLine("Press Ctrl+C to stop.");
                Thread.Sleep(Timeout.Infinite);
                return 0;
            }
            catch (Exception e)
            {
                Console.Error.WriteLine("Cannot start: " + e.Message);
                return 1;
            }
        }
    }
}
