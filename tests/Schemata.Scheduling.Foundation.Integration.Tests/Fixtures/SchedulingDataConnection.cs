using LinqToDB;
using LinqToDB.Data;

namespace Schemata.Scheduling.Foundation.Integration.Tests.Fixtures;

public class SchedulingDataConnection(DataOptions options) : DataConnection(options);