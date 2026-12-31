// Shared by AutoCountReports.exe and AutoCountGateway.exe.
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Reflection;
using System.ServiceProcess;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace AutoCountCommon
{
    // A mistake the caller can correct. Its message is safe to show them.
    [Serializable]
    class UsageException : Exception
    {
        public UsageException(string message) : base(message) { }
        protected UsageException(System.Runtime.Serialization.SerializationInfo i, System.Runtime.Serialization.StreamingContext c) : base(i, c) { }
    }

    static class App
    {
        public static readonly string ExePath = Assembly.GetExecutingAssembly().Location;
        public static readonly string Root = Path.GetDirectoryName(ExePath);

        public static string File(string name) { return Path.Combine(Root, name); }
    }

    class Ini
    {
        readonly string file;
        readonly Dictionary<string, string> v = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public Ini(string name)
        {
            file = name;
            string path = App.File(name);
            if (!File.Exists(path)) throw new UsageException("Missing " + path + ". Copy " + name + ".example to " + name + " and fill it in.");
            foreach (string raw in File.ReadAllLines(path))
            {
                string line = raw.Trim();
                int eq = line.IndexOf('=');
                if (line.Length == 0 || line[0] == '#' || eq < 1) continue;
                v[line.Substring(0, eq).Trim()] = line.Substring(eq + 1).Trim();
            }
        }

        public string Get(string key, string otherwise)
        {
            string x;
            return v.TryGetValue(key, out x) && x.Length > 0 ? x : otherwise;
        }

        public string Need(string key)
        {
            string x = Get(key, "");
            if (x.Length == 0 || x.StartsWith("CHANGE_ME")) throw new UsageException(key + " is not set in " + file + ".");
            return x;
        }

        public string Key(string name)
        {
            string x = Need(name);
            if (x.Length < 32) throw new UsageException(name + " in " + file + " must be at least 32 characters.");
            return x;
        }

        public string Address(string key)
        {
            string x = Need(key);
            return x.EndsWith("/") ? x : x + "/";
        }
    }

    static class Json
    {
        public static string Write(object o)
        {
            var s = new JavaScriptSerializer();
            s.MaxJsonLength = int.MaxValue;
            return s.Serialize(o);
        }

        // Null when the text is not a JSON object.
        public static Dictionary<string, object> ReadObject(string text)
        {
            var s = new JavaScriptSerializer();
            s.MaxJsonLength = int.MaxValue;
            try { return s.DeserializeObject(text) as Dictionary<string, object>; }
            catch (ArgumentException) { return null; }
            catch (InvalidOperationException) { return null; }
        }

        public static object Get(Dictionary<string, object> o, string key)
        {
            object x;
            return o != null && o.TryGetValue(key, out x) ? x : null;
        }

        public static string Text(Dictionary<string, object> o, string key)
        {
            object x = Get(o, key);
            return x == null ? null : Convert.ToString(x, System.Globalization.CultureInfo.InvariantCulture);
        }

        public static Dictionary<string, object> Of(params object[] pairs)
        {
            var d = new Dictionary<string, object>();
            for (int i = 0; i < pairs.Length; i += 2) d[(string)pairs[i]] = pairs[i + 1];
            return d;
        }
    }

    class Log
    {
        readonly string prefix;
        readonly object gate = new object();

        public Log(string prefix)
        {
            this.prefix = prefix;
            Directory.CreateDirectory(App.File("logs"));
        }

        public void Write(string message)
        {
            string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss ") + message.Replace("\r", " ").Replace("\n", " ") + Environment.NewLine;
            lock (gate) File.AppendAllText(App.File("logs\\" + prefix + "-" + DateTime.Now.ToString("yyyy-MM-dd") + ".log").Replace('\\', Path.DirectorySeparatorChar), line, Encoding.UTF8);
        }
    }

    // Listens for HTTP requests and hands each one to Handle on its own thread.
    abstract class Server
    {
        protected readonly Log Log;
        readonly string prefix;
        HttpListener listener;

        protected Server(string prefix, Log log) { this.prefix = prefix; Log = log; }

        protected abstract void Handle(HttpListenerContext ctx);

        public virtual void Start()
        {
            listener = new HttpListener();
            listener.Prefixes.Add(prefix);
            listener.Start();
            var t = new Thread(Accept);
            t.IsBackground = true;
            t.Start();
            Log.Write("started on " + prefix);
        }

        public virtual void Stop()
        {
            if (listener != null) listener.Close();
            Log.Write("stopped");
        }

        void Accept()
        {
            while (true)
            {
                HttpListenerContext ctx;
                try { ctx = listener.GetContext(); }
                catch (HttpListenerException) { if (!listener.IsListening) return; continue; }
                catch (ObjectDisposedException) { return; }
                catch (InvalidOperationException) { return; }
                ThreadPool.QueueUserWorkItem(delegate
                {
                    try { Handle(ctx); }
                    catch (Exception e)
                    {
                        Log.Write("ERROR " + e.GetType().Name + ": " + e.Message);
                        try { ctx.Response.Abort(); } catch (Exception) { }
                    }
                });
            }
        }

        // Null when the body is longer than the limit.
        protected static string Body(HttpListenerRequest req, int limit)
        {
            using (var reader = new StreamReader(req.InputStream, Encoding.UTF8))
            {
                var buffer = new char[limit + 1];
                int n = reader.ReadBlock(buffer, 0, buffer.Length);
                return n > limit ? null : new string(buffer, 0, n);
            }
        }

        protected static void Send(HttpListenerContext ctx, int status, string type, byte[] data)
        {
            ctx.Response.StatusCode = status;
            ctx.Response.Headers["Cache-Control"] = "no-store";
            ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
            if (type != null) ctx.Response.ContentType = type;
            ctx.Response.ContentLength64 = data.Length;
            ctx.Response.OutputStream.Write(data, 0, data.Length);
            ctx.Response.Close();
        }

        protected static void SendJson(HttpListenerContext ctx, int status, object body)
        {
            Send(ctx, status, "application/json; charset=utf-8", Encoding.UTF8.GetBytes(Json.Write(body)));
        }

        // Takes the same time wherever the first difference is.
        protected static bool SameText(string a, string b)
        {
            if (a == null || b == null) return false;
            int diff = a.Length ^ b.Length;
            for (int i = 0; i < a.Length; i++) diff |= a[i] ^ b[i % b.Length];
            return diff == 0;
        }

        // In a window until Enter is pressed, or as a Windows service.
        public static void Run(Server server, string name, bool asService)
        {
            if (asService) { ServiceBase.Run(new Service(server, name)); return; }
            server.Start();
            Console.WriteLine(name + " is running on " + server.prefix + "  Press Enter to stop.");
            if (Console.ReadLine() == null) Thread.Sleep(Timeout.Infinite);
            server.Stop();
        }

        class Service : ServiceBase
        {
            readonly Server server;
            public Service(Server server, string name) { this.server = server; ServiceName = name; }
            protected override void OnStart(string[] args) { server.Start(); }
            protected override void OnStop() { server.Stop(); }
        }
    }
}
