using System;
using System.Linq;
using Microsoft.AspNetCore.Builder;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Resource;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Expressions.Aip;
using Schemata.Expressions.Cel;
using Schemata.Expressions.Order;
using Schemata.Insight.Foundation;
using Schemata.Insight.Foundation.Drivers;
using Schemata.Insight.Integration.Tests.Fixtures;
using Schemata.Insight.Http.Integration.Tests.Fixtures;
using Schemata.Insight.Skeleton.Entities;

var options = new WebApplicationOptions { Args = args };

var builder = WebApplication.CreateBuilder(options);
var connectionString = builder.Configuration["SqliteConnectionString"] ?? "Data Source=:memory:";
using var connection = new SqliteConnection(connectionString);
connection.Open();


var customSource = builder.Environment.EnvironmentName == "CustomSource";
var canonicalWire = builder.Environment.EnvironmentName == "CanonicalWire";

builder.UseSchemata(schema => {
    var insight = customSource ? schema.UseInsight<TransportSource>() : schema.UseInsight();
    ConfigureInsight(insight);

    void ConfigureInsight(SchemataInsightBuilder i) {
        i.WithTotalSize(TotalSizeMode.Exact);
        if (builder.Environment.EnvironmentName == "Authenticated") {
            i.WithAuthentication("InsightTest");
        } else if (builder.Environment.EnvironmentName == "DefaultAuthenticated") {
            i.WithAuthentication();
        }

        i.AddRepositorySource<Student, StudentQuery>("students", s => new StudentQuery { FullName = s.FullName, Age = s.Age })
         .AddRepositorySource<Customer, CustomerQuery>("customers", c => new CustomerQuery { FullName = c.FullName,
             Orders = c.Orders.Select(o => new OrderQuery { Number = o.Number, Status = o.Status, Amount = o.Amount, Placed = o.Placed }).ToList() })
         .AddRepositorySource<Order, OrderQuery>("orders", o => new OrderQuery { Number = o.Number, Status = o.Status, Amount = o.Amount, Placed = o.Placed })
         .AddRepositorySource<Purchase, PurchaseQuery>("purchases", p => new PurchaseQuery { BuyerId = p.BuyerId, Amount = p.Amount, Status = p.Status })
         .AddSourceDriver<RepositoryDriver>(RepositoryDriver.DriverName);
        i.AddRepositorySource<Customer, ProtectedQuery>("protected", c => new ProtectedQuery {
            Label = c.FullName,
            Years = c.Orders.Count,
            Secret = c.Orders.Count,
            String = c.FullName,
            Children = c.Orders.OrderBy(o => o.Number).Select(o => new ProtectedChild {
                Number = o.Number, Secret = o.Status,
                Detail = new ProtectedDetail { Label = o.Status, Secret = o.Status },
            }).ToList(),
        });
        if (canonicalWire) {
            var orders = new System.Collections.Generic.List<WireOrderQuery> {
                new() { Status = "paid", Amount = 100, Meta = new() { ["code"] = "Z" } },
                new() { Status = "paid", Amount = 200, Meta = new() { ["code"] = "A" } },
            };
            i.AddRepositorySource<Buyer, WireBuyerQuery>("buyers", buyer => new() {
                Id = buyer.Id, FullName = buyer.FullName, Secret = buyer.FullName, Orders = orders,
            });
            i.AddRepositorySource<Buyer, ValueQuery>("values", buyer => ValueQuery.From(buyer.Id));
        } else {
            i.AddRepositorySource<Buyer, BuyerQuery>("buyers", buyer => new() { Id = buyer.Id, FullName = buyer.FullName });
        }
    }

    if (canonicalWire) {
        insight.UseAip().UseCel();
    } else {
        insight.UseAip(entry => entry.Filtering = Schemata.Expressions.Skeleton.FilteringMode.Residual)
               .UseCel(entry => entry.Filtering = Schemata.Expressions.Skeleton.FilteringMode.Residual);
    }
    insight.UseOrdering();
    insight.UseDatabaseCatalog();
    insight.MapHttp();
    schema.UseAuthentication((Microsoft.AspNetCore.Authentication.AuthenticationBuilder _) => { });

    schema.Services.AddDbContextFactory<TestDbContext>(opts => {
        opts.UseSqlite(connection);
        opts.ReplaceService<IModelCustomizer, SchemataModelCustomizer>();
    });
    schema.Services.AddRepository<Student, EfCoreRepository<TestDbContext, Student>>();
    schema.Services.AddRepository<Customer, EfCoreRepository<TestDbContext, Customer>>();
    schema.Services.AddRepository<Order, EfCoreRepository<TestDbContext, Order>>();
    schema.Services.AddRepository<Buyer, EfCoreRepository<TestDbContext, Buyer>>();
    schema.Services.AddRepository<Purchase, EfCoreRepository<TestDbContext, Purchase>>();
    if (customSource) {
        schema.Services.AddRepository<TransportSource, EfCoreRepository<TestDbContext, TransportSource>>();
    } else {
        schema.Services.AddRepository<SchemataInsightSource, EfCoreRepository<TestDbContext, SchemataInsightSource>>();
    }
});

var app = builder.Build();

if (builder.Configuration["Test:DispatchClient"] != "true") {
    using var scope = app.Services.CreateScope();
    var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<TestDbContext>>();
    using var context = factory.CreateDbContext();
    context.Database.EnsureCreated();
    context.Students.AddRange(
        new Student { Uid = Guid.NewGuid(), Name = "ada", FullName = "Ada", Age = 36 },
        new Student { Uid = Guid.NewGuid(), Name = "bob", FullName = "Bob", Age = 19 },
        new Student { Uid = Guid.NewGuid(), Name = "cleo", FullName = "Cleo", Age = 24 });

    context.Customers.Add(new() {
        Uid      = Guid.NewGuid(),
        Name     = "ada",
        FullName = "Ada",
        Orders = [
            new() { Uid = Guid.NewGuid(), Number = 1, Status = "paid", Amount = 100, Placed = 3 },
            new() { Uid = Guid.NewGuid(), Number = 2, Status = "open", Amount = 999, Placed = 2 },
            new() { Uid = Guid.NewGuid(), Number = 3, Status = "paid", Amount = 200, Placed = 5 },
            new() { Uid = Guid.NewGuid(), Number = 4, Status = "paid", Amount = 50, Placed = 1 },
        ],
    });

    context.Buyers.AddRange(
        new Buyer { Uid = Guid.NewGuid(), Id = 1, FullName = "Ada" },
        new Buyer { Uid = Guid.NewGuid(), Id = 2, FullName = "Bob" });
    context.Purchases.AddRange(
        new Purchase { Uid = Guid.NewGuid(), BuyerId = 1, Amount = 100, Status = "paid" },
        new Purchase { Uid = Guid.NewGuid(), BuyerId = 1, Amount = 50, Status = "open" },
        new Purchase { Uid = Guid.NewGuid(), BuyerId = 2, Amount = 200, Status = "paid" });

    SchemataInsightSource source = customSource
        ? new TransportSource { Name = "custom_buyers" }
        : new SchemataInsightSource { Name = "live_buyers" };
    source.Uid = Guid.NewGuid();
    source.Driver = "repository";
    source.Params = """{"binding":"buyers"}""";
    context.Add(source);

    context.SaveChanges();
}

app.Run();

namespace Schemata.Insight.Http.Integration.Tests
{
    public partial class Program;
}
