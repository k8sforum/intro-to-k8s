namespace mytravels.contract.Constants;

/// <summary>
/// The dense vector fields SOLR stores per document: one vector per indexed text field, so a query can weigh
/// the address, the tags and the description separately. A field with no text has no vector.
/// </summary>
public static class VectorFields
{
    /// <summary>BGE-M3 dense output. Must match the vectorDimension of the field type in SolrIndexService.</summary>
    public const int Dimensions = 1024;

    public const string Address = "address_vector";
    public const string Tags = "tags_vector";
    public const string Description = "description_vector";
}
