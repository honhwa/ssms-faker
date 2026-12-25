using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Bogus;

namespace FakeData.Core
{
    /// <summary>State shared by the columns of one row, so that name, email and dates agree with each other.</summary>
    public sealed class RowContext
    {
        public readonly Faker Faker;
        public long RowNumber;
        private string _first, _last;
        public DateTime? Anchor;
        public readonly Dictionary<string, string[]> Lists = new Dictionary<string, string[]>();
        public ColumnModel Column;
        public ColumnHints Hints;
        public Func<ColumnModel, long> NextSequence;

        public RowContext(Faker faker) { Faker = faker; }
        public Randomizer Random => Faker.Random;
        public string First => _first ?? (_first = Faker.Name.FirstName());
        public string Last => _last ?? (_last = Faker.Name.LastName());
        public void NextRow() { RowNumber++; _first = _last = null; Anchor = null; }
        public void NewPerson() { _first = _last = null; }
    }

    public sealed class Generator
    {
        public string Id;
        public string Label;
        public string ArgumentHint;             // null when the generator takes no argument
        public string DefaultArgument;
        public TypeClass[] Types;               // null means any type
        public Func<RowContext, string, object> Next;
        public override string ToString() => Label;
    }

    public static class Generators
    {
        // These are handled by the engine rather than by a function.
        public const string ForeignKey = "fk", Default = "default", Null = "null", Sequence = "sequence";

        public static readonly List<Generator> All = Build();
        private static readonly Dictionary<string, Generator> ById = All.ToDictionary(g => g.Id);
        public static Generator Get(string id) => ById.TryGetValue(id, out var g) ? g : throw new FakeDataException("Unknown generator '" + id + "'.");

        public static IEnumerable<Generator> For(ColumnModel c) =>
            All.Where(g => (g.Id != Default || c.HasDefault) && (g.Id != Null || c.IsNullable) && (g.Id != ForeignKey || c.IsForeignKey)
                        && (g.Types == null || g.Types.Contains(c.Class)));

        private static List<Generator> Build()
        {
            var list = new List<Generator>();
            var text = new[] { TypeClass.Text };
            var number = new[] { TypeClass.Number, TypeClass.Text };
            var date = new[] { TypeClass.Date, TypeClass.Text };

            void Add(string id, string label, TypeClass[] types, Func<RowContext, string, object> next, string hint = null, string arg = null) =>
                list.Add(new Generator { Id = id, Label = label, Types = types, Next = next, ArgumentHint = hint, DefaultArgument = arg });

            Add(ForeignKey, "Existing parent row", null, null);
            Add(Default, "Column default", null, null);
            Add(Null, "Always NULL", null, (r, a) => null);
            Add(Sequence, "Sequence (1, 2, 3...)", number, (r, a) => r.NextSequence(r.Column));

            Add("fixed", "Fixed value", null, (r, a) => a ?? "", "Value, for example: Active", "");
            Add("list", "Pick from list", null, (r, a) => PickFrom(r, a), "Comma-separated, for example: New, Paid, Shipped", "");
            Add("template", "Bogus template", text, (r, a) => r.Faker.Parse(a ?? ""),
                "For example: {{name.firstName}} from {{address.city}}", "{{name.fullName}}");
            Add("pattern", "Pattern (# digit, ? letter)", text, (r, a) => r.Random.Replace(string.IsNullOrEmpty(a) ? "???-####" : a), "For example: ???-####", "???-####");

            Add("firstname", "First name", text, (r, a) => r.First);
            Add("middlename", "Middle name", text, (r, a) => r.Faker.Name.FirstName());
            Add("lastname", "Last name", text, (r, a) => r.Last);
            Add("fullname", "Full name", text, (r, a) => r.First + " " + r.Last);
            Add("nametitle", "Name title (Mr., Ms.)", text, (r, a) => r.Faker.Name.Prefix());
            Add("suffix", "Name suffix (Jr., PhD)", text, (r, a) => r.Faker.Name.Suffix());
            Add("initial", "Initial", text, (r, a) => r.Random.Char('A', 'Z').ToString());
            Add("gender", "Gender", text, (r, a) => Fits(r, r.Random.Bool() ? "Female" : "Male"));
            // example.com is reserved, so test mail can never reach a real person.
            Add("email", "Email (example.com)", text, (r, a) => Mailbox(r) + "@example.com");
            Add("username", "User name", text, (r, a) => Ascii(r.Faker.Internet.UserName(r.First, r.Last)).ToLowerInvariant());
            // 555-01xx numbers are reserved for fiction.
            Add("phone", "Phone number", text, (r, a) => Fits(r, r.Random.Replace("(###) 555-01##"), r.Random.Replace("###-555-01##"), r.Random.Replace("###55501##"), r.Random.Replace("##########")));
            Add("jobtitle", "Job title", text, (r, a) => r.Faker.Name.JobTitle());
            Add("department", "Department", text, (r, a) => r.Faker.Commerce.Department(1));
            Add("company", "Company", text, (r, a) => r.Faker.Company.CompanyName());

            Add("street", "Street address", text, (r, a) => r.Faker.Address.StreetAddress());
            Add("address2", "Address line 2", text, (r, a) => r.Faker.Address.SecondaryAddress());
            Add("fulladdress", "Full address", text, (r, a) => r.Faker.Address.FullAddress());
            Add("city", "City", text, (r, a) => r.Faker.Address.City());
            Add("state", "State or region", text, (r, a) => Limit(r) <= 5 ? r.Faker.Address.StateAbbr() : r.Faker.Address.State());
            Add("zip", "Postal code", text, (r, a) => r.Faker.Address.ZipCode(Limit(r) < 10 ? "#####" : null));
            Add("country", "Country", text, (r, a) => r.Faker.Address.Country());
            Add("countrycode", "Country code", text, (r, a) => r.Faker.Address.CountryCode(Limit(r) == 3 ? Bogus.DataSets.Iso3166Format.Alpha3 : Bogus.DataSets.Iso3166Format.Alpha2));
            Add("latitude", "Latitude", number, (r, a) => r.Faker.Address.Latitude());
            Add("longitude", "Longitude", number, (r, a) => r.Faker.Address.Longitude());

            Add("product", "Product name", text, (r, a) => r.Faker.Commerce.ProductName());
            Add("category", "Product category", text, (r, a) => r.Faker.Commerce.Categories(1)[0]);
            Add("sku", "SKU or code", text, (r, a) => Fits(r, r.Random.Replace("???-#####"), r.Random.Replace("??####"), r.Random.Replace("?##"), r.Random.Replace("??")));
            Add("ean", "Barcode (EAN-13)", text, (r, a) => r.Faker.Commerce.Ean13());
            Add("color", "Color", text, (r, a) => r.Faker.Commerce.Color());
            Add("price", "Price or amount", number, (r, a) => { Range(a, 1, 1000, out var lo, out var hi); return Math.Round(r.Random.Decimal(lo, hi), 2); }, "Range, for example: 1..1000", "1..1000");
            Add("currency", "Currency code", text, (r, a) => r.Faker.Finance.Currency().Code);
            Add("account", "Account number", text, (r, a) => r.Faker.Finance.Account());
            Add("iban", "IBAN", text, (r, a) => r.Faker.Finance.Iban());
            Add("creditcard", "Credit card number (fake)", text, (r, a) => r.Faker.Finance.CreditCardNumber().Replace("-", ""));
            Add("ssn", "National id (fake, 9xx)", text, (r, a) => Fits(r, r.Random.Replace("9##-##-####"), r.Random.Replace("9########")));

            Add("url", "Website", text, (r, a) => "https://www.example.com/" + r.Faker.Internet.DomainWord());
            Add("imageurl", "Image URL", text, (r, a) => "https://www.example.com/images/" + r.Random.AlphaNumeric(10) + ".jpg");
            Add("ip", "IP address", text, (r, a) => r.Faker.Internet.Ip());
            Add("mac", "MAC address", text, (r, a) => r.Faker.Internet.Mac());
            Add("useragent", "User agent", text, (r, a) => r.Faker.Internet.UserAgent());
            Add("filename", "File name", text, (r, a) => r.Faker.System.FileName());
            Add("hash", "Hash (hex)", text, (r, a) => r.Random.Hash(Math.Min(64, Limit(r))));
            Add("word", "Words", text, (r, a) => Words(r));
            Add("sentence", "Sentence", text, (r, a) => r.Faker.Lorem.Sentence());
            Add("paragraph", "Paragraph", text, (r, a) => r.Faker.Lorem.Paragraph());
            Add("letters", "Random letters", text, (r, a) => r.Random.String2(Math.Max(1, Math.Min(Limit(r), 10)), "ABCDEFGHIJKLMNOPQRSTUVWXYZ"));
            Add("json", "JSON object", text, (r, a) => "{\"id\":" + r.Random.Number(1, 9999) + ",\"name\":\"" + r.Faker.Lorem.Word() + "\"}");

            Add("number", "Number in range", number, (r, a) =>
            {
                Range(a, 1, 1000, out var lo, out var hi);
                if (r.Column.Class == TypeClass.Text || r.Column.IsWholeNumber) return r.Random.Long((long)Math.Ceiling(lo), (long)Math.Floor(hi));
                return r.Random.Decimal(lo, hi);
            }, "Range, for example: 1..1000", "1..1000");
            Add("quantity", "Quantity (1 to 20)", number, (r, a) => r.Random.Int(1, 20));
            Add("percent", "Percentage", number, (r, a) =>
                r.Column.Class == TypeClass.Number && !r.Column.IsWholeNumber && r.Column.Precision - r.Column.Scale <= 1
                    ? Math.Round(r.Random.Decimal(0, 0.95m), 2) : r.Random.Int(0, 95));
            Add("age", "Age (18 to 90)", number, (r, a) => r.Random.Int(18, 90));
            Add("year", "Year", number, (r, a) => DateTime.Today.Year - r.Random.Int(0, 20));
            Add("month", "Month (1 to 12)", number, (r, a) => r.Random.Int(1, 12));

            Add("pastdate", "Date in the past", date, (r, a) => { var d = DaysBack(r, 0, Days(a, 730)); if (r.Anchor == null) r.Anchor = d; return d; }, "How many days back, for example: 730", "730");
            Add("laterdate", "Date after the row's first date", date, (r, a) =>
            {
                var from = r.Anchor ?? DaysBack(r, 30, 730);
                return from.AddSeconds(r.Random.Int(60, Days(a, 30) * 86400));
            }, "How many days after at most, for example: 30", "30");
            Add("futuredate", "Date in the future", date, (r, a) => DateTime.Today.AddDays(1).AddSeconds(r.Random.Double() * Days(a, 365) * 86400), "How many days ahead, for example: 365", "365");
            Add("birthdate", "Birth date (18 to 90)", date, (r, a) => DateTime.Today.AddDays(-r.Random.Int(18 * 366, 90 * 365)));
            Add("time", "Time of day", new[] { TypeClass.Time, TypeClass.Text }, (r, a) => TimeSpan.FromSeconds(r.Random.Int(0, 86399)));

            Add("bool", "True or false", new[] { TypeClass.Bool, TypeClass.Number, TypeClass.Text }, (r, a) => r.Random.Bool(Days(a, 50) / 100f) ? 1 : 0, "Percent true, for example: 50", "50");
            Add("guid", "GUID", new[] { TypeClass.Guid, TypeClass.Text }, (r, a) => r.Random.Guid());
            Add("bytes", "Random bytes", new[] { TypeClass.Binary }, (r, a) => r.Random.Bytes(Math.Min(32, Limit(r))));
            Add("xml", "XML element", new[] { TypeClass.Xml, TypeClass.Text }, (r, a) => "<item id=\"" + r.Random.Number(1, 9999) + "\"><name>" + r.Faker.Lorem.Word() + "</name></item>");
            return list;
        }

        // ---- choosing a generator from the column's name and type ----------------------------------------

        public static ColumnSetting Suggest(TableModel table, ColumnModel c, ColumnHints hints)
        {
            var s = new ColumnSetting { NullPercent = c.IsNullable ? 10 : 0 };
            ColumnSetting Use(string id, string arg = null, double? nulls = null)
            {
                s.GeneratorId = id;
                s.Argument = arg ?? Get(id).DefaultArgument;
                if (nulls != null && c.IsNullable) s.NullPercent = nulls.Value;
                return s;
            }

            if (table.ForeignKeys.Any(fk => fk.Columns.Contains(c))) return Use(ForeignKey);
            if (c.Class == TypeClass.Unsupported) return c.HasDefault ? Use(Default) : Use(Null, null, 100);

            var defaultText = (c.DefaultDefinition ?? "").ToLowerInvariant();
            if (defaultText.Contains("newid(") || defaultText.Contains("newsequentialid(") || defaultText.Contains("next value for"))
                return Use(Default, null, 0);
            if (hints?.Values != null && hints.Values.Count > 0)
                return Use("list", string.Join(", ", hints.Values.Select(v => QuoteItem(Convert.ToString(v, CultureInfo.InvariantCulture)))));
            if (c.Class == TypeClass.Number && c.IsWholeNumber && table.UniqueKeys.Any(k => k.Columns.Contains(c)
                && k.Columns.All(x => x == c || table.ForeignKeys.Any(fk => fk.Columns.Contains(x)))))
                return Use(Sequence, null, 0);

            var words = Split(c.Name);
            var last = words.Count > 0 ? words[words.Count - 1] : "";
            var tableName = string.Concat(Split(table.Name));
            bool W(params string[] any) => any.Any(words.Contains);
            // Whole trailing words only: "ShipAddress" ends in "address", not in "ipaddress".
            var endings = Enumerable.Range(0, words.Count).Select(i => string.Concat(words.Skip(i))).ToList();
            bool N(params string[] any) => any.Any(endings.Contains);
            bool T(params string[] any) => any.Any(tableName.Contains);

            switch (c.Class)
            {
                case TypeClass.Bool:
                    if (W("deleted", "archived", "disabled", "locked", "discontinued", "cancelled", "canceled")) return Use("bool", "5");
                    if (W("active", "enabled")) return Use("bool", "90");
                    return Use("bool");
                case TypeClass.Guid: return Use("guid");
                case TypeClass.Time: return Use("time");
                case TypeClass.Xml: return Use("xml");
                case TypeClass.Binary: return Use("bytes");

                case TypeClass.Date:
                    if (W("birth", "dob", "birthday") || N("birthdate", "dateofbirth")) return Use("birthdate");
                    if (W("deleted", "archived", "cancelled", "canceled")) return Use("laterdate", null, 90);
                    if (W("expiry", "expires", "expiration", "expire", "renewal")) return Use("futuredate");
                    if (W("modified", "updated", "changed", "due", "required", "end", "finish", "finished", "completed", "shipped", "ship", "closed", "paid", "delivered", "sellend", "discontinued"))
                        return Use("laterdate");
                    return Use("pastdate");

                case TypeClass.Number:
                    if (W("lat", "latitude")) return Use("latitude");
                    if (W("lon", "lng", "long", "longitude")) return Use("longitude");
                    if (W("qty", "quantity") || N("quantity")) return Use("quantity");
                    if (W("percent", "percentage", "pct", "discount", "rate") && !c.IsWholeNumber || W("percent", "percentage", "pct")) return Use("percent");
                    if (W("age")) return Use("age");
                    if (W("year")) return Use("year");
                    if (W("month")) return Use("month");
                    if (c.SqlType.EndsWith("money", StringComparison.Ordinal) || !c.IsWholeNumber && W("price", "amount", "total", "cost", "subtotal", "tax", "fee", "salary", "balance", "freight", "budget", "revenue", "value"))
                        return Use("price", W("salary") ? "30000..180000" : null);
                    return Use("number");
            }

            // Text.
            if (c.SqlType == "json") return Use("json");
            if (N("firstname", "givenname", "forename")) return Use("firstname");
            if (N("lastname", "surname", "familyname")) return Use("lastname");
            if (N("middlename")) return Use(c.MaxLength == 1 ? "initial" : "middlename", null, 50);
            if (N("middleinitial")) return Use("initial", null, 50);
            if (N("email", "emailaddress", "mail")) return Use("email");
            if (N("username", "login", "loginid", "userid")) return Use("username");
            if (N("filename", "filepath")) return Use("filename");
            if (N("companyname", "company", "organization", "organisation", "employer", "vendorname", "suppliername")) return Use("company");
            if (N("productname", "itemname")) return Use("product");
            if (N("fullname", "contactname", "customername", "employeename", "displayname", "createdby", "modifiedby", "updatedby", "shipname", "salesperson")) return Use("fullname");
            if (N("jobtitle", "position", "contacttitle") || last == "title" && T("employee", "staff", "contact")) return Use("jobtitle");
            if (W("courtesy", "salutation", "honorific")) return Use("nametitle");
            if (last == "title" && T("person", "people", "customer", "user")) return Use("nametitle");
            if (last == "suffix") return Use("suffix", null, 80);
            if (W("phone", "mobile", "cell", "fax", "telephone") || N("phone", "phonenumber")) return Use("phone");
            if (W("ip") || N("ipaddress")) return Use("ip");
            if (W("mac") || N("macaddress")) return Use("mac");
            if (N("useragent")) return Use("useragent");
            if (N("addressline2", "address2", "street2", "apartment", "suite")) return Use("address2", null, 60);
            if (W("address", "street") || N("address")) return Use("street");
            if (W("city", "town") || N("city")) return Use("city");
            if (W("state", "province", "region", "county")) return Use("state");
            if (W("zip", "postal", "postcode") || N("zipcode", "postalcode")) return Use("zip");
            if (W("country", "nationality") || N("country")) return Use(c.MaxLength == 2 || c.MaxLength == 3 ? "countrycode" : "country");
            if (W("latitude")) return Use("latitude");
            if (W("longitude")) return Use("longitude");
            if (W("image", "photo", "avatar", "picture", "thumbnail") && c.MaxLength != 1) return Use("imageurl");
            if (W("url", "website", "homepage", "link", "uri", "domain")) return Use("url");
            if (W("password", "hash", "salt", "token", "secret", "checksum")) return Use("hash");
            if (W("currency")) return Use("currency");
            if (W("iban")) return Use("iban");
            if (N("creditcard", "cardnumber", "ccnumber", "creditcardnumber")) return Use("creditcard");
            if (W("ssn", "nin") || N("socialsecuritynumber", "nationalid", "taxid", "nationalidnumber")) return Use("ssn");
            if (N("accountnumber", "accountno")) return Use("account");
            if (W("ean", "barcode", "upc", "gtin")) return Use("ean");
            if (W("gender", "sex")) return Use("gender");
            if (W("color", "colour")) return Use("color");
            if (W("department")) return Use("department");
            if (W("category")) return Use("category");
            if (W("sku", "code", "number", "no", "ref", "reference", "serial")) return Use("sku");
            if (W("status")) return Use("list", "Active, Pending, Closed");
            if (last == "guid" || last == "uuid") return Use("guid");
            if (last == "json") return Use("json");
            if (last == "xml") return Use("xml");
            if (W("description", "notes", "note", "comment", "comments", "remarks", "body", "message", "summary", "bio", "content"))
                return Use(c.MaxLength > 0 && c.MaxLength < 300 ? "sentence" : "paragraph");
            if (last == "name")
            {
                if (T("product", "item")) return Use(T("category") ? "category" : "product");
                if (T("category")) return Use("category");
                if (T("company", "vendor", "supplier", "shipper", "store", "organi", "brand", "client", "account")) return Use("company");
                if (T("customer", "person", "people", "employee", "user", "contact", "member", "patient", "student", "author", "staff")) return Use("fullname");
                if (T("department")) return Use("department");
                if (T("city", "cities")) return Use("city");
                if (T("country", "countries")) return Use("country");
                if (T("state", "province", "region")) return Use("state");
                if (T("color", "colour")) return Use("color");
            }
            if (c.MaxLength > 0 && c.MaxLength <= 5) return Use("letters");
            return Use("word");
        }

        /// <summary>"CustomerFirst_name2" becomes customer, first, name2.</summary>
        public static List<string> Split(string name)
        {
            var words = new List<string>();
            var sb = new StringBuilder();
            void Flush() { if (sb.Length > 0) words.Add(sb.ToString().ToLowerInvariant()); sb.Clear(); }
            for (var i = 0; i < name.Length; i++)
            {
                var ch = name[i];
                if (!char.IsLetterOrDigit(ch)) { Flush(); continue; }
                if (char.IsUpper(ch) && i > 0 && (char.IsLower(name[i - 1]) || i + 1 < name.Length && char.IsLower(name[i + 1]) && char.IsUpper(name[i - 1])))
                    Flush();
                sb.Append(ch);
            }
            Flush();
            return words;
        }

        // ---- helpers ------------------------------------------------------------------------------------

        private static int Limit(RowContext r) => r.Column.MaxLength <= 0 ? int.MaxValue : r.Column.MaxLength;

        /// <summary>The first candidate that fits the column, or the last one cut to size.</summary>
        private static string Fits(RowContext r, params string[] candidates) =>
            candidates.FirstOrDefault(x => x.Length <= Limit(r)) ?? candidates[candidates.Length - 1];

        private static string Mailbox(RowContext r)
        {
            // Names in other scripts have no ASCII form, so fall back to a plain word.
            string Part(string s) => new string(Ascii(s).Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
            string first = Part(r.First), last = Part(r.Last);
            var name = first.Length > 0 && last.Length > 0 ? first + "." + last : first + last;
            return (name.Length > 0 ? name : "user") + r.Random.Number(1, 9999).ToString(CultureInfo.InvariantCulture);
        }

        private static string Words(RowContext r)
        {
            var text = string.Join(" ", r.Faker.Lorem.Words(r.Random.Int(1, 3)));
            return text.Length == 0 ? text : char.ToUpper(text[0], CultureInfo.InvariantCulture) + text.Substring(1);
        }

        public static string Ascii(string s)
        {
            var sb = new StringBuilder(s.Length);
            foreach (var ch in s.Normalize(NormalizationForm.FormD))
                if (ch < 128) sb.Append(ch);
            return sb.ToString();
        }

        private static DateTime DaysBack(RowContext r, int least, int most) =>
            DateTime.Today.AddDays(-least).AddSeconds(-Math.Floor(r.Random.Double() * Math.Max(1, most - least) * 86400));

        private static int Days(string a, int fallback) =>
            int.TryParse((a ?? "").Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var d) && d >= 0 && d <= 36500 ? d : fallback;

        public static void Range(string a, decimal lo0, decimal hi0, out decimal lo, out decimal hi)
        {
            lo = lo0; hi = hi0;
            if (string.IsNullOrWhiteSpace(a)) return;
            var parts = a.Split(new[] { ".." }, StringSplitOptions.None);
            if (parts.Length != 2
                || !decimal.TryParse(parts[0].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out lo)
                || !decimal.TryParse(parts[1].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out hi) || lo > hi)
                throw new FakeDataException("'" + a + "' is not a range. Write it like 1..1000.");
        }

        private static string QuoteItem(string s) => s.IndexOf(',') >= 0 || s.IndexOf('"') >= 0 || s.Trim() != s || s.Length == 0 ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;

        private static object PickFrom(RowContext r, string a)
        {
            a = a ?? "";
            if (!r.Lists.TryGetValue(a, out var items)) r.Lists[a] = items = ParseList(a);
            if (items.Length == 0) throw new FakeDataException("The list for " + r.Column.Name + " is empty.");
            return items[r.Random.Int(0, items.Length - 1)];
        }

        public static string[] ParseList(string a)
        {
            var items = new List<string>();
            var sb = new StringBuilder();
            bool quoted = false, wasQuoted = false;
            foreach (var ch in (a ?? "") + ",")
            {
                if (ch == '"')
                {
                    if (!quoted && wasQuoted) sb.Append('"');
                    else if (!quoted) sb.Clear();
                    quoted = !quoted;
                    wasQuoted = true;
                }
                else if (ch == ',' && !quoted)
                {
                    var item = wasQuoted ? sb.ToString() : sb.ToString().Trim();
                    if (item.Length > 0 || wasQuoted) items.Add(item);
                    sb.Clear();
                    wasQuoted = false;
                }
                else sb.Append(ch);
            }
            return items.ToArray();
        }
    }
}
