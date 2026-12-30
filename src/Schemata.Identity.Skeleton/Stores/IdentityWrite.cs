using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Schemata.Abstractions.Exceptions;
using Schemata.Common.Errors;
using Schemata.Entity.Repository;

namespace Schemata.Identity.Skeleton.Stores;

internal static class IdentityWrite
{
    public static async Task<IdentityResult> ExecuteAsync(
        IUnitOfWork transaction, Func<Task<IdentityResult>> stage, IdentityErrorDescriber errors, CancellationToken ct) {
        IdentityResult result;
        try {
            result = await stage();
        } catch (AbortedException error) when (SchemataResourceErrors.IsConditionalWriteConflict(error)) {
            await RollbackAsync(transaction, error);
            return IdentityResult.Failed(errors.ConcurrencyFailure());
        }

        if (result.Succeeded && !await CommitAsync(transaction, ct)) {
            return IdentityResult.Failed(errors.ConcurrencyFailure());
        }

        return result;
    }

    public static async Task<bool> CommitAsync(IUnitOfWork transaction, CancellationToken ct) {
        var rolledBack = false;
        transaction.AddRollbackSink(() => rolledBack = true);
        try {
            await transaction.CommitAsync(ct);
            return true;
        } catch (AbortedException error) when (rolledBack && SchemataResourceErrors.IsConditionalWriteConflict(error)) {
            return false;
        }
    }

    public static async Task RollbackAsync(IUnitOfWork transaction, AbortedException conflict) {
        try {
            await transaction.RollbackAsync(CancellationToken.None);
        } catch (Exception rollback) {
            throw new AggregateException(conflict, rollback);
        }
    }
}
