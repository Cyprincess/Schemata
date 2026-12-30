using Microsoft.AspNetCore.Http;

namespace Schemata.Core;

/// <summary>
///     Formats the fallback subject of a framework-generated rate-limit rejection.
///     Formatters are resolved from the current request scope and do not run for explicit lease subjects.
/// </summary>
public interface IRateLimitSubjectFormatter
{
    /// <summary>Formatters run in ascending order, with ties resolved in service enumeration order.</summary>
    int Order { get; }

    /// <summary>Returns the subject to pass to the next formatter or to include in the rejection.</summary>
    /// <param name="context">The rejected request.</param>
    /// <param name="subject">The fallback subject after any earlier formatting.</param>
    /// <returns>The formatted fallback subject.</returns>
    string Format(HttpContext context, string subject);
}
