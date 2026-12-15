# Federated query

## What you'll build

A working Insight setup with two repository-backed sources. You will register customers and purchases,
run a joined sales summary with a compute and group-by pipeline, then run a nested customer drill-down
that filters and projects child orders.

Insight treats source names as catalog entries. The request binds each source name to a short alias and
uses those aliases in expressions and selections.

## Prerequisites

- The EF Core Student app from [Getting Started](../guides/getting-started.md).
- The packages and existing `UseInsight()` registration from [Insight](../guides/insight.md).
- A fresh development database or a migration that adds the three entities below.

## Step 1: Add the entities

```csharp
using System;
using System.Collections.Generic;
using Schemata.Abstractions.Entities;
using EfPrimaryKey = Microsoft.EntityFrameworkCore.PrimaryKeyAttribute;

[CanonicalName("customers/{customer}")]
[EfPrimaryKey(nameof(Uid))]
public class Customer : IIdentifier, ICanonicalName
{
    public Guid        Uid           { get; set; }
    public string?     Name          { get; set; }
    public string?     CanonicalName { get; set; }
    public int         Id            { get; set; }
    public string?     FullName      { get; set; }
    public List<Order> Orders        { get; set; } = [];
}

[EfPrimaryKey(nameof(Uid))]
public class Order
{
    public Guid    Uid    { get; set; }
    public int     Number { get; set; }
    public string? Status { get; set; }
    public int     Amount { get; set; }
    public int     Placed { get; set; }
}

[CanonicalName("purchases/{purchase}")]
[EfPrimaryKey(nameof(Uid))]
public class Purchase : IIdentifier, ICanonicalName
{
    public Guid    Uid           { get; set; }
    public string? Name          { get; set; }
    public string? CanonicalName { get; set; }
    public int     CustomerId    { get; set; }
    public int     Amount        { get; set; }
    public string? Status        { get; set; }
}
```

## Step 2: Extend the context

Add these properties to the existing `AppDbContext` so you can seed both query sources. Keep the
Student set and the context's existing configuration. The `Customer.Orders` navigation includes
`Order` in the EF model as a related entity, not an owned value.

```csharp
public DbSet<Customer> Customers => Set<Customer>();
public DbSet<Purchase> Purchases => Set<Purchase>();
```

Import `Microsoft.EntityFrameworkCore` in the context file. Apply the migration or use a fresh
database for the startup `EnsureCreated` call.

## Step 3: Register Insight sources

Add the source calls inside your existing `UseInsight(i => { … })` callback. Keep the original
driver and language registrations. Add the repository registrations inside the existing
`schema.ConfigureServices(services => { … })` callback so both reuse the same context factory.

```csharp
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Entity.EntityFrameworkCore;

i.AddRepositorySource<Customer, CustomerRow>("customers",
    c => new CustomerRow {
        FullName = c.FullName,
        Id = c.Id,
        Orders = c.Orders.Select(o => new OrderRow {
            Number = o.Number, Status = o.Status, Amount = o.Amount, Placed = o.Placed
        }).ToList(),
    });
i.AddRepositorySource<Purchase, PurchaseRow>("purchases",
    p => new PurchaseRow { CustomerId = p.CustomerId, Amount = p.Amount, Status = p.Status });

// In ConfigureServices:
services.AddRepository<Customer, EfCoreRepository<AppDbContext, Customer>>();
services.AddRepository<Purchase, EfCoreRepository<AppDbContext, Purchase>>();
```

Declare the public row types in a separate file:

```csharp
using System.Collections.Generic;

public sealed class CustomerRow
{
    public string? FullName { get; set; }
    public int     Id       { get; set; }
    public List<OrderRow> Orders { get; set; } = [];
}

public sealed class OrderRow
{
    public int Number { get; set; }
    public string? Status { get; set; }
    public int Amount { get; set; }
    public int Placed { get; set; }
}

public sealed class PurchaseRow
{
    public int     CustomerId { get; set; }
    public int     Amount     { get; set; }
    public string? Status     { get; set; }
}
```

These projections expose the join keys and public fields while keeping the repository types
independent of the query schema.

## Step 4: Seed a small data set

In the existing database setup scope, run the seed once after database creation and before
`app.Run()`. Here `db` is your `AppDbContext`; import `System` in the host file for `Guid`.
The sample seeds through the context, not the resource API.

```csharp
db.Customers.AddRange(
    new Customer {
        Uid = Guid.NewGuid(), Id = 1, Name = "ada", FullName = "Ada",
        Orders = [
            new Order { Uid = Guid.NewGuid(), Number = 1, Status = "paid", Amount = 100, Placed = 3 },
            new Order { Uid = Guid.NewGuid(), Number = 2, Status = "open", Amount = 50, Placed = 2 }
        ]
    },
    new Customer {
        Uid = Guid.NewGuid(), Id = 2, Name = "bob", FullName = "Bob",
        Orders = [
            new Order { Uid = Guid.NewGuid(), Number = 3, Status = "paid", Amount = 200, Placed = 5 }
        ]
    });

db.Purchases.AddRange(
    new Purchase { Uid = Guid.NewGuid(), CustomerId = 1, Amount = 100, Status = "paid" },
    new Purchase { Uid = Guid.NewGuid(), CustomerId = 1, Amount = 50, Status = "open" },
    new Purchase { Uid = Guid.NewGuid(), CustomerId = 2, Amount = 200, Status = "paid" });

db.SaveChanges();
```

## Step 5: Query joined sales totals

Start the app at the address printed by `dotnet run`. Send a joined query that filters paid purchases,
computes a tax-inclusive amount, groups by customer, and orders by total:

```http
POST /v1/insight:query
Content-Type: application/json

{
  "sources": [
    { "alias": "c", "name": "customers" },
    { "alias": "p", "name": "purchases" }
  ],
  "joins": [
    { "left": "c", "right": "p", "kind": "inner", "on": { "source": "c.id == p.customer_id", "language": "cel" } }
  ],
  "transformations": [
    { "filter": { "predicate": { "source": "p.status == 'paid'", "language": "cel" } } },
    {
      "compute": {
        "fields": [
          { "alias": "gross", "expression": { "source": "double(p.amount) * 11.0 / 10.0", "language": "cel" } }
        ]
      }
    },
    {
      "group_by": {
        "keys": ["c.full_name"],
        "aggregations": [
          { "field": "gross", "function": "sum", "alias": "gross_total" },
          { "field": "p.amount", "function": "count", "alias": "purchase_count" }
        ]
      }
    },
    { "order_by": { "order_by": "gross_total desc" } }
  ]
}
```

Check that the first row is Bob with `gross_total` 220, followed by Ada with `gross_total` 110.
Each group has `purchase_count` 1. Dynamic fields can carry a typed JSON payload; use its `value`
when inspecting a scalar.

## Step 6: Query nested order details

Run a second query for the customer drill-down. Nested selections run against the parent repository
source and can have their own child pipeline:

```http
POST /v1/insight:query
Content-Type: application/json

{
  "sources": [{ "alias": "c", "name": "customers" }],
  "selections": [
    { "field": "c.full_name", "alias": "full_name" },
    {
      "field": "c.orders",
      "alias": "paid_orders",
      "transformations": [
        { "filter": { "predicate": { "source": "o.status = 'paid'" } } },
        { "order_by": { "order_by": "o.placed desc" } },
        { "top": { "count": 2 } }
      ],
      "selections": [
        { "field": "o.number", "alias": "number" },
        { "field": "o.amount", "alias": "amount" }
      ]
    }
  ]
}
```

Check that Ada's `paid_orders` list contains only order 1 and Bob's contains only order 3.

## Common pitfalls

**Forgetting the driver registration.** `AddRepositorySource` creates a source binding, but the keyed
`RepositoryDriver` must also be registered with `AddSourceDriver<RepositoryDriver>`.

**Filtering on the public shape, not the entity.** `TPublic` properties are the field set for the
source. `RepositoryDriver` compiles pushed filters against `TPublic`, so a filter on an
`ICanonicalName` property that the public row does not project is rejected.

**Referencing a property the public shape hides with `[JsonIgnore]`.** `PublicModel` reads only
public instance properties without a `JsonIgnoreAttribute`. Filtering or ordering a `[JsonIgnore]`
property fails public-shape validation.

**Using value expressions with AIP only.** Compute fields need a value-capable language. Use CEL for
computed values or set another value-capable language on the expression slot.

**Adding top or skip as top-level transformations.** Top-level `top` and `skip` transformations are
rejected. Use `page_size`, `skip`, and `page_token` on the request.

**Omitting the child projection.** The child pipeline operates on the list returned by the
parent source. Include the collection and its public child fields in `CustomerRow`.

## See also

- [Insight Guide](../guides/insight.md) — first query and nested selection walkthrough
- [Insight Planning](../documents/insight/planning.md) — plan nodes and validation rules
- [Insight Drivers](../documents/insight/drivers.md) — repository pushdown and residual execution
- [Insight Transports](../documents/insight/transports.md) — HTTP and gRPC query surfaces
