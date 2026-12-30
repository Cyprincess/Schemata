using Schemata.Push.Foundation.Integration.Tests.Fixtures;

namespace Schemata.Push.Foundation.Integration.Tests;

public sealed class LinqToDbPushSubscriptionRecreateShould : PushSubscriptionRecreateShould
{
    protected override IPushSubscriptionFixture CreateFixture(
        bool nameAdvisor = true,
        bool blockCreate = false,
        bool blockUndelete = false,
        bool blockRemove = false
    ) {
        return new LinqToDbPushSubscriptionFixture(nameAdvisor, blockCreate, blockUndelete, blockRemove);
    }
}
