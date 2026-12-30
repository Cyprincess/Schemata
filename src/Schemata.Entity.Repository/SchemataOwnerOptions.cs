namespace Schemata.Entity.Repository;

/// <summary>
///     Options governing the behavior of the owner advisors when
///     <see cref="IOwnerResolver{TEntity}" /> cannot resolve an owner.
/// </summary>
public sealed class SchemataOwnerOptions
{
    /// <summary>
    ///     Service key for the resolver of a previously authorized operation's owner.
    ///     A missing owner delegates to the unkeyed resolver.
    /// </summary>
    public const string OperationResolverKey = "Schemata.Repository.Owner.Operation";

    /// <summary>
    ///     Gets or sets the policy applied when the resolver returns <see langword="null" />
    ///     or an empty string. Defaults to <see cref="OnNullOwnerPolicy.Reject" /> so unowned
    ///     entities and unauthenticated queries fail closed.
    /// </summary>
    public OnNullOwnerPolicy OnNullOwner { get; set; } = OnNullOwnerPolicy.Reject;
}