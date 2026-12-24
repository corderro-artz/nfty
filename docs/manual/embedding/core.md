# Cook and render with Nfty.Core

`Nfty.Core` is the whole engine: reading and writing archives, validation, generation, rendering,
Sets, export, sealing and statistics. The code on this page comes from `samples/Nfty.Embedding.Sample`,
which references `Nfty.Core` and `Nfty.Model`.

```csharp
--8<-- "samples/Nfty.Embedding.Sample/Program.cs:usings"
```

## Read a book and generate

The runnable sample requests three assets with distinct DNA, so its CookBook must permit at least three.

```csharp
--8<-- "samples/Nfty.Embedding.Sample/Program.cs:cook"
```

**You own the images.** Reading a `.cbk` decodes every variant PNG, so `LoadedCookBook` (and the
Recipes and Ingredients inside it) is `IDisposable`, and `using var` frees the whole tree.
`GeneratedSet` and `GeneratedAsset` are disposable too; disposing the set disposes every asset image.

- `Generator.Generate` validates the book itself and throws on any problem, with a message listing
  every one, so there is nothing to pre-check. `Validator.Validate` reports without throwing when you
  want to show problems yourself.
- It holds the whole collection in memory. For a collection too big for that, use
  `Generator.GenerateStreaming`, which yields one asset at a time and hands you its ownership
  (abandoning the enumeration leaves the last one undisposed).
- It rolls sequentially and renders in parallel; `GenerateOptions.Parallelism` sets the width. Output
  is byte-identical at any width.
- Async twins (`GenerateAsync`, `CookBookArchive.ReadAsync`) report progress and honor cancellation.

## Write and read a working Set

Use the saved-source current APIs, not a transient `GeneratedSet`, to issue one
authoritative private record per item. The saved archive and issued media are validated.

```csharp
using Nfty.Core.Output;

var options = new GenerateOptions(Count: 3, Seed: "embed-demo");
var manifest = SetWriter.CookCurrent("mybook.cbk", options, "new-working-set");
SetWriter.PackCurrent("new-working-set", "new-working-set.set");

var inventory = SetReader.SummarizeCurrent("new-working-set", includeDnas: false);
using var view = SetReader.ReadCurrent("new-working-set.set");
foreach (var row in view.Items)
{
    var native = row.Native!;
    Console.WriteLine($"{native.RecipeId}: {native.SetNumber}");
}
```

Choose unused paths with existing parent folders. The inventory operation verifies the
records and media without retaining a gallery snapshot. The disposable current view
owns its verified media paths until disposal. For extension use
`SetWriter.ExtendCurrent` with the exact saved source, original working Set, different
new destination, additional count and seed, and the recorded roll policy. Supply the same
private game-rate table (if originally supplied) and modeler settings.
The original is untouched. Async twins support cancellation and verified progress.
Historical dual-metadata collections are not current editable inputs.

## Render a ticket

```csharp
--8<-- "samples/Nfty.Embedding.Sample/Program.cs:render"
```

`MenuRenderer.Render` uses the same colorizer and compositor as `generate`, so a client rendering a
server's ticket gets identical pixels. You dispose the returned image. Rule rejection consumes a
roll, so the sample keeps the same RNG stream and retries up to 1,000 times; reaching that bound
does not prove the book has no legal selections.

## Write a Menu

```csharp
MenuWriter.Write(book, "book.mnu", new MenuWriteOptions { Art = MenuArtMode.Atlas });
```

It validates first and writes nothing for a book with problems. An atlas past the pixel ceiling throws
`AtlasTooLargeException`; `MenuArtMode.Loose` avoids it.

## Export and seal

Use a held current review plan:

```csharp
using Nfty.Core.Publish.Profiles;

var request = new NativePublishRequest(
    NativePackage.Marketplace, new PublicProfile(PublicTarget.OpenSea), "new-public-copy");
var plan = await SetExporter.PlanCurrentAsync("new-working-set", request);
// Show Summary, Entries, PublicationNotices and DisclosureDigest;
// obtain explicit approval for this exact disclosure before committing.
var approval = plan.Approve(plan.DisclosureDigest);
await SetExporter.CommitCurrentAsync(plan, approval);
```

The last two statements apply only **after** the user approves the exact reviewed
digest. Choose public profile, private package, media and naming deliberately.
For a sealed public critique use `NativePackage.SealedCritique` with a new `.tin` path
and supply the passphrase to the commit operation, never to its receipt.
Current export refuses sealed and historical sources. See [Export a Set](../publishing/export.md).

## Run the sample

```bash
dotnet run --project samples/Nfty.Embedding.Sample -- ./demo/ChestDemo.cbk ./demo/chest.mnu ./out
```

It writes three cooked PNGs, the rendered ticket, and one `.glb` into `./out`.

## See also

- [Make models with Nfty.Model](models.md)
- [Nfty.Core API pages](../reference/api/nfty-core/index.md)
