using System;
using System.ComponentModel.DataAnnotations;
using System.Linq;
using System.Security.Claims;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Resource;
using Schemata.Common.Errors;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Schemata.Dispatch;

namespace Schemata.Resource.Http.Integration.Tests.Fixtures;

[Microsoft.EntityFrameworkCore.PrimaryKey(nameof(Uid))]
[Resource<Course, CourseRequest, CourseDetail, CourseSummary>]
[HttpResource]
[GrpcResource]
[CanonicalName("courses/{course}")]
[ResourceMethod("publish", typeof(PublishCourseHandler), ResourceMethodScope.Instance)]
public sealed class Course : ICanonicalName, IIdentifier, ITimestamp, ISoftDelete, IConcurrency
{
    public string? Name          { get; set; }
    public string? CanonicalName { get; set; }
    public Guid    Uid           { get; set; }

    public DateTime? CreateTime { get; set; }
    public DateTime? UpdateTime { get; set; }
    public DateTime? DeleteTime { get; set; }
    public DateTime? PurgeTime  { get; set; }

    public string? Title   { get; set; }
    public int     Credits { get; set; }

    [ConcurrencyCheck]
    public Guid Timestamp { get; set; }

    public CoursePublicationState State { get; set; } = CoursePublicationState.Draft;
}

public enum CoursePublicationState
{
    StateUnspecified,
    Draft,
    Published,
}

public sealed class CourseRequest : ICanonicalName
{
    public string? Name          { get; set; }
    public string? CanonicalName { get; set; }
    public string? Title         { get; set; }
    public int     Credits       { get; set; }
}

public sealed class CourseDetail : ICanonicalName, IFreshness, IConcurrency
{
    public string? Name          { get; set; }
    public string? CanonicalName { get; set; }
    public string? EntityTag     { get; set; }
    public string? Title         { get; set; }
    public int     Credits       { get; set; }

    public DateTime? CreateTime { get; set; }
    public DateTime? UpdateTime { get; set; }

    [JsonIgnore]
    public Guid Timestamp { get; set; }

    public CoursePublicationState State { get; set; }
}

public sealed class CourseSummary : ICanonicalName
{
    public string? Name          { get; set; }
    public string? CanonicalName { get; set; }
    public string? Title         { get; set; }

    public CoursePublicationState State { get; set; }
}

public sealed class PublishCourseRequest : ICommand<CourseDetail>, ICanonicalName, IFreshness,
    IRequestIdentification, IRequestPrincipal
{
    public string? Name          { get; set; }
    public string? CanonicalName { get; set; }
    public string? EntityTag     { get; set; }
    public string? RequestId     { get; set; }

    [JsonIgnore]
    public ClaimsPrincipal? Principal { get; set; }
}

public sealed class PublishCourseHandler(IRepository<Course> courses, IResourceMutation<Course> mutation)
    : IRequestHandler<PublishCourseRequest, CourseDetail>
{
    public async Task<CourseDetail> HandleAsync(
        PublishCourseRequest request, AdviceContext context, CancellationToken ct = default) {
        var course = await courses.SingleOrDefaultAsync(
            query => query.Where(candidate => candidate.CanonicalName == request.CanonicalName), ct)
            ?? throw SchemataResourceErrors.NotFound<Course>(request.CanonicalName);

        if (course.State != CoursePublicationState.Draft) {
            throw SchemataResourceErrors.InvalidTransition<Course>(
                course.CanonicalName, subject: "state",
                description: "Only draft courses can be published.", reason: "COURSE_NOT_DRAFT");
        }

        course.State = CoursePublicationState.Published;
        var outcome = await mutation.UpdateAsync(course, null, Operations.Update, ct);
        if (outcome != MutationResult.Applied) {
            throw SchemataResourceErrors.PreconditionFailed<Course>(
                course.CanonicalName, subject: "state",
                description: "The publication update was not applied.", reason: "COURSE_NOT_PUBLISHED");
        }

        return new() {
            Name          = course.Name,
            CanonicalName = course.CanonicalName,
            Title         = course.Title,
            Credits       = course.Credits,
            CreateTime    = course.CreateTime,
            UpdateTime    = course.UpdateTime,
            State         = course.State,
        };
    }
}

internal sealed class VetoCoursePublication : IRepositoryUpdateAdvisor<Course>
{
    public const string BlockedTitle = "Publication blocked";

    public int Order => -1;

    public Task<AdviseResult> AdviseAsync(
        AdviceContext ctx, IRepository<Course> repository, Course entity, MutationOptions options, CancellationToken ct) =>
        Task.FromResult(entity.Title == BlockedTitle && entity.State == CoursePublicationState.Published
            ? AdviseResult.Handle : AdviseResult.Continue);
}
