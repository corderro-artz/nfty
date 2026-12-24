using Nfty.Core.Formats;
using Nfty.Core.Generation;
using Nfty.Core.Model;
using Nfty.Core.Output;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace Nfty.Core.Tests;

/// <summary>
/// Whether the CookBook about to extend a Set is the one that cooked it.
///
/// <para>The rule that is easy to get backwards, and is therefore what most of this file is:
/// <b>a null on either side means "cannot tell", which is not "they differ".</b> Both sides are
/// legitimately absent — an unsaved book has no file to hash, a Set can be cooked from one, and an
/// older Set may carry no stamp at all — so warning on a null would fire on the ordinary case and
/// teach the author to ignore the one message that matters.</para>
/// </summary>
public class SetProvenanceTests
{
    private const string ShaA = "a7675bf3aedb558afba2905e75c44a64b1936a71fb77b6bb4fbaa50deebe3e77";
    private const string ShaB = "9e5862c59af759cd6ba2cd26a42b7f0e41567ce8aa96e23e45c13893ed31d2db";

    [Theory]
    [InlineData(null, ShaB)]   // the Set recorded nothing
    [InlineData(ShaA, null)]   // the book never came from a file
    [InlineData(null, null)]   // neither
    public void A_null_on_either_side_cannot_tell_and_so_does_not_warn(string? recorded, string? book) =>
        Assert.Null(SetProvenance.Warning(recorded, book));

    [Fact]
    public void The_same_hash_does_not_warn() => Assert.Null(SetProvenance.Warning(ShaA, ShaA));

    /// <summary><c>set.json</c> is plain JSON a person can edit, and an uppercase copy of a hash is
    /// the same hash — a warning over letter case would be pure noise.</summary>
    [Fact]
    public void The_same_hash_in_a_different_case_does_not_warn() =>
        Assert.Null(SetProvenance.Warning(ShaA, ShaA.ToUpperInvariant()));

    [Fact]
    public void Two_different_hashes_warn_and_name_both()
    {
        string? warning = SetProvenance.Warning(ShaA, ShaB);

        Assert.NotNull(warning);
        Assert.Contains(ShaA, warning, StringComparison.Ordinal);
        Assert.Contains(ShaB, warning, StringComparison.Ordinal);

        // It must say what actually goes wrong, not merely that something differs: extending with a
        // changed book adds assets from a second generation to a collection minted from the first.
        Assert.Contains("seed", warning, StringComparison.Ordinal);
    }

    // ---- the same rule, over real files, since that is where the two hashes actually come from ----

    /// <summary>
    /// Both ends wired up: <c>SetWriter</c> stamps the source archive's hash into <c>set.json</c> at
    /// cook time, <c>CookBookArchive.Read</c> hashes the archive on the way in, and
    /// <c>ReadExisting</c> hands the stamp back for the comparison. Cooking and re-reading the SAME
    /// book must be silent.
    /// </summary>
    [Fact]
    public void A_set_cooked_from_a_book_does_not_warn_about_that_same_book()
    {
        var tmp = Directory.CreateTempSubdirectory();
        try
        {
            string cbk = Path.Combine(tmp.FullName, "book.cbk");
            WriteBook(cbk, ["body", "hat"]);
            string setDir = Path.Combine(tmp.FullName, "set");

            SetWriter.CookCurrent(cbk,new GenerateOptions(2,"s"),setDir);

            using var reopened = CookBookArchive.Read(cbk);
            using var snapshot=SetReader.ReadCurrent(setDir);
            var existing=snapshot.Manifest;

            Assert.Equal(reopened.SourceSha256, existing.CookbookSha256);
            Assert.Null(SetProvenance.Warning(existing.CookbookSha256, reopened.SourceSha256));
        }
        finally { tmp.Delete(recursive: true); }
    }

    /// <summary>
    /// The case the warning exists for: the same recipe with its layers reordered is a different
    /// archive, and — because reordering moves which draw reaches which layer — a different
    /// collection. Nothing but the hash records that.
    /// </summary>
    [Fact]
    public void A_reordered_book_warns_against_a_set_cooked_from_the_original()
    {
        var tmp = Directory.CreateTempSubdirectory();
        try
        {
            string original = Path.Combine(tmp.FullName, "book.cbk");
            string reordered = Path.Combine(tmp.FullName, "reordered.cbk");
            WriteBook(original, ["body", "hat"]);
            WriteBook(reordered, ["hat", "body"]);
            string setDir = Path.Combine(tmp.FullName, "set");

            SetWriter.CookCurrent(original,new GenerateOptions(2,"s"),setDir);

            using var other = CookBookArchive.Read(reordered);
            using var snapshot=SetReader.ReadCurrent(setDir);
            var existing=snapshot.Manifest;

            Assert.NotNull(SetProvenance.Warning(existing.CookbookSha256, other.SourceSha256));
        }
        finally { tmp.Delete(recursive: true); }
    }

    /// <summary>Working Set identity must be established before reading extension inputs.</summary>
    [Fact]
    public void An_unreadable_manifest_refuses_extension_without_mutation()
    {
        var tmp = Directory.CreateTempSubdirectory();
        try
        {
            string cbk = Path.Combine(tmp.FullName, "book.cbk");
            WriteBook(cbk, ["body", "hat"]);
            string setDir = Path.Combine(tmp.FullName, "set");

            SetWriter.CookCurrent(cbk,new GenerateOptions(2,"s"),setDir);

            File.WriteAllText(Path.Combine(setDir, "set.json"), "{ this is not json");

            string dest=Path.Combine(tmp.FullName,"grown");
            var ex=Assert.Throws<CorruptSetException>(()=>SetWriter.ExtendCurrent(cbk,setDir,dest,new GenerateOptions(1,"next")));
            Assert.False(Directory.Exists(dest));
            Assert.Contains("set.json", ex.Message);
            Assert.Equal("{ this is not json", File.ReadAllText(Path.Combine(setDir, "set.json")));
            Assert.Equal(2, Directory.GetFiles(Path.Combine(setDir, "nfty"), "*.json").Length);
        }
        finally { tmp.Delete(recursive: true); }
    }

    [Fact]
    public void A_folder_that_is_not_a_set_yet_records_nothing_rather_than_failing()
    {
        var tmp = Directory.CreateTempSubdirectory();
        try
        {
            Assert.False(SetReader.IsCurrentFolder(tmp.FullName));
            Assert.Empty(Directory.EnumerateFileSystemEntries(tmp.FullName));
        }
        finally { tmp.Delete(recursive: true); }
    }

    /// <summary>
    /// <b>The warning must survive being heeded — or ignored.</b> Extending stamps a fresh
    /// <c>set.json</c>, and it used to stamp the hash of the book in hand, so the very first mismatched
    /// extend erased the record it had just warned about. The collection was then genuinely mixed while
    /// claiming a single origin: the second book, which had minted the <i>fewest</i> of its assets.
    ///
    /// <para>Both halves of the damage are asserted, because the second is the one that misleads
    /// rather than merely forgets: a further extend with the wrong book fell silent, and one with the
    /// <i>right</i> book — the one that actually cooked the collection — started warning. The check
    /// did not just stop working, it inverted.</para>
    /// </summary>
    [Fact]
    public void Extending_with_the_wrong_book_does_not_overwrite_the_set_s_record_of_its_origin()
    {
        var tmp = Directory.CreateTempSubdirectory();
        try
        {
            string original = Path.Combine(tmp.FullName, "book.cbk");
            string reordered = Path.Combine(tmp.FullName, "reordered.cbk");
            WriteBook(original, ["body", "hat"]);
            WriteBook(reordered, ["hat", "body"]);
            string setDir = Path.Combine(tmp.FullName, "set");

            var issued=SetWriter.CookCurrent(original,new GenerateOptions(2,"s"),setDir);
            var before=Wave3SliceHarness.Tree(setDir);
            string dest=Path.Combine(tmp.FullName,"grown");
            Assert.Throws<InvalidDataException>(()=>SetWriter.ExtendCurrent(reordered,setDir,dest,new GenerateOptions(1,"s2")));
            Assert.False(Path.Exists(dest));
            Assert.Equal(before,Wave3SliceHarness.Tree(setDir));
            using var read=SetReader.ReadCurrent(setDir);
            var after=read.Manifest;
            Assert.Equal(issued.CookbookSha256,after.CookbookSha256);

            // The check still works afterwards, and still points the same way.
            using var wrongAgain = CookBookArchive.Read(reordered);
            using var right = CookBookArchive.Read(original);
            Assert.NotNull(SetProvenance.Warning(after.CookbookSha256, wrongAgain.SourceSha256));
            Assert.Null(SetProvenance.Warning(after.CookbookSha256, right.SourceSha256));
        }
        finally { tmp.Delete(recursive: true); }
    }

    /// <summary>Missing provenance is never proof: do not backfill a file from an approved source.</summary>
    [Fact]
    public void A_set_that_recorded_no_origin_cannot_be_extended_or_backfilled()
    {
        using var tmp=new Wave3SliceHarness();
        string cbk=tmp.PathTo("book.cbk"),dir=tmp.PathTo("set"),dest=tmp.PathTo("grown");
        WriteBook(cbk,["body","hat"]);
        SetWriter.CookCurrent(cbk,new GenerateOptions(2,"s"),dir);
        string header=SetLayout.ManifestPath(dir);
        var json=System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllBytes(header))!.AsObject();
        json["cookbookSha256"]=null;
        File.WriteAllText(header,json.ToJsonString(Json.Options));
        var before=Wave3SliceHarness.Tree(dir);
        Assert.ThrowsAny<Exception>(()=>SetWriter.ExtendCurrent(cbk,dir,dest,new GenerateOptions(1,"s2")));
        Assert.False(Path.Exists(dest));
        Assert.Equal(before,Wave3SliceHarness.Tree(dir));
    }

    /// <summary>A 1x1 two-layer book, written to <paramref name="path"/> with the given layer order —
    /// the whole point being that two orders of the same layers are two different archives.</summary>
    private static void WriteBook(string path, IReadOnlyList<string> layerOrder)
    {
        var ingredients = layerOrder.Select(id => new LoadedIngredient
        {
            Manifest = new IngredientManifest(id, id, LayerKind.Custom, null,
                [new Variant("a", "A", 1), new Variant("b", "B", 1)]),
            VariantImages = new Dictionary<string, Image<Rgba32>>(StringComparer.Ordinal)
            {
                ["a"] = new(1, 1, new Rgba32(10, 20, 30, 255)),
                ["b"] = new(1, 1, new Rgba32(40, 50, 60, 255)),
            },
        }).ToList();

        try
        {
            var recipe = new LoadedRecipe
            {
                Manifest = new RecipeManifest("cat", "Cat", layerOrder, []),
                Ingredients = ingredients,
            };
            var manifest = new CookBookManifest("cb", "Book", new Dimensions(1, 1),
                new Collection("Book", "provenance fixture", "BK"),
                new Dictionary<string, double> { ["cat"] = 1 });

            CookBookArchive.Write(path, manifest, [recipe]);
        }
        finally { foreach (var ing in ingredients) ing.Dispose(); }
    }
}
