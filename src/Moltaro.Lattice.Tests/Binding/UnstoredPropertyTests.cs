namespace Moltaro.Lattice.Tests.Binding;

// The schema is the only source of stored fields (the remarks of ILatticeDatabase.Set<TEntity>()): a
// public property with a set accessor, set or init, and no field is BindingFailed with every such property
// named, unless it is marked [LatticeNotStored]; a marked property is neither stored nor filled by a read; a
// get-only one needs no mark; a mark on the property of a field is refused. Inherited properties and the
// class of an owned type are held to the same rule. The schemas are those of AccessorSchema.
public sealed class UnstoredPropertyTests
{
    [Fact]
    public async Task Class_with_settable_properties_that_have_no_field_is_refused_when_its_set_is_obtained_with_each_named_and_the_remedy_given()
    {
        await using var database = await TestDatabases.OpenMasterAsync(AccessorSchema.Note<UnmarkedNote>());

        var refused = Assert.Throws<LatticeException>(() => database.Set<UnmarkedNote>());

        Assert.Equal(LatticeErrorEnum.BindingFailed, refused.Error);
        Assert.Contains("Selected", refused.Message, StringComparison.Ordinal);
        Assert.Contains("Draft", refused.Message, StringComparison.Ordinal);
        Assert.Contains("Counted", refused.Message, StringComparison.Ordinal);
        Assert.Contains("add the field to the schema", refused.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("[LatticeNotStored]", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Property_marked_LatticeNotStored_binds_and_is_neither_stored_nor_filled_by_a_read()
    {
        await using var database = await TestDatabases.OpenMasterAsync(AccessorSchema.Note<MarkedNote>());
        var notes = database.Set<MarkedNote>();

        await notes.InsertAsync(new MarkedNote { Id = 1, Text = "inserted", Selection = "set before the insert" });

        ExpectReadWithoutSelection(notes, "inserted");

        await notes.ReplaceAsync(new MarkedNote { Id = 1, Text = "replaced", Selection = "set before the replace" });

        ExpectReadWithoutSelection(notes, "replaced");
        Assert.False(database.Set("Note").EntityType.TryGetField(nameof(MarkedNote.Selection), out _));
    }

    [Fact]
    public async Task Get_only_property_without_a_field_needs_no_mark()
    {
        await using var database = await TestDatabases.OpenMasterAsync(AccessorSchema.Note<SummarizedNote>());
        var notes = database.Set<SummarizedNote>();

        await notes.InsertAsync(new SummarizedNote { Id = 1, Text = "Printer" });

        var read = notes.Get(1L)!;
        Assert.Equal("1: Printer", read.Summary);
        Assert.Equal(SummarizedNote.FromTheConstructor, read.Origin);
    }

    [Fact]
    public async Task Mark_on_a_property_that_has_a_field_is_refused_with_the_property_named()
    {
        await AccessorSchema.ExpectNotBoundAsync(AccessorSchema.Note<MarkedFieldNote>(), new MarkedFieldNote { Id = 1 });

        await AccessorSchema.ExpectNotBoundAsync(
            AccessorSchema.Stamped<MarkedFieldStamp>(),
            new BindingSchema.Holder<MarkedFieldStamp> { Id = 1, Value = new MarkedFieldStamp() });
    }

    [Fact]
    public async Task Inherited_settable_property_without_a_field_is_refused_and_binds_when_its_base_class_marks_it()
    {
        await AccessorSchema.ExpectNotBoundAsync(AccessorSchema.Note<InheritingNote>(), new InheritingNote { Id = 1 }, "Selected");

        await AccessorSchema.ExpectBoundAsync(AccessorSchema.Note<InheritingMarkedNote>(), new InheritingMarkedNote { Id = 1 });
    }

    [Fact]
    public async Task Class_of_an_owned_type_with_a_settable_property_without_a_field_is_refused_and_marked_it_binds_without_storing_it()
    {
        await AccessorSchema.ExpectNotBoundAsync(
            AccessorSchema.Stamped<UnmarkedStamp>(),
            new BindingSchema.Holder<UnmarkedStamp> { Id = 1, Value = new UnmarkedStamp() },
            "Remark");

        await using var database = await TestDatabases.OpenMasterAsync(AccessorSchema.Stamped<MarkedStamp>());
        var holders = database.Set<BindingSchema.Holder<MarkedStamp>>();

        await holders.InsertAsync(new BindingSchema.Holder<MarkedStamp> { Id = 1, Value = new MarkedStamp { Text = "sealed", Level = 2, Remark = "set before the insert" } });

        var read = holders.Get(1L)!.Value;
        Assert.Equal(("sealed", 2, MarkedStamp.FromTheConstructor), (read.Text, read.Level, read.Remark));
    }

    // Get, TryGet and Enumerate give the stored text, and the marked property what the constructor gave it.
    private static void ExpectReadWithoutSelection(ILatticeSet<MarkedNote> notes, string text)
    {
        Assert.True(notes.TryGet(1L, out var tried));
        MarkedNote[] reads = [notes.Get(1L)!, tried, Assert.Single(notes.Enumerate())];

        Assert.All(reads, read => Assert.Equal((text, MarkedNote.FromTheConstructor), (read.Text, read.Selection)));
    }

    // Not one of the following has the name of a property it is refused for in its own name, so that a
    // message that names only the class does not name the property.
    private sealed class UnmarkedNote
    {
        public long Id { get; set; }

        public string Text { get; set; } = "";

        public bool Selected { get; set; }

        public string? Draft { get; init; }

        public int Counted { get; private set; }
    }

    private sealed class MarkedNote
    {
        public const string FromTheConstructor = "given by the constructor";

        public long Id { get; set; }

        public string Text { get; set; } = "";

        [LatticeNotStored]
        public string Selection { get; set; } = FromTheConstructor;
    }

    private sealed class SummarizedNote
    {
        public const string FromTheConstructor = "local";

        public long Id { get; set; }

        public string Text { get; set; } = "";

        public string Summary => $"{Id}: {Text}";

        public string Origin { get; } = FromTheConstructor;
    }

    private sealed class MarkedFieldNote
    {
        public long Id { get; set; }

        [LatticeNotStored]
        public string Text { get; set; } = "";
    }

    private class NoteBase
    {
        public bool Selected { get; set; }
    }

    private sealed class InheritingNote : NoteBase
    {
        public long Id { get; set; }

        public string Text { get; set; } = "";
    }

    private class MarkedNoteBase
    {
        [LatticeNotStored]
        public bool Selected { get; set; }
    }

    private sealed class InheritingMarkedNote : MarkedNoteBase
    {
        public long Id { get; set; }

        public string Text { get; set; } = "";
    }

    private sealed class UnmarkedStamp
    {
        public string Text { get; set; } = "";

        public int Level { get; set; }

        public string? Remark { get; set; }
    }

    private sealed class MarkedStamp
    {
        public const string FromTheConstructor = "given by the constructor";

        public string Text { get; set; } = "";

        public int Level { get; set; }

        [LatticeNotStored]
        public string Remark { get; set; } = FromTheConstructor;
    }

    private sealed class MarkedFieldStamp
    {
        [LatticeNotStored]
        public string Text { get; set; } = "";

        public int Level { get; set; }
    }
}
