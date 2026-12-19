namespace Moltaro.Lattice.Tests.Versions;

// The version is not stored. Its view gives the value through the typed accessor of its type, as any
// field does, and refuses every byte accessor, because there are no stored bytes to lend. Generic code
// finds the field by comparing it with LatticeEntityType.Version.
public sealed class VersionViewTests
{
    [Fact]
    public async Task An_Int64_version_view_gives_its_value_and_refuses_every_byte_accessor()
    {
        await using var database = await VersionSchema.OpenMasterAsync();
        var ledgers = database.Set("Ledger");
        await ledgers.InsertAsync(VersionSchema.LedgerRecord(ledgers, 1, "cash"));
        var version = (long)ledgers.Get(1L)!["Version"]!;

        Assert.True(ledgers.TryView(1L, static view => (view[view.EntityType.Version!].Get<long>(), ByteAccessorFailures(view[view.EntityType.Version!])), out var viewed));

        Assert.Equal(version, viewed.Item1);
        Assert.All(viewed.Item2, failure => Assert.Equal(typeof(InvalidOperationException), failure));
    }

    [Fact]
    public async Task A_String_version_view_gives_its_text_and_refuses_every_byte_accessor()
    {
        await using var database = await VersionSchema.OpenMasterAsync();
        var profiles = database.Set("Profile");
        await profiles.InsertAsync(VersionSchema.ProfileRecord(profiles, "ada", "Ada"));
        var stamp = (string)profiles.Get("ada")!["ConcurrencyStamp"]!;

        Assert.True(profiles.TryView("ada", static view => (view[view.EntityType.Version!].GetString(), ByteAccessorFailures(view[view.EntityType.Version!])), out var viewed));

        Assert.Equal(stamp, viewed.Item1);
        Assert.All(viewed.Item2, failure => Assert.Equal(typeof(InvalidOperationException), failure));
    }

    // The type of what each byte accessor of the value throws, in the order ByteLength, PartCount, GetPart;
    // null for one that throws nothing.
    private static Type?[] ByteAccessorFailures(LatticeValueView value)
    {
        var failures = new Type?[3];

        try
        {
            _ = value.ByteLength;
        }
        catch (Exception exception)
        {
            failures[0] = exception.GetType();
        }

        try
        {
            _ = value.PartCount;
        }
        catch (Exception exception)
        {
            failures[1] = exception.GetType();
        }

        try
        {
            _ = value.GetPart(0);
        }
        catch (Exception exception)
        {
            failures[2] = exception.GetType();
        }

        return failures;
    }
}
