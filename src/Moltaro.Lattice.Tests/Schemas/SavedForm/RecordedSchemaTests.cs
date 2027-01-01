using System.Security.Cryptography;
using Moltaro.Lattice.Tests.Schemas.Fingerprints;

namespace Moltaro.Lattice.Tests.Schemas.SavedForm;

// The fingerprint and the saved bytes of schemas without an index over the members of a collection, recorded
// before the schema language had one. Such a schema keeps both: a durable store holds the saved bytes and is
// opened only with the same ones, and a fingerprint names a schema in every process.
public sealed class RecordedSchemaTests
{
    // Two indexes over fields of the entity type, one of them unique.
    private const string FieldsFingerprint = "e4d0cb436f115b6f6ca79cbc3f49fcaa69263671068d81435c530f7b3958f97c";
    private const string FieldsSaved = "bd69db531cd09746f85421a691d9e4e95051ace0f2ef0c2feac4790bcdd40e81";

    // Owned types, collections, references and an index through an owned value.
    private const string PathsFingerprint = "6bb5a03ad20ca4e2a2dc639130f3ffa7c51a5534951e5c6142bd29d7a0a1d104";
    private const string PathsSaved = "c5463182359bd32a3d9385aefccec89da66d9f5a1251f8fc86c28e78254a0fb0";

    // The same with a version, which the fingerprint writes after everything else.
    private const string VersionedFingerprint = "aa78c9ee5fb41f66f7405e1708b8d11a565f81c64113bdf594f19d7d17067475";
    private const string VersionedSaved = "047c073a91645766907ebd51e9272ad458646aa6d0f84edb47c31f26c3f4dbc4";

    [Theory]
    [InlineData(nameof(FingerprintDescriptor), FieldsFingerprint, FieldsSaved)]
    [InlineData(nameof(ValueFingerprintDescriptor), PathsFingerprint, PathsSaved)]
    [InlineData("Versioned", VersionedFingerprint, VersionedSaved)]
    public void Schema_without_an_index_over_members_keeps_its_fingerprint_and_its_saved_bytes(string name, string fingerprint, string saved)
    {
        var schema = name switch
        {
            nameof(FingerprintDescriptor) => FingerprintDescriptor.Compile(),
            nameof(ValueFingerprintDescriptor) => ValueFingerprintDescriptor.Compile(),
            _ => LatticeSchema.Compile(Descriptor.With(
                Descriptor.With(ValueFingerprintDescriptor.Json, "{ 'Id': 9, 'Name': 'Badge', 'Type': 'String' }", "{ 'Id': 9, 'Name': 'Badge', 'Type': 'String' }, { 'Id': 10, 'Name': 'Stamp', 'Type': 'Int64' }"),
                "'PrimaryKey': [1],", "'PrimaryKey': [1], 'Version': 'Stamp',")),
        };

        using var stream = new MemoryStream();
        schema.Save(stream);

        Assert.Equal((fingerprint, saved), (schema.Fingerprint.ToString(), Convert.ToHexStringLower(SHA256.HashData(stream.ToArray()))));
    }
}
