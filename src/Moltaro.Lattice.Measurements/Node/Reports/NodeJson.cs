using System.Text.Json;
using System.Text.Json.Serialization;

namespace Moltaro.Lattice.Measurements.Node.Reports;

// How a node writes its report and the driver reads it back: JSON with the names of enum values, so that
// a report kept under src/.local can be read without the program.
internal static class NodeJson
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static void Write<T>(string path, T report) => File.WriteAllText(path, JsonSerializer.Serialize(report, Options));

    public static T Read<T>(string path) =>
        JsonSerializer.Deserialize<T>(File.ReadAllText(path), Options) ?? throw new InvalidDataException($"The report {path} is empty.");
}
