using Moltaro.Lattice.PostgreSql.Tests.Processes;
using Moltaro.Lattice.TestSupport.Dependencies;
using Moltaro.Lattice.TestSupport.Persistence;

namespace Moltaro.Lattice.PostgreSql.Tests;

public sealed class DependencyTests
{
    [Fact]
    public void The_provider_contract_depends_on_dotnet_alone()
    {
        var contract = typeof(ILatticePersistenceProvider).Assembly;
        Assert.Same(contract, typeof(ILatticePersistenceSession).Assembly);
        Assert.Same(typeof(LatticeDatabaseOptions).Assembly, contract);
        Assert.All(contract.GetReferencedAssemblies(), reference => Assert.True(BuiltDependencies.IsPartOfDotnet(reference)));
    }

    [Fact(Skip = PersistenceSkip.Pending)]
    public void The_provider_depends_only_on_the_contract_and_Npgsql()
    {
        var provider = typeof(LatticePostgreSqlProvider).Assembly;
        var name = provider.GetName().Name!;
        var references = provider.GetReferencedAssemblies()
            .Where(reference => !BuiltDependencies.IsPartOfDotnet(reference))
            .Select(reference => reference.Name);
        var tests = typeof(DependencyTests).Assembly;

        string[] expected = ["Moltaro.Lattice", "Npgsql"];
        Assert.Equal(expected, references.Order(StringComparer.Ordinal));
        Assert.Equal(expected, BuiltDependencies.Recorded(tests, name).Keys.Order(StringComparer.Ordinal));
        Assert.Equal(["Npgsql"], BuiltDependencies.ReferencedPackages(tests, name));
    }

    [Fact]
    public async Task Opening_MemoryOnly_loads_neither_the_provider_nor_its_driver()
    {
        await using var node = new Node("memory");
        var loaded = await node.ReadAsync<string[]>();
        Assert.Contains("Moltaro.Lattice.Engine", loaded);
        Assert.DoesNotContain("Moltaro.Lattice.PostgreSql", loaded);
        Assert.DoesNotContain("Npgsql", loaded);
    }
}
