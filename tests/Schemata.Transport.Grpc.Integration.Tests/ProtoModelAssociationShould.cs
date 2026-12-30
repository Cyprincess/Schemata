using System;
using System.IO;
using ProtoBuf;
using ProtoBuf.Meta;
using Schemata.Flow.Skeleton.Entities;
using Schemata.Transport.Grpc.Proto;
using Xunit;

namespace Schemata.Transport.Grpc.Integration.Tests;

[Trait("Category", "Integration")]
public sealed class ProtoModelAssociationShould
{
    [Fact]
    public void Configured_Model_Retains_Associations_For_Unmapped_Resource_Shapes() {
        var model = RuntimeTypeModel.Create();
        model.DefaultCompatibilityLevel = CompatibilityLevel.Level300;
        AssertAssociation(new SchemataProcessParticipant { Process = "processes/team", Subject = "users/actor" },
            row => row.Process, "processes/team");
        AssertAssociation(new SchemataProcessSource { Process = "processes/source", Name = "source", SourceType = "Order", Source = "orders/order" },
            row => row.Process, "processes/source");
        AssertAssociation(new SchemataProcessCompensation { Process = "processes/undo", ScopeOwnerCanonicalName = "processes/undo/tokens/token", ActivityName = "undo", BoundaryName = "boundary" },
            row => row.Process, "processes/undo");
        AssertAssociation(new SchemataFlowEffectIntent { Process = "processes/effect", Token = "processes/effect/tokens/token", RequestId = "effect/request", Task = "task" },
            row => row.Process, "processes/effect");

        void AssertAssociation<T>(T entity, Func<T, string?> process, string expected) where T : class {
            SchemataProtoModelConfigurator.ConfigureType(model, typeof(T));
            using var payload = new MemoryStream();
            model.Serialize(payload, entity);
            payload.Position = 0;
            Assert.Equal(expected, process(model.Deserialize<T>(payload)));
        }
    }
}
