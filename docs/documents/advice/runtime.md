# Advice runtime

An advice runner resolves advisors from the calling operation's service provider, orders them, and invokes them with the same context and arguments. It returns a control result to the operation that owns the stage.

## Where the code lives

| Concern | Source |
| --- | --- |
| Token and entry point | `src/Schemata.Advice/AdvicePipeline.cs`, `src/Schemata.Advice/Advisor.cs` |
| Execution loop | `generators/Schemata.Advice.Generator/AdvicePipelineGenerator.cs` (`BuildRunnerSource`) |
| Result and stage context | `src/Schemata.Abstractions/Advisors/AdviseResult.cs`, `src/Schemata.Abstractions/Advisors/AdviceContext.cs` |
| Handled output validation | `src/Schemata.Abstractions/Advisors/HandledResponseRunner.cs` |

## Dispatch

`Advisor.For<TAdvisor>()` returns a stateless `readonly struct` token, `AdvicePipeline<TAdvisor>`. A generated `RunAsync` extension binds that token to the runner for the chosen interface. The token carries neither a provider nor operation state. The invocation supplies the `AdviceContext` and the domain arguments; see [Generator](generator.md) for the signatures and arities.

## Execution order

1. Resolve all registered implementations of the stage interface from `ctx.ServiceProvider`.
2. Sort by ascending `Order` and materialize the sequence. Equal order values preserve the order supplied by DI.
3. Check the cancellation token immediately before invoking each advisor, then await its result.
4. Return the first result other than `Continue`. If the list is empty or all advisors continue, return `Continue`.

Advisor exceptions propagate to the caller. An empty chain returns `Continue` without reaching the per-advisor cancellation check. The runner does not create scopes, reuse a resolved advisor list across calls, or commit writes.

## Stage outcomes

| Result | What the runner does |
| --- | --- |
| `Continue` | Advance to the next advisor, or return control to the caller when the chain ends. |
| `Block` | Stop the chain and return `Block`. |
| `Handle` | Stop the chain and return `Handle`. The stage contract determines whether the owning caller expects a typed output, skips a write, or takes another action. |

The control result contains no response payload. When the chain returns `Handle`, a stage that uses `HandledResponseRunner` reads `IHandledResponse<TResponse>` on the stage argument. Other stages define their own outcomes. The [repository mutation pipeline](../repository/mutation-pipeline.md) distinguishes a replacement write staged by an advisor from a handled operation with no write.

## Extension points

Register implementations as enumerable services under the exact interface used at the call site. Use a scoped registration when the advisor consumes operation-scoped state. Choose an order relative to the advisors for that stage; the runner compares integers and reserves no range. The caller selects the provider, so invocation inside a repository may resolve services from a different provider than invocation by the request dispatcher.

## See also

- [Advice overview](overview.md)
- [Advice generator](generator.md)
- [Advice pipeline](../core/advice-pipeline.md)
- [Custom advisor recipe](../../cookbook/custom-advisor.md)
