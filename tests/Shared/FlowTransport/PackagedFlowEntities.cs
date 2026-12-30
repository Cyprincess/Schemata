using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Resource;
using Schemata.Flow.Skeleton.Entities;

namespace Schemata.Tests.FlowTransport;

[CanonicalName("processes/{process}")]
[ResourcePackage("flowv1")]
public sealed class PackagedProcess : SchemataProcess;

[CanonicalName("processes/{process}/tokens/{token}")]
[ResourcePackage("flowv1")]
public sealed class PackagedToken : SchemataProcessToken;
