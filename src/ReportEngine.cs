// Fills AutoCount report templates through AutoCount's own API. Runs inside AutoCount's app domain.
//
// report-types.txt says which AutoCount class supplies the data for each report type. The classes
// follow a few patterns, so they are called by reflection instead of one hand-written method each.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using AutoCount.Authentication;
using AutoCount.Data;
using AutoCount.GL;
using AutoCount.MainEntry;
using AutoCount.Report;
using AutoCount.SearchFilter;
using AutoCountCommon;

namespace AutoCountReports
{
    class Recipe
    {
        public string Type, How, Class, Source, Options;

        public static Dictionary<string, Recipe> LoadAll()
        {
            var all = new Dictionary<string, Recipe>(StringComparer.OrdinalIgnoreCase);
            foreach (string line in File.ReadAllLines(App.File("report-types.txt")))
            {
                if (line.Length == 0 || line[0] == '#') continue;
                string[] p = line.Split(';').Select(x => x.Trim()).Concat(new[] { "", "", "", "" }).ToArray();
                all[p[0]] = new Recipe { Type = p[0], How = p[1], Class = "AutoCount." + p[2], Source = p[3], Options = p[4] };
            }
            return all;
        }
    }

    class Engine
    {
        const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        const int MaxDocuments = 20000;
        static readonly string[] CustomerFilters = { "DebtorFilter", "DebtorCodeFilter" };
        static readonly string[] SupplierFilters = { "CreditorFilter", "CreditorCodeFilter" };
        static readonly string[] ItemFilters = { "ItemCodeFilter", "ItemFilter", "StockItemFilter" };
        static readonly string[] AccountFilters = { "AccountFilter", "AccNoFilter" };

        readonly Dictionary<string, Recipe> recipes = Recipe.LoadAll();
        readonly List<Assembly> libraries = new List<Assembly>();
        UserSession session;
        DBSetting db;

        // What the report covers, returned with it so the reader can't mistake its scope.
        List<string> notes;

        public Engine(string folder)
        {
            foreach (string f in Directory.GetFiles(folder, "AutoCount*.dll"))
                try { libraries.Add(Assembly.Load(AssemblyName.GetAssemblyName(f))); }
                catch (BadImageFormatException) { }
                catch (FileLoadException) { }
        }

        public void Login(Ini s)
        {
            string user = s.Get("SqlUser", "");
            db = user.Length > 0
                ? new DBSetting(DBServerType.SQL2000, s.Need("SqlServer"), user, s.Need("SqlPassword"), s.Need("Database"))
                : new DBSetting(DBServerType.SQL2000, s.Need("SqlServer"), s.Need("Database"));
            var login = new UserSession(db);
            if (!login.Login(s.Need("AutoCountUser"), s.Need("AutoCountPassword")))
                throw new UsageException("AutoCount did not accept AutoCountUser and AutoCountPassword.");
            session = login;
            MainStartup.Default.SubProjectStartup(session, StartupPlugInOption.NoLoad);
        }

        public void Logout() { if (session != null) session.Logout(); }

        // Every template AutoCount has, built-in and your own.
        public List<object> List()
        {
            var list = new List<object>();
            foreach (DataRow row in AutoCountReport.GetInstance().GetAllReportList(db).Rows)
            {
                string type = Convert.ToString(row["ReportType"]);
                Recipe r;
                recipes.TryGetValue(type, out r);
                list.Add(Json.Of("template", Convert.ToString(row["ReportName"]), "type", type, "how", r == null ? "unknown" : r.How));
            }
            return list;
        }

        public List<string> Make(Request req, string pdf)
        {
            notes = new List<string>();
            string type = null, name = null;
            foreach (DataRow row in AutoCountReport.GetInstance().GetAllReportList(db).Rows)
                if (string.Equals(Convert.ToString(row["ReportName"]), req.Template, StringComparison.OrdinalIgnoreCase))
                {
                    name = Convert.ToString(row["ReportName"]);
                    type = Convert.ToString(row["ReportType"]);
                }
            if (name == null) throw new UsageException("AutoCount has no template called '" + req.Template + "'.");
            Recipe recipe;
            if (!recipes.TryGetValue(type, out recipe)) throw new UsageException("'" + type + "' reports are not supported yet.");
            if (recipe.How == "screen")
                throw new UsageException("'" + type + "' reports print what a person enters on an AutoCount screen, so they can only be made in AutoCount.");

            object data = Data(recipe, req);
            var set = data as DataSet;
            DataTable main = set == null || set.Tables.Count == 0 ? null : set.Tables["Master"] ?? set.Tables[0];
            if (set != null && (main == null || main.Rows.Count == 0)) throw new NoDataException("There is nothing to report for these settings.");

            // Empty access rights: this login's right to each screen isn't checked, only the template's own deny list.
            ReportTool.ExportReportByName(name, data, session, new BasicReportOption(), new ReportInfo(type, "", "", ""), pdf, ExportFormat.Pdf);
            if (!File.Exists(pdf) || new FileInfo(pdf).Length == 0) throw new Exception("AutoCount did not create the PDF.");
            return notes;
        }

        object Data(Recipe r, Request req)
        {
            if (r.How != "document" && r.How != "cashbook" && req.Number != null)
                throw new UsageException("A '" + r.Type + "' report covers many documents, so it can't take a document number.");
            switch (r.How)
            {
                case "document": return Document(r, req);
                case "cashbook": return CashBook(r, req);
                case "listing": return Listing(r, req, false, false);
                case "detail": return Listing(r, req, true, false);
                case "outstanding": return Listing(r, req, false, true);
                case "outstanding-detail": return Listing(r, req, true, true);
                case "codes": return Codes(r, req);
                case "items": return Items(r, req);
                case "packages": return Packages(r, req);
                case "inquiry": return Inquiry(r, req);
                case "helper": return Helper(r, req);
            }
            throw new Exception("Unknown entry in report-types.txt: " + r.How);
        }

        // ---- One document ----

        object Document(Recipe r, Request req)
        {
            NoFilters(r, req);
            var s = new KeySource(db, r.Source);
            long key = s.FindDocument(req, null, notes);
            object command = Create(Find(r.Class), null);
            MethodInfo m = Find(r.Class).GetMethods(Any).First(x => x.Name == "GetReportDataSource" && x.GetParameters().Length > 0 && x.GetParameters()[0].ParameterType == typeof(long));
            return Call(m, command, key);
        }

        object CashBook(Recipe r, Request req)
        {
            string[] p = r.Source.Split('|');
            var s = new KeySource(db, p[0]);
            long[] keys;
            if (p[2].Length > 0) { NoFilters(r, req); keys = new[] { s.FindDocument(req, p[2], notes) }; }
            else
            {
                if (req.Number != null) throw new UsageException("A '" + r.Type + "' report covers a period, so it can't take a document number.");
                keys = s.Keys(req, false, false, notes).ToArray();
            }
            object criteria = null;
            object command = Create(Find(r.Class), delegate(Type t) { criteria = NewCriteria(t); SetDates(criteria, req); SetOptions(r, req, criteria, null); return criteria; });
            return Call(Find(r.Class).GetMethod(p[1], Any), command, r.Type, keys);
        }

        // ---- Lists of documents ----

        object Listing(Recipe r, Request req, bool lines, bool outstanding)
        {
            var s = new KeySource(db, r.Source);
            Type type = Find(r.Class);
            string wanted = outstanding ? "GetOutstanding" : lines ? "GetDetailListing" : "GetDocumentListing";
            MethodInfo m = type.GetMethods(Any).First(x => x.Name.StartsWith(wanted, StringComparison.OrdinalIgnoreCase) && x.Name.EndsWith("ReportDataSource"));
            List<long> keys = s.Keys(req, lines, outstanding, notes);

            var args = new List<object>();
            foreach (ParameterInfo p in m.GetParameters())
            {
                if (p.ParameterType == typeof(long[])) args.Add(keys.ToArray());
                // The second list of an outstanding report is the document lines.
                else if (p.ParameterType == typeof(string)) args.Add(string.Join(",", args.Count == 0 ? keys : s.Keys(req, true, outstanding, new List<string>())));
                else
                {
                    object criteria = NewCriteria(p.ParameterType);
                    if (args.OfType<SearchCriteria>().Any()) { args.Add(criteria); continue; } // advanced search: left empty
                    SetDates(criteria, req);
                    SetOptions(r, req, criteria, null);
                    args.Add(criteria);
                }
            }
            return Invoke(m, Create(type, null), args.ToArray());
        }

        // Customers, suppliers, agents, item groups and similar lists.
        object Codes(Recipe r, Request req)
        {
            string[] t = r.Source.Split(':');
            if (req.Item != null || req.Account != null
                || req.Customer != null && t[0] != "Debtor" || req.Supplier != null && t[0] != "Creditor") NoFilters(r, req);
            List<string> codes = CodeList(t[0], t[1], req.Customer ?? req.Supplier);
            // Customers and suppliers are looked up as a plain list, the others inside a SQL IN (...).
            bool plain = t[1] == "AccNo";
            string list = string.Join(",", codes.Select(c => plain ? c : "N'" + c.Replace("'", "''") + "'"));
            Type type = Find(r.Class);
            MethodInfo m = type.GetMethods(Any).First(x => x.Name == "GetDocumentListingReportDataSource");
            object criteria = NewCriteria(m.GetParameters()[1].ParameterType);
            SetOptions(r, req, criteria, null);
            notes.Add("As it is today; this list has no date option.");
            return Invoke(m, Create(type, null), list, criteria);
        }

        object Items(Recipe r, Request req)
        {
            if (req.Customer != null || req.Supplier != null || req.Account != null) NoFilters(r, req);
            string[] t = r.Source.Split(':');
            var codes = new ArrayList(CodeList(t[0], t[1], req.Item));
            object helper = Create(Find(r.Class), null);
            SetOptions(r, req, null, null);
            Invoke(helper.GetType().GetMethod("Inquire", Any, null, new[] { typeof(ArrayList), typeof(bool) }, null), helper, codes, false);
            notes.Add("As it is today; this list has no date option.");
            return Result(helper);
        }

        List<string> CodeList(string table, string column, string only)
        {
            string sql = "SELECT " + column + " FROM [" + table + "]" + (only == null ? "" : " WHERE " + column + " = ?") + " ORDER BY " + column;
            DataTable d = only == null ? db.GetDataTable(sql, false) : db.GetDataTable(sql, false, only);
            if (d.Rows.Count == 0) throw new NoDataException(only == null ? "There is nothing in this list." : "AutoCount has no code '" + only + "'.");
            return d.Rows.Cast<DataRow>().Select(x => Convert.ToString(x[0])).ToList();
        }

        object Packages(Recipe r, Request req)
        {
            NoFilters(r, req);
            object report = Create(Find(r.Class), null);
            MethodInfo load = report.GetType().GetMethod("LoadItemPackageListing", Any);
            object criteria = NewCriteria(load.GetParameters()[0].ParameterType);
            SetOptions(r, req, criteria, null);
            Invoke(load, report, criteria);
            var set = (DataSet)report.GetType().GetProperty("dsItemPackage", Any).GetValue(report, null);
            notes.Add("As it is today; this list has no date option.");
            return Invoke(report.GetType().GetMethod("GetReportDataSource", Any, null, new[] { typeof(DataSet), criteria.GetType() }, null), report, set, criteria);
        }

        // ---- Aging, statements and ledger: Inquire(criteria) ----

        object Inquiry(Recipe r, Request req)
        {
            object source = Create(Find(r.Class), null);
            // The public criteria class, not the "Internal" one its screen uses.
            MethodInfo inquire = source.GetType().GetMethods(Any).First(x => x.Name == "Inquire" && x.GetParameters().Length == 1 && !x.GetParameters()[0].ParameterType.Name.StartsWith("Internal"));
            object criteria = NewCriteria(inquire.GetParameters()[0].ParameterType);
            SetDates(criteria, req);
            SetFilters(r, req, criteria);
            var later = new List<string>(); // options that only exist on what AutoCount keeps after the inquiry
            SetOptions(r, req, criteria, later);
            Invoke(inquire, source, criteria);

            PropertyInfo last = source.GetType().GetProperty("LastInquiredCriteria", Any);
            object used = last == null ? null : last.GetValue(source, null);
            foreach (string name in later)
                if (used == null || !SetOption(used, name, req.Options[name])) throw UnknownOption(name, criteria, used);
            if (used is ReportCriteria) ((ReportCriteria)used).IsShowCriteria = true;
            if (r.Source.Length == 0) return Result(source);
            return Result(Find("AutoCount." + r.Source).GetConstructors(Any).First(c => c.GetParameters().Length == 2).Invoke(new[] { source, session }));
        }

        // ---- Analysis reports: set Criteria, Inquire(dates...), GetReportDataSource() ----

        object Helper(Recipe r, Request req)
        {
            object helper = Create(Find(r.Class), null);
            object criteria = null;
            PropertyInfo p = helper.GetType().GetProperties(Any).FirstOrDefault(x => x.Name == "Criteria" && x.GetIndexParameters().Length == 0);
            if (p != null)
            {
                // AutoCount remembers each user's last filters. Start clean so they can't leave data out.
                if (p.GetSetMethod(true) != null && Constructor(p.PropertyType) != null) p.SetValue(helper, NewCriteria(p.PropertyType), null);
                criteria = p.GetValue(helper, null);
                ClearFilters(criteria);
                SetDates(criteria, req);
            }
            SetFilters(r, req, criteria);
            SetOptions(r, req, criteria, null);

            foreach (MethodInfo m in helper.GetType().GetMethods(Any).Where(x => x.Name == "Inquire" || x.Name == "Inquiry" || x.Name == "InquiryMember" || x.Name == "InquireBasic"))
            {
                object[] args = InquireArguments(m, criteria, req);
                if (args == null) continue;
                Invoke(m, helper, args);
                TickAll(helper);
                return Result(helper);
            }
            // A few, such as gift rules, load their data in GetReportDataSource.
            if (r.Class.EndsWith("GiftCommandSQL")) return Result(helper);
            throw new Exception("No usable Inquire method in " + r.Class);
        }

        object[] InquireArguments(MethodInfo m, object criteria, Request req)
        {
            ParameterInfo[] ps = m.GetParameters();
            int dates = ps.Count(x => x.ParameterType == typeof(DateTime));
            bool forecast = ps.Any(x => x.ParameterType == typeof(int)); // starts on a date and looks ahead
            var args = new object[ps.Length];
            for (int i = 0; i < ps.Length; i++)
            {
                Type t = ps[i].ParameterType;
                if (t == typeof(DateTime))
                {
                    bool from = (dates > 1 || forecast) && ps[i].Name.StartsWith("from", StringComparison.OrdinalIgnoreCase);
                    args[i] = from ? req.From : req.To;
                    Note(from ? "From " + Day(req.From) : dates > 1 ? "To " + Day(req.To) : "As at " + Day(req.To));
                }
                else if (t == typeof(DataTable)) args[i] = CurrencyRates();
                else if (t == typeof(string[])) args[i] = new[] { "DocDate" };
                else if (t == typeof(List<string>)) args[i] = Months(req, "MMM yyyy");
                else if (t == typeof(ArrayList)) args[i] = new ArrayList(Months(req, "MMM-yyyy"));
                else if (t == typeof(bool)) args[i] = !(ps[i].Name.Contains("ReportBuilder") || ps[i].Name.Contains("Designer") || ps[i].Name == "Capitalize");
                else if (t.IsEnum || t == typeof(int)) args[i] = FromCriteria(criteria, t) ?? (t.IsEnum ? Enum.ToObject(t, 0) : 6);
                else return null;
            }
            return args;
        }

        static object FromCriteria(object criteria, Type t)
        {
            if (criteria == null) return null;
            PropertyInfo p = criteria.GetType().GetProperties().FirstOrDefault(x => x.PropertyType == t && x.GetIndexParameters().Length == 0
                && (t.IsEnum || x.Name.Contains("Column")));
            return p == null ? null : p.GetValue(criteria, null);
        }

        static List<string> Months(Request req, string format)
        {
            var months = new List<string>();
            for (var d = new DateTime(req.From.Year, req.From.Month, 1); d <= req.To; d = d.AddMonths(1)) months.Add(d.ToString(format, CultureInfo.InvariantCulture));
            if (months.Count > 12) throw new UsageException("This report covers at most 12 months.");
            return months;
        }

        // Exchange rates kept in AutoCount, as its screens show them by default.
        DataTable CurrencyRates()
        {
            return LocalCurrency.Create(db).GetCurrencyRate(true, LocalCurrency.GetEmptyLocalCurrencyTable(true));
        }

        // Some screens print only the rows a person ticks. Tick them all.
        static void TickAll(object helper)
        {
            foreach (PropertyInfo p in helper.GetType().GetProperties(Any).Where(x => x.PropertyType == typeof(DataSet) && x.GetIndexParameters().Length == 0))
            {
                var set = p.GetValue(helper, null) as DataSet;
                if (set == null) continue;
                foreach (DataTable t in set.Tables)
                    if (t.Columns.Contains("Check") && t.Columns["Check"].DataType == typeof(bool) && !t.Columns["Check"].ReadOnly)
                        foreach (DataRow row in t.Rows) row["Check"] = true;
            }
        }

        static object Result(object source)
        {
            return Invoke(source.GetType().GetMethod("GetReportDataSource", Any, null, Type.EmptyTypes, null), source);
        }

        // ---- Settings ----

        static string Day(DateTime d) { return d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture); }

        void Note(string text) { if (!notes.Contains(text)) notes.Add(text); }

        void SetDates(object criteria, Request req)
        {
            PropertyInfo[] dates = criteria.GetType().GetProperties().Where(p => p.PropertyType == typeof(DateTime) && p.GetSetMethod() != null).ToArray();
            bool period = dates.Any(p => p.Name.StartsWith("From"));
            foreach (PropertyInfo p in dates)
            {
                if (p.Name.StartsWith("Created")) // when a change was recorded, not the date of the document
                {
                    p.SetValue(criteria, p.Name.Contains("From") ? new DateTime(1900, 1, 1) : DateTime.Today, null);
                    continue;
                }
                bool from = p.Name.StartsWith("From");
                p.SetValue(criteria, from ? req.From : req.To, null);
                Note(from ? "From " + Day(req.From) : period ? "To " + Day(req.To) : "As at " + Day(req.To));
            }
        }

        static void ClearFilters(object criteria)
        {
            foreach (PropertyInfo p in criteria.GetType().GetProperties().Where(x => x.PropertyType == typeof(Filter) && x.GetIndexParameters().Length == 0))
            {
                var f = p.GetValue(criteria, null) as Filter;
                if (f != null) f.Reset();
            }
        }

        void SetFilters(Recipe r, Request req, object criteria)
        {
            SetFilter(r, criteria, CustomerFilters, req.Customer, "customer");
            SetFilter(r, criteria, SupplierFilters, req.Supplier, "supplier");
            SetFilter(r, criteria, ItemFilters, req.Item, "item");
            SetFilter(r, criteria, AccountFilters, req.Account, "account");
        }

        // Fails rather than quietly reporting on everyone.
        void SetFilter(Recipe r, object criteria, string[] names, string value, string label)
        {
            if (value == null) return;
            foreach (string name in names)
            {
                PropertyInfo p = criteria == null ? null : criteria.GetType().GetProperty(name);
                object f = p == null ? null : p.GetValue(criteria, null);
                if (f is ReportFilter) ((ReportFilter)f).ByOne(value);
                else if (f is Filter)
                {
                    var one = new ReportFilter();
                    one.ByOne(value);
                    ((Filter)f).AssignFrom(one);
                }
                else continue;
                notes.Add("Only " + label + " " + value);
                return;
            }
            throw new UsageException("'" + r.Type + "' reports can't be limited to one " + label + ".");
        }

        static void NoFilters(Recipe r, Request req)
        {
            if (req.Customer != null || req.Supplier != null || req.Item != null || req.Account != null)
                throw new UsageException("'" + r.Type + "' reports can't be limited to one customer, supplier, item or account.");
        }

        void SetOptions(Recipe r, Request req, object criteria, List<string> later)
        {
            foreach (string pair in r.Options.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
                if (!SetOption(criteria, pair.Split('=')[0], pair.Split('=')[1])) throw new Exception("report-types.txt has an unknown option: " + pair);
            foreach (KeyValuePair<string, object> o in req.Options)
            {
                if (criteria != null && SetOption(criteria, o.Key, o.Value)) notes.Add(o.Key + " = " + o.Value);
                else if (later != null) { later.Add(o.Key); notes.Add(o.Key + " = " + o.Value); }
                else throw UnknownOption(o.Key, criteria);
            }
        }

        static IEnumerable<PropertyInfo> OptionsOf(object criteria)
        {
            if (criteria == null) return new PropertyInfo[0];
            return criteria.GetType().GetProperties().Where(p => p.GetSetMethod() != null && p.GetIndexParameters().Length == 0
                && (p.PropertyType == typeof(bool) || p.PropertyType == typeof(int) || p.PropertyType.IsEnum));
        }

        static bool SetOption(object criteria, string name, object value)
        {
            PropertyInfo p = OptionsOf(criteria).FirstOrDefault(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (p == null) return false;
            string text = Convert.ToString(value, CultureInfo.InvariantCulture);
            object parsed;
            try
            {
                parsed = p.PropertyType.IsEnum ? Enum.Parse(p.PropertyType, text, true) : Convert.ChangeType(text, p.PropertyType, CultureInfo.InvariantCulture);
                if (p.PropertyType.IsEnum && !Enum.IsDefined(p.PropertyType, parsed)) throw new FormatException();
            }
            catch (Exception)
            {
                throw new UsageException("Option " + p.Name + " can be: " + Choices(p.PropertyType) + ".");
            }
            p.SetValue(criteria, parsed, null);
            return true;
        }

        static string Choices(Type t)
        {
            return t.IsEnum ? string.Join(", ", Enum.GetNames(t)) : t == typeof(bool) ? "true, false" : "a whole number";
        }

        static UsageException UnknownOption(string name, params object[] criteria)
        {
            List<string> known = criteria.SelectMany(c => OptionsOf(c)).Select(p => p.Name + " (" + Choices(p.PropertyType) + ")").Distinct().ToList();
            return new UsageException("There is no option '" + name + "'. " + (known.Count == 0 ? "This report has no options." : "This report has: " + string.Join("; ", known) + "."));
        }

        // ---- Calling AutoCount ----

        Type Find(string name)
        {
            foreach (Assembly a in libraries)
            {
                Type t = a.GetType(name, false);
                if (t != null) return t;
            }
            throw new Exception("This AutoCount version has no " + name);
        }

        // Uses the class's Create method if it has one, otherwise its constructor.
        object Create(Type type, Func<Type, object> criteria)
        {
            IEnumerable<MethodBase> ways = type.GetMethods(Any).Where(m => m.IsStatic && m.Name == "Create").Cast<MethodBase>().OrderBy(m => m.GetParameters().Length)
                .Concat(type.GetConstructors(Any & ~BindingFlags.Static).Where(m => !type.IsAbstract).Cast<MethodBase>().OrderByDescending(m => m.GetParameters().Length));
            foreach (MethodBase way in ways)
            {
                ParameterInfo[] ps = way.GetParameters();
                if (!ps.All(p => p.ParameterType == typeof(UserSession) || p.ParameterType == typeof(DBSetting) || p.ParameterType == typeof(BasicReportOption)
                    || p.ParameterType == typeof(bool) || criteria != null && p.ParameterType.Name.EndsWith("Criteria"))) continue;
                object[] args = ps.Select(p => p.ParameterType == typeof(UserSession) ? session : p.ParameterType == typeof(DBSetting) ? db
                    : p.ParameterType == typeof(BasicReportOption) ? new BasicReportOption() : p.ParameterType == typeof(bool) ? true : criteria(p.ParameterType)).ToArray();
                var c = way as ConstructorInfo;
                return c != null ? Unwrap(delegate { return c.Invoke(args); }) : Unwrap(delegate { return way.Invoke(null, args); });
            }
            throw new Exception("Don't know how to create " + type.FullName);
        }

        static ConstructorInfo Constructor(Type t)
        {
            return t.GetConstructor(new[] { typeof(DBSetting) }) ?? t.GetConstructor(new[] { typeof(UserSession) }) ?? t.GetConstructor(Type.EmptyTypes);
        }

        object NewCriteria(Type t)
        {
            ConstructorInfo c = Constructor(t);
            if (c == null) throw new Exception("Don't know how to create " + t.FullName);
            object[] args = c.GetParameters().Select(p => p.ParameterType == typeof(DBSetting) ? (object)db : session).ToArray();
            return Unwrap(delegate { return c.Invoke(args); });
        }

        // Fills in a criteria object for any parameter after the given ones.
        object Call(MethodInfo m, object target, params object[] first)
        {
            var args = new List<object>(first);
            foreach (ParameterInfo p in m.GetParameters().Skip(first.Length)) args.Add(NewCriteria(p.ParameterType));
            return Invoke(m, target, args.ToArray());
        }

        static object Invoke(MethodInfo m, object target, params object[] args)
        {
            return Unwrap(delegate { return m.Invoke(target, args); });
        }

        // Reports AutoCount's own error instead of "Exception has been thrown by the target of an invocation".
        static object Unwrap(Func<object> call)
        {
            try { return call(); }
            catch (TargetInvocationException e)
            {
                throw new Exception(e.InnerException.GetType().Name + ": " + e.InnerException.Message, e.InnerException);
            }
        }

        // Finds the documents a report covers. Source is table[:key:number:date].
        class KeySource
        {
            readonly DBSetting db;
            readonly string table, key, number, date;

            public KeySource(DBSetting db, string source)
            {
                this.db = db;
                string[] p = source.Split(':');
                table = p[0];
                key = p.Length > 1 ? p[1] : "DocKey";
                number = p.Length > 2 ? p[2] : "DocNo";
                date = p.Length > 3 ? p[3] : "DocDate";
            }

            string Lines { get { return table.StartsWith("EInvoice") ? table + "Detail" : table + "DTL"; } }

            HashSet<string> Columns(string name)
            {
                DataTable d = db.GetDataTable("SELECT COLUMN_NAME FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = ?", false, name);
                if (d.Rows.Count == 0) throw new Exception("This account book has no table " + name);
                return new HashSet<string>(d.Rows.Cast<DataRow>().Select(x => (string)x[0]), StringComparer.OrdinalIgnoreCase);
            }

            public long FindDocument(Request req, string docType, List<string> notes)
            {
                bool byPeriod = number == key; // tax returns have no number, only a period
                var args = new List<object>();
                var where = new List<string>();
                if (docType != null) { where.Add("DocType = ?"); args.Add(docType); }
                if (req.Number != null)
                {
                    if (byPeriod) throw new UsageException("This report has no document number. Use 'to' to choose the period.");
                    where.Add(number + " = ?"); args.Add(req.Number);
                }
                else if (!byPeriod && !req.Latest) throw new UsageException("Give the document number.");
                else if (date.Length > 0) { where.Add(date + " < ?"); args.Add(req.To.AddDays(1)); }
                HashSet<string> columns = Columns(table);
                bool hasVoid = columns.Contains("Cancelled");
                string sql = "SELECT TOP 2 " + key + " AS K, " + number + " AS N" + (hasVoid ? ", Cancelled AS C" : "") + " FROM [" + table + "]"
                    + (where.Count > 0 ? " WHERE " + string.Join(" AND ", where) : "") + " ORDER BY " + (date.Length > 0 ? date + " DESC, " : "") + key + " DESC";
                DataTable d = db.GetDataTable(sql, false, args.ToArray());
                if (d.Rows.Count == 0) throw new NoDataException(req.Number != null ? "There is no document " + req.Number + " of this type." : "There are no documents of this type.");
                if (req.Number != null && d.Rows.Count > 1) throw new UsageException("More than one document has the number " + req.Number + ".");
                notes.Add(byPeriod ? "Latest period up to " + Day(req.To) : "Document " + d.Rows[0][1]);
                if (hasVoid && Convert.ToString(d.Rows[0][2]) == "T") notes.Add("This document is VOID");
                return Convert.ToInt64(d.Rows[0][0]);
            }

            // Approved documents in the period: their keys, or the keys of their lines.
            public List<long> Keys(Request req, bool lines, bool outstanding, List<string> notes)
            {
                if (req.Account != null) throw new UsageException("This report can't be limited to one account.");
                HashSet<string> h = Columns(table);
                bool join = lines || outstanding && table != "ASMOrder" || req.Item != null;
                HashSet<string> l = join ? Columns(Lines) : new HashSet<string>();
                var args = new List<object>();
                var where = new List<string>();
                where.Add("H." + date + " >= ?"); args.Add(req.From);
                where.Add("H." + date + " < ?"); args.Add(req.To.AddDays(1));
                if (h.Contains("Cancelled")) where.Add("H.Cancelled = 'F'");
                if (h.Contains("DocStatus")) where.Add("H.DocStatus = 'A'");
                if (req.Customer != null) Only(h, "H", "DebtorCode", req.Customer, "customer", where, args);
                if (req.Supplier != null) Only(h, "H", "CreditorCode", req.Supplier, "supplier", where, args);
                if (req.Item != null) Only(l, "L", "ItemCode", req.Item, "item", where, args);
                if (outstanding) where.Add(NotCompleted(h, l));

                string column = lines ? "L.DtlKey" : "H." + key;
                string sql = "SELECT " + column + " FROM [" + table + "] H" + (join ? " INNER JOIN [" + Lines + "] L ON L.DocKey = H." + key : "")
                    + " WHERE " + string.Join(" AND ", where) + " GROUP BY " + column + ", H." + date + ", H." + number + " ORDER BY H." + date + ", H." + number + ", " + column;
                DataTable d = db.GetDataTable(sql, false, args.ToArray());
                if (d.Rows.Count == 0) throw new NoDataException("There is nothing between " + Day(req.From) + " and " + Day(req.To) + " for these settings.");
                if (d.Rows.Count > MaxDocuments) throw new UsageException("That is " + d.Rows.Count + " records. Choose a shorter period.");
                foreach (string note in new[] { "From " + Day(req.From), "To " + Day(req.To), "Void documents left out" })
                    if (!notes.Contains(note)) notes.Add(note);
                if (req.Customer != null) notes.Add("Only customer " + req.Customer);
                if (req.Supplier != null) notes.Add("Only supplier " + req.Supplier);
                if (req.Item != null) notes.Add(lines ? "Only item " + req.Item : "Only documents that include item " + req.Item);
                return d.Rows.Cast<DataRow>().Select(x => Convert.ToInt64(x[0])).ToList();
            }

            static void Only(HashSet<string> columns, string alias, string column, string value, string label, List<string> where, List<object> args)
            {
                if (!columns.Contains(column)) throw new UsageException("This report can't be limited to one " + label + ".");
                where.Add(alias + "." + column + " = ?");
                args.Add(value);
            }

            // The rule AutoCount's outstanding screens use: transferable, and not yet fully transferred.
            string NotCompleted(HashSet<string> h, HashSet<string> l)
            {
                if (table == "ASMOrder") return "COALESCE(H.Qty, 0) > COALESCE(H.TransferedQty, 0)";
                var s = new StringBuilder("(COALESCE(L.SmallestQty, 0) > COALESCE(L.TransferedQty, 0)");
                if (l.Contains("FOCQty")) s.Append(" OR COALESCE(L.FOCQty, 0) > COALESCE(L.FOCTransferedQty, 0)");
                s.Append(") AND L.ParentDtlKey IS NULL");
                if (h.Contains("Transferable")) s.Append(" AND H.Transferable = 'T'");
                if (h.Contains("ToDocType")) s.Append(" AND H.ToDocType IS NULL");
                if (l.Contains("Transferable")) s.Append(" AND L.Transferable = 'T'");
                return s.ToString();
            }
        }
    }
}
