# Advice pipeline

An advisor participates in an operation through a typed interception point. It can inspect or
change that stage's arguments, continue to the next advisor, or return an early result. This
reference covers the generated `AdviseResult` runners; request continuation advisors use a
[separate dispatch contract](../dispatch/overview.md).

## Where the code lives

| Concern | Source |
| --- | --- |
| Advisor contracts | `src/Schemata.Abstractions/Advisors/IAdvisor.cs`, `AdviceContext.cs`, `AdviseResult.cs`, `HandledResponseRunner.cs` |
| Runtime entry point | `src/Schemata.Advice/Advisor.cs`, `AdvicePipeline.cs` |
| Generated loop and overloads | `generators/Schemata.Advice.Generator/AdvicePipelineGenerator.cs` |
| Repository callers | `src/Schemata.Entity.Repository/RepositoryBase.cs`, `QueryOptions.cs`, `MutationOptions.cs` |

## Advisor inputs

`IAdvisor` declares an `Order`. Its generic variants (`IAdvisor<T1>` through
`IAdvisor<T1, ..., T16>`) declare `AdviseAsync` with an `AdviceContext`, one to sixteen typed
arguments, and a cancellation token. The type parameters are contravariant in C#; register the
service contract the caller actually resolves, since dependency resolution selects registrations
for that service type.

`AdviceContext` exposes the service provider supplied by the caller. The payload and any stage
result are separate typed arguments, rather than state on `AdviceContext`. Dispatch creates a
context for a request and passes it to the handler; a repository instance carries its own context
for repository advisors. The provider and scope depend on the component opening the pipeline.

## AdviseResult

| Result | Generated runner behavior | Meaning at the caller |
| --- | --- | --- |
| `Continue` | Calls the next advisor; returns `Continue` if all continue. | The caller can proceed with its normal work. |
| `Block` | Stops and returns `Block`. | The caller owns the outcome. Validation throws `ValidationException`; a repository query advisor can stop the query with a default result. |
| `Handle` | Stops and returns `Handle`. | The caller can consume a stage-specific result. A query reads its query context; a resource advisor with a handled-output carrier writes `HandledResponse<TResponse>`. |

`HandledResponseRunner` interprets the result for stages using that carrier. A result does not
apply uniformly to every integration; see the [Event dispatch pipeline](../event/dispatch-pipeline.md)
for event publish and consume behavior.

## Pipeline execution

`Advisor.For<TAdvisor>()` returns a typed `AdvicePipeline<TAdvisor>` dispatch token. The generator
emits `RunAsync` overloads that call an `AdviceRunner` for the selected arity. Each invocation
resolves `IEnumerable<TAdvisor>` from `ctx.ServiceProvider`, sorts by `Order` (preserving DI order
for ties), checks the cancellation token before each advisor, and returns the first result other
than `Continue`. There is no ambient context to look up or share between runs.

Repository add advisors, for example, receive the repository, entity and `MutationOptions` in
addition to the context and cancellation token. Their sequence includes identifier assignment
(90,000,000), timestamps (100,000,000), concurrency (110,000,000), canonical name (120,000,000),
entity validation (130,000,000), uniqueness (140,000,000) and the terminal add soft-delete advisor
(900,000,000). See the [Mutation pipeline](../repository/mutation-pipeline.md) for the individual
behaviors and transaction effects.

## Registering advisors

Use `TryAddEnumerable` with a descriptor for the advisor interface and implementation. This
keeps repeated registrations of that pair from multiplying executions while allowing multiple
distinct implementations. Choose a lifetime appropriate to the caller's provider. The
[Student name advisor](../../guides/getting-started.md#create-the-name-advisor) is a scoped,
closed-type example ahead of the default identifier and canonical-name stages.

## Per-operation options

Repository advisors receive `QueryOptions` or `MutationOptions` at the corresponding call site.
Ordinary per-call overrides travel with that invocation. `IgnoreCacheEviction` is a commit-scoped
exception: the repository records it on the current commit scope and consumes it when it runs
commit advisors. See [Repository caching](../repository/caching.md) for the eviction boundary.

## Extension points

- Implement the advisor interface for the stage you want to change and choose an `Order` relative
  to its other advisors.
- Define a typed advisor contract and explicit output carrier for a new stage. The owner must
  interpret short-circuit results and read the carrier when an advisor handles the stage.

## See also

- [Advice runtime](../advice/runtime.md) describes the generated entry points and runner family.
- [Advice generator](../advice/generator.md) describes generated overloads and arities.
- [Validation](../validation.md) shows collector advisors whose accumulated field violations cause `ValidationHelper` to reject unless handled.
