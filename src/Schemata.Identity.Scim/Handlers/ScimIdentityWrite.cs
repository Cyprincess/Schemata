using System;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions.Exceptions;
using Schemata.Entity.Repository;
using Schemata.Scim;

namespace Schemata.Identity.Scim.Handlers;

internal static class ScimIdentityWrite
{
    public static Task ExecuteAsync(IUnitOfWork transaction, Func<Task> stage, CancellationToken ct) =>
        ExecuteAsync(transaction, async () => {
            await stage();
            return true;
        }, ct);

    public static Task<T> ExecuteAsync<T>(IUnitOfWork transaction, Func<Task<T>> stage, CancellationToken ct) =>
        GuardAsync(async () => {
            T result;
            try {
                result = await stage();
            } catch (AlreadyExistsException) {
                throw Uniqueness();
            }

            var rolledBack = false;
            transaction.AddRollbackSink(() => rolledBack = true);
            try {
                await transaction.CommitAsync(ct);
            } catch (AlreadyExistsException) when (rolledBack) {
                throw Uniqueness();
            }

            return result;
        });

    public static async Task<T> GuardAsync<T>(Func<Task<T>> operation) {
        try {
            return await operation();
        } catch (FormatException error) {
            throw new ScimProtocolException(400, ScimConstants.InvalidValue, error.Message);
        }
    }

    private static ScimProtocolException Uniqueness() =>
        new(409, ScimConstants.Uniqueness, "The write conflicts with an existing resource.");
}
