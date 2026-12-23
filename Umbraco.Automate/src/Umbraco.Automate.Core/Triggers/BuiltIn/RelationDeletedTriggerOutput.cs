namespace Umbraco.Automate.Core.Triggers.BuiltIn;

/// <summary>
/// Output produced by the <see cref="RelationDeletedTrigger"/> for each deleted relation.
/// </summary>
public sealed class RelationDeletedTriggerOutput
{
    /// <summary>
    /// Gets the relation's ID.
    /// </summary>
    public int Id { get; init; }

    /// <summary>
    /// Gets the relation type's unique key.
    /// </summary>
    public Guid RelationTypeKey { get; init; }

    /// <summary>
    /// Gets the child entity's ID.
    /// </summary>
    public int ChildId { get; init; }

    /// <summary>
    /// Gets the child entity's unique key, or <c>null</c> when it could not be resolved
    /// (for example because the entity has been deleted as well).
    /// </summary>
    public Guid? ChildKey { get; init; }

    /// <summary>
    /// Gets the parent entity's ID.
    /// </summary>
    public int ParentId { get; init; }

    /// <summary>
    /// Gets the parent entity's unique key, or <c>null</c> when it could not be resolved
    /// (for example because the entity has been deleted as well).
    /// </summary>
    public Guid? ParentKey { get; init; }

    /// <summary>
    /// Gets the child entity's object type key.
    /// </summary>
    public Guid ChildObjectTypeKey { get; init; }

    /// <summary>
    /// Gets the parent entity's object type key.
    /// </summary>
    public Guid ParentObjectTypeKey { get; init; }

    /// <summary>
    /// Gets the comment associated with the relation.
    /// </summary>
    public string? Comment { get; init; }
}
