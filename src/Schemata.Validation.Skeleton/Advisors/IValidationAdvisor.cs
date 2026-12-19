using System.Collections.Generic;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Errors;

namespace Schemata.Validation.Skeleton.Advisors;

/// <summary>
///     Advisor interface for the validation pipeline.
/// </summary>
/// <typeparam name="T">The type being validated.</typeparam>
/// <remarks>
///     Implementations receive the CRUD <see cref="Operations" /> kind, the entity being validated,
///     and a mutable list of <see cref="ErrorFieldViolation" /> to populate with validation errors.
///     Advisors run in order. Return <see cref="AdviseResult.Continue" /> to let later advisors collect
///     violations. The validation boundary rejects accumulated violations unless an advisor explicitly
///     ends validation with <see cref="AdviseResult.Handle" />.
/// </remarks>
public interface IValidationAdvisor<in T> : IAdvisor<Operations, T, IList<ErrorFieldViolation>>;
