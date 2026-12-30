using System.Collections.Generic;
using System.Threading.Tasks;
using Moq;
using Xunit;

namespace Schemata.Mapping.Skeleton.Tests;

public sealed class MapperExtensionsShould
{
    [Fact]
    public void Each_Preserves_Iteration_Order_And_Skips_Null_Projections() {
        var mapper = Mapper();

        Assert.Equal(["last", "first"], mapper.Each<int, string>([3, 2, 1]));
    }

    [Fact]
    public async Task EachAsync_Preserves_Iteration_Order_And_Skips_Null_Projections() {
        var mapper = Mapper();
        var results = new List<string>();

        await foreach (var item in mapper.EachAsync<int, string>(Items())) {
            results.Add(item);
        }

        Assert.Equal(["last", "first"], results);
    }

    private static ISimpleMapper Mapper() {
        var mapper = new Mock<ISimpleMapper>(MockBehavior.Strict);
        mapper.Setup(value => value.Map<int, string>(1)).Returns("first");
        mapper.Setup(value => value.Map<int, string>(2)).Returns((string?)null);
        mapper.Setup(value => value.Map<int, string>(3)).Returns("last");
        return mapper.Object;
    }

    private static async IAsyncEnumerable<int> Items() {
        yield return 3;
        await Task.Yield();
        yield return 2;
        yield return 1;
    }
}
