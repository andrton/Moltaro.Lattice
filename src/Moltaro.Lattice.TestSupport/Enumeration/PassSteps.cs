namespace Moltaro.Lattice.TestSupport.Enumeration;

// Takes the steps of a pass on the calling thread, at most the count given, so that a pass that would not end
// stops: the entities it returned, in order, and whether it ended, with a last step that returned none. After each
// step that returned an entity the action runs, as a writer beside the pass.
internal static class PassSteps
{
    public static (List<T> Returned, bool Ended) Take<T>(IEnumerator<T> pass, int most, Action<T> afterStep)
    {
        var returned = new List<T>();

        for (var step = 0; step < most; step++)
        {
            if (!pass.MoveNext())
            {
                return (returned, true);
            }

            returned.Add(pass.Current);
            afterStep(pass.Current);
        }

        return (returned, false);
    }
}
