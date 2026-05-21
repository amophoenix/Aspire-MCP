using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using AspireAPI.Generated;

namespace AspireAPI.Compositions
{
    /// <summary>
    /// Natural-language-ish dispatch over the catalog. Takes a short phrase,
    /// fuzzy-matches a routable resource, extracts a date phrase / id / name
    /// fragment, builds an OData $filter, and invokes the corresponding List*
    /// endpoint. No LLM call — the caller of this tool is already an LLM and
    /// can do better reasoning than we can; this exists for terse direct use
    /// and as a stable shortcut over the 70-resource surface.
    /// </summary>
    public sealed class SearchAspireHandler : CompositionBase
    {
        // Routable resources mapped to the singular/keyword variants that should
        // pull a query toward them. Order in the value array is just for readability.
        private static readonly Dictionary<string, string[]> ResourceSynonyms = new(StringComparer.OrdinalIgnoreCase)
        {
            ["Contacts"]          = new[] { "contact", "customer", "client", "lead" },
            ["Properties"]        = new[] { "property", "site", "location", "address" },
            ["Jobs"]              = new[] { "job" },
            ["Opportunities"]     = new[] { "opportunity", "opp", "quote", "estimate", "proposal" },
            ["WorkTickets"]       = new[] { "workticket", "ticket", "workorder", "wo" },
            ["Invoices"]          = new[] { "invoice", "bill" },
            ["Payments"]          = new[] { "payment", "paid" },
            ["Receipts"]          = new[] { "receipt" },
            ["Vendors"]           = new[] { "vendor", "supplier" },
            ["Users"]             = new[] { "user", "login", "account" },
            ["Employees"]         = new[] { "employee", "staff", "crew", "tech", "technician" },
            ["Activities"]        = new[] { "activity", "note", "task", "log" },
            ["Attachments"]       = new[] { "attachment", "file", "doc", "document", "photo" },
            ["WorkTicketTimes"]   = new[] { "time", "hours", "timesheet", "labor" },
            ["WorkTicketVisits"]  = new[] { "visit", "appointment", "stop" },
        };

        public SearchAspireHandler(
            ILogger<SearchAspireHandler> logger,
            IHttpClientFactory httpClientFactory,
            AspireApiHelpers apiHelpers,
            AspireGenericClient client,
            TokenService tokenService)
            : base(logger, httpClientFactory, apiHelpers, client, tokenService) { }

        protected override async Task<JsonNode> ComposeAsync(
            IReadOnlyDictionary<string, object?> args,
            string accessToken,
            CancellationToken cancellationToken)
        {
            var query = Required(args, "query");

            var routing = Route(query);
            if (routing.Resource is null)
            {
                return new JsonObject
                {
                    ["query"] = query,
                    ["routingError"] = "no resource keyword matched. Try one of: " +
                                       string.Join(", ", ResourceSynonyms.Keys),
                    ["hint"] = "Phrases like 'open invoices for Smith last quarter' or 'tickets since 2026-04-01' work best.",
                };
            }

            var filter = string.IsNullOrEmpty(routing.Filter) ? "1 eq 1" : routing.Filter;
            var invocation = await SafeAsync(() => ListWithFilterAsync(
                routing.Resource, filter, accessToken, cancellationToken, top: routing.Top));

            return new JsonObject
            {
                ["query"] = query,
                ["routing"] = new JsonObject
                {
                    ["resource"] = routing.Resource,
                    ["filter"] = routing.Filter ?? "",
                    ["top"] = routing.Top,
                    ["matchedTokens"] = new JsonArray(routing.MatchedTokens.Select(t => (JsonNode)t).ToArray()),
                    ["ignoredTokens"] = new JsonArray(routing.IgnoredTokens.Select(t => (JsonNode)t).ToArray()),
                    ["explanation"] = routing.Explanation,
                },
                ["results"] = invocation,
            };
        }

        // ---- routing -----------------------------------------------------------

        internal static RouterDecision Route(string query)
        {
            var decision = new RouterDecision { Top = 25 };
            var tokens = Tokenize(query);
            var consumed = new bool[tokens.Count];

            decision.Resource = MatchResource(tokens, consumed);

            // Date phrase ("last quarter", "since 2026-04-01", "in 2025", "last 30 days").
            var dateFilter = ExtractDateFilter(tokens, consumed, out var dateExplain);

            // Numeric id — first standalone integer becomes <Resource>ID eq <n>
            // when we have a resource to anchor it to.
            string? idFilter = null;
            if (decision.Resource is not null)
            {
                for (var i = 0; i < tokens.Count; i++)
                {
                    if (consumed[i]) continue;
                    if (long.TryParse(tokens[i].Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n))
                    {
                        idFilter = $"{SingularId(decision.Resource)} eq {n}";
                        consumed[i] = true;
                        break;
                    }
                }
            }

            // Remaining capitalized / quoted tokens → contains(Name, '...').
            var nameFilter = ExtractNameFilter(tokens, consumed, query);

            var parts = new List<string>();
            if (dateFilter is not null) parts.Add(dateFilter);
            if (idFilter is not null) parts.Add(idFilter);
            if (nameFilter is not null) parts.Add(nameFilter);
            decision.Filter = parts.Count == 0 ? null : string.Join(" and ", parts);

            decision.MatchedTokens = tokens.Where((_, i) => consumed[i]).Select(t => t.Text).ToList();
            decision.IgnoredTokens = tokens.Where((_, i) => !consumed[i]).Select(t => t.Text).ToList();

            var bits = new List<string>();
            if (decision.Resource is not null) bits.Add($"resource={decision.Resource}");
            if (dateExplain is not null) bits.Add(dateExplain);
            if (idFilter is not null) bits.Add(idFilter);
            if (nameFilter is not null) bits.Add(nameFilter);
            decision.Explanation = string.Join("; ", bits);

            return decision;
        }

        // ---- tokenization ------------------------------------------------------

        private sealed record Token(string Text, bool Quoted);

        private static List<Token> Tokenize(string query)
        {
            var result = new List<Token>();
            // Pull quoted substrings out first so multi-word names survive.
            var quoteRegex = new Regex("\"([^\"]+)\"|'([^']+)'");
            var remainder = quoteRegex.Replace(query, m =>
            {
                result.Add(new Token((m.Groups[1].Success ? m.Groups[1] : m.Groups[2]).Value, Quoted: true));
                return " ";
            });
            foreach (var raw in remainder.Split(new[] { ' ', '\t', ',', ';', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var trimmed = raw.Trim('.', '?', '!', ':');
                if (trimmed.Length > 0) result.Add(new Token(trimmed, Quoted: false));
            }
            return result;
        }

        // ---- resource matching (fuzzy) -----------------------------------------

        private static string? MatchResource(IList<Token> tokens, bool[] consumed)
        {
            // Pass 1: exact synonym hit.
            for (var i = 0; i < tokens.Count; i++)
            {
                if (consumed[i] || tokens[i].Quoted) continue;
                var resource = FindByExactSynonym(tokens[i].Text);
                if (resource is not null) { consumed[i] = true; return resource; }
            }
            // Pass 2: fuzzy match against synonyms (handles "invoces", "tikets", "vistor").
            (string resource, int distance, int tokenIndex)? best = null;
            for (var i = 0; i < tokens.Count; i++)
            {
                if (consumed[i] || tokens[i].Quoted) continue;
                var t = NormalizeForFuzzy(tokens[i].Text);
                if (t.Length < 4) continue; // too short → too many false positives
                foreach (var (resource, syns) in ResourceSynonyms)
                {
                    foreach (var syn in syns)
                    {
                        var d = Levenshtein(t, syn);
                        if (d <= 2 && (best is null || d < best.Value.distance))
                        {
                            best = (resource, d, i);
                        }
                    }
                }
            }
            if (best is { } pick)
            {
                consumed[pick.tokenIndex] = true;
                return pick.resource;
            }
            return null;
        }

        private static string? FindByExactSynonym(string text)
        {
            var norm = NormalizeForFuzzy(text);
            foreach (var (resource, syns) in ResourceSynonyms)
            {
                if (string.Equals(norm, NormalizeForFuzzy(resource), StringComparison.OrdinalIgnoreCase)) return resource;
                if (syns.Any(s => string.Equals(s, norm, StringComparison.OrdinalIgnoreCase))) return resource;
            }
            return null;
        }

        private static string NormalizeForFuzzy(string s)
        {
            s = s.ToLowerInvariant();
            // Naive plural strip — "invoices" → "invoice", "vendors" → "vendor".
            if (s.EndsWith("ies") && s.Length > 4) return s[..^3] + "y";
            if (s.EndsWith("s") && s.Length > 3) return s[..^1];
            return s;
        }

        private static int Levenshtein(string a, string b)
        {
            if (a.Length == 0) return b.Length;
            if (b.Length == 0) return a.Length;
            var prev = new int[b.Length + 1];
            var curr = new int[b.Length + 1];
            for (var j = 0; j <= b.Length; j++) prev[j] = j;
            for (var i = 1; i <= a.Length; i++)
            {
                curr[0] = i;
                for (var j = 1; j <= b.Length; j++)
                {
                    var cost = a[i - 1] == b[j - 1] ? 0 : 1;
                    curr[j] = Math.Min(Math.Min(curr[j - 1] + 1, prev[j] + 1), prev[j - 1] + cost);
                }
                (prev, curr) = (curr, prev);
            }
            return prev[b.Length];
        }

        // Aspire's convention: <Resource>ID for the primary key, with the resource
        // name singularized (Invoices → InvoiceID, WorkTickets → WorkTicketID).
        private static string SingularId(string resource)
        {
            var stem = resource.EndsWith("ies") ? resource[..^3] + "y"
                     : resource.EndsWith("s")   ? resource[..^1]
                     : resource;
            return stem + "ID";
        }

        // ---- date phrase extraction --------------------------------------------

        private static string? ExtractDateFilter(IList<Token> tokens, bool[] consumed, out string? explain)
        {
            explain = null;
            var today = DateTime.UtcNow.Date;

            // Multi-word phrases first.
            var lower = tokens.Select(t => t.Text.ToLowerInvariant()).ToList();
            string? Phrase(params string[] words) =>
                FindPhrase(lower, consumed, words);

            DateTime? from = null, to = null;
            string? label = null;

            if (Phrase("today") is not null) { from = today; to = today.AddDays(1); label = "today"; }
            else if (Phrase("yesterday") is not null) { from = today.AddDays(-1); to = today; label = "yesterday"; }
            else if (Phrase("this", "week") is not null) { from = StartOfWeek(today); to = from.Value.AddDays(7); label = "this week"; }
            else if (Phrase("last", "week") is not null) { from = StartOfWeek(today).AddDays(-7); to = from.Value.AddDays(7); label = "last week"; }
            else if (Phrase("this", "month") is not null) { from = new DateTime(today.Year, today.Month, 1); to = from.Value.AddMonths(1); label = "this month"; }
            else if (Phrase("last", "month") is not null) { var f = new DateTime(today.Year, today.Month, 1).AddMonths(-1); from = f; to = f.AddMonths(1); label = "last month"; }
            else if (Phrase("this", "quarter") is not null) { var q = QuarterStart(today); from = q; to = q.AddMonths(3); label = "this quarter"; }
            else if (Phrase("last", "quarter") is not null) { var q = QuarterStart(today).AddMonths(-3); from = q; to = q.AddMonths(3); label = "last quarter"; }
            else if (Phrase("this", "year") is not null) { from = new DateTime(today.Year, 1, 1); to = from.Value.AddYears(1); label = "this year"; }
            else if (Phrase("last", "year") is not null) { from = new DateTime(today.Year - 1, 1, 1); to = from.Value.AddYears(1); label = "last year"; }

            // "last N days/weeks/months"
            if (from is null)
            {
                for (var i = 0; i < tokens.Count - 2; i++)
                {
                    if (consumed[i] || consumed[i + 1] || consumed[i + 2]) continue;
                    if (!string.Equals(tokens[i].Text, "last", StringComparison.OrdinalIgnoreCase)) continue;
                    if (!int.TryParse(tokens[i + 1].Text, out var n) || n <= 0) continue;
                    var unit = tokens[i + 2].Text.ToLowerInvariant().TrimEnd('s');
                    DateTime? start = unit switch
                    {
                        "day"   => today.AddDays(-n),
                        "week"  => today.AddDays(-7 * n),
                        "month" => today.AddMonths(-n),
                        "year"  => today.AddYears(-n),
                        _       => null,
                    };
                    if (start is null) continue;
                    from = start; to = today.AddDays(1);
                    label = $"last {n} {unit}s";
                    consumed[i] = consumed[i + 1] = consumed[i + 2] = true;
                    break;
                }
            }

            // "in YYYY"
            if (from is null)
            {
                for (var i = 0; i < tokens.Count - 1; i++)
                {
                    if (consumed[i] || consumed[i + 1]) continue;
                    if (!string.Equals(tokens[i].Text, "in", StringComparison.OrdinalIgnoreCase)) continue;
                    if (int.TryParse(tokens[i + 1].Text, out var year) && year >= 2000 && year <= 2100)
                    {
                        from = new DateTime(year, 1, 1);
                        to = from.Value.AddYears(1);
                        label = $"in {year}";
                        consumed[i] = consumed[i + 1] = true;
                        break;
                    }
                }
            }

            // "since YYYY-MM-DD" / "after YYYY-MM-DD" / "before YYYY-MM-DD"
            for (var i = 0; i < tokens.Count - 1; i++)
            {
                if (consumed[i] || consumed[i + 1]) continue;
                var kw = tokens[i].Text.ToLowerInvariant();
                if (kw is not ("since" or "after" or "before")) continue;
                if (!DateTime.TryParse(tokens[i + 1].Text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dt))
                    continue;
                if (kw is "since" or "after") { from ??= dt.Date; }
                else { to ??= dt.Date; }
                label ??= $"{kw} {dt:yyyy-MM-dd}";
                consumed[i] = consumed[i + 1] = true;
            }

            if (from is null && to is null) return null;

            var parts = new List<string>();
            if (from is { } f2) parts.Add($"LastModifiedDateTime ge {f2:yyyy-MM-dd}");
            if (to is { } t2) parts.Add($"LastModifiedDateTime lt {t2:yyyy-MM-dd}");
            explain = label is null ? string.Join(" and ", parts) : $"date={label}";
            return string.Join(" and ", parts);
        }

        private static string? FindPhrase(IList<string> lower, bool[] consumed, string[] words)
        {
            for (var i = 0; i <= lower.Count - words.Length; i++)
            {
                var ok = true;
                for (var k = 0; k < words.Length; k++)
                {
                    if (consumed[i + k] || !string.Equals(lower[i + k], words[k], StringComparison.Ordinal)) { ok = false; break; }
                }
                if (!ok) continue;
                for (var k = 0; k < words.Length; k++) consumed[i + k] = true;
                return string.Join(" ", words);
            }
            return null;
        }

        private static DateTime StartOfWeek(DateTime d)
        {
            var diff = (7 + (int)d.DayOfWeek - (int)DayOfWeek.Monday) % 7;
            return d.AddDays(-diff).Date;
        }

        private static DateTime QuarterStart(DateTime d)
        {
            var month = ((d.Month - 1) / 3) * 3 + 1;
            return new DateTime(d.Year, month, 1);
        }

        // ---- name extraction ---------------------------------------------------

        private static string? ExtractNameFilter(IList<Token> tokens, bool[] consumed, string originalQuery)
        {
            // Quoted tokens are always treated as a name fragment.
            var quoted = tokens.Where((t, i) => !consumed[i] && t.Quoted).Select(t => t.Text).ToList();
            for (var i = 0; i < tokens.Count; i++) if (tokens[i].Quoted && !consumed[i]) consumed[i] = true;

            // Capitalized non-stopwords from the original query → likely a proper noun.
            var stop = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "for", "of", "the", "a", "an", "to", "from", "with", "by", "and", "or", "in", "on",
                "open", "closed", "paid", "unpaid", "active", "all", "any",
            };
            var capitalized = new List<string>();
            for (var i = 0; i < tokens.Count; i++)
            {
                if (consumed[i] || tokens[i].Quoted) continue;
                var t = tokens[i].Text;
                if (t.Length > 1 && char.IsUpper(t[0]) && t.Skip(1).Any(char.IsLetter) && !stop.Contains(t))
                {
                    capitalized.Add(t);
                    consumed[i] = true;
                }
            }

            var fragments = quoted.Concat(capitalized).ToList();
            if (fragments.Count == 0) return null;
            var needle = EscapeOData(string.Join(" ", fragments));
            return $"contains(Name, '{needle}')";
        }

        private static string EscapeOData(string s) => s.Replace("'", "''");

        internal sealed class RouterDecision
        {
            public string? Resource;
            public string? Filter;
            public int Top = 25;
            public string? Explanation;
            public List<string> MatchedTokens = new();
            public List<string> IgnoredTokens = new();
        }
    }

    public sealed class SearchAspireToolDefinition : CompositionToolDefinitionBase
    {
        public override string Name => "SearchAspire";
        public override string Description =>
            "[composition] Quick natural-language-ish search across Aspire. Fuzzy-matches a " +
            "resource keyword (invoices, tickets, customers, ...), parses a date phrase " +
            "(last quarter, since 2026-04-01, last 30 days), extracts an id or capitalized " +
            "name, and dispatches to the matching List* endpoint. Deterministic — no LLM call.";
        protected override string SchemaJson => """
{
  "$schema": "http://json-schema.org/draft-07/schema#",
  "type": "object",
  "additionalProperties": false,
  "properties": {
    "query": {
      "type": "string",
      "description": "Phrase like 'open invoices for Smith last quarter' or 'tickets since 2026-04-01'."
    }
  },
  "required": ["query"]
}
""";
    }
}
