using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Newtonsoft.Json.Linq;
using System.Diagnostics;
using System.Globalization;
using mytravels.contract.Config;
using mytravels.contract.Constants;
using mytravels.contract.Dtos;
using mytravels.contract.Interfaces;
using mytravels.contract.Responses;

namespace mytravels.common.Services
{
    public class SolrSearchService : ISolrSearchService
    {
        // Boosts are query-time parameters, so relevance can be retuned without reindexing or a schema change.
        private const string QueryFields = "formatted_address^5 tags^3 description^1";

        // Vector search weights mirror the keyword boosts above, so a match on the address counts for the most.
        private const double AddressWeight = 5;
        private const double TagsWeight = 3;
        private const double DescriptionWeight = 1;

        // Embedding plus the vector query share one budget. Past it the search falls back to keyword search.
        private static readonly TimeSpan VectorBudget = TimeSpan.FromSeconds(2);

        // Rewritten searches target each half of the term at its own fields. The text itself is never spliced into
        // query syntax: it travels in the loc/kw parameters and is pulled in by v=$loc / v=$kw, and uf=-* stops
        // edismax honouring field:value syntax inside it. mm=100% makes every token of the place name match
        // (so "cape town" does not match every "town"); mm=1 lets any one keyword match.
        private const string LocationQuery = "{!edismax qf=formatted_address^5 mm=100% uf=-* v=$loc}";
        private const string KeywordQuery = "{!edismax qf='tags^3 description^1' mm=1 uf=-* v=$kw}";

        // Every search writes one line under this event id, so rewritten searches can be evaluated against the
        // term they came from: grep the api (or mcp) log for "SOLR search" and every field needed is on that line.
        private static readonly EventId SearchExecuted = new(1001, "SolrSearchExecuted");
        private const int LoggedResultIds = 10;

        // Which query produced the results. "both" requires the location AND the keywords; "relaxed" is the OR
        // it falls back to when "both" found nothing; "location" and "keywords" are rewrites with only one half.
        private const string RawStrategy = "raw";
        private const string LocationStrategy = "location";
        private const string KeywordsStrategy = "keywords";
        private const string BothStrategy = "both";
        private const string RelaxedStrategy = "relaxed";

        // Vector strategies. "vector" embeds the raw term against all three vector fields; "vector-rewritten" embeds
        // the location and keywords separately. "vector-fallback" is a vector search that failed or ran out of budget,
        // answered by the keyword search instead.
        private const string VectorStrategy = "vector";
        private const string VectorRewrittenStrategy = "vector-rewritten";
        private const string VectorFallbackStrategy = "vector-fallback";

        // Parameter names that carry a query vector. They are redacted from the search log: a vector is 1024 floats.
        private static readonly HashSet<string> VectorParameterNames = ["vector", "location_vector", "keyword_vector"];

        private readonly SolrClient _client;
        private readonly IEmbeddingService _embeddings;
        private readonly VectorSearchConfig _vectorConfig;
        private readonly ILogger<SolrSearchService> _logger;

        public SolrSearchService(SolrClient client, IEmbeddingService embeddings, IOptions<VectorSearchConfig> vectorOptions, ILogger<SolrSearchService> logger)
        {
            _client = client ?? throw new ArgumentNullException(nameof(client));
            _embeddings = embeddings ?? throw new ArgumentNullException(nameof(embeddings));
            _vectorConfig = vectorOptions?.Value ?? throw new ArgumentNullException(nameof(vectorOptions));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        }

        public async Task<List<GetPointOfInterestResponse>> SearchAsync(SolrSearchQuery query, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(query);

            long started = Stopwatch.GetTimestamp();

            SolrQueryRun run = query.VectorSearch && !string.IsNullOrWhiteSpace(query.Term)
                ? await SearchByVectorAsync(query, cancellationToken)
                : await SearchByKeywordAsync(query, cancellationToken);

            LogSearch(query, run, Stopwatch.GetElapsedTime(started));

            JToken documents = run.Response["response"]?["docs"];

            if (documents is null)
            {
                _logger.LogWarning("SOLR returned no response body for term '{Term}'.", query.Term);
                return new List<GetPointOfInterestResponse>();
            }

            var results = new List<GetPointOfInterestResponse>();
            int rowId = 1;

            foreach (JToken document in documents)
            {
                results.AddRange(Expand(document, ref rowId));
            }

            return results;
        }

        public async Task<List<string>> GetTopTagsAsync(int limit, CancellationToken cancellationToken)
        {
            // Facet on tag_exact rather than tags: tags is tokenised, so its facet would return tokens, not tag names.
            List<KeyValuePair<string, string>> parameters =
            [
                new("q", "*:*"),
                new("rows", "0"),
                new("facet", "true"),
                new("facet.field", "tag_exact"),
                new("facet.limit", (limit <= 0 ? 100 : limit).ToString(CultureInfo.InvariantCulture)),
                new("facet.mincount", "1"),
                new("facet.sort", "count"),
                new("wt", "json")
            ];

            JObject response = await _client.SelectAsync(parameters, cancellationToken);

            // json.nl defaults to "flat": ["beach", 12, "ocean", 9, ...], so the names sit at the even indexes.
            if (response["facet_counts"]?["facet_fields"]?["tag_exact"] is not JArray counts)
            {
                return new List<string>();
            }

            var tags = new List<string>();
            for (int i = 0; i < counts.Count; i += 2)
            {
                string name = counts[i]?.ToString();
                if (!string.IsNullOrWhiteSpace(name)) tags.Add(name);
            }

            return tags;
        }

        private Task<SolrQueryRun> SearchByKeywordAsync(SolrSearchQuery query, CancellationToken cancellationToken) =>
            query.Rewrite is { } rewrite && HasContent(rewrite)
                ? SearchRewrittenAsync(query, rewrite, cancellationToken)
                : RunAsync(RawStrategy, RawTermParameters(query), cancellationToken);

        /// <summary>
        /// Embeds the term (or the rewritten location and keywords) and runs a pure vector query. A document
        /// matches only if a vector field clears that field's cutoff. An empty result is returned as it is: no
        /// keyword fallback and no relaxed retry. Only a failure or an exhausted budget falls back to keyword search.
        /// </summary>
        private async Task<SolrQueryRun> SearchByVectorAsync(SolrSearchQuery query, CancellationToken cancellationToken)
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            budget.CancelAfter(VectorBudget);

            try
            {
                return await RunVectorAsync(query, budget.Token);
            }
            catch (Exception ex) when (cancellationToken.IsCancellationRequested)
            {
                // The caller gave up (the search box aborts on every keystroke): not a vector failure, so no keyword
                // fallback. Flurl wraps the cancellation in a FlurlHttpException, hence the filter on the token rather
                // than on the exception type.
                throw new OperationCanceledException("The search was cancelled by the caller.", ex, cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Vector search failed or exceeded {BudgetMs}ms for '{Term}'; searching by keyword instead.",
                    VectorBudget.TotalMilliseconds, query.Term);

                return (await SearchByKeywordAsync(query, cancellationToken)) with { Strategy = VectorFallbackStrategy };
            }
        }

        private async Task<SolrQueryRun> RunVectorAsync(SolrSearchQuery query, CancellationToken cancellationToken)
        {
            SearchTermRewrite rewrite = query.Rewrite is { } candidate && HasContent(candidate) ? candidate : null;

            // Embed everything in one call. Location and keywords are separate texts so each embeds on its own.
            var texts = new List<string>();
            int locationIndex = -1;
            int keywordIndex = -1;

            if (rewrite is null)
            {
                texts.Add(query.Term.Trim());
            }
            else
            {
                if (HasLocation(rewrite))
                {
                    locationIndex = texts.Count;
                    texts.Add(rewrite.Location.Trim());
                }

                if (HasKeywords(rewrite))
                {
                    keywordIndex = texts.Count;
                    texts.Add(string.Join(' ', rewrite.Keywords.Where(k => !string.IsNullOrWhiteSpace(k))));
                }
            }

            IReadOnlyList<float[]> vectors = await _embeddings.EmbedAsync(texts, cancellationToken);

            var parameters = new List<KeyValuePair<string, string>>();
            string q;
            string detail;

            if (rewrite is null)
            {
                // Raw term: OR across all three fields, each boosted and gated by its own cutoff.
                AddSimilarityClause(parameters, "address", VectorFields.Address, AddressWeight, _vectorConfig.MinSimilarity.Address, "vector");
                AddSimilarityClause(parameters, "tags", VectorFields.Tags, TagsWeight, _vectorConfig.MinSimilarity.Tags, "vector");
                AddSimilarityClause(parameters, "description", VectorFields.Description, DescriptionWeight, _vectorConfig.MinSimilarity.Description, "vector");
                parameters.Add(new("vector", VectorLiteral(vectors[0])));
                q = "{!bool should=$address should=$tags should=$description}";
                detail = $"{VectorFields.Address}, {VectorFields.Tags}, {VectorFields.Description} from term";
            }
            else
            {
                var must = new List<string>();

                if (locationIndex >= 0)
                {
                    // Location is matched against the address only.
                    AddSimilarityClause(parameters, "address", VectorFields.Address, AddressWeight, _vectorConfig.MinSimilarity.Address, "location_vector");
                    parameters.Add(new("location_vector", VectorLiteral(vectors[locationIndex])));
                    must.Add("$address");
                }

                if (keywordIndex >= 0)
                {
                    // Keywords are matched against the tags and the description, never the address.
                    AddSimilarityClause(parameters, "tags", VectorFields.Tags, TagsWeight, _vectorConfig.MinSimilarity.Tags, "keyword_vector");
                    AddSimilarityClause(parameters, "description", VectorFields.Description, DescriptionWeight, _vectorConfig.MinSimilarity.Description, "keyword_vector");
                    parameters.Add(new("keyword_vector", VectorLiteral(vectors[keywordIndex])));
                    parameters.Add(new("keywords", "{!bool should=$tags should=$description}"));
                    must.Add("$keywords");
                }

                // Both halves must match, as in the keyword "both" strategy. Unlike that strategy there is no relaxed retry.
                q = "{!bool " + string.Join(' ', must.Select(m => "must=" + m)) + "}";
                detail = string.Join(", ", new[]
                {
                    locationIndex >= 0 ? $"{VectorFields.Address} from location" : null,
                    keywordIndex >= 0 ? $"{VectorFields.Tags}, {VectorFields.Description} from keywords" : null
                }.Where(d => d is not null));
            }

            parameters.Insert(0, new("q", q));
            parameters.AddRange(SimilarityFieldParameters(rewrite, locationIndex >= 0, keywordIndex >= 0));

            string strategy = rewrite is null ? VectorStrategy : VectorRewrittenStrategy;
            List<KeyValuePair<string, string>> paged = WithPaging(query, parameters);
            return await RunAsync(strategy, paged, cancellationToken, detail);
        }

        /// <summary>
        /// One boosted similarity clause. <c>name</c> is the boosted clause (a boost of the similarity clause),
        /// <c>name_sim</c> is the vectorSimilarity query that keeps only documents at or above the cutoff.
        /// The query vector is referenced by name, so it appears once in the parameters and never in the query text.
        /// <paramref name="cosineMinimum"/> is a cosine similarity, the unit the cutoffs are calibrated in. SOLR's
        /// cosine score is shifted to (1 + cos) / 2 so it is never negative, so the cutoff is converted to that scale here.
        /// Passing a cosine straight through would let nearly every document clear a 0.4 cutoff.
        /// </summary>
        private static void AddSimilarityClause(List<KeyValuePair<string, string>> parameters, string name, string field, double weight, double cosineMinimum, string vectorParameter)
        {
            double solrMinimum = CosineToSolrScore(cosineMinimum);

            parameters.Add(new(name, "{!boost b=" + weight.ToString(CultureInfo.InvariantCulture) + " v=$" + name + "_sim}"));
            parameters.Add(new(name + "_sim",
                "{!vectorSimilarity f=" + field + " minReturn=" + solrMinimum.ToString("R", CultureInfo.InvariantCulture) + " v=$" + vectorParameter + "}"));
        }

        /// <summary>Maps a cosine similarity onto the score SOLR's cosine similarity function reports.</summary>
        internal static double CosineToSolrScore(double cosine) => (1 + cosine) / 2;

        /// <summary>The inverse of <see cref="CosineToSolrScore"/>, for logging per-field scores as cosines.</summary>
        internal static double SolrScoreToCosine(double score) => 2 * score - 1;

        /// <summary>
        /// Unboosted similarity of each field, returned per document so a search can be calibrated and debugged from
        /// the log. A document that fell below its cutoff reports 0 for that field, which is what kept it out.
        /// </summary>
        private static IEnumerable<KeyValuePair<string, string>> SimilarityFieldParameters(SearchTermRewrite rewrite, bool hasLocation, bool hasKeywords)
        {
            bool all = rewrite is null;
            var fl = new List<string> { "*", "score" };

            if (all || hasLocation) fl.Add("address_similarity:query($address_sim)");
            if (all || hasKeywords)
            {
                fl.Add("tags_similarity:query($tags_sim)");
                fl.Add("description_similarity:query($description_sim)");
            }

            yield return new("fl", string.Join(',', fl));
        }

        private static string VectorLiteral(float[] vector) =>
            "[" + string.Join(',', vector.Select(component => component.ToString("R", CultureInfo.InvariantCulture))) + "]";

        private static List<KeyValuePair<string, string>> RawTermParameters(SolrSearchQuery query) =>
            WithPaging(query,
            [
                new("q", string.IsNullOrWhiteSpace(query.Term) ? "*:*" : query.Term),
                new("defType", "edismax"),
                new("qf", QueryFields)
            ]);

        /// <summary>
        /// Searches a rewritten term. With both a location and keywords it first asks for photos matching both
        /// (beaches in Cape Town), because the map draws every hit regardless of rank and an OR would put a pin
        /// on every beach anywhere plus every Cape Town photo. Only if that finds nothing does it relax to an OR
        /// with the location boosted, so an over-specific rewrite still returns the closest matches.
        /// </summary>
        private async Task<SolrQueryRun> SearchRewrittenAsync(SolrSearchQuery query, SearchTermRewrite rewrite, CancellationToken cancellationToken)
        {
            string strategy = (HasLocation(rewrite), HasKeywords(rewrite)) switch
            {
                (true, true) => BothStrategy,
                (true, false) => LocationStrategy,
                _ => KeywordsStrategy
            };

            SolrQueryRun run = await RunAsync(strategy, RewrittenParameters(query, rewrite, requireBoth: true), cancellationToken);

            if (strategy != BothStrategy || NumFound(run.Response) > 0)
            {
                return run;
            }

            // Logged as strategy "relaxed" by LogSearch, which is how an empty "both" shows up in the search log.
            return await RunAsync(RelaxedStrategy, RewrittenParameters(query, rewrite, requireBoth: false), cancellationToken);
        }

        private async Task<SolrQueryRun> RunAsync(string strategy, List<KeyValuePair<string, string>> parameters, CancellationToken cancellationToken, string vectorDetail = null) =>
            new(strategy, parameters, await _client.SelectAsync(parameters, cancellationToken), vectorDetail);

        /// <summary>
        /// One line per search with everything an evaluation needs: the original term, whether a rewrite was asked
        /// for, the location and keywords it produced, which query ran, what it found, and the exact parameters
        /// sent, URL-encoded so they replay as-is against <c>/solr/{collection}/select?</c>. A rewritten search can
        /// be compared with its raw term by replaying the term (strategy "raw" is just q=term over every field).
        /// </summary>
        private void LogSearch(SolrSearchQuery query, SolrQueryRun run, TimeSpan elapsed)
        {
            // The map's list is a term-less q=*:* that it polls every few seconds; only real searches are worth reading.
            LogLevel level = string.IsNullOrWhiteSpace(query.Term) ? LogLevel.Debug : LogLevel.Information;
            if (!_logger.IsEnabled(level)) return;

            bool vector = run.Strategy is VectorStrategy or VectorRewrittenStrategy;
            SearchTermRewrite rewrite = run.Strategy is RawStrategy or VectorStrategy ? null : query.Rewrite;
            long numFound = NumFound(run.Response);
            JArray documents = run.Response["response"]?["docs"] as JArray;

            string topIds = documents is null
                ? string.Empty
                : string.Join(", ", documents.Take(LoggedResultIds).Select(document => document["poi_id"]?.ToString()));

            // Per-field similarity of the top hits, so a cutoff can be judged from the log. "-" means the field has
            // no similarity on that document (no text, or the search did not query it).
            string topScores = documents is null || !vector
                ? string.Empty
                : string.Join("; ", documents.Take(LoggedResultIds).Select(document =>
                    $"{document["poi_id"]} score={Score(document, "score")} address={Cosine(document, "address_similarity")} " +
                    $"tags={Cosine(document, "tags_similarity")} description={Cosine(document, "description_similarity")}"));

            string thresholds = vector
                ? $"address={Score(_vectorConfig.MinSimilarity.Address)} tags={Score(_vectorConfig.MinSimilarity.Tags)} description={Score(_vectorConfig.MinSimilarity.Description)}"
                : string.Empty;

            // An empty vector result is valid, but it has to stand out in the log from an ordinary empty keyword search.
            string result = vector && numFound == 0 ? " NO_HITS" : string.Empty;

            string parameters = string.Join('&', run.Parameters.Select(parameter =>
                $"{Uri.EscapeDataString(parameter.Key)}={Uri.EscapeDataString(VectorParameterNames.Contains(parameter.Key) ? "redacted" : parameter.Value ?? string.Empty)}"));

            _logger.Log(
                level,
                SearchExecuted,
                "SOLR search {Strategy} in {ElapsedMs}ms: '{Term}' rewriteRequested={RewriteRequested} location={Location} keywords=[{Keywords}] vectorFields=[{VectorFields}] thresholds=[{Thresholds}] -> numFound={NumFound}{Result} topIds=[{TopIds}] topScores=[{TopScores}] params={Parameters}",
                run.Strategy,
                (long)elapsed.TotalMilliseconds,
                query.Term,
                query.RewriteTerm,
                rewrite?.Location,
                rewrite is null ? string.Empty : string.Join(", ", rewrite.Keywords),
                run.VectorDetail ?? string.Empty,
                thresholds,
                numFound,
                result,
                topIds,
                topScores,
                parameters);
        }

        /// <summary>
        /// The SOLR request whose response a search returns, kept so <see cref="LogSearch"/> can record it.
        /// VectorDetail names the vector fields a vector run queried (null for keyword runs).
        /// </summary>
        private sealed record SolrQueryRun(string Strategy, List<KeyValuePair<string, string>> Parameters, JObject Response, string VectorDetail = null);

        private static List<KeyValuePair<string, string>> RewrittenParameters(SolrSearchQuery query, SearchTermRewrite rewrite, bool requireBoth)
        {
            bool hasLocation = HasLocation(rewrite);
            bool hasKeywords = HasKeywords(rewrite);

            string q = (hasLocation, hasKeywords) switch
            {
                (true, true) when requireBoth => "{!bool must=$locq must=$kwq}",
                (true, true) => "{!bool should=$locq should=$kwq}",
                (true, false) => LocationQuery,
                _ => KeywordQuery
            };

            // No defType here, unlike RawTermParameters: Solr only honours a leading {!...} in q under the default
            // lucene parser, so setting defType=edismax would make it search for the local-params text literally.
            List<KeyValuePair<string, string>> parameters = [new("q", q)];

            if (hasLocation)
            {
                parameters.Add(new("locq", LocationQuery));
                parameters.Add(new("loc", rewrite.Location.Trim()));
            }

            if (hasKeywords)
            {
                parameters.Add(new("kwq", KeywordQuery));
                parameters.Add(new("kw", string.Join(' ', rewrite.Keywords.Where(k => !string.IsNullOrWhiteSpace(k)))));
            }

            return WithPaging(query, parameters);
        }

        private static List<KeyValuePair<string, string>> WithPaging(SolrSearchQuery query, List<KeyValuePair<string, string>> parameters)
        {
            parameters.Add(new("rows", (query.Rows <= 0 ? 100 : query.Rows).ToString(CultureInfo.InvariantCulture)));
            parameters.Add(new("start", (query.Start < 0 ? 0 : query.Start).ToString(CultureInfo.InvariantCulture)));
            parameters.Add(new("wt", "json"));
            return parameters;
        }

        private static bool HasContent(SearchTermRewrite rewrite) => HasLocation(rewrite) || HasKeywords(rewrite);

        private static bool HasLocation(SearchTermRewrite rewrite) => !string.IsNullOrWhiteSpace(rewrite.Location);

        private static bool HasKeywords(SearchTermRewrite rewrite) =>
            rewrite.Keywords is { } keywords && keywords.Any(k => !string.IsNullOrWhiteSpace(k));

        private static long NumFound(JObject response) => response["response"]?["numFound"]?.Value<long>() ?? 0;

        /// <summary>A per-field similarity from SOLR, logged as a cosine so it reads against the configured cutoffs.</summary>
        private static string Cosine(JToken document, string field) =>
            document[field]?.Value<double?>() is { } value
                ? SolrScoreToCosine(value).ToString("0.000", CultureInfo.InvariantCulture)
                : "-";

        private static string Score(JToken document, string field) =>
            document[field]?.Value<double?>() is { } value ? value.ToString("0.000", CultureInfo.InvariantCulture) : "-";

        private static string Score(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);

        /// <summary>
        /// Turns one SOLR document into one response row per tag, or a single row with a null tag when the
        /// document carries none - the exact shape spGetPointOfInterest() produces.
        /// </summary>
        private static IEnumerable<GetPointOfInterestResponse> Expand(JToken document, ref int rowId)
        {
            List<string> tagNames = ReadArray(document, "tags");
            List<string> tagIds = ReadArray(document, "tag_ids");

            var rows = new List<GetPointOfInterestResponse>();
            int tagCount = Math.Min(tagNames.Count, tagIds.Count);

            if (tagCount == 0)
            {
                rows.Add(MapRow(document, rowId++, null, null));
                return rows;
            }

            for (int i = 0; i < tagCount; i++)
            {
                int? tagId = int.TryParse(tagIds[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) ? parsed : null;
                rows.Add(MapRow(document, rowId++, tagId, tagNames[i]));
            }

            return rows;
        }

        private static GetPointOfInterestResponse MapRow(JToken document, int rowId, int? tagId, string tagName)
        {
            return new GetPointOfInterestResponse
            {
                // RowId is the EF key of this type, so it has to stay unique across the whole result set.
                RowId = rowId,
                PointOfInterestId = document["poi_id"]?.Value<int>() ?? 0,
                Container = document["container"]?.ToString(),
                OriginalFileName = document["original_file_name"]?.ToString(),
                GeneratedBlobName = document["generated_blob_name"]?.ToString(),
                Latitude = document["latitude"]?.Value<double>() ?? 0,
                Longitude = document["longitude"]?.Value<double>() ?? 0,
                DateCreated = ParseDate(document["date_created"]) ?? default,
                DateTaken = ParseDate(document["date_taken"]),
                FormattedAddress = document["formatted_address"]?.ToString(),
                Description = document["description"]?.ToString(),
                ImageResized = document["image_resized"]?.Value<bool>() ?? false,
                PointOfInterestKey = document["id"]?.ToString(),
                CorrelationId = Guid.TryParse(document["correlation_id"]?.ToString(), out Guid correlationId) ? correlationId : null,
                TagId = tagId,
                TagName = tagName
            };
        }

        /// <summary>Parses a SOLR date, always landing on a UTC DateTime as PostgreSQL used to return.</summary>
        private static DateTime? ParseDate(JToken value)
        {
            string raw = value?.ToString();
            if (string.IsNullOrWhiteSpace(raw)) return null;

            return DateTime.TryParse(
                raw,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
                out DateTime parsed)
                ? parsed
                : null;
        }

        private static List<string> ReadArray(JToken document, string field)
        {
            JToken value = document[field];

            if (value is JArray array)
            {
                return array.Select(item => item?.ToString()).Where(item => item is not null).ToList();
            }

            return value is null ? new List<string>() : new List<string> { value.ToString() };
        }
    }
}
