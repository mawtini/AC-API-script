// Stands in for ReportEngine.cs, so the service around it can be tested without AutoCount.
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using AutoCountCommon;

namespace AutoCountReports
{
    class Engine
    {
        public Engine(string folder) { }
        public void Login(Ini s) { if (s.Need("AutoCountPassword") == "wrong") throw new UsageException("AutoCount did not accept the login."); }
        public void Logout() { File.AppendAllText(App.File("logout.txt"), "x"); }

        static object T(string name, string type, string how) { return Json.Of("template", name, "type", type, "how", how); }

        public List<object> List()
        {
            return new List<object>
            {
                T("Aging 6 Months", "Debtor Aging", "inquiry"), T("Invoice (Plain) \"A\"", "Invoice Document", "document"),
                T("Secret Margin", "Profit", "helper"), T("Budget", "Budget", "screen"), T("Odd", "New Type", "unknown"),
                T("Crash", "Test", "helper"), T("Broken", "Test", "helper"), T("Empty", "Test", "helper"), T("Slow", "Test", "helper")
            };
        }

        public List<string> Make(Request r, string pdf)
        {
            Console.WriteLine("noise that AutoCount might print");
            if (r.Template == "Crash") Environment.Exit(3);
            if (r.Template == "Broken") throw new Exception("template script failed");
            if (r.Template == "Empty") throw new NoDataException("There is nothing to report.");
            if (r.Template == "Slow") Thread.Sleep(4000);
            File.WriteAllText(pdf, "%PDF-fake " + r.Template + " " + r.Number + " latest=" + r.Latest);
            return new List<string> { "As at " + r.To.ToString("yyyy-MM-dd") };
        }
    }
}
