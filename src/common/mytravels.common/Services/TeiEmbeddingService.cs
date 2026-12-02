using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Flurl;
using Flurl.Http;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Newtonsoft.Json.Linq;
using mytravels.contract.Config;
using mytravels.contract.Constants;
using mytravels.contract.Interfaces;

namespace mytravels.common.Services
{
    /// <summary>
    /// Embeds text with BGE-M3 through a Text Embeddings Inference server (POST /embed). Vectors are requested
    /// normalised, so SOLR's cosine similarity and a dot product agree.
    /// Embeddings are cached in memory by a hash of the text. The index path re-embeds every field each time an
    /// index-solr message arrives, and most of that text has not changed since the last one, so the cache is what
    /// keeps the three indexing publishes per upload from costing three model calls per field.
    /// </summary>
    public class TeiEmbeddingService : IEmbeddingService
    {
        public const string ActivitySourceName = AnthropicSearchTermRewriter.ActivitySourceName;
        private static readonly ActivitySource _activitySource = new(ActivitySourceName);

        // TEI rejects client batches above its max_client_batch_size, which defaults to 32.
        private const int MaxBatchSize = 32;
        private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(30);
        private const string CacheKeyPrefix = "embedding:";

        private readonly EmbeddingConfig _config;
        private readonly IMemoryCache _cache;
        private readonly ILogger<TeiEmbeddingService> _logger;

        public TeiEmbeddingService(IOptions<EmbeddingConfig> options, IMemoryCache cache, ILogger<TeiEmbeddingService> logger)
        {
            _config = options?.Value ?? throw new ArgumentNullException(nameof(options));
            _cache = cache ?? throw new ArgumentNullException(nameof(cache));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        }

        public async Task<IReadOnlyList<float[]>> EmbedAsync(IReadOnlyList<string> texts, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(texts);
            if (texts.Count == 0) return Array.Empty<float[]>();

            using Activity activity = _activitySource.StartActivity("embedding");
            activity?.SetTag("embedding.count", texts.Count);

            var result = new float[texts.Count][];
            var misses = new List<int>();

            for (int i = 0; i < texts.Count; i++)
            {
                if (_cache.TryGetValue(CacheKey(texts[i]), out float[] cached))
                {
                    result[i] = cached;
                }
                else
                {
                    misses.Add(i);
                }
            }

            activity?.SetTag("embedding.cache_misses", misses.Count);

            for (int offset = 0; offset < misses.Count; offset += MaxBatchSize)
            {
                List<int> chunk = misses.Skip(offset).Take(MaxBatchSize).ToList();
                List<string> inputs = chunk.Select(i => texts[i]).ToList();

                List<float[]> vectors = await PostAsync(inputs, cancellationToken);

                for (int j = 0; j < chunk.Count; j++)
                {
                    result[chunk[j]] = vectors[j];
                    _cache.Set(CacheKey(texts[chunk[j]]), vectors[j], CacheTtl);
                }
            }

            return result;
        }

        private async Task<List<float[]>> PostAsync(List<string> inputs, CancellationToken cancellationToken)
        {
            // Plain JSON body: the inputs are user text (search terms, descriptions) and are never spliced into a URL.
            var payload = new { inputs, normalize = true, truncate = true };

            // Parsed with Newtonsoft explicitly, like SolrClient, so the result does not depend on Flurl's default serializer.
            string body = await _config.Url.AppendPathSegment("embed")
                .WithTimeout(TimeSpan.FromSeconds(_config.TimeoutSeconds <= 0 ? 30 : _config.TimeoutSeconds))
                .PostJsonAsync(payload, cancellationToken: cancellationToken)
                .ReceiveString();

            JArray response = JArray.Parse(body);

            if (response.Count != inputs.Count)
            {
                throw new InvalidOperationException($"The embedding server returned {response.Count} vector(s) for {inputs.Count} input(s).");
            }

            var vectors = new List<float[]>(response.Count);
            foreach (JToken item in response)
            {
                float[] vector = item.ToObject<float[]>() ?? throw new InvalidOperationException("The embedding server returned an empty vector.");

                if (vector.Length != VectorFields.Dimensions)
                {
                    // A mismatch would be rejected by SOLR at index time, so fail here with the real cause.
                    throw new InvalidOperationException($"Expected {VectorFields.Dimensions}-dimensional vectors but the embedding server returned {vector.Length}.");
                }

                vectors.Add(vector);
            }

            _logger.LogDebug("Embedded {Count} text(s).", inputs.Count);
            return vectors;
        }

        private static string CacheKey(string text) =>
            CacheKeyPrefix + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }
}
