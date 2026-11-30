using System.Reflection;

namespace Moltaro.Lattice.Tests;

// The folders of the built contract assembly depend on each other in one direction (AGENTS.md, principle 11),
// as far as the signatures of its types show it: NamespaceCycles reads bases, interfaces, fields,
// properties, events, parameters, returns and their generic arguments, not method bodies, so a folder that
// calls into another only inside a method body is not seen here.
public sealed class FolderDirectionTests
{
    [Fact]
    public void No_two_folders_of_the_contract_name_each_other_in_their_signatures()
    {
        var cycles = NamespaceCycles.In(Assembly.Load("Moltaro.Lattice"));

        Assert.True(cycles.Count == 0, $"Folders that depend on each other:{Environment.NewLine}{string.Join(Environment.NewLine, cycles)}");
    }
}
