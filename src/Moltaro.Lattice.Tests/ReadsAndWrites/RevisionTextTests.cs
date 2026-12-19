namespace Moltaro.Lattice.Tests.ReadsAndWrites;

// The text of a revision (LatticeRevision.ToString, Parse and TryParse): 32 lowercase hexadecimal digits
// that hold the whole revision, which Parse reads back to the revision TryGet reported, so that a revision
// carried as text serves a partial update. Any other text is no revision: TryParse is false with the
// default value, Parse a FormatException, and Parse of null an ArgumentNullException.
public sealed class RevisionTextTests
{
    private const string Text = "0123456789abcdef0123456789abcdef";

    [Fact]
    public async Task Text_of_a_revision_is_32_lowercase_hexadecimal_digits_that_Parse_reads_back_to_the_revision_TryGet_reported()
    {
        await using var database = await TestDatabases.OpenMasterAsync();
        var users = database.Users();
        await users.InsertAsync(new User { Id = 1, Name = "Ada" });
        Assert.True(users.TryGet(1L, out _, out var revision));

        var text = revision.ToString();

        Assert.Matches("^[0-9a-f]{32}$", text);
        Assert.Equal(revision, LatticeRevision.Parse(text));
        Assert.True(LatticeRevision.TryParse(text, out var parsed));
        Assert.Equal(revision, parsed);

        // Read back from its text, the revision serves a partial update.
        var update = users.CreateUpdate(1L);
        update.Assign("Name", "Ada Lovelace");
        await update.CommitAsync(LatticeRevision.Parse(text));

        Assert.Equal("Ada Lovelace", users.Get(1L)!.Name);
    }

    [Fact]
    public void Default_revision_is_read_back_from_its_text()
    {
        var text = default(LatticeRevision).ToString();

        Assert.Matches("^[0-9a-f]{32}$", text);
        Assert.Equal(default, LatticeRevision.Parse(text));
    }

    [Fact]
    public void Text_that_is_not_32_hexadecimal_digits_is_not_a_revision()
    {
        foreach (var text in new[] { "", Text[..^1], Text + "0", Text[..^1] + "g", " " + Text, Text + " ", " " + Text[1..], Text[..^1] + " " })
        {
            Assert.False(LatticeRevision.TryParse(text, out var failed), $"'{text}' was read as a revision.");
            Assert.Equal(default, failed);
            Assert.Throws<FormatException>(() => LatticeRevision.Parse(text));
        }

        Assert.False(LatticeRevision.TryParse(null, out _));
        Assert.Throws<ArgumentNullException>(() => LatticeRevision.Parse(null!));
    }

    [Fact]
    public void Text_with_an_upper_case_digit_is_not_a_revision()
    {
        // Only the spelling ToString gives is a revision; another spelling of the same digits would be
        // a value the database never assigned.
        foreach (var text in new[] { Text.ToUpperInvariant(), "A" + Text[1..^1] + "f", Text[..^1] + "F" })
        {
            Assert.False(LatticeRevision.TryParse(text, out var failed), $"'{text}' was read as a revision.");
            Assert.Equal(default, failed);
            Assert.Throws<FormatException>(() => LatticeRevision.Parse(text));
        }
    }
}
