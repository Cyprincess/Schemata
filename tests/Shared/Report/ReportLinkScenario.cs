using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using LinqToDB;
using Schemata.Entity.Repository;
using Schemata.Tests;
using Schemata.Scheduling.Skeleton.Entities;
using Schemata.Abstractions.Linking;
using Schemata.Transport.Http.Linking;
using Xunit;
using Grpc.Core;
using ProtoBuf;
using ProtoBuf.Meta;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Resource;
using Schemata.Common;
using Schemata.Report.Skeleton.Entities;
using Schemata.Resource.Grpc.Runtime;
using Schemata.Transport.Grpc;
using Schemata.Transport.Grpc.Proto;

namespace Schemata.Report.Testing;

internal static class ReportLinkScenario
{
    internal static async Task<string> CreateAsync(HttpClient client, bool periodic) {
        var definition = JsonSerializer.Serialize(new {
            sources    = new[] { new { alias = "record", name = "source-records" } },
            selections = new[] { new { field = "value" } },
        });
        var response = await client.PostAsJsonAsync("/v1/reports", new {
            definition,
            source_kind   = 0,
            periodic,
            interval_ticks = periodic ? TimeSpan.FromDays(1).Ticks : (long?)null,
            schedule_kind = 0,
        });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        var created = await response.Content.ReadFromJsonAsync<JsonElement>();
        return created.GetProperty("name").GetString()!.Split('/').Last();
    }

    internal static async Task<string> SeedScheduleDecoysAsync(WebAppFactory factory, LinqToDbSchedulingDatabase? native, string name) {
        string expected;
        using (var scope = factory.Services.CreateScope()) {
            var key = $"report:reports/{name}";
            var repository = scope.ServiceProvider.GetRequiredService<IRepository<SchemataJob>>();
            var scheduleRows = await repository.ListAsync(rows => rows.Where(job => job.Key == key)).ToListAsync();
            expected = Assert.IsType<string>(Assert.Single(scheduleRows).CanonicalName);

            var decoys = new[] { key.ToUpperInvariant(), key + " ", null }.Select(value => {
                var id = Guid.NewGuid();
                return new SchemataJob { Uid = id, Name = id.ToString("N"), CanonicalName = $"jobs/{id:N}", Key = value };
            });
            if (native is not null) {
                await using var connection = native.Open();
                foreach (var decoy in decoys) await connection.InsertAsync(decoy);
            } else {
                var database = scope.ServiceProvider.GetRequiredService<TestDbContext>();
                database.Jobs.AddRange(decoys);
                await database.SaveChangesAsync();
            }
        }

        return expected;
    }
}
