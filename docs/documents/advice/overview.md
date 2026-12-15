# Advice overview

An advice pipeline runs registered advisors at a named stage of an operation. It passes the caller's `AdviceContext` and the stage's typed arguments to each advisor. The owning caller decides how to interpret the chain's result.

## Where the code lives

| Concern | Source |
| --- | --- |
| Advisor contract and context | `src/Schemata.Abstractions/Advisors/IAdvisor.cs`, `src/Schemata.Abstractions/Advisors/AdviceContext.cs`, `src/Schemata.Abstractions/Advisors/AdviseResult.cs` |
| Pipeline entry point and token | `src/Schemata.Advice/Advisor.cs`, `src/Schemata.Advice/AdvicePipeline.cs` |
| Runner and call-site generation | `generators/Schemata.Advice.Generator/AdvicePipelineGenerator.cs` |

## Choose the right reference

- To add behavior to an existing stage, implement its advisor interface and register it as an enumerable service. The [custom advisor recipe](../../cookbook/custom-advisor.md) shows a repository update.
- To add a stage, declare an advisor interface and invoke its generated `RunAsync` from the operation that owns it. See [Generator](generator.md) for discovery, build requirements and diagnostics.
- To reason about service resolution, cancellation, ordering or a short-circuit, see [Runtime](runtime.md).
- To design stage arguments or a handled output, start with [Advice pipeline](../core/advice-pipeline.md). Domain references describe when that domain invokes the stage and which outcomes it accepts.

## See also

- [Repository mutation pipeline](../repository/mutation-pipeline.md)
- [Messaging dispatch](../messaging/overview.md)
- [Event dispatch pipeline](../event/dispatch-pipeline.md)
