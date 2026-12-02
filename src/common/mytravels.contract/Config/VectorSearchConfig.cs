namespace mytravels.contract.Config
{
    /// <summary>
    /// Per-field cosine similarity cutoffs for vector search. A field contributes to a document only when its
    /// similarity to the query is at least that field's threshold. Bound from "VectorSearch" (VectorSearch__MinSimilarity__Address
    /// and so on). Changing a value needs a restart of api and mcp. See SPEC.md for how the defaults were calibrated.
    /// </summary>
    public class VectorSearchConfig
    {
        public MinSimilarityConfig MinSimilarity { get; set; } = new();

        public class MinSimilarityConfig
        {
            public double Address { get; set; } = 0.40;
            public double Tags { get; set; } = 0.40;
            public double Description { get; set; } = 0.40;
        }
    }
}
