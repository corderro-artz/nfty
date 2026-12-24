using System.IO;
using Nfty.Core.Formats;
using Nfty.Core.Generation;
using Nfty.Core.Model;
using Nfty.Core.Output;
using Nfty.Core.Publish;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Png;
using SixLabors.ImageSharp.PixelFormats;
using Xunit;

namespace Nfty.Core.Tests;

/// <summary>
/// Stitching a cooked Set into one image. The assertions are on PIXELS at known cell corners,
/// because a sheet whose cells are laid out in the wrong order is still a perfectly valid PNG.
/// </summary>
public class SpriteSheetTests
{
    /// <summary>A book of N distinctly-coloured 4x4 custom variants, so a cell can be identified
    /// from the colour of one pixel.</summary>
    internal static LoadedCookBook Book(int variants, int canvas = 4)
    {
        var images = new Dictionary<string, Image<Rgba32>>();
        var list = new List<Variant>();
        for (int i = 0; i < variants; i++)
        {
            list.Add(new Variant($"v{i}", $"V{i}", 1));
            images[$"v{i}"] = new Image<Rgba32>(canvas, canvas, new Rgba32((byte)(10 + i * 20), 40, 60, 255));
        }

        var ing = new LoadedIngredient
        {
            Manifest = new IngredientManifest("bg", "bg", LayerKind.Custom, null, list),
            VariantImages = images,
        };
        return new LoadedCookBook
        {
            Manifest = new CookBookManifest("cb", "Book", new Dimensions(canvas, canvas),
                new Collection("Sheets", "d", "SH"), new Dictionary<string, double> { ["cat"] = 1 }),
            Recipes =
            [
                new LoadedRecipe
                {
                    Manifest = new RecipeManifest("cat", "Cat", new[] { "bg" },
                        Array.Empty<IncompatibilityRule>()),
                    Ingredients = new[] { ing },
                },
            ],
        };
    }

    private static string Cook(int count, int variants = 6) => SpriteSheetFixture.Cook(count, variants);

    [Fact]
    public void A_sheet_nfty_writes_carries_its_grid()
    {
        string dir = Cook(3);
        try
        {
            using var set = SetReader.ReadCurrent(dir);
            string png = Path.Combine(dir, "sheet.png");
            var layout = SpriteSheet.Fit(3, 4, 4);

            SpriteSheet.Write(set.Items, layout, png);

            Assert.Equal(new SheetGrid(layout.Columns, layout.Rows, 4, 4, 3), SheetGrid.Read(png));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void A_sheet_of_no_assets_carries_no_grid()
    {
        string dir = Cook(1);
        try
        {
            string png = Path.Combine(dir, "empty.png");
            SpriteSheet.Write(Array.Empty<SetItem>(), new SpriteSheetLayout(1, 1, 4, 4), png);
            // Read() would say null for a "count=0" chunk too (Parse refuses it), so look at the raw entries.
            Assert.DoesNotContain(Image.Identify(png).Metadata.GetPngMetadata().TextData,
                t => t.Keyword == SheetGrid.ChunkKeyword);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void Writing_a_sheet_twice_gives_identical_bytes()
    {
        string dir = Cook(3);
        try
        {
            using var set = SetReader.ReadCurrent(dir);
            string a = Path.Combine(dir, "a.png"), b = Path.Combine(dir, "b.png");
            var layout = SpriteSheet.Fit(3, 4, 4);

            SpriteSheet.Write(set.Items, layout, a);
            SpriteSheet.Write(set.Items, layout, b);

            Assert.Equal(File.ReadAllBytes(a), File.ReadAllBytes(b));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void A_SHEET_PLACES_ASSETS_LEFT_TO_RIGHT_THEN_TOP_TO_BOTTOM()
    {
        // THE ASSERTION THE WHOLE FEATURE IS. Cell n must be asset n+1 in the Set's own numbering -
        // that is what makes a sheet addressable, and a sheet laid out down-then-across is still a
        // valid PNG that every other test here would pass.
        string dir = Cook(6);
        try
        {
            using var set = SetReader.ReadCurrent(dir);
            string png = Path.Combine(dir, "sheet.png");
            var layout = new SpriteSheetLayout(3, 2, 4, 4);

            SpriteSheet.Write(set.Items, layout, png);

            using var sheet = Image.Load<Rgba32>(png);
            Assert.Equal(12, sheet.Width);
            Assert.Equal(8, sheet.Height);

            for (int i = 0; i < set.Items.Count; i++)
            {
                using var asset = Image.Load<Rgba32>(set.Items[i].ImagePath);
                int x = i % 3 * 4, y = i / 3 * 4;
                Assert.Equal(asset[0, 0], sheet[x, y]);
                Assert.Equal(asset[3, 3], sheet[x + 3, y + 3]);
            }
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void A_short_last_row_leaves_transparent_cells_rather_than_shrinking_the_grid()
    {
        // That is what a spritesheet looks like, and the alternative renumbers frames: a grid that
        // closed the gap would put asset 5 where an engine indexing rows expects asset 7.
        string dir = Cook(5);
        try
        {
            using var set = SetReader.ReadCurrent(dir);
            string png = Path.Combine(dir, "sheet.png");

            SpriteSheet.Write(set.Items, new SpriteSheetLayout(3, 2, 4, 4), png);

            using var sheet = Image.Load<Rgba32>(png);
            Assert.Equal(0, sheet[10, 6].A);        // the sixth cell, never filled
            Assert.NotEqual(0, sheet[6, 6].A);      // the fifth, which was
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void A_missing_asset_leaves_a_hole_rather_than_failing_the_sheet()
    {
        // The Set browser already takes this position - show the damage rather than refuse to open -
        // and a hole is information: a transparent cell among drawn ones is unmistakable, where a
        // sheet that closed the gap would renumber every frame after it.
        string dir = Cook(4);
        try
        {
            using var set = SetReader.ReadCurrent(dir);
            File.Delete(set.Items[1].ImagePath);
            string png = Path.Combine(dir, "sheet.png");

            SpriteSheet.Write(set.Items, new SpriteSheetLayout(2, 2, 4, 4), png);

            using var sheet = Image.Load<Rgba32>(png);
            Assert.Equal(0, sheet[5, 1].A);         // cell 1, whose file is gone
            Assert.NotEqual(0, sheet[1, 1].A);      // cell 0, still there
            Assert.NotEqual(0, sheet[1, 5].A);      // cell 2, drawn after the failure
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void Fit_is_the_squarest_grid_that_holds_the_collection()
    {
        Assert.Equal(new SpriteSheetLayout(3, 3, 4, 4), SpriteSheet.Fit(9, 4, 4));
        Assert.Equal(new SpriteSheetLayout(4, 4, 4, 4), SpriteSheet.Fit(16, 4, 4));
        Assert.Equal(new SpriteSheetLayout(3, 2, 4, 4), SpriteSheet.Fit(5, 4, 4));
        Assert.Equal(new SpriteSheetLayout(1, 1, 4, 4), SpriteSheet.Fit(1, 4, 4));

        // Square by CELL COUNT, not by pixels: a 4:1 canvas must not produce a grid four cells wide.
        Assert.Equal(4, SpriteSheet.Fit(16, 64, 16).Columns);
    }

    [Fact]
    public void A_GRID_TOO_SMALL_FOR_THE_SET_IS_REFUSED_WITH_THE_NUMBERS()
    {
        // A refusal an author can act on. It names what the grid holds and what the Set has, so the
        // fix is arithmetic rather than guesswork.
        string? problem = SpriteSheet.ProblemWith(new SpriteSheetLayout(2, 2, 4, 4), 9);

        Assert.NotNull(problem);
        Assert.Contains("holds 4", problem, StringComparison.Ordinal);
        Assert.Contains("this Set has 9", problem, StringComparison.Ordinal);
    }

    [Fact]
    public void A_SHEET_PAST_THE_PIXEL_CEILING_IS_REFUSED_BEFORE_ANYTHING_IS_ALLOCATED()
    {
        // A sheet is one contiguous raster, so the ceiling is real rather than defensive: 500 assets
        // at 1000px in a 23x23 grid is 529 megapixels and about 2 GB of RGBA before the encoder sees
        // it. Refusing with the numbers beats an OutOfMemoryException half a minute in.
        var huge = new SpriteSheetLayout(100, 100, 1000, 1000);

        Assert.NotNull(SpriteSheet.ProblemWith(huge, 10_000));
        Assert.Contains("limit", SpriteSheet.ProblemWith(huge, 10_000)!, StringComparison.Ordinal);

        // And the writer throws on the same condition, so a caller that skipped the check still
        // cannot produce a broken sheet.
        Assert.Throws<ArgumentException>(() =>
            SpriteSheet.Write(Array.Empty<SetItem>(), huge, "unused.png"));
    }

    [Fact]
    public void A_long_thin_strip_is_refused_on_its_SIDE_rather_than_its_area()
    {
        // Small in area and still not an image anything can open, which is why the two limits are
        // checked separately.
        var strip = new SpriteSheetLayout(20_000, 1, 4, 4);

        string? problem = SpriteSheet.ProblemWith(strip, 20_000);

        Assert.NotNull(problem);
        Assert.Contains("on a side", problem, StringComparison.Ordinal);
    }

    [Fact]
    public void Progress_is_reported_once_per_asset_and_reaches_the_end()
    {
        string dir = Cook(6);
        try
        {
            using var set = SetReader.ReadCurrent(dir);
            var seen = new List<SpriteSheetProgress>();

            SpriteSheet.Write(set.Items, new SpriteSheetLayout(3, 2, 4, 4),
                Path.Combine(dir, "sheet.png"),
                new SynchronousProgress<SpriteSheetProgress>(seen.Add));

            // Reporting is inline, so every report is in hand here and the last one seen really is
            // the last one sent — which is the invariant this test is about.
            Assert.Equal(6, seen[^1].Placed);
            Assert.Equal(1, seen[^1].Fraction);
            Assert.All(seen, p => Assert.Equal(6, p.Total));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public async Task An_export_that_asks_for_a_sheet_carries_one_and_says_so_first()
    {
        // The plan is what the screen promises, so a sheet that appeared in the output without
        // appearing in the list is the defect this seam exists to prevent.
        string dir = Cook(4);
        string outDir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var req=new NativePublishRequest(NativePackage.ImagesOnly,new(Nfty.Core.Publish.Profiles.PublicTarget.OpenSea),Path.Combine(outDir,"sheet")){SpriteSheet=true,SpriteSheetColumns=2,SpriteSheetRows=2};
            var plan=await SetExporter.PlanCurrentAsync(dir,req);
            Assert.Equal(new SpriteSheetLayout(2,2,4,4),plan.SpriteSheet);
            Assert.Contains(plan.Entries,e=>e.Name=="spritesheet.png");
            string result=await SetExporter.CommitCurrentAsync(plan,plan.Approve(plan.DisclosureDigest));
            string sheet=Path.Combine(result,"spritesheet.png");

            Assert.True(File.Exists(sheet));
            using var image = Image.Load<Rgba32>(sheet);
            Assert.Equal(8, image.Width);
            Assert.Equal(8, image.Height);

            // In the RESULT it is an ordinary entry with a real size, which is what lets the total
            // be honest once the file exists.
            Assert.Contains(plan.Entries, e => e.Name == "spritesheet.png" && e.Length == new FileInfo(sheet).Length && e.Length > 0);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
            Directory.Delete(outDir, recursive: true);
        }
    }

    [Fact]
    public async Task An_export_without_the_option_is_byte_for_byte_what_it_always_was()
    {
        // The axis is additive: a book that does not ask for a sheet must not gain one, and nothing
        // about the plan it already produced may change.
        string dir = Cook(4);
        string outDir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var req=new NativePublishRequest(NativePackage.ImagesOnly,new(Nfty.Core.Publish.Profiles.PublicTarget.OpenSea),Path.Combine(outDir,"no-sheet"));
            var plan=await SetExporter.PlanCurrentAsync(dir,req);
            Assert.Null(plan.SpriteSheet);
            Assert.DoesNotContain(plan.Entries,e=>e.Name.Contains("spritesheet",StringComparison.Ordinal));
            string result=await SetExporter.CommitCurrentAsync(plan,plan.Approve(plan.DisclosureDigest));
            Assert.False(File.Exists(Path.Combine(result,"spritesheet.png")));
            Assert.All(plan.Entries,e=>Assert.Equal(e.Sha256,Wave3SliceHarness.Digest(Path.Combine(result,e.Name))));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
            Directory.Delete(outDir, recursive: true);
        }
    }

    [Fact]
    public async Task An_export_reports_progress_that_ends_at_the_end()
    {
        string dir = Cook(4);
        string outDir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var seen = new List<ExportProgress>();
            var req=new NativePublishRequest(NativePackage.ImagesOnly,new(Nfty.Core.Publish.Profiles.PublicTarget.OpenSea),Path.Combine(outDir,"output")){SpriteSheet=true};
            var planned=new List<ExportProgress>();
            var plan=await SetExporter.PlanCurrentAsync(dir,req,progress:new SynchronousProgress<ExportProgress>(planned.Add));
            Assert.Equal(Enumerable.Range(1,5),planned.Select(p=>p.Done));
            var withoutObserver=await SetExporter.PlanCurrentAsync(dir,req); Assert.Equal(withoutObserver.DisclosureDigest,plan.DisclosureDigest);
            await SetExporter.CommitCurrentAsync(plan,plan.Approve(plan.DisclosureDigest),progress:new SynchronousProgress<ExportProgress>(seen.Add));
            Assert.Equal(Enumerable.Range(1,plan.Entries.Count+1),seen.Select(p=>p.Done));

            Assert.NotEmpty(seen);
            Assert.All(seen, p => Assert.InRange(p.Fraction, 0, 1));
            Assert.Equal(1, seen[^1].Fraction);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
            Directory.Delete(outDir, recursive: true);
        }
    }

    [Theory]
    [InlineData(false,false)]
    [InlineData(true,false)]
    [InlineData(false,true)]
    [InlineData(true,true)]
    public async Task Canceling_from_actual_projection_or_stage_progress_leaves_no_output(bool packed,bool duringCommit)
    {
        using var h=new Wave3SliceHarness();
        string dir=Cook(4);
        try {
            var request=new NativePublishRequest(NativePackage.ImagesOnly,new(Nfty.Core.Publish.Profiles.PublicTarget.OpenSea),h.PathTo(packed?"pack.zip":"folder")){Packed=packed,SpriteSheet=true};
            var before=Wave3SliceHarness.Tree(dir);
            using var cts=new CancellationTokenSource();
            var seen=new List<ExportProgress>();
            var progress=new SynchronousProgress<ExportProgress>(p=>{seen.Add(p);if(p.Done==1)cts.Cancel();});
            if(duringCommit){
                var plan=await SetExporter.PlanCurrentAsync(dir,request);
                await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>SetExporter.CommitCurrentAsync(plan,plan.Approve(plan.DisclosureDigest),ct:cts.Token,progress:progress));
            }else await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>SetExporter.PlanCurrentAsync(dir,request,cts.Token,progress));
            var row=Assert.Single(seen); Assert.Equal(1,row.Done); Assert.True(row.Fraction<1);
            Assert.Empty(Directory.EnumerateFileSystemEntries(h.Dir)); Assert.Equal(before,Wave3SliceHarness.Tree(dir));
        } finally {Directory.Delete(dir,true);}
    }

    /// <summary>
    /// <see cref="Progress{T}"/> hands the callback to the captured SynchronizationContext, and a
    /// console test run has none — so it queues to the thread pool and the reports land after the
    /// assertions have already read the list. That is not a slow machine or a flaky runner: over
    /// 2000 isolated trials the list was still empty 1811 times and short of the final report 158
    /// more. Real work between reports usually lets the pool drain first, which is what made this
    /// fail only sometimes, and only on the runners with the least headroom. Reporting inline makes
    /// delivery ordered and complete by the time the awaited call returns.
    /// <para>Both reporting paths here are sequential, so a plain list is safe to accumulate into.</para>
    /// </summary>
    private sealed class SynchronousProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }
}
