using System;
using System.Collections.Generic;
using System.Text.Json;
using Schemata.Abstractions.Entities;
using Schemata.Common;
using Schemata.Core.Linking;
using Schemata.Report.Foundation.Jobs;
using Schemata.Report.Skeleton.Entities;
using static Schemata.Abstractions.SchemataConstants;

namespace Schemata.Report.Foundation.Linking;

public sealed class ReportLinkContributor(
    IServiceProvider              services,
    ReportSchedulingRegistration? scheduling = null
) : ILinkContributor
{
    public IEnumerable<SemanticLink> GetLinks(LinkContext context) {
        if (context.Target is null) yield break;
        if (scheduling is not null
         && context.Result is SchemataReport report
         && report.Periodic
         && (report is not ISoftDelete deleted || deleted.DeleteTime is null)
         && services.GetService(scheduling.SchedulerType) is not null) {
            yield return new(LinkRelations.Related, new ResourceCollectionTarget(scheduling.JobType,
                Filter: "key=" + JsonSerializer.Serialize(ReportJobKeyResolver.Slot(report))), "schedule");
        }
        if (context.Result is SchemataReportSnapshot { CanonicalName: { Length: > 0 } name } snapshot) {
            var entity = context.Resource?.Entity ?? snapshot.GetType();
            var descriptor = ResourceNameDescriptor.ForType(entity);
            if (descriptor.ParentOf(name) is null) yield break;
            yield return new(LinkRelations.Related,
                new ResourceInstanceTarget(entity, name, Verbs.Read), "rows");
        }
    }
}
