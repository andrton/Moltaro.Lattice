using Moltaro.Lattice.Storage.Values;

namespace Moltaro.Lattice.Tests.Indexes.BeginsWith.Probes;

// Makes the texts of BeginningsProbes: a few stems whose sizes lie at the places where a text is held or compared another way,
// the texts around them, which share as much of a stem as chance gives them, and the beginnings to ask for.
internal sealed class SpellingMaker(Random random, bool isUtf8)
{
    // In bytes, what an entry holds itself and what a search key writes down; in code units, the pieces a text is compared by.
    private static readonly int[] Borders = [64, 256, 512, 768];

    private static readonly byte[] Greatest = [.. Enumerable.Range(0, Letters.Count).Select(letter => (byte)letter).Where(letter => Letters.TextOf(letter) is "\uFFFF" or "\U0010FFFF")];

    public Spelling Stem()
    {
        if (random.Next(3) == 0)
        {
            return new Spelling([.. Enumerable.Range(0, random.Next(6)).Select(_ => NextLetter())]);
        }

        return OfSize(Borders[random.Next(Borders.Length)] + random.Next(-3, 4), inUnits: random.Next(2) == 0);
    }

    // It ends about where a chunk does.
    public Spelling LargeStem() => OfSize((ValueBlocks.ChunkPayload * random.Next(1, 3)) + random.Next(-3, 4), inUnits: false);

    public Spelling Around(Spelling stem)
    {
        var letters = Cut(stem);
        Vary(letters, change: 4);

        for (var tail = random.Next(4); tail > 0; tail--)
        {
            letters.Add(random.Next(3) == 0 ? Greatest[random.Next(Greatest.Length)] : NextLetter());
        }

        return new Spelling([.. letters]);
    }

    public Spelling BeginningOf(Spelling text)
    {
        if (random.Next(12) == 0)
        {
            return new Spelling([]);
        }

        var letters = Cut(text);
        Vary(letters, change: 6);

        if (random.Next(8) == 0)
        {
            letters.Add(NextLetter());
        }

        return new Spelling([.. letters]);
    }

    // Another text that is equal without case.
    public Spelling Respelled(Spelling text)
    {
        List<byte> letters = [.. text.Places];
        Respell(letters);

        return new Spelling([.. letters]);
    }

    private Spelling OfSize(int least, bool inUnits)
    {
        var letters = new List<byte>();

        for (var size = 0; size < least; size += SizeOf(letters[^1], inUnits))
        {
            letters.Add(NextLetter());
        }

        return new Spelling([.. letters]);
    }

    private byte NextLetter() => (byte)random.Next(Letters.Count);

    private int SizeOf(byte letter, bool inUnits)
    {
        var text = Letters.TextOf(letter);

        return inUnits ? text.Length : isUtf8 ? System.Text.Encoding.UTF8.GetByteCount(text) : 2 * text.Length;
    }

    private List<byte> Cut(Spelling text)
    {
        var length = text.Places.Length;
        var kept = random.Next(4) switch
        {
            0 => length,
            1 => length - random.Next(4),
            2 => LettersToABorder(text) + random.Next(-2, 3),
            _ => random.Next(length + 1),
        };

        return [.. text.Places[..Math.Clamp(kept, 0, length)]];
    }

    private int LettersToABorder(Spelling text)
    {
        var inUnits = random.Next(2) == 0;
        var border = random.Next(Borders.Length + 1) is var place && place < Borders.Length ? Borders[place] : ValueBlocks.ChunkPayload;
        var (size, letters) = (0, 0);

        while (letters < text.Places.Length && size < border)
        {
            size += SizeOf(text.Places[letters], inUnits);
            letters++;
        }

        return letters;
    }

    // Some letters in another case, and one in so many texts another letter.
    private void Vary(List<byte> letters, int change)
    {
        if (random.Next(2) == 0)
        {
            Respell(letters);
        }

        if (letters.Count > 0 && random.Next(change) == 0)
        {
            letters[random.Next(2) == 0 ? letters.Count - 1 : random.Next(letters.Count)] = NextLetter();
        }
    }

    private void Respell(List<byte> letters)
    {
        for (var times = letters.Count == 0 ? 0 : random.Next(1, 6); times > 0; times--)
        {
            var place = times == 1 ? letters.Count - 1 : random.Next(letters.Count);
            var equal = Letters.EqualTo(letters[place]);

            letters[place] = equal[random.Next(equal.Length)];
        }
    }
}
