# Reading

Every read is answered from the memory of the node you call, master or child, without a
network call. The examples use the `User` and `Setting` types of the
[README](../../README.md#schema).

## Owned copies

`Get`, `TryGet` and `Enumerate` return copies that belong to you. Nothing you hold changes
when the database changes, and editing a copy changes nothing until you write it. A read is
coherent for one entity; several reads are not a snapshot. A pass of `Enumerate` does not
return an entity you insert after the pass begins.

When the entity type declares a [version](schema.md#versions), every read fills it with the
version of the state it read in a class and a `LatticeRecord`, and a view shows it. Replace
the copy, or delete it given the copy, and the write fails with `RevisionConflict` if the
entity changed since you read it ([versions](writes-and-outcomes.md#versions)).

`TryGet` also returns the entity's revision, which identifies the state you read; every change
gives the entity a new one. Pass it to a partial update's `CommitAsync`, and the update fails
with `RevisionConflict` if the entity changed since you read it.

## Reading in place

When a short, synchronous function only needs a few fields of one entity, a view reads them
in place, from one written state, without a copy. Resolve a field once when you read it
often.

```csharp
if (settings.TryView("ui.theme", static view => view["Priority"].Get<int>(), out var priority))
{
    Console.WriteLine(priority);
}

var valueField = settings.EntityType.GetField("Value");
if (settings.TryView("ui.theme", valueField, static (view, field) => view[field].GetString(), out var theme))
{
    Console.WriteLine(theme);
}
```

The callback can read scalars, nested fields, collections and the stored bytes of text or
binary values. `GetPart` borrows a read-only span and `GetString` returns an owned string.
For a composite reference check `IsNull`, then use `GetKeyPart(index)` to borrow one part at
a time in primary-key order. A version is not stored: read it with `Get<long>` or
`GetString`; its byte accessors, such as `ByteLength` and `GetPart`, throw
`InvalidOperationException`.

> **Keep view callbacks short and synchronous.** Do not wait, perform I/O or call any
> database from the callback. Calling `Dispose()` on the same database would deadlock,
> because it waits for this reader to finish. For asynchronous work or I/O, use an owned copy
> from `Get`.

A write may publish while the view reads the earlier state. An active view delays the reuse
of memory retired meanwhile. Under memory pressure that can delay a write, a child's
progress, new reads once all protection slots are occupied, and closing. A child that has to
[load the database again](replication.md#when-a-child-loads-again) waits for every callback
before it can begin: all other reads on that child wait meanwhile, and fail once
`ReloadReadTimeout` is up. See the
[view sample](../../src/Moltaro.Lattice.Samples/Basics/ViewSample.cs).

### Generated views for a class

The optional generator `Moltaro.Lattice.Generators` writes typed views for an entity class.
Its package is not published yet. Until it is, import into your project file the build file
the samples use, from a clone of this repository; it adds the generator as an analyzer of
your build. Your project targets .NET 10, as the repository does.

```xml
<Import Project="..\Moltaro.Lattice\src\Moltaro.Lattice.Generators\UseGenerator.targets" />
```

Then declare a view for the entity class. The compiler generates its properties; a nested
declaration requires partial containing types.

```csharp
if (users.TryView(1L, static (UserView view) => view.Name.GetString(), out var name))
{
    Console.WriteLine(name);
}

[LatticeView(typeof(User))]
public readonly ref partial struct UserView;
```

When the schema is a file, include it as an `AdditionalFiles` item with a `.schema.json`
suffix to check field binding during the build. For a schema built in code, the first view
checks its fields against the database's schema. `LatticeViewField` on the view selects
Binary or List for a `byte[]` property, supplies nullability for a borrowed field, or omits a
property with `Ignore = true`. Nullable owned, List, Map and Set fields use
`LatticeOptionalView<TView>`: check `HasValue` before using `Value`.

## Finding by index

Each index belongs to one entity type. `Setting.BySectionAndName` orders settings by
`Section`, then `Name`. You name the index to search; Lattice never falls back to scanning
every entity.

```csharp
var bySectionAndName = settings.Index("BySectionAndName");
foreach (var row in bySectionAndName.Find(IndexKey.Equal("ui", "theme")))
{
    Console.WriteLine(row["Value"]);
}

// All names in the section from "a" up to, but excluding, "z", last first, 20 per page.
var range = IndexKey.Equal("ui").Range(IndexBound.Inclusive("a"), IndexBound.Exclusive("z"));
var page = bySectionAndName.Find(range, new LatticeFindOptions { Reverse = true, Limit = 20 });
Console.WriteLine($"{page.Items.Count} settings, more follow: {page.HasMore}");
```

- `Index(name)` looks the name up and makes a new object on every call. Keep the object it
  returns, as `bySectionAndName` above, and search through it as often as you need.
- `IndexKey.Equal` matches one to four leading fields in index order, and each `ThenEqual` after
  it one field more, as many as the index has. A key of fewer fields matches a prefix. Add
  `Range` on the next field, or use `IndexKey.All.Range` for a range on the first field.
- `IndexKey.StartsWith("ui.")` matches the texts that begin with what you give, in the first field of an index, and
  `ThenStartsWith` in the next one. It stands where a range could, so nothing can follow it. Whether case matters is what
  the field declares.
- Results follow index order, with missing values last, or its exact reverse (not exact
  [over the members of a collection](#one-of-several-values-an-entity-has)). Each matching
  entity comes at most once, even across deletion and re-creation.
- An unpaged search includes every entity that matches and keeps its indexed values
  throughout the search. The result is not a snapshot.
- Pass the field's type or an exact numeric equivalent, such as an `int` for a `Decimal`
  field. A conversion that would round is refused: an integer field rejects `42.0`.

See the [index sample](../../src/Moltaro.Lattice.Samples/Indexes/IndexSample.cs).

When a page filters by more than one value, the filter decides what to use:

| You filter by | Use |
| --- | --- |
| One field, any of several values | A [set of values](#any-of-several-values): `IndexKey.In` |
| The beginning of a text | `IndexKey.StartsWith` |
| Two fields, each with its own index | `Find` on the index whose order you need, and a [condition](#several-conditions-at-once) on the other |
| Two fields that each match many entities but together few | One index over both fields |
| One of several values an entity has, such as its barcodes | An index [over the members of a collection](#one-of-several-values-an-entity-has) |

### One entity by a unique value

Someone signs in, and all you have is the login. If the accounts have an index `ByLogin` that is
declared [unique](schema.md#unique-indexes), a login belongs to one account at most, so read that
account as you would by its primary key:

```csharp
var byLogin = database.Set("Account").Index("ByLogin");
var account = byLogin.Get(IndexKey.Equal("ada"));

if (account is null)
{
    Console.WriteLine("Nobody has this login.");
}
```

- Null means that no account on this node had the login at some moment during the call. On a
  child, a new account may not have arrived yet:
  [wait for its write](#reading-your-own-writes) first.
- While a batch moves the login to another account, you get the old owner or the new one, never
  null.
- The call throws `ArgumentException` when more than one entity could match: the index is not
  unique, or the key leaves out a field or has a null, several values, a range or only the beginning
  of a text. Check what a user typed for null before you make the key.
- Text is compared as its field declares. To find `ada` when someone types `Ada`, declare the login
  with `OrdinalIgnoreCase` ([schema](schema.md#the-descriptor)).
- `TryGet` also returns the entity's revision.

`TryView` [reads the account in place](#reading-in-place). Name the type of the view in the callback:
`LatticeRecordView` by name, the generated view with a class.

```csharp
if (byLogin.TryView(IndexKey.Equal("ada"), static (LatticeRecordView view) => view["Id"].Get<long>(), out var id))
{
    Console.WriteLine(id);
}
```

Take `Find` when several entities can match:

- the index is not unique, for example one on a mail address that several people may share;
- you know only the first fields of the index, for example the tenant without the login;
- you look for the entities that have no value.

Do not read one login with `Find`. If a batch moves the login to another account meanwhile, the
search can miss both: `Single` then throws, and `SingleOrDefault` returns null although somebody has
the login.

See the [unique index sample](../../src/Moltaro.Lattice.Samples/Indexes/UniqueIndexSample.cs).

### Any of several values

A user ticks two statuses in a filter and expects the orders that have either. With an index
`ByStatus` on the orders, give it the values as a set:

```csharp
var byStatus = database.Set("Order").Index("ByStatus");
string[] ticked = ["new", "paid"];

foreach (var order in byStatus.Find(IndexKey.In(ticked)))
{
    Console.WriteLine(order["Id"]);
}
```

- The orders come in index order, or its reverse, each once. The order of the values you
  give does not matter, nor does giving one twice.
- With nothing ticked, the set is empty and finds nothing. If that should mean "any status",
  search without it: `ticked.Length == 0 ? IndexKey.All : IndexKey.In(ticked)`.
- Compared with a search for each value, a set gives you one order and one page over all the values,
  in one call. It is not faster: in our measurement it took up to about a fifth longer.

On an index over several fields, one field can have a set, and a value or a range can follow
it. With an index on (Region, Status, Created), this key finds the new and the paid orders of
one region since 2 March. They come status by status, and by date only within one status:

```csharp
var openInEurope = IndexKey.Equal("EU").ThenIn(["new", "paid"]);
var sinceThatDay = openInEurope.Range(IndexBound.Inclusive(new DateOnly(2026, 3, 2)), null);
```

Only one field of a key can have a set. If the user also ticks two regions, give one of the two sets as
a [condition](#several-conditions-at-once).

### Several conditions at once

A page shows the latest orders of one region, and the user ticks the statuses to see. One index,
`ByRegionAndCreated`, has the orders of a region by date. Another, `ByStatus`, has them by status.
Call `Find` on the index whose order you need, and make the other filter a condition:

```csharp
var orders = database.Set("Order");
var newOrPaid = orders.Index("ByStatus").Condition(IndexKey.In(["new", "paid"]));

var latest = orders.Index("ByRegionAndCreated").Find(
    IndexKey.Equal("EU"),
    new LatticeFindOptions { Reverse = true, Limit = 20 },
    newOrPaid);
```

You get only orders that match everything, in the order of the index you called `Find` on, here the
latest first across both statuses. `Offset`, `Limit` and `HasMore` count only those orders.

**Which index to search.** The search looks at the orders of the region one after another, until the
page is full, and copies only those with the right status. Then it looks for one more match, to
answer `HasMore`: on the last page it looks at every order that is left. So its time depends on how
many matches the key of `Find` has:

- Call `Find` on the index with the fewest matches, or on the one whose order you need.
- Do not add an index only to use it as a condition. It does not reduce the number of orders the
  search looks at. It saves copying those that do not match, and every write has to keep it up to date.
- If a region has very many orders and only a few of them are new or paid, the search has to look at
  many to fill a page. Declare one index over both fields instead, as in the
  [example above](#any-of-several-values). Its orders come status by status. For the latest across
  several statuses, search it once for each status, with `Reverse` and the same `Limit`, and take the
  latest of the results.

**Conditions.**

- A condition takes any key `Find` takes. Give as many conditions as you need, several on one index
  too.
- With nothing ticked, a condition with an empty set makes the whole search find nothing. If that
  should mean "any status", leave the condition out.
- You can keep a condition and use it for many searches. It belongs to the entity type and the
  database whose index made it: a search of another type or database refuses it with
  `ArgumentException`.
- Like any search, this one is not a snapshot. Every order you get matched everything in the state
  you got it in. An order whose region, date or status changes while the search runs may be missing.

See the [sample of several conditions](../../src/Moltaro.Lattice.Samples/Indexes/SeveralConditionsSample.cs).

### How many match

The page shows twenty orders, and above them "312 orders". `Count` takes the key and the conditions of `Find` and gives
the number. Each order counts once, and none is copied:

```csharp
var found = orders.Index("ByRegionAndCreated").Count(IndexKey.Equal("EU"), newOrPaid);
```

- It looks at every match of its key, as a search to the end does, however short the page is. So the more matches, the
  longer it takes: call it on the index with the fewest matches.
- Often "more than 1,000" is enough. First search with an `Offset` of 1,000 and a `Limit` of 1. If an order comes back,
  show "more than 1,000". If none does, `Count` gives the exact number.
- The page and the number are two calls, and neither is a snapshot. They can differ when orders are written in between.
  To offer a next page, look at `HasMore` and not at the number.
- If you set `ReadTimeLimit` or `ReadMemoryLimit`, a count beyond it fails with `ReadLimitExceeded` and gives no number.
  Show the page without one. Without these options nothing bounds a count but the number of matches.

### One of several values an entity has

Someone scans a barcode. A product has several of them, one on the box and one on each piece, and keeps them
in a Set. An index over the members of that Set finds the product by any of them. In the
[schema](schema.md#indexes-over-the-members-of-a-collection) the word `"Element"` leads into the collection, here the
field 4, `Barcodes`:

```json
"Indexes": [
  { "Id": 1, "Name": "ByBarcode", "Fields": [[4, "Element"]] }
]
```

```csharp
var products = database.Set("Product");
var scanned = products.Index("ByBarcode").Find(IndexKey.Equal("4006381333931")).FirstOrDefault();
```

- While a batch moves a barcode from one product to another, the search can miss both. Search once more before
  you answer "no such product".
- The database does not stop two products from having the same barcode: such an index cannot be unique. If a
  barcode must belong to one product, also keep an entity `Barcode`, whose key is the code. Insert it in the batch that
  gives the product the code, and delete it in the batch that takes the code away or deletes the product. A second
  product with that code is then refused with `DuplicateKey`; an upsert would take the code over instead. To move a
  code to another product in one batch, leave its `Barcode`, or replace it if it names the product: a batch takes one
  operation per entity.

**A characteristic and its value.** A screw has a diameter and a length, a mug has a volume. Keep such
characteristics in a List of an owned type `Characteristic`: `Feature` says what is described, and `Number` or `Text` has
the value. The index `ByKindAndNumber` has the kind of the product, then the feature and the number of a
characteristic. `ByText` has the feature and the text. The [schema guide](schema.md#indexes-over-the-members-of-a-collection)
declares both. One key then finds the screws with a diameter of 4 mm:

```csharp
// The application's own numbers for what a characteristic describes.
const int material = 1;
const int diameter = 2;

var steel = products.Index("ByText").Condition(IndexKey.Equal(material, "steel"));
var screws = products.Index("ByKindAndNumber").Find(IndexKey.Equal("screw", diameter, 4), steel);
```

The feature and the number of a key have to be in the same characteristic. So a screw with a diameter of 6 mm and a
length of 4 mm is not found. The material is another characteristic, so it is a [condition](#several-conditions-at-once)
of its own.

**A price in one currency.** The key and the value of a Map entry are one member, so one key can have both. This finds
the products that cost 10 to 20 euro, the cheapest first:

```csharp
var tenToTwenty = IndexKey.Equal("EUR").Range(IndexBound.Inclusive(10), IndexBound.Inclusive(20));
var affordable = products.Index("ByPrice").Find(tenToTwenty);
```

**What somebody types.** A search box shows the first twenty products while someone types, and how many there are. So far
it says "scr he", and each of the two should begin a word of the product: "Hex screw M4" is one. Keep the words a product
should be found by in a Set that ignores case. The database does not split text: fill the Set yourself, and again when the
name changes. Search by one of the typed words, and make each further one a condition on the same index:

```csharp
var byWord = products.Index("ByWord");
var typed = IndexKey.StartsWith("scr");
var other = byWord.Condition(IndexKey.StartsWith("he"));

var page = byWord.Find(typed, new LatticeFindOptions { Limit = 20 }, other);
var found = byWord.Count(typed, other);
```

- Split what was typed with `text.Split(' ', StringSplitOptions.RemoveEmptyEntries)`. If no word is left, do not search:
  `StartsWith("")` finds every product that has a word.
- Which products match does not depend on the word you search, but the time does: take the one you expect in the
  fewest products, as a rule the longest. One index over both words is not possible, since a key is compared with one member.
- One letter can match most of the products. The page of a single word is still there at once, but
  [the number](#how-many-match) has to look at every one of them. With a further word that few products have, the page takes
  long too. Ask for the number from the second or third letter on, or when the typing stops.
- To find whole words only, take `IndexKey.Equal` in place of `StartsWith`.
- The products come in the order of the words that match, "scraper" before "screw", which means little to a reader of the
  page. To have them by name, search an index over the name with `IndexKey.All` and make every word a condition. The search
  then looks at the products in the order of their names until the page is full.

What to know about every such index:

- A product comes once, however many of its members match, at the first match in the direction of the search.
  So `Reverse` need not give the exact opposite order here.
- A product without any member is not in the index. Even `IndexKey.All` leaves it out. To find the products without
  a barcode, keep a field that says so.
- Equal members count once.
- A key takes [several values](#any-of-several-values), a range or the beginning of a text as on any index. It has one
  range. For a price below 10 and a stock above 5 of the same supplier, search by the price and check the stock on the
  copies, without a `Limit`, which would count those you drop. Do not make the stock a condition: another supplier of the
  product could meet it.

**What it costs.** The index has an entry for each member of each product. 50,000 products with 20 words
make a million entries. A write changes only the entries of members that came or went, but a new value in a field that
stands beside them, such as `Kind` above, changes every entry of the product in that index. A write that changes one member
costs more the larger the collection is: one word replaced in a product took 7 ms with 1,000 words and 200 ms with
20,000, against 0.25 ms and 5 ms without the index, on one ARM64 machine with 16 cores. The other writes of the database
wait that long. A search looks through the members of each product it meets until one matches.

Opening the database and loading a child take clearly longer with such an index, because its entries are not stored: each time
they are made from the members and sorted. 50,000 products with 38 members each in three indexes were ready after 6 s, and
after 0.5 s without the indexes, on the same machine. The time grows with the number of members.

Choose it when people look for an entity by things it has several of. If one entity would have many thousands of
them and they change often, consider making them entities of their own, with an index over the field that names the owner.

**If a write is refused for memory.** A batch takes memory for the entries of all its products at once. When an import is
refused with `WriteRejected` and `Memory`, submit it in smaller batches. The database also keeps enough memory
aside to delete the product with the most members, about 3 KB for each of them in each such index. So a write that gives
one product very many members can be refused while smaller ones still fit. If a batch of one product is refused, raise
`MemoryLimit`. Deleting the product with the most members does not make what is kept aside smaller: only the next open
does ([memory](hosting.md#memory)).

See the [catalog sample](../../src/Moltaro.Lattice.Samples/Indexes/CatalogSample.cs).

## Reading your own writes

A child can lag behind its master, and every read answers at once from what its node has, except
while a child [loads the database again](replication.md#when-a-child-loads-again).
Every write returns the `Position` at which it took effect. To read what a write left, on
any node, wait for that position once on the node that serves the read, then read as usual.

```csharp
var ada = new User { Id = 1, Name = "Ada" };

// Written on one node ...
var written = await master.Set<User>().InsertAsync(ada);

// ... and read on another, once that node has the write.
await child.WaitForPositionAsync(written.Position);
User? read = child.Set<User>().Get(ada.Id);
```

- No read takes a position. Once the wait has succeeded, the reads that follow on that node see
  that position or a later one: `Get`, `TryGet`, `TryView` and `Enumerate` of a set, and `Get`,
  `TryGet`, `TryView` and `Find` of an index.
- The wait fails with `SynchronizationTimeout` rather than let you read older data as
  current. It is bounded by the timeout you pass, otherwise by the database's
  `SynchronizationTimeout`, 10 seconds by default. Do not read anyway: answer with an error
  the caller can retry, or serve the request from a node that has caught up.
- The wait fails with `HistoryMismatch` when the database does not hold that write. Either
  the database was replaced since, for example a MemoryOnly master restarted, or PostgreSQL
  failed over to a standby that had not received the write
  ([hosting](hosting.md#promoting-the-standby)). Waiting again does not help.

  On a child, first look at `GetLocalStatus()`. If it is not `Ready` and `Connected`, the child
  itself may be out of date. It [comes up to date by
  itself](replication.md#when-a-child-falls-behind-or-disconnects): wait again once it is both,
  also after `HistoryMismatch`, since the write can be of a new database that this child
  has not loaded yet. Or wait on another node. With the reason `SchemaChanged` or `MasterRefused`,
  wait on another node.
  If the child is `Ready` and `Connected` and the position still times out, wait for it on the
  master, which answers `HistoryMismatch` at once when it does not hold the write.

  Once a master, or a child that is `Ready` and `Connected`, answers `HistoryMismatch`, drop the
  position, read what the database holds now, and decide whether to make the write again.

  A store remembers about the last 1,000 times a master opened it and wrote something. A
  master refuses a position from before them too, though its write is still there. A position
  carried from one request to the next does not get that old in ordinary use.
- A write through a child completes once the child has applied it, so its next read on that
  child sees it without a wait.

Wait once per request, for the position of the last write the request depends on. Between
HTTP requests, carry that position as text: `written.Position.ToString()`, 50 characters, and on
the next request `LatticePosition.Parse(text)`. Keep it in trusted server-side storage, or protect it
against tampering before you send it to the client and verify that on return. Reject a
malformed position (`LatticePosition.TryParse` returns `false`) instead of reading without
it and losing the dependency.
