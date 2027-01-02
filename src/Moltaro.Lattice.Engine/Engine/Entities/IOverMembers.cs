namespace Moltaro.Lattice.Engine.Entities;

// Marks the copy of a search through an index over the members of a collection (MemberCopy), so that the step of any other
// search is compiled without what such an index asks (EntityTable.Step).
internal interface IOverMembers;
