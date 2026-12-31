namespace Meshmakers.Octo.Backend.AssetRepositoryServices.DataTransferObjects.CkIndexStates;

/// <summary>
///     Which indexes the CK types of a tenant declare and whether the database holds them. The counts cover every selected
///     type, also the indexes the <c>state</c> filter leaves out of <see cref="Items" />.
/// </summary>
public class CkIndexStatesResponseDto
{
    /// <summary>
    ///     Number of selected types that were evaluated. Types of a model that is not <c>Available</c> are not evaluated.
    ///     0 when no evaluated type matches the model or the type of the request, so a misspelled name is not taken for a
    ///     tenant without a problem.
    /// </summary>
    public int EvaluatedTypeCount { get; set; }

    /// <summary>Number of declared indexes whose last build failed.</summary>
    public int FailedCount { get; set; }

    /// <summary>Number of declared indexes the database does not hold, without a recorded failure.</summary>
    public int MissingCount { get; set; }

    /// <summary>
    ///     Number of declared indexes whose state is not known because the indexes of a collection could not be read. An
    ///     index no collection needs is not counted.
    /// </summary>
    public int UnknownCount { get; set; }

    /// <summary>The declared indexes in the requested states, ordered by type.</summary>
    public List<CkIndexStateItemDto> Items { get; set; } = [];
}

/// <summary>An index a CK type declares, with its state over all collections that need it.</summary>
public class CkIndexStateItemDto
{
    /// <summary>The model of the type, for example <c>Energy-2.1.0</c>.</summary>
    public string CkModelId { get; set; } = string.Empty;

    /// <summary>The declaring type without versions, for example <c>Energy/MeteringPoint</c>.</summary>
    public string CkTypeId { get; set; } = string.Empty;

    /// <summary>
    ///     Name of the index in the database, or the name it gets when it is built; null when no collection needs it.
    /// </summary>
    public string? Name { get; set; }

    /// <summary>Kind of the index: <c>ascending</c>, <c>text</c>, <c>unique</c> or <c>uniqueNotDeleted</c>.</summary>
    public string IndexType { get; set; } = string.Empty;

    /// <summary>The attribute paths as the model declares them.</summary>
    public List<string> Fields { get; set; } = [];

    /// <summary>Whether the index prevents duplicates.</summary>
    public bool IsUnique { get; set; }

    /// <summary>
    ///     The worst state over the collections: <c>failed</c>, <c>missing</c> or <c>applied</c>; null when it cannot be
    ///     told (no collection stores the type, or the indexes of a collection could not be read).
    /// </summary>
    public string? State { get; set; }

    /// <summary>
    ///     Error of the last failed build, without entity values. For display only, never parse it. An applied index has
    ///     one when its rebuild into the current shape failed.
    /// </summary>
    public string? ErrorText { get; set; }

    /// <summary>When the state was recorded (UTC); null for a missing index.</summary>
    public DateTime? RecordedAt { get; set; }

    /// <summary>Number of collections that need the index.</summary>
    public int CollectionCount { get; set; }

    /// <summary>The collections where the index is not applied.</summary>
    public List<CkIndexStateCollectionDto> AffectedCollections { get; set; } = [];
}

/// <summary>State of a declared index in one collection.</summary>
public class CkIndexStateCollectionDto
{
    /// <summary>The MongoDB collection.</summary>
    public string CollectionName { get; set; } = string.Empty;

    /// <summary>Name of the index in the collection, or the name it gets when it is built.</summary>
    public string IndexName { get; set; } = string.Empty;

    /// <summary>See <see cref="CkIndexStateItemDto.State" />.</summary>
    public string? State { get; set; }

    /// <summary>See <see cref="CkIndexStateItemDto.ErrorText" />.</summary>
    public string? ErrorText { get; set; }

    /// <summary>See <see cref="CkIndexStateItemDto.RecordedAt" />.</summary>
    public DateTime? RecordedAt { get; set; }
}
