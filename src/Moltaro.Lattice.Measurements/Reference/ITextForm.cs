namespace Moltaro.Lattice.Measurements.Reference;

// How a variant of the managed reference holds a text: made from a .NET string, read back as one,
// compared ordinally, and sized by the layout of the runtime. The members are static, so that the
// reference is compiled once for each form and calls them without dispatch.
internal interface ITextForm<TText>
    where TText : class
{
    // The empty text, which compares before every other.
    static abstract TText Empty { get; }

    // A text of the form holding the characters given.
    static abstract TText From(string text);

    static abstract string ToText(TText text);

    // An ordinal comparison: of UTF-16 code units for a string, of bytes for UTF-8. For the text of the
    // fixture, whose indexed text holds no character outside the Basic Multilingual Plane, both give the
    // order of the code points, which is the order of the engine.
    static abstract int Compare(TText left, TText right);

    static abstract bool Equal(TText left, TText right);

    static abstract int Hash(TText text);

    // The bytes the text takes on the managed heap.
    static abstract long Bytes(TText text);
}
