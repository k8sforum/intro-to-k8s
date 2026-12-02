using Flurl.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using System.Globalization;
using mytravels.contract.Constants;
using mytravels.contract.Interfaces;
using mytravels.contract.Responses;
using mytravels.domain;

namespace mytravels.common.Services
{
    public class SolrIndexService : ISolrIndexService
    {
        // A DenseVectorField with cosine similarity. Vectors are normalised by the embedding server, so cosine and
        // dot product agree. Declared in EnsureSchemaAsync before any vector field that uses it.
        private const string VectorFieldType = "mytravels_vector_1024";

        /// <summary>
        /// The fields the app queries and reads back. Everything else about the collection is left to the
        /// configset SOLR ships with, so this is the single definition of the schema across all stages.
        /// Vector fields are not stored: nothing reads them back, and a default fl=* would otherwise return 1024
        /// floats per field on every search.
        /// </summary>
        private static readonly SolrField[] Fields =
        [
            new("poi_id", "pint", false),
            new("formatted_address", "text_general", false),
            new("tags", "text_general", true),
            new("tag_exact", "string", true),
            new("tag_ids", "pint", true),
            new("description", "text_general", false),
            new("date_taken", "pdate", false),
            new("date_created", "pdate", false),
            new("latitude", "pdouble", false),
            new("longitude", "pdouble", false),
            new("container", "string", false),
            new("original_file_name", "string", false),
            new("generated_blob_name", "string", false),
            new("image_resized", "boolean", false),
            new("correlation_id", "string", false),
            new(VectorFields.Address, VectorFieldType, false, Stored: false),
            new(VectorFields.Tags, VectorFieldType, false, Stored: false),
            new(VectorFields.Description, VectorFieldType, false, Stored: false)
        ];

        private readonly SolrClient _client;
        private readonly ICoreDbContext _context;
        private readonly IEmbeddingService _embeddings;
        private readonly ILogger<SolrIndexService> _logger;

        public SolrIndexService(SolrClient client, ICoreDbContext context, IEmbeddingService embeddings, ILogger<SolrIndexService> logger)
        {
            _client = client ?? throw new ArgumentNullException(nameof(client));
            _context = context ?? throw new ArgumentNullException(nameof(context));
            _embeddings = embeddings ?? throw new ArgumentNullException(nameof(embeddings));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        }

        public async Task IndexAsync(int pointOfInterestId, CancellationToken cancellationToken)
        {
            contract.Entities.PointOfInterest point = await _context.PointOfInterests
                .FirstOrDefaultAsync(x => x.Id == pointOfInterestId, cancellationToken);

            if (point is null)
            {
                throw new ArgumentException($"Could not find point with id: {pointOfInterestId}");
            }

            if (string.IsNullOrWhiteSpace(point.PointOfInterestKey))
            {
                _logger.LogWarning("Point {PointOfInterestId} has no PointOfInterestKey, skipping SOLR indexing.", pointOfInterestId);
                return;
            }

            // Index the newest row for the key rather than the row the message names. Replacing a photo
            // inserts a new row under the same key, so indexing the named row would let two messages
            // arriving out of order leave stale data behind.
            List<GetPointOfInterestResponse> rows = await _context.GetPointsOfInterestByKeyAsync(point.PointOfInterestKey, cancellationToken);

            if (rows.Count == 0)
            {
                _logger.LogWarning("No read-model rows for key {PointOfInterestKey}, skipping SOLR indexing.", point.PointOfInterestKey);
                return;
            }

            await IndexBatchAsync(rows, cancellationToken);
        }

        public async Task IndexBatchAsync(IEnumerable<GetPointOfInterestResponse> rows, CancellationToken cancellationToken)
        {
            List<Dictionary<string, object>> documents = rows
                .Where(row => !string.IsNullOrWhiteSpace(row.PointOfInterestKey))
                .GroupBy(row => row.PointOfInterestKey)
                .Select(group => ToDocument(group.Key, group))
                .ToList();

            if (documents.Count == 0) return;

            // Embedding comes before the update so that a failure writes nothing. A document is never stored
            // without the vectors its text implies, and the rethrow lets messaging retry and dead-letter the message.
            await AddVectorsAsync(documents, cancellationToken);

            await _client.UpdateAsync(documents, cancellationToken);
            _logger.LogInformation("Indexed {DocumentCount} document(s) into SOLR collection {Collection}.", documents.Count, _client.Config.Collection);
        }

        public async Task PurgeAsync(CancellationToken cancellationToken)
        {
            var payload = new Dictionary<string, object>
            {
                ["delete"] = new Dictionary<string, object> { ["query"] = "*:*" }
            };

            await _client.UpdateAsync(payload, cancellationToken);
            _logger.LogInformation("Purged SOLR collection {Collection}.", _client.Config.Collection);
        }

        public async Task EnsureSchemaAsync(CancellationToken cancellationToken)
        {
            await EnsureFieldTypesAsync(cancellationToken);

            HashSet<string> existing = await _client.GetSchemaFieldNamesAsync(cancellationToken);
            List<SolrField> missing = Fields.Where(field => !existing.Contains(field.Name)).ToList();

            if (missing.Count == 0)
            {
                _logger.LogInformation("SOLR schema for {Collection} is already up to date.", _client.Config.Collection);
                return;
            }

            foreach (SolrField field in missing)
            {
                var payload = new Dictionary<string, object>
                {
                    ["add-field"] = new Dictionary<string, object>
                    {
                        ["name"] = field.Name,
                        ["type"] = field.Type,
                        ["stored"] = field.Stored,
                        ["indexed"] = true,
                        ["multiValued"] = field.MultiValued,
                        ["required"] = false
                    }
                };

                try
                {
                    await _client.PostSchemaAsync(payload, cancellationToken);
                    _logger.LogInformation("Added SOLR field {Field} ({Type}).", field.Name, field.Type);
                }
                catch (FlurlHttpException ex)
                {
                    // A field that already exists is reported as a 400. Another instance racing us to the
                    // same schema is the expected cause, so log it and carry on rather than failing startup.
                    string body = await ex.GetResponseStringAsync();
                    _logger.LogWarning("Could not add SOLR field {Field}: {Response}", field.Name, body);
                }
            }
        }

        /// <summary>Declares the dense vector field type the vector fields use, before any of them is added.</summary>
        private async Task EnsureFieldTypesAsync(CancellationToken cancellationToken)
        {
            HashSet<string> existing = await _client.GetSchemaFieldTypeNamesAsync(cancellationToken);
            if (existing.Contains(VectorFieldType)) return;

            var payload = new Dictionary<string, object>
            {
                ["add-field-type"] = new Dictionary<string, object>
                {
                    ["name"] = VectorFieldType,
                    ["class"] = "solr.DenseVectorField",
                    ["vectorDimension"] = VectorFields.Dimensions,
                    ["similarityFunction"] = "cosine"
                }
            };

            try
            {
                await _client.PostSchemaAsync(payload, cancellationToken);
                _logger.LogInformation("Added SOLR field type {Type} ({Dimensions} dims, cosine).", VectorFieldType, VectorFields.Dimensions);
            }
            catch (FlurlHttpException ex)
            {
                string body = await ex.GetResponseStringAsync();
                _logger.LogWarning("Could not add SOLR field type {Type}: {Response}", VectorFieldType, body);
            }
        }

        /// <summary>
        /// Adds one vector per non-empty text field, embedding each distinct text once per call. A field whose text
        /// is empty gets no vector at all, and a SOLR update replaces the whole document, so that absence is real.
        /// </summary>
        private async Task AddVectorsAsync(List<Dictionary<string, object>> documents, CancellationToken cancellationToken)
        {
            var texts = new List<string>();
            var textIndexes = new Dictionary<string, int>(StringComparer.Ordinal);
            var targets = new List<(Dictionary<string, object> Document, string Field, int TextIndex)>();

            foreach (Dictionary<string, object> document in documents)
            {
                foreach ((string field, string text) in VectorTexts(document))
                {
                    if (!textIndexes.TryGetValue(text, out int index))
                    {
                        index = texts.Count;
                        textIndexes[text] = index;
                        texts.Add(text);
                    }

                    targets.Add((document, field, index));
                }
            }

            if (texts.Count == 0) return;

            IReadOnlyList<float[]> vectors = await _embeddings.EmbedAsync(texts, cancellationToken);

            foreach ((Dictionary<string, object> document, string field, int index) in targets)
            {
                document[field] = vectors[index];
            }
        }

        private static IEnumerable<(string Field, string Text)> VectorTexts(Dictionary<string, object> document)
        {
            if (document["formatted_address"] is string address && !string.IsNullOrWhiteSpace(address))
            {
                yield return (VectorFields.Address, address);
            }

            // Tags are embedded as one comma-separated string so the vector describes the set, not each label.
            if (document.TryGetValue("tags", out object tags) && tags is List<string> names && names.Count > 0)
            {
                yield return (VectorFields.Tags, string.Join(", ", names));
            }

            if (document["description"] is string description && !string.IsNullOrWhiteSpace(description))
            {
                yield return (VectorFields.Description, description);
            }
        }

        private static Dictionary<string, object> ToDocument(string pointOfInterestKey, IEnumerable<GetPointOfInterestResponse> rowsForKey)
        {
            List<GetPointOfInterestResponse> rows = rowsForKey.ToList();

            // Both indexing paths must agree on which row wins, or a rebuild would silently disagree with
            // the incremental path. spGetPointOfInterest() already applies this rule; applying it here too
            // means a batch straight from that procedure and a single incremental index converge.
            int latestPointOfInterestId = rows
                .OrderByDescending(row => row.DateCreated)
                .ThenByDescending(row => row.PointOfInterestId)
                .First()
                .PointOfInterestId;

            rows = rows.Where(row => row.PointOfInterestId == latestPointOfInterestId).ToList();
            GetPointOfInterestResponse first = rows[0];

            List<GetPointOfInterestResponse> tagged = rows
                .Where(row => row.TagId is not null && !string.IsNullOrWhiteSpace(row.TagName))
                .GroupBy(row => row.TagId.Value)
                .Select(group => group.First())
                .OrderBy(row => row.TagId)
                .ToList();

            var document = new Dictionary<string, object>
            {
                ["id"] = pointOfInterestKey,
                ["poi_id"] = first.PointOfInterestId,
                ["formatted_address"] = first.FormattedAddress ?? string.Empty,
                ["description"] = first.Description ?? string.Empty,
                ["date_created"] = FormatDate(first.DateCreated),
                ["latitude"] = first.Latitude,
                ["longitude"] = first.Longitude,
                ["container"] = first.Container ?? string.Empty,
                ["original_file_name"] = first.OriginalFileName ?? string.Empty,
                ["generated_blob_name"] = first.GeneratedBlobName ?? string.Empty,
                ["image_resized"] = first.ImageResized
            };

            // An add replaces the whole document, so a field left out here is genuinely absent afterwards.
            // Omitting nulls avoids sending a null SOLR would reject.
            if (first.DateTaken.HasValue) document["date_taken"] = FormatDate(first.DateTaken.Value);
            if (first.CorrelationId.HasValue) document["correlation_id"] = first.CorrelationId.Value.ToString();

            if (tagged.Count > 0)
            {
                // tags, tag_exact and tag_ids are written in the same order so the search side can pair a
                // tag name back up with the id it had in PostgreSQL.
                document["tags"] = tagged.Select(row => row.TagName).ToList();
                document["tag_exact"] = tagged.Select(row => row.TagName).ToList();
                document["tag_ids"] = tagged.Select(row => row.TagId.Value).ToList();
            }

            return document;
        }

        private static string FormatDate(DateTime value)
        {
            DateTime utc = value.Kind == DateTimeKind.Unspecified
                ? DateTime.SpecifyKind(value, DateTimeKind.Utc)
                : value.ToUniversalTime();

            return utc.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        }

        private sealed record SolrField(string Name, string Type, bool MultiValued, bool Stored = true);
    }
}
