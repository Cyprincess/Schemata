using LinqToDB;
using LinqToDB.Data;

namespace Schemata.Push.Foundation.Integration.Tests.Fixtures;

public class PushDataConnection(DataOptions options) : DataConnection(options);
