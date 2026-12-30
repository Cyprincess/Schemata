using System.Threading;
using System.Threading.Tasks;
using Schemata.Security.Skeleton.Entities;
using Schemata.Security.Skeleton.Services;
using Schemata.Abstractions.Advisors;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Attributes;

namespace Schemata.Authorization.Foundation.Services;

/// <summary>
///     Prunes expired / revoked / consumed tokens via
///     <see cref="ITokenStore{TToken}" />.  Registered as an hourly cron
///     entry on <see cref="SchemataSchedulingOptions.Jobs" />.
/// </summary>
[ScheduledJob(JobKey)]
public sealed class TokenCleanupJob<TToken>(ITokenStore<TToken> tokens) : IScheduledJob
    where TToken : SchemataToken, new()
{
    /// <summary>Stable scheduler key persisted on token-cleanup job and execution rows.</summary>
    public const string JobKey = "schemata.authorization.token.cleanup";

    #region IScheduledJob Members

    public Task ExecuteAsync(JobContext context, AdviceContext advice, CancellationToken ct) {
        return tokens.PruneAsync(ct);
    }

    #endregion
}
