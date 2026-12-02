namespace mytravels.contract.Interfaces;

/// <summary>
/// Turns text into a dense BGE-M3 vector (1024 dimensions, normalised so cosine similarity is a dot product).
/// Implementations may cache, but must return one vector per input, in input order, or throw.
/// </summary>
public interface IEmbeddingService
{
    Task<IReadOnlyList<float[]>> EmbedAsync(IReadOnlyList<string> texts, CancellationToken cancellationToken);
}
