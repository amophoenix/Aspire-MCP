using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using AspireAPI.Generated;

namespace AspireAPI.Compositions
{
    /// <summary>
    /// Aspire's UI has no report that surfaces every visit note across a work ticket
    /// (or across a date range). This composition queries /WorkTicketVisitNotes with
    /// an OData $filter built from the args, sorts by ticket + scheduled date, and
    /// returns a CSV ready to paste into Excel.
    /// </summary>
    public sealed class GetWorkTicketNotesHandler : CompositionBase
    {
        private readonly string _webBaseUrl;

        public GetWorkTicketNotesHandler(
            ILogger<GetWorkTicketNotesHandler> logger,
            IHttpClientFactory httpClientFactory,
            AspireApiHelpers apiHelpers,
            AspireGenericClient client,
            TokenService tokenService,
            IOptions<AspireApiOptions> options)
            : base(logger, httpClientFactory, apiHelpers, client, tokenService)
        {
            // Aspire's web app sits at the same hostname as the API but without
            // the "-api" suffix (cloudsandbox-api.youraspire.com → cloudsandbox.youraspire.com).
            // The work-ticket detail path is /app/worktickets/details/<WorkTicketID>
            // — verified empirically against a sandbox tenant since the OpenAPI
            // spec doesn't document web-UI URLs.
            var apiBase = options.Value.BaseUrl?.TrimEnd('/') ?? "";
            _webBaseUrl = apiBase
                .Replace("//cloudsandbox-api.", "//cloudsandbox.")
                .Replace("//cloud-api.", "//cloud.")
                .Replace("//api.", "//");
        }

        protected override async Task<JsonNode> ComposeAsync(
            IReadOnlyDictionary<string, object?> args,
            string accessToken,
            CancellationToken cancellationToken)
        {
            var workTicketId = GetString(args, "workTicketId");
            var since = GetString(args, "since");
            var until = GetString(args, "until");
            var routeId = GetString(args, "routeId");

            var clauses = new List<string>();
            if (!string.IsNullOrEmpty(workTicketId))
            {
                clauses.Add($"WorkTicketID eq {workTicketId}");
            }
            if (!string.IsNullOrEmpty(since))
            {
                clauses.Add($"CreatedDateTime ge {since}");
            }
            if (!string.IsNullOrEmpty(until))
            {
                clauses.Add($"CreatedDateTime le {until}");
            }
            if (!string.IsNullOrEmpty(routeId))
            {
                clauses.Add($"RouteID eq {routeId}");
            }

            // Fall back to "last 30 days" so a no-arg call still does something useful
            // rather than streaming every note in the tenant.
            if (clauses.Count == 0)
            {
                var defaultSince = DateTime.UtcNow.AddDays(-30).ToString("yyyy-MM-ddTHH:mm:ssZ");
                clauses.Add($"CreatedDateTime ge {defaultSince}");
            }

            var filter = string.Join(" and ", clauses);

            var query = new Dictionary<string, string?>
            {
                ["$filter"] = filter,
                ["$top"] = "1000",
                ["$orderby"] = "WorkTicketID,CreatedDateTime",
            };

            var body = await Client.SendAsync(
                "GET", "/WorkTicketVisitNotes", query, body: null,
                accessToken: accessToken, cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            var parsed = JsonNode.Parse(body);
            // Aspire returns either a bare array or an OData envelope { value: [...] };
            // accept both so this composition works regardless of which mode the
            // tenant exposes.
            JsonArray rows = parsed switch
            {
                JsonArray arr => arr,
                JsonObject obj when obj["value"] is JsonArray inner => inner,
                _ => new JsonArray(),
            };

            var csv = BuildCsv(rows, _webBaseUrl);

            return new JsonObject
            {
                ["filter"] = filter,
                ["rowCount"] = rows.Count,
                ["truncated"] = rows.Count >= 1000,
                ["webBaseUrl"] = _webBaseUrl,
                ["csv"] = csv,
            };
        }

        private static readonly string[] Columns =
        {
            "WorkTicketNumber",
            "WorkTicketID",
            "WorkTicketVisitID",
            "ScheduledDate",
            "CreatedDateTime",
            "CreatedByUserName",
            "RouteName",
            "IsPublic",
            "Note",
            "HasAttachments",
            "WorkTicketUrl",
        };

        // Aspire embeds inline photo references in the note body as
        // [Attachments][Attachment]<id>[/Attachment][/Attachments]. Replaced with a
        // plain [image] marker in the Note column (preserves positional context)
        // and surfaced as a boolean in HasAttachments. The raw AttachmentIDs aren't
        // useful in the report — the operator clicks WorkTicketUrl and views the
        // photo on the visit page in the Aspire UI.
        private static readonly Regex AttachmentMarker =
            new(@"\[Attachments\]\[Attachment\](\d+)\[/Attachment\]\[/Attachments\]",
                RegexOptions.Compiled);

        private static string BuildCsv(JsonArray rows, string webBaseUrl)
        {
            var sb = new StringBuilder();
            sb.AppendLine(string.Join(",", Columns));
            foreach (var node in rows)
            {
                if (node is not JsonObject row) continue;

                var rawNote = (row["Note"] as JsonValue)?.TryGetValue<string>(out var s) == true ? s : string.Empty;
                var (cleanedNote, photoIds) = ExtractPhotos(rawNote ?? string.Empty);
                var workTicketId = (row["WorkTicketID"] as JsonValue)?.ToString();
                var ticketUrl = !string.IsNullOrEmpty(workTicketId) && !string.IsNullOrEmpty(webBaseUrl)
                    ? $"{webBaseUrl}/app/worktickets/details/{workTicketId}"
                    : string.Empty;

                var values = Columns.Select(c => c switch
                {
                    "Note" => CsvField(JsonValue.Create(cleanedNote)),
                    "HasAttachments" => CsvField(JsonValue.Create(photoIds.Count > 0)),
                    "WorkTicketUrl" => CsvField(JsonValue.Create(ticketUrl)),
                    _ => CsvField(row[c]),
                });
                sb.AppendLine(string.Join(",", values));
            }
            return sb.ToString();
        }

        private static (string note, List<string> ids) ExtractPhotos(string note)
        {
            var ids = new List<string>();
            var cleaned = AttachmentMarker.Replace(note, m =>
            {
                ids.Add(m.Groups[1].Value);
                return "[image]";
            });
            return (cleaned, ids);
        }

        private static string CsvField(JsonNode? node)
        {
            if (node is null) return string.Empty;
            string raw = node switch
            {
                JsonValue v when v.TryGetValue<string>(out var s) => s ?? string.Empty,
                JsonValue v when v.TryGetValue<bool>(out var b) => b ? "true" : "false",
                JsonValue v when v.TryGetValue<long>(out var l) => l.ToString(CultureInfo.InvariantCulture),
                JsonValue v when v.TryGetValue<double>(out var d) => d.ToString(CultureInfo.InvariantCulture),
                _ => node.ToJsonString(),
            };

            // RFC 4180: wrap in quotes if the field contains a comma, quote, or newline;
            // double up internal quotes.
            if (raw.IndexOfAny(new[] { ',', '"', '\r', '\n' }) >= 0)
            {
                return "\"" + raw.Replace("\"", "\"\"") + "\"";
            }
            return raw;
        }
    }
}
