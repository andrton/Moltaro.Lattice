namespace Moltaro.Lattice.Measurements.Sides;

// What a side answered to one read, in a form that compares across sides: how many entities it returned
// and their content. For a read that returns records, Content is the digest of those records in the order
// returned (RecordDigest), so an equal answer is the same records with the same values in the same order;
// for a read through a view, Count is 1 when the entity was found and Content the values the view read.
internal readonly record struct ReadAnswer(int Count, string Content);
