using System.Linq;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Resource;
using Schemata.Core.Building;
using Schemata.Core.Linking;
using Schemata.Scheduling.Foundation.Linking;
using Schemata.Scheduling.Skeleton.Entities;
using Xunit;

namespace Schemata.Scheduling.Foundation.Tests;

public sealed class SchedulingLinkContributorShould
{
    [Fact]
    public void Derived_Resources_Select_The_Correct_Collection_Owner_And_Subject() {
        var registry = new ResourceRegistry();
        registry.Add(new ResourceAttribute<CustomJob>(), []);
        registry.Add(new ResourceAttribute<CustomExecution>(), []);
        var contributor = new SchedulingLinkContributor<CustomJob, CustomExecution>(registry);
        var job = new CustomJob { CanonicalName = "jobs/owner", Subject = "jobs/subject" };
        var jobTarget = new ResourceInstanceTarget(typeof(CustomJob), "jobs/owner");
        var jobContext = new LinkContext(jobTarget, job, registry.GetResource(typeof(CustomJob)));

        var links = contributor.GetLinks(jobContext).ToArray();
        Assert.Equal(new ResourceCollectionTarget(typeof(CustomExecution), Filter: "job=\"jobs/owner\""),
            Assert.Single(links, link => link.Title == "executions").Target);
        Assert.Equal(new ResourceInstanceTarget(typeof(CustomJob), "jobs/subject"),
            Assert.Single(links, link => link.Title == "subject").Target);

        var operation = new Operation { Metadata = new() { Job = "jobs/owner", Subject = "jobs/subject" } };
        var executionContext = new LinkContext(new ResourceInstanceTarget(typeof(CustomExecution), "operations/run"),
            operation, registry.GetResource(typeof(CustomExecution)));
        AssertOperationLinks(executionContext);
        AssertOperationLinks(new(jobTarget with { Verb = "run" }, operation, jobContext.Resource));

        void AssertOperationLinks(LinkContext context) {
            var related = contributor.GetLinks(context).ToArray();
            Assert.Equal(new ResourceInstanceTarget(typeof(CustomJob), "jobs/owner"),
                Assert.Single(related, link => link.Title == "job").Target);
            Assert.Equal(new ResourceInstanceTarget(typeof(CustomJob), "jobs/subject"),
                Assert.Single(related, link => link.Title == "subject").Target);
        }
    }

    [Fact]
    public void Unregistered_Resources_Produce_No_Relation_Targets() {
        var registry = new ResourceRegistry();
        registry.Add(new ResourceAttribute<CustomJob>(), []);
        var contributor = new SchedulingLinkContributor<CustomJob, CustomExecution>(registry);
        var job = new CustomJob { CanonicalName = "jobs/owner", Subject = "missing/subject" };
        var context = new LinkContext(new ResourceInstanceTarget(typeof(CustomJob), "jobs/owner"), job,
            registry.GetResource(typeof(CustomJob)));

        Assert.Empty(contributor.GetLinks(context));
    }

    [CanonicalName("jobs/{job}")]
    private sealed class CustomJob : SchemataJob;

    [CanonicalName("operations/{operation}")]
    private sealed class CustomExecution : SchemataJobExecution;
}
