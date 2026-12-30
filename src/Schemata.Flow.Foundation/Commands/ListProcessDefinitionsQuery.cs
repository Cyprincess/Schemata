using System.Collections.Generic;
using Schemata.Flow.Skeleton.Models;
using Schemata.Dispatch;

namespace Schemata.Flow.Foundation.Commands;

public sealed record ListProcessDefinitionsQuery(string? DefinitionName = null, string? DefinitionVersion = null) : IQuery<IReadOnlyList<ProcessDefinitionInfo>>;
