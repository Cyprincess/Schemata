using System;
using System.Collections.Generic;

namespace Schemata.Report.Actor.Integration.Tests;

internal sealed record ConcurrencyOutcome(IReadOnlyList<Exception> Conflicts);