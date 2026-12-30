using System.Security.Claims;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Resource;
using Schemata.Dispatch;
using Schemata.Resource.Integration.Tests.Fixtures;

namespace Schemata.Tests.ResourceTransport;

public sealed class ReturnRecord : ICanonicalName, IRequestIdentification, IRequestPrincipal, ICommand<ReturnedRecord>
{
    public string? Name { get; set; }
    public string? CanonicalName { get; set; }
    public string? RequestId { get; set; }

    [JsonIgnore]
    public ClaimsPrincipal? Principal { get; set; }
}

public sealed class ReturnedRecord : ICanonicalName, IChild
{
    public string? Name { get; set; }
    public string? CanonicalName { get; set; }
    public string? Parent { get; set; }
}

public interface IReturnRecordSource : ICanonicalName
{
    int Age { get; set; }
}

public sealed class ReturnRecordHandler<TContext, TSource>(IDbContextFactory<TContext> database)
    : IRequestHandler<ReturnRecord, ReturnedRecord>
    where TContext : DbContext
    where TSource : class, IReturnRecordSource
{
    public async Task<ReturnedRecord> HandleAsync(ReturnRecord request, AdviceContext ctx, CancellationToken ct = default) {
        await using var db = await database.CreateDbContextAsync(ct);
        var student = await db.Set<TSource>().SingleAsync(row => row.CanonicalName == request.CanonicalName, ct);
        var record = await db.Set<ParentedRecord>().SingleAsync(row => row.Note == "destination", ct);
        student.Age++;
        await db.SaveChangesAsync(ct);
        return new() { Name = record.Name, CanonicalName = record.CanonicalName, Parent = "parents/stale" };
    }
}
