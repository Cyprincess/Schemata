using Schemata.Abstractions.Exceptions;

namespace Schemata.Scheduling.Skeleton;

/// <summary>The job observed by a conditional schedule write no longer matches the stored schedule.</summary>
public sealed class ScheduleRevisionConflictException : FailedPreconditionException;
