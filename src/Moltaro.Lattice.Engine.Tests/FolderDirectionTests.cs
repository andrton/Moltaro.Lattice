using System.Reflection;

namespace Moltaro.Lattice.Engine.Tests;

// The folders of the built engine assembly depend on each other in one direction (AGENTS.md, principle 11),
// as NamespaceCycles reads them from the signatures of its types.
public sealed class FolderDirectionTests
{
    [Fact]
    public void The_folders_of_the_engine_depend_on_each_other_in_one_direction()
    {
        var cycles = NamespaceCycles.In(Assembly.Load("Moltaro.Lattice.Engine"));

        Assert.True(cycles.Count == 0, $"Folders that depend on each other:{Environment.NewLine}{string.Join(Environment.NewLine, cycles)}");
    }
}
