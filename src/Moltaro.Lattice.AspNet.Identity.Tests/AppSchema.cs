using System.Text.Json.Nodes;

namespace Moltaro.Lattice.AspNet.Identity.Tests;

// The application's schema: app.schema.json, kept in the application and compiled by it.
// It started as the default Identity declaration and was edited by hand: the user and the
// role are bound to the application's classes under the application's names, the user has
// two more fields and an index, and the application's own entity type Tenant stands next
// to the Identity ones.
internal static class AppSchema
{
    public static readonly string Json = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "app.schema.json"));

    public static readonly LatticeSchema Compiled = LatticeSchema.Compile(Json);

    // The application's schema with one mistake made in it, to see how it is reported.
    public static LatticeSchema CompileWith(Action<JsonArray> change)
    {
        var descriptor = JsonNode.Parse(Json)!;
        change(descriptor["EntityTypes"]!.AsArray());
        return LatticeSchema.Compile(descriptor.ToJsonString());
    }

    // The refusal of a schema the stores cannot work with, returned for the problems a test checks further.
    internal static LatticeException ExpectInvalid(Action action, string expectedProblem)
    {
        var exception = Assert.Throws<LatticeException>(action);
        Assert.Equal(LatticeErrorEnum.InvalidSchema, exception.Error);
        Assert.Contains(expectedProblem, exception.Message);
        return exception;
    }

    public static JsonNode Table(this JsonArray tables, string name) =>
        tables.Single(table => table!["Name"]!.GetValue<string>() == name)!;

    public static JsonNode Named(this JsonNode table, string collection, string name) =>
        table[collection]!.AsArray().Single(item => item!["Name"]!.GetValue<string>() == name)!;
}
