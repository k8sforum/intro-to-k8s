namespace mytravels.contract.Config
{
    /// <summary>
    /// Where the BGE-M3 embedding server lives. The server is Hugging Face Text Embeddings Inference (TEI),
    /// which exposes POST /embed. Bound from the "Embeddings" section (Embeddings__Url in the environment).
    /// </summary>
    public class EmbeddingConfig
    {
        public string Url { get; set; } = "http://localhost:8082";
        public int TimeoutSeconds { get; set; } = 30;
    }
}
