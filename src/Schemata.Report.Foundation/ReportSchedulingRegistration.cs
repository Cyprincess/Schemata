using System;

namespace Schemata.Report.Foundation;

/// <summary>Records the job entity type registered when report scheduling is enabled.</summary>
/// <param name="JobType">The host-configured job entity type.</param>
public sealed record ReportSchedulingRegistration(Type JobType);
