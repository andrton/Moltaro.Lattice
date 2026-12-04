using System.Text.Json;
using System.Text.Json.Serialization;

namespace Moltaro.Lattice.Measurements.Node.Reports;

// How a node writes its report and the driver reads it back: indented JSON with the names of enum values.
// The file is the way from the container to the driver, which deletes it as soon as it has read it unless
// the figures of a gate run were released, so that no figure is left readable before then; a released
// report is kept beside the report of the run.
internal static class NodeJson
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static void Write<T>(string path, T report) => File.WriteAllText(path, JsonSerializer.Serialize(report, Options));

    // Reads the report at the path and deletes it unless it is kept, whether it read or not.
    public static T Take<T>(string path, bool keep)
    {
        try
        {
            return JsonSerializer.Deserialize<T>(File.ReadAllText(path), Options) ?? throw new InvalidDataException($"The report {path} is empty.");
        }
        finally
        {
            Drop(path, keep);
        }
    }

    // Deletes the report at the path, when there is one, unless it is kept: the way out of a report whose
    // node failed after writing it, and of every report taken.
    public static void Drop(string path, bool keep)
    {
        if (!keep)
        {
            File.Delete(path);
        }
    }
}
