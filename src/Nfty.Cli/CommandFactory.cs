using System.CommandLine;
using System.Globalization;
using Nfty.Core;
using Nfty.Core.Demo;
using Nfty.Core.Editing;
using Nfty.Core.Formats;
using Nfty.Core.Generation;
using Nfty.Core.Imaging;
using Nfty.Core.Model;
using Nfty.Core.Output;
using Nfty.Core.Publish;
using Nfty.Core.Stats;
using Nfty.Model;
using Nfty.Ticket;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Png;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;

namespace Nfty.Cli;

/// <summary>
/// Builds the command surface across its main, authoring, modeling, publishing and sheet partials.
/// Handler failures propagate to <c>Program</c>, which reports parsing and invocation failures
/// through <see cref="ErrorReport"/>.
/// </summary>
public static partial class CommandFactory
{
    /// <summary>
    /// Recursive, so it works on any subcommand rather than only before one. Read by
    /// <c>Program</c> when a command throws, to decide whether the trace is wanted.
    /// </summary>
    public static Option<bool> VerboseOption { get; } = new("--verbose")
    {
        Description = "On error, print the full stack trace as well as the message.",
        Recursive = true,
    };

    /// <summary>
    /// How wide the heavy work may run. Recursive like <c>--verbose</c>, so one declaration covers
    /// <c>generate</c>, <c>extend</c>, <c>menu</c>, <c>export</c>, <c>model</c> and <c>inspect --voxel</c>.
    /// Never recorded: the count changes how fast a run goes and nothing it writes.
    /// </summary>
    public static Option<string?> ThreadsOption { get; } = BuildThreadsOption();

    /// <summary>Worded when the command tree is built, so the default it names is this machine's.</summary>
    private static string ThreadsDescription() =>
        "Worker threads for heavy work: a whole number, or 'max' (0 also means all). "
        + $"The count never changes what is written. (default: {Parallelism.DefaultDegree} of "
        + $"{Parallelism.LogicalProcessors} logical processors; "
        + $"{Parallelism.EnvironmentVariable} sets it when this is not given)";

    /// <summary>Builds the recursive thread option and its input validator.</summary>
    private static Option<string?> BuildThreadsOption()
    {
        var option = new Option<string?>("--threads")
        {
            Description = ThreadsDescription(),
            Recursive = true,
        };
        option.Validators.Add(result =>
        {
            if (!result.TryGetValue<string?>(out var text)) return;
            if (text is not null && !Parallelism.TryParse(text, out _))
                result.AddError($"--threads takes a whole number or 'max', not '{text}'.");
        });
        return option;
    }

    /// <summary>
    /// The thread count a command runs with: <c>--threads</c>, else <c>NFTY_THREADS</c>, else the
    /// default (two thirds of the logical processors). A count above the machine's runs at the
    /// machine's and says so on stderr. An invalid <c>NFTY_THREADS</c> is an error naming the variable.
    /// </summary>
    /// <param name="parse">The parsed command line.</param>
    /// <returns>The requested parallelism; its effective worker count is capped to the machine.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="parse"/> is null.</exception>
    /// <exception cref="ArgumentException"><c>NFTY_THREADS</c> is set to something that is not a count.</exception>
    public static Parallelism ResolveThreads(ParseResult parse)
    {
        ArgumentNullException.ThrowIfNull(parse);
        var given = parse.GetValue(ThreadsOption);
        string label;
        string text;
        if (given is not null) { label = "--threads"; text = given; }
        else if (Environment.GetEnvironmentVariable(Parallelism.EnvironmentVariable) is { } env
                 && !string.IsNullOrWhiteSpace(env))
        {
            label = Parallelism.EnvironmentVariable;
            text = env.Trim();
        }
        else return Parallelism.Default;

        if (!Parallelism.TryParse(text, out var p))
            throw new ArgumentException(
                $"{label} must be a whole number or 'max', not '{text}'.");

        var lp = Math.Max(1, Parallelism.LogicalProcessors);
        if (p.Requested > lp)
            Console.Error.WriteLine(label == "--threads"
                ? $"--threads {p.Requested} exceeds {lp} logical processors; using {lp}."
                : $"{label}={p.Requested} exceeds {lp} logical processors; using {lp}.");
        return p;
    }

    /// <summary>Builds the root command with every subcommand attached.</summary>
    /// <returns>A parser-ready root command.</returns>
    public static RootCommand Build()
    {
        var root = new RootCommand("nfty — layered NFT asset generator");
        root.Options.Add(VerboseOption);
        ThreadsOption.Description = ThreadsDescription();
        root.Options.Add(ThreadsOption);
        root.Subcommands.Add(Demo());
        root.Subcommands.Add(Inspect());
        root.Subcommands.Add(Validate());
        root.Subcommands.Add(Stats());
        root.Subcommands.Add(Preview());
        root.Subcommands.Add(ModelCommand());
        root.Subcommands.Add(Generate());
        root.Subcommands.Add(Extend());
        root.Subcommands.Add(Menu());
        root.Subcommands.Add(Serve());
        root.Subcommands.Add(Export());
        root.Subcommands.Add(SheetGroup());
        root.Subcommands.Add(IpfsGroup());
        root.Subcommands.Add(ShareGroup());
        root.Subcommands.Add(NewGroup());
        root.Subcommands.Add(AddGroup());
        root.Subcommands.Add(MoveGroup());
        root.Subcommands.Add(RemoveGroup());
        root.Subcommands.Add(SetGroup());
        return root;
    }

    /// <summary>Creates the embedded-demo extraction command, preserving an edited copy by default.</summary>
    private static Command Demo()
    {
        var outDir = new Argument<string>("directory")
        {
            Description = "Folder to write the demo CookBook into. Created if it is not there.",
            DefaultValueFactory = _ => ".",
        };
        var force = new Option<bool>("--force")
        {
            Description = "Overwrite a copy that is already there. Without this, an existing "
                + "ChestDemo.cbk is left exactly as it is — the demo is meant to be edited, and "
                + "silently reverting someone's work is worse than refusing to write.",
        };
        var cmd = new Command("demo",
            "Write out the built-in demo CookBook. " + DemoCookBook.Summary
                + " It is embedded in the program, so this works on a copy with nothing beside it.")
        { outDir, force };
        cmd.SetAction(parse =>
        {
            var dir = parse.GetValue(outDir)!;
            var path = Path.GetFullPath(Path.Combine(dir, DemoCookBook.FileName));
            var existed = File.Exists(path);
            var written = DemoCookBook.WriteTo(dir, parse.GetValue(force));
            Console.WriteLine(existed && !parse.GetValue(force)
                ? $"{written} is already there — left as it is. Pass --force to replace it."
                : $"Wrote {written}");
            return 0;
        });
        return cmd;
    }

    /// <summary>Creates archive, Set and upload-bundle inspection with optional source-art scanning.</summary>
    private static Command Inspect()
    {
        var path = new Argument<string>("file")
        {
            Description = "Path to a .cbk, .rcp, .igt, .ktn, .set or .tin file, a cooked Set folder, or a marketplace upload bundle folder.",
        };
        var key = KeyOption();
        var voxel = new Option<bool>("--voxel")
        {
            Description = "Also report voxel readiness: which variants carry PARTIAL alpha, which a "
                + "voxel converter cannot resolve (it must drop the pixel or make it solid). Partial "
                + "alpha is legal — this is a report, not a validation — so it is opt-in, and it "
                + "costs a full scan of every variant image. Not available for a Kitchen or a "
                + "cooked Set, both of which list paths without opening them.",
        };
        var metadata = new Option<bool>("--metadata") { Description = "Print private owner blocks as a reusable edit batch." };
        var explain = new Option<bool>("--explain") { Description = "Include local private values in the selection trace." };
        var selection = SelectionOption();
        var ticket = TicketOption();
        var forced = ForcedOption();
        var json = JsonOption();
        var native = NativeOption();
        var item = ItemOption();
        var profile = ProfileOption();
        var cmd = new Command("inspect",
            "Print the tree of a CookBook, Recipe or Ingredient, showing each Recipe's, "
                + "Ingredient's and Variant's [id] alongside its name, and each Recipe's rules "
                + "with the positions `remove rule` addresses them by. Those ids — not the display names — are "
                + "what --recipe and --variant expect elsewhere on this command line, so inspect "
                + "is how you find them. Given a Kitchen, lists what that workspace holds; given a "
                + "cooked Set, reports what that run actually produced; given a sealed export, says "
                + "what it holds, and — with the passphrase — what is inside it.")
        { path, voxel, key, metadata, explain, selection, ticket, forced, json, native, item, profile };
        cmd.SetAction(parse =>
        {
            string file = parse.GetValue(path)!;
            if (parse.IsGiven(forced) || parse.IsGiven(metadata) || parse.IsGiven(selection) || parse.IsGiven(ticket) || parse.IsGiven(explain) ||
                parse.IsGiven(json) || parse.IsGiven(native) || parse.IsGiven(item) || parse.IsGiven(profile))
                return ItemCommand(parse.GetValue(json), () =>
                {
                    if (parse.IsGiven(forced) && !parse.IsGiven(selection) && !parse.IsGiven(ticket)) throw new ArgumentException("--forced-recipe requires a selection or pinned ticket.");
                    if (Archives.TryKindOf(file, out var kind) && kind == ArchiveKind.Sealed)
                    {
                        if (parse.IsGiven(voxel) || parse.IsGiven(metadata) || parse.IsGiven(selection) ||
                            parse.IsGiven(ticket) || parse.IsGiven(explain) || parse.IsGiven(item))
                            throw new ArgumentException("Inspect a view-only sealed package separately.");
                        return InspectPublicSeal(file, parse.GetValue(profile), parse.GetValue(key));
                    }
                    if (parse.IsGiven(profile)) throw new ArgumentException("Use validate --profile for a public token.");
                    if (parse.IsGiven(voxel) || parse.IsGiven(key)) throw new ArgumentException("Use --voxel or --key separately.");
                    if (parse.IsGiven(selection) || parse.IsGiven(ticket))
                    {
                        if (parse.IsGiven(metadata) || parse.IsGiven(item)) throw new ArgumentException("Inspect a selection separately.");
                        return ExactPreview(file, parse.GetValue(selection), parse.GetValue(ticket), parse.GetValue(explain), forced: parse.GetValue(forced));
                    }
                    if (parse.IsGiven(explain)) throw new ArgumentException("--explain requires --selection or --ticket.");
                    if (parse.GetValue(metadata))
                    {
                        if (parse.IsGiven(item)) throw new ArgumentException("Choose an archive or a Set item.");
                        return OwnerBlocks(file);
                    }
                    return NativeDetails(file, parse.GetValue(item), false, parse.GetValue(json));
                });
            bool wantVoxel = parse.GetValue(voxel);
            var threads = ResolveThreads(parse);
            string? keySpec = parse.GetValue(key);

            // Before KindOf, because a Set is the one kind that is also a FOLDER and KindOf resolves
            // an extension. `generate --out ./collection` writes a folder and `--pack` is optional,
            // so `inspect ./collection` is the very next thing a person types — and it used to fail
            // with "has no extension", which describes the mechanism rather than the situation.
            if (SetReader.IsCurrentFolder(file) ||
                (File.Exists(file) && Path.GetFileName(file).Equals(SetLayout.ManifestFile, StringComparison.OrdinalIgnoreCase)))
            {
                PrintSet(file, wantVoxel, threads);
                return 0;
            }

            // A marketplace export left without set.json is not a Set, so it is summarized as what it
            // is - an upload bundle - to check it before uploading. Also a packed .set without one.
            if (MarketplaceBundle.IsBundle(file)) { PrintBundle(file, wantVoxel); return 0; }

            var kind = Archives.KindOf(file);
            switch (kind)
            {
                case ArchiveKind.CookBook:
                {
                    using var cb = CookBookArchive.ReadForNativeItems(file, threads);
                    PrintCookBook(cb);
                    if (wantVoxel) PrintVoxel(cb.Manifest.Name, VoxelReport.Scan(cb, threads));
                    break;
                }
                case ArchiveKind.Recipe:
                {
                    using var recipe = RecipeArchive.ReadForNativeItems(file, threads);
                    PrintRecipe(recipe, weight: null, indent: "", canvas: recipe.Manifest.Canvas is { } own
                        ? $"{own.Width}x{own.Height}" : "from book");
                    if (wantVoxel) PrintVoxel(recipe.Manifest.Name, VoxelReport.Scan(recipe, threads));
                    break;
                }
                case ArchiveKind.Ingredient:
                {
                    using var ing = IngredientArchive.ReadForNativeItems(file, threads);
                    PrintIngredient(ing, indent: "");
                    if (wantVoxel) PrintVoxel(ing.Manifest.Name, VoxelReport.Scan(ing, threads));
                    break;
                }
                case ArchiveKind.Kitchen:
                {
                    // Nothing to dispose: a Kitchen lists PATHS rather than loading the archives it
                    // names, precisely so inspecting a workspace does not decode every PNG in it.
                    // --voxel would have to open every one, so it is refused rather than quietly
                    // ignored — an option that silently does nothing is worse than one that says no.
                    if (wantVoxel)
                        throw new InvalidOperationException(
                            "--voxel needs artwork to scan, and a Kitchen lists paths without opening "
                            + "them. Run it on one of the CookBooks the listing names.");
                    Console.Write(KitchenReport.Render(Kitchen.Open(file)));
                    break;
                }
                // The only kind here that is read but never authored, and the one most likely to
                // have been handed to you by somebody else — which is exactly why it needs a way to
                // be looked at. See the Set arm's note in ArchiveKind.
                case ArchiveKind.Set: PrintSet(file, wantVoxel, threads); break;
                // The header prints with no passphrase at all, which is the whole reason it is
                // outside the encryption: a recipient who has not found the key yet is still told
                // what they are holding, rather than meeting a parse failure.
                case ArchiveKind.Sealed:
                    if (wantVoxel)
                        throw new InvalidOperationException(
                            "--voxel scans the ARTWORK a book is built from, and a sealed export "
                            + "holds finished assets. Run it on the CookBook that produced them.");
                    PrintSealed(file, keySpec);
                    break;
                case ArchiveKind.Menu:
                {
                    // Unlike the Kitchen and Set refusals above, a Menu carries its source variants,
                    // uncolorized — exactly the art --voxel wants, cropped cell by cell.
                    using var menu = MenuArchive.Open(file);
                    PrintMenu(menu);
                    if (wantVoxel) PrintVoxel(menu.Book.CollectionName, VoxelReport.Scan(menu, threads));
                    break;
                }
                default:
                    // Archives.KindOf already rejects an unknown extension before we get here,
                    // so this only guards against a future ArchiveKind case added without a
                    // matching inspect branch.
                    throw new NotSupportedException($"inspect does not know how to print archive kind '{kind}'.");
            }
            return 0;
        });
        return cmd;
    }

    /// <summary>Prints a borrowed book's identity, palette and recipe tree.</summary>
    private static void PrintCookBook(LoadedCookBook cb)
    {
        // Uniform books print exactly as they always did; a mixed one names the default (what a
        // recipe stating no canvas takes) and how many sizes there are, then each recipe's own.
        var sizes = CookBookCanvas.Distinct(cb);
        var def = cb.Manifest.Canvas;
        Console.WriteLine(sizes.Count > 1
            ? $"CookBook: {cb.Manifest.Name} (default {def.Width}x{def.Height}, mixed: {sizes.Count} sizes)"
            : $"CookBook: {cb.Manifest.Name} ({def.Width}x{def.Height})");

        // What the book PUBLISHES under, and the figures an author set on it: the collection name is
        // the "<name> #n" every asset carries, which the line above (the book's own name) is not.
        var info = cb.Manifest.Collection;
        Console.WriteLine($"  Collection: {info.Name} ({info.Symbol})");
        if (info.Description.Length > 0) Console.WriteLine($"  Description: {info.Description}");
        Console.WriteLine("  Target supply: " + (cb.Manifest.TargetSupply is int supply
            ? supply.ToString("N0", CultureInfo.InvariantCulture) : "(none)"));
        if (cb.Manifest.RecipeOrder is { Count: > 0 } order)
            Console.WriteLine("  Recipe order: " + string.Join(", ", order));

        // A book's palette travels inside the archive, so a collection handed to someone else brings
        // its colors with it — and nothing else in the CLI would have shown they were there.
        // Printed as the specs it is stored as: the same form an author types.
        if (cb.Manifest.Palette is { Count: > 0 } specs)
        {
            Console.WriteLine($"  Palette: {specs.Count} swatch{(specs.Count == 1 ? "" : "es")}");
            foreach (var spec in specs) Console.WriteLine($"    {spec}");
        }

        foreach (var r in cb.Recipes)
        {
            var size = CookBookCanvas.Of(cb, r.Manifest.Id);
            PrintRecipe(r, cb.Manifest.RecipeWeights.GetValueOrDefault(r.Manifest.Id), "  ",
                sizes.Count > 1 ? $"{size.Width}x{size.Height}" : null);
        }
    }

    /// <summary>Prints a cooked Set's report, from a packed <c>.set</c> or from the folder one was
    /// generated into. One method for both, because they are one question.</summary>
    private static void PrintSet(string path, bool wantVoxel, Parallelism threads)
    {
        // Refused rather than quietly ignored, exactly as it is for a Kitchen, and for a reason
        // stronger than "there is nothing to scan": a Set's images are OUTPUT. Partial alpha in one
        // came from a variant in the book that made it, which is where it can still be fixed, so
        // pointing there is more useful than scanning ten thousand finished PNGs to say so.
        if (wantVoxel)
            throw new InvalidOperationException(
                "--voxel scans the ARTWORK a book is built from, and a cooked Set is the output "
                + "rather than the source. Run it on the CookBook that produced this Set, where a "
                + "partial-alpha variant is something you can still change.");

        using var set = SetReader.ReadCurrent(path);
        Console.Write(SetReport.Render(set));
    }

    /// <summary>Prints the summary of an upload bundle: a marketplace export with no <c>set.json</c>.</summary>
    private static void PrintBundle(string path, bool wantVoxel)
    {
        if (wantVoxel)
            throw new InvalidOperationException(
                "--voxel scans the ARTWORK a book is built from, and an upload bundle holds finished assets. "
                + "Run it on the CookBook that produced them.");
        using var bundle = MarketplaceBundle.Read(path);
        Console.Write(BundleReport.Render(bundle));
    }

    /// <summary>Prints the voxel-readiness report under whatever tree was just printed. Rendered in
    /// Core so the CLI and the GUI show byte-identical text.</summary>
    private static void PrintVoxel(string title, IReadOnlyList<VoxelVariant> rows)
    {
        Console.WriteLine();
        Console.Write(VoxelReport.Render(title, rows));
    }

    /// <summary>Prints a borrowed recipe's real layer order and numbered rules, tolerating missing IDs.</summary>
    private static void PrintRecipe(LoadedRecipe recipe, double? weight, string indent, string? canvas = null)
    {
        // `canvas` is null for a uniform book (nothing to say), "WxH" on a mixed book's row, and for a
        // loose .rcp either its stated "WxH" or "from book" - printed on its own line there.
        string suffix = weight is double w
            ? $" (weight={w.ToString(CultureInfo.InvariantCulture)}{(canvas is null ? "" : ", canvas=" + canvas)})"
            : string.Empty;
        Console.WriteLine($"{indent}Recipe: {recipe.Manifest.Name} [{recipe.Manifest.Id}]{suffix}");
        if (weight is null && canvas is not null) Console.WriteLine($"{indent}  canvas: {canvas}");

        // inspect is a diagnostic run on any file, including a malformed one — the very case a
        // user reaches for it. So resolve tolerantly (last id wins, like Validator) and name a
        // dangling layerOrder entry rather than throwing a raw KeyNotFoundException at someone
        // trying to see what is wrong.
        var byId = RecipeLayers.ById(recipe);
        foreach (var layerId in recipe.Manifest.LayerOrder)
        {
            if (byId.TryGetValue(layerId, out var ing))
                PrintIngredient(ing, indent + "  ", recipe.Manifest.AbsentPercentOf(layerId));
            else Console.WriteLine($"{indent}  Ingredient: <missing '{layerId}'>");
        }

        // Rules were invisible in every text surface the product has, which made `remove rule`
        // unusable before this existed: a rule is addressed by position, and nothing printed one.
        // Listed after the layers because every rule names them.
        for (int i = 0; i < recipe.Manifest.Rules.Count; i++)
            Console.WriteLine($"{indent}  Rule {i + 1}: {RuleLine(recipe.Manifest.Rules[i])}");
    }

    /// <summary>
    /// One ingredient, with the chance its owning recipe leaves it out. The chance lives on the
    /// RECIPE, so it is passed in rather than read off the ingredient — an .igt inspected on its own
    /// has no owning recipe and therefore no chance to print, which is exactly right. The ID is
    /// printed with the kind: `add rule --when` takes an ingredient id, and inspect is where the
    /// user reads it.
    /// </summary>
    private static void PrintIngredient(LoadedIngredient ing, string indent, double absentPercent = 0)
    {
        Console.WriteLine(
            $"{indent}Ingredient: {ing.Manifest.Name} [{ing.Manifest.Id}] ({ing.Manifest.Kind}){AbsentSuffix(absentPercent)}");
        foreach (var v in ing.Manifest.Variants)
            Console.WriteLine(VariantLine(indent, v.Name, v.Id, v.Weight));
    }

    /// <summary>The "  absent 20%" / "  never appears" tail of an ingredient line; empty when the layer
    /// always appears. Shared by the book and the Menu printer so the two cannot word it apart.</summary>
    private static string AbsentSuffix(double absentPercent) =>
        absentPercent > 0
            ? absentPercent >= 100
                ? "  never appears"
                : $"  absent {Pct(absentPercent)}"
            : string.Empty;

    /// <summary>One variant line under an ingredient printed at <paramref name="indent"/>.</summary>
    private static string VariantLine(string indent, string name, string id, double weight) =>
        $"{indent}  Variant: {name} [{id}] (w={weight.ToString(CultureInfo.InvariantCulture)})";

    /// <summary>
    /// A Menu's tree: recipes, layers, variants, its art mode/size, and the source book's hash —
    /// the same shape <see cref="PrintCookBook"/> prints, over the Menu's own flattened types
    /// rather than the <c>Loaded*</c> ones, since a Menu carries no decoded pixels to build those
    /// from.
    /// </summary>
    private static void PrintMenu(MenuArchive menu)
    {
        var book = menu.Book;
        var sizes = book.Recipes.Select(r => book.CanvasOf(r.Id)).Distinct().ToList();
        Console.WriteLine(sizes.Count > 1
            ? $"Menu: {book.CollectionName} (default {book.Canvas.Width}x{book.Canvas.Height}, mixed: {sizes.Count} sizes)"
            : $"Menu: {book.CollectionName} ({book.Canvas.Width}x{book.Canvas.Height})");
        Console.WriteLine("  Source book: " + (book.SourceCookBookSha256 ?? "(unknown — not built from a file)"));
        Console.WriteLine(book.Art.Mode == MenuArtMode.Atlas
            ? $"  Art: atlas {book.Art.AtlasWidth}x{book.Art.AtlasHeight}, "
                + $"{book.Art.Cells.Count} cell{(book.Art.Cells.Count == 1 ? "" : "s")}"
            : $"  Art: loose, {book.Art.Cells.Count} cell{(book.Art.Cells.Count == 1 ? "" : "s")}");

        foreach (var recipe in book.Recipes) PrintMenuRecipe(recipe, "  ", sizes.Count > 1 ? book.CanvasOf(recipe.Id) : null);
    }

    /// <summary>Prints one Menu recipe in its recorded layer order.</summary>
    private static void PrintMenuRecipe(MenuRecipe recipe, string indent, Dimensions? canvas = null)
    {
        string size = canvas is { } c ? $", canvas={c.Width}x{c.Height}" : string.Empty;
        Console.WriteLine(
            $"{indent}Recipe: {recipe.Name} [{recipe.Id}] (weight={recipe.Weight.ToString(CultureInfo.InvariantCulture)}{size})");

        var byId = Lookup.ById(recipe.Layers, l => l.Id);
        foreach (string layerId in recipe.LayerOrder)
        {
            if (byId.TryGetValue(layerId, out var layer))
                PrintMenuLayer(layer, indent + "  ", recipe.AbsentPercentOf(layerId));
            else
                Console.WriteLine($"{indent}  Ingredient: <missing '{layerId}'>");
        }

        for (int i = 0; i < recipe.Rules.Count; i++)
            Console.WriteLine($"{indent}  Rule {i + 1}: {RuleLine(recipe.Rules[i])}");
    }

    /// <summary>Prints a Menu layer, its absence chance and weighted variants.</summary>
    private static void PrintMenuLayer(MenuLayer layer, string indent, double absentPercent)
    {
        Console.WriteLine($"{indent}Ingredient: {layer.Name} [{layer.Id}] ({layer.Kind}){AbsentSuffix(absentPercent)}");
        foreach (var v in layer.Variants)
            Console.WriteLine(VariantLine(indent, v.Name, v.Id, v.Weight));
    }

    /// <summary>Creates validation for a complete book or a standalone recipe or ingredient.</summary>
    private static Command Validate()
    {
        var path = new Argument<string>("file") { Description = "A .cbk, .rcp, .igt, native Set, native item, or public token with --profile." };
        var native = NativeOption();
        var json = JsonOption();
        var profile = ProfileOption();
        var lint = new Option<bool>("--open-rarity") { Description = "Report token-local ranking warnings with --profile." };
        var erc721 = new Option<bool>("--erc721-collection") { Description = "Confirm ERC-721 status for --open-rarity." };
        var cmd = new Command("validate",
            "Check a CookBook, Recipe or Ingredient for problems and report every one found (id "
                + "collisions, rule conflicts, canvas mismatches, etc.) instead of stopping at the "
                + "first. A loose .rcp or .igt is checked for everything that needs no canvas. "
                + "generate runs the CookBook check itself and refuses to run over a broken "
                + "CookBook, so this command exists for humans who want to see what's wrong "
                + "before generating.")
        { path, native, json, profile, lint, erc721 };
        cmd.SetAction(parse =>
        {
            string file = parse.GetValue(path)!;
            if (parse.IsGiven(profile) || parse.IsGiven(lint) || parse.IsGiven(erc721))
                return ItemCommand(parse.GetValue(json), () => parse.GetValue(native)
                    ? throw new ArgumentException("Public profiles do not apply to native records.")
                    : ValidatePublic(file, parse.GetValue(profile) ?? throw new ArgumentException("--profile required."),
                        parse.GetValue(lint), parse.GetValue(erc721)));
            if (parse.GetValue(native) || parse.GetValue(json) || IsNativeInput(file))
                return ItemCommand(parse.GetValue(json), () => ValidateNative(file));
            IReadOnlyList<string> problems;
            switch (Archives.KindOf(file))
            {
                case ArchiveKind.CookBook:
                    using (var cb = CookBookArchive.ReadForNativeItems(file)) problems = Validator.Validate(cb);
                    break;
                case ArchiveKind.Recipe:
                    using (var rcp = RecipeArchive.ReadForNativeItems(file)) problems = Validator.ValidateRecipe(rcp);
                    break;
                case ArchiveKind.Ingredient:
                    using (var igt = IngredientArchive.ReadForNativeItems(file)) problems = Validator.ValidateIngredient(igt);
                    break;
                default:
                    throw new InvalidOperationException(
                        $"validate checks a .cbk, .rcp or .igt; '{file}' is none of those.");
            }
            if (problems.Count == 0) { Console.WriteLine("OK — no problems."); return 0; }
            foreach (var p in problems) Console.Error.WriteLine(p);
            return 1;
        });
        return cmd;
    }

    /// <summary>Creates the command that prints Core's invariant book-odds report.</summary>
    private static Command Stats()
    {
        var path = new Argument<string>("cookbook") { Description = "Path to a .cbk file." };
        var selection = SelectionOption();
        var ticket = TicketOption();
        var forced = ForcedOption();
        var unlimited = new Option<bool>("--unlimited") { Description = "Price an exact selection under a duplicate-allowed cook policy." };
        var json = JsonOption();
        var item = ItemOption();
        var native = NativeOption();
        var cmd = new Command("stats",
            "Show the odds this CookBook's weights imply: percent share per Recipe, and percent "
                + "share per Variant across the whole collection — computed from the CookBook's "
                + "configured weights, not from an actual generated Set.")
        { path, selection, ticket, forced, unlimited, json, native, item };
        cmd.Validators.Add(result => result.RejectUnless(result.IsGiven(selection) || result.IsGiven(ticket),
            "applies only to exact selection or ticket odds; existing items already record their roll policy.", forced, unlimited));
        cmd.SetAction(parse =>
        {
            var file = parse.GetValue(path)!;
            if (parse.IsGiven(selection) || parse.IsGiven(ticket) || parse.IsGiven(item) ||
                parse.GetValue(json) || parse.GetValue(native) || IsNativeInput(file))
                return ItemCommand(parse.GetValue(json), () => parse.IsGiven(selection) || parse.IsGiven(ticket)
                    ? parse.IsGiven(item) ? throw new ArgumentException("Choose a selection or a Set item.")
                        : ExactPreview(file, parse.GetValue(selection), parse.GetValue(ticket), false, odds: true, forced: parse.GetValue(forced), unique: !parse.GetValue(unlimited))
                    : NativeDetails(file, parse.GetValue(item), true, parse.GetValue(json)));
            using var cb = CookBookArchive.ReadForNativeItems(parse.GetValue(path)!);
            // Rendered in Core so the GUI's copyable report is byte-identical to this - the same
            // report, not a similar one. Includes the unique-DNA space, the figure generate reports
            // only on failure, surfaced so a run can be sized before it starts.
            Console.Write(CollectionReport.Render(cb));
            return 0;
        });
        return cmd;
    }

    /// <summary>Creates the single-variant and seeded-recipe preview forms.</summary>
    private static Command Preview()
    {
        var path = new Argument<string>("file")
        {
            Description = "Path to a .igt (one layer's variants) or a .rcp (a whole layer stack). "
                + "Which one you pass chooses the form: an .igt renders exactly one named variant, "
                + "a .rcp rolls the whole stack from --seed.",
        };
        var variant = new Option<string>("--variant")
        {
            Description = "Variant id to render — an id, not its display name. Run inspect on "
                + "this .igt (or its parent Recipe/CookBook) to list the ids and names side by "
                + "side. Required for an .igt; the .rcp form rolls each layer's variant instead.",
        };
        var color = new Option<string?>("--color")
        {
            Description = "Color spec to colorize with. Required for Dynamic and Static "
                + "ingredients; omit it for Custom ingredients, which are full-color already and "
                + "are always rendered as-is, never colorized. Must carry an explicit hex:, rgb:, "
                + "hsl:, or hsv: prefix, e.g. hex:d6249f or hsv:200,70,80 — a missing or "
                + "unrecognized prefix is a validation error, never guessed.",
        };
        var model = new Option<string?>("--model")
        {
            Description = "Override the ingredient's own stored colorization model. Valid "
                + "values: hsv, hsl (case-insensitive). Defaults to whatever the ingredient "
                + "declares, since that is what generation actually uses; pass this only to "
                + "preview the variant as if it had been authored with the other model.",
        };
        model.Validators.Add(result =>
        {
            if (!result.TryGetValue<string?>(out var v)) return;
            if (v is not null
                && !v.Equals("hsv", StringComparison.OrdinalIgnoreCase)
                && !v.Equals("hsl", StringComparison.OrdinalIgnoreCase))
                result.AddError($"--model must be 'hsv' or 'hsl', not '{v}'.");
        });
        var outp = new Option<string>("--out")
        {
            Description = "Output PNG path.",
            DefaultValueFactory = _ => "preview.png",
        };
        var seed = new Option<string>("--seed")
        {
            Description = "RNG seed for the .rcp form: it drives one roll of the whole stack — each "
                + "layer's variant, and each Dynamic layer's color — so the same recipe and seed "
                + "always render the same PNG. Defaults to a fixed value, so the command works "
                + "without it.",
            DefaultValueFactory = _ => "nfty",
        };
        var only = new Option<string?>("--only")
        {
            Description = "Comma-separated ingredient ids to draw, for the .rcp form. The layers "
                + "still sit at their REAL depths — --only hides the others, it does not renumber "
                + "or compact the stack — and the whole recipe is still rolled, so a layer looks "
                + "the same whether or not its neighbours are drawn. An id the recipe does not "
                + "stack is an error.",
        };
        var with = new Option<string?>("--with")
        {
            Description = "Path to a loose .igt to composite ON TOP of the .rcp's stack — a layer "
                + "being authored against the recipe it will join. Its variant is PICKED rather "
                + "than rolled (see --with-variant) so it holds still while you vary --seed; a "
                + "colorized one still takes its color from --seed. It must match the recipe's "
                + "canvas, and is never scaled to fit.",
        };
        var withVariant = new Option<string?>("--with-variant")
        {
            Description = "Which variant of --with to draw. Defaults to the deterministic pick "
                + "(highest weight, ties broken by ordinal-first id) so a reference layer never "
                + "changes appearance between runs.",
        };
        var selection = SelectionOption();
        var ticket = TicketOption();
        var forced = ForcedOption();
        var json = JsonOption();
        var resolved = new Option<string?>("--resolved") { Description = "New file for the resolved private record." };
        var cmd = new Command("preview",
            "Render a PNG exactly as generation would. Given an .igt, renders one named Variant: "
                + "colorized from its value-map for Dynamic/Static ingredients, or passed through "
                + "untouched for Custom ones. Given a .rcp, rolls that Recipe's whole layer stack "
                + "from --seed and composites it in depth order — depth 1 paints first and sits "
                + "furthest back.")
        { path, variant, color, model, outp, seed, only, with, withVariant, selection, ticket, forced, resolved, json };

        // Which options are legal depends on which FORM the file argument selects, and silently
        // ignoring a flag that does not apply is how a user comes to believe --color did something.
        // So the split is enforced at parse time, where the error names the form rather than
        // surfacing halfway through a render.
        cmd.Validators.Add(result =>
        {
            string? file = result.GetValue(path);
            if (string.IsNullOrEmpty(file)) return;   // the missing-argument error already speaks
            if (result.IsGiven(selection) || result.IsGiven(ticket))
            {
                result.RejectUnless(false, "cannot modify an exact selection.", variant, color, model, seed, only, with, withVariant);
                return;
            }
            result.RejectUnless(false, "requires --selection or --ticket.", resolved, json, forced);

            // Neither form, checked first. Without this the else-branch below treats "not a .rcp" as
            // "an .igt", so `preview book.cbk` was told --variant is required — advice that, followed,
            // produced a different error from a different layer. Say what preview actually reads, and
            // say it once.
            var form = PreviewForm(file);
            if (form is null)
            {
                result.AddError($"preview reads an Ingredient ({Archives.IngredientExtension}) or a "
                    + $"Recipe ({Archives.RecipeExtension}); '{file}' is neither. An .igt renders one "
                    + "variant, a .rcp rolls the whole layer stack.");
                return;
            }

            if (form == ArchiveKind.Recipe)
            {
                if (result.IsGiven(variant))
                    result.AddError("--variant names one Variant of an .igt; the .rcp form rolls "
                        + "every layer's variant from --seed. Use --with-variant for the --with layer.");
                if (result.IsGiven(color))
                    result.AddError("--color applies to the .igt form; in the .rcp form each "
                        + "colorized layer's color is rolled from --seed, as generation rolls it.");
                if (result.IsGiven(model))
                    result.AddError("--model applies to the .igt form; in the .rcp form every layer "
                        + "renders in the color model its own ingredient declares.");
                if (result.IsGiven(withVariant) && !result.IsGiven(with))
                    result.AddError("--with-variant names a variant of --with, but no --with was given.");
            }
            else
            {
                if (!result.IsGiven(variant))
                    result.AddError($"--variant is required to preview '{file}': an Ingredient holds "
                        + "several variants and this form renders exactly one. Pass a .rcp instead to "
                        + "roll a whole stack.");
                result.RejectUnless(false, "applies to the .rcp form, which rolls a whole layer "
                    + "stack; this form renders the one variant named by --variant.",
                    seed, only, with, withVariant);
            }
        });

        cmd.SetAction(parse =>
        {
            string file = parse.GetValue(path)!;
            string outPath = parse.GetValue(outp)!;
            if (parse.IsGiven(selection) || parse.IsGiven(ticket))
                return ItemCommand(parse.GetValue(json), () => ExactPreview(file, parse.GetValue(selection), parse.GetValue(ticket),
                    true, parse.IsGiven(outp) || (!parse.IsGiven(resolved) && !parse.GetValue(json)) ? outPath : null, parse.GetValue(resolved), forced: parse.GetValue(forced)));

            // Archives.KindOf owns the extension→kind decision, and rejects an unknown extension
            // rather than guessing, so preview never has to.
            return Archives.KindOf(file) switch
            {
                ArchiveKind.Ingredient => PreviewIngredient(
                    file, outPath, parse.GetValue(variant)!, parse.GetValue(color), parse.GetValue(model)),
                ArchiveKind.Recipe => PreviewRecipe(
                    file, outPath, parse.GetValue(seed)!, parse.GetValue(only),
                    parse.GetValue(with), parse.GetValue(withVariant)),
                // A backstop, not a reachable path: the validator above has already refused anything
                // that is neither form, with a better-worded message. Kept because a bare switch
                // expression would otherwise raise SwitchExpressionException if that ever stopped
                // being true, and this says what went wrong instead.
                var kind => throw new NotSupportedException(
                    $"preview reads an Ingredient ({Archives.IngredientExtension}) or a Recipe "
                    + $"({Archives.RecipeExtension}), not a {kind}."),
            };
        });
        return cmd;
    }

    /// <summary>
    /// Which of <c>preview</c>'s two forms a path selects, or null for neither.
    ///
    /// <para>Goes through <see cref="Archives.TryKindOf"/> rather than comparing extensions here:
    /// this runs during validation, where an unknown extension must become a parse error about the
    /// FORM rather than a thrown <c>NotSupportedException</c> from inside the parser — but the
    /// extension→kind table still has exactly one owner, which is what <c>Archives</c> is for. The
    /// action calls <c>KindOf</c> and gets its real message.</para>
    ///
    /// <para>Both forms are asked about explicitly rather than one being inferred from the other's
    /// absence — "not a .rcp" is not "an .igt", and treating it that way sent a <c>.cbk</c> the
    /// ingredient form's advice.</para>
    /// </summary>
    private static ArchiveKind? PreviewForm(string path) =>
        Archives.TryKindOf(path, out var kind) && kind is ArchiveKind.Recipe or ArchiveKind.Ingredient
            ? kind
            : null;

    /// <summary>The original form: one named Variant of one Ingredient.</summary>
    private static int PreviewIngredient(
        string file, string outPath, string variantId, string? colorSpec, string? modelName)
    {
        using var ing = IngredientArchive.ReadForNativeItems(file);

        ColorModel? modelOverride = modelName is null
            ? null
            : modelName.Equals("hsl", StringComparison.OrdinalIgnoreCase) ? ColorModel.Hsl : ColorModel.Hsv;

        // The rule itself lives in Core so the GUI's export renders the identical image — the
        // whole point of this command is that it shows what generation would produce, and two
        // copies of that rule is how it stops being true. --color's requiredness, the Custom
        // passthrough and the spec→(H,S) resolution are all VariantPreview's.
        using var img = VariantPreview.Render(ing, variantId, colorSpec, modelOverride);
        img.Save(outPath, new PngEncoder());

        Console.WriteLine(ing.Manifest.Kind == LayerKind.Custom
            ? $"Wrote {outPath} (custom layer — rendered as-is, not colorized)"
            : $"Wrote {outPath}");
        return 0;
    }

    /// <summary>
    /// The stack form: one deterministic roll of a whole Recipe, composited in depth order.
    /// </summary>
    private static int PreviewRecipe(
        string file, string outPath, string seed, string? only, string? with, string? withVariant)
    {
        using var recipe = RecipeArchive.ReadForNativeItems(file);

        // Gated on the same check `new recipe` and `add ingredient` use, and for a reason beyond
        // tidiness: it is what makes the canvas below well-defined. Rendering a recipe whose images
        // disagree in size would have to pick one of them as "the" canvas and reject the rest.
        var problems = Validator.ValidateRecipe(recipe);
        if (problems.Count > 0) { Report(problems); return 1; }

        var canvas = CanvasOf(recipe);

        // Resolved before anything is rolled: a mistyped --only id is a mistake in the command line,
        // and there is no reason to make the user wait for a roll and a composite to hear about it.
        var keep = OnlyFilter(recipe, only);

        // One RNG for the whole command: the recipe's layers first, in layerOrder, then the --with
        // layer that sits on top of them. Re-seeding for the loose layer would hand it a color
        // correlated with the bottom layer's, which is exactly the sort of thing a preview is used
        // to judge.
        //
        // The roll walks EVERY layer, --only or not. --only decides what is drawn, never what was
        // rolled, so a layer looks identical whether or not its neighbours are on screen — which is
        // the only reading under which "at their real depths" means anything.
        var rng = StackRoll.RngFor(seed);
        var rolled = StackRoll.ForRecipe(recipe, rng);

        // The roll returns only the PRESENT layers - one the recipe's absent chance left out has no
        // entry - so a rolled layer is paired with its depth by id, never by index. By index, every
        // layer above an absent one was labeled, and --only-filtered, as the layer below it.
        var drawn = new List<(string Depth, PreviewLayer Layer, string? Source)>();
        foreach (var layer in rolled)
        {
            string id = layer.Ingredient.Manifest.Id;
            if (keep is not null && !keep.Contains(id)) continue;

            // The layer's own depth, not its position among the drawn ones: --only hides layers, it
            // does not renumber them, and a printed "1, 3, 4" is what says so.
            int depth = LayerDepth.DepthOf(recipe.Manifest, id);
            drawn.Add((Num(depth), layer, null));
        }

        LoadedIngredient? loose = null;
        try
        {
            if (with is not null)
            {
                // Asked before opening, so a wrong extension gets the domain's own message
                // ("expected one of .cbk, .rcp, .igt, .ktn") instead of a JSON deserializer
                // complaining about missing required properties from inside the archive reader.
                if (Archives.KindOf(with) is var withKind and not ArchiveKind.Ingredient)
                    throw new InvalidOperationException(
                        $"--with adds one loose Ingredient ({Archives.IngredientExtension}) on top of "
                        + $"the stack; '{with}' is a {withKind}.");

                loose = IngredientArchive.ReadForNativeItems(with);

                // Picked, not rolled. A --with layer is a REFERENCE — "how does this sit against
                // that stack?" — so it must hold still while the author varies --seed to look at
                // different rolls of the recipe. StackPreview.PickVariant is that deterministic
                // choice (highest weight, ordinal-first on a tie). Its color still comes from the
                // seed, because a colorized layer needs one and there is no other source.
                string variantId = withVariant ?? StackPreview.PickVariant(loose);
                drawn.Add(("+", StackRoll.ForIngredient(loose, rng, variantId), with));
            }

            using var img = StackPreview.Render(canvas, drawn.Select(d => d.Layer).ToList());
            img.Save(outPath, new PngEncoder());

            ReportStack(outPath, recipe, canvas, seed, recipe.Manifest.LayerOrder.Count, drawn);
            return 0;
        }
        finally { loose?.Dispose(); }
    }

    /// <summary>
    /// The ids <c>--only</c> admits, or null when every layer draws.
    /// </summary>
    /// <exception cref="InvalidOperationException">An id the recipe does not stack — named, with the
    /// real stack listed beside it, because the usual cause is a display name typed where an id
    /// belongs.</exception>
    private static HashSet<string>? OnlyFilter(LoadedRecipe recipe, string? only)
    {
        if (only is null) return null;

        var wanted = only.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        // RemoveEmptyEntries turns "", "," and " , " into NO ids, and an empty allow-list filters
        // every layer out — so this used to write a fully transparent PNG and report success, while a
        // single typo'd id was a hard error. Silent nothing is the worse of the two: the file looks
        // like the render failed for some reason the tool did not mention.
        if (wanted.Length == 0)
            throw new InvalidOperationException(
                "--only was given no layer ids. Pass a comma-separated list of ids to draw, or omit "
                + "--only entirely to draw the whole stack.");

        var stacked = new HashSet<string>(recipe.Manifest.LayerOrder, StringComparer.Ordinal);
        foreach (var id in wanted)
            if (!stacked.Contains(id))
                throw new InvalidOperationException(
                    $"Recipe '{recipe.Manifest.Id}' does not stack an ingredient '{id}'. Its layers, "
                    + "bottom to top: " + string.Join(", ", LayerDepth.Ordered(recipe.Manifest)
                        .Select(l => $"{l.IngredientId} (depth {Num(l.Depth)})"))
                    + ".");

        return new HashSet<string>(wanted, StringComparer.Ordinal);
    }

    /// <summary>
    /// The canvas a Recipe previews at.
    ///
    /// <para>A <c>.rcp</c> has no canvas of its own — canvas is a CookBook property, the single source
    /// of truth for a whole book, and the same recipe can legitimately be nested in books of different
    /// sizes. So the size is <b>derived from the recipe's own art</b>: <c>Validator.ValidateRecipe</c>
    /// has just proved that every variant image across every ingredient shares one size, which makes
    /// "the first one" well-defined rather than arbitrary — and that shared size is the only canvas
    /// this recipe could ever be cooked at.</para>
    ///
    /// <para>A <c>--canvas WxH</c> option was rejected: it would let a preview render at a size no
    /// CookBook could use, and <see cref="StackPreview"/> never scales a layer precisely so that a
    /// preview cannot show art lining up at a size it will not ship at.</para>
    /// </summary>
    private static Dimensions CanvasOf(LoadedRecipe recipe)
    {
        // A recipe that states its own canvas draws there (Validator.ValidateRecipe has proved every
        // variant matches it); one that states none keeps the size its art shares.
        if (recipe.Manifest.Canvas is { } stated) return stated;
        foreach (var ing in recipe.Ingredients)
            foreach (var img in ing.VariantImages.Values)
                return new Dimensions(img.Width, img.Height);

        throw new InvalidOperationException(
            $"Recipe '{recipe.Manifest.Id}' has no variant images, so there is no canvas to "
            + "preview it at.");
    }

    /// <summary>What was drawn, at what depth, in what color — printed under the output path.</summary>
    private static void ReportStack(
        string outPath, LoadedRecipe recipe, Dimensions canvas, string seed, int total,
        IReadOnlyList<(string Depth, PreviewLayer Layer, string? Source)> drawn)
    {
        int stacked = drawn.Count(d => d.Source is null);
        string scope = stacked == total
            ? $"{Num(total)} layers"
            : $"{Num(stacked)} of {Num(total)} layers";
        if (drawn.Count > stacked) scope += $" + {Num(drawn.Count - stacked)} loose";

        Console.WriteLine($"Wrote {outPath} — recipe '{recipe.Manifest.Name}' [{recipe.Manifest.Id}] "
            + $"at {Num(canvas.Width)}x{Num(canvas.Height)}, seed '{seed}', {scope}");

        int idWidth = drawn.Count == 0 ? 0 : drawn.Max(d => d.Layer.Ingredient.Manifest.Id.Length);
        int variantWidth = drawn.Count == 0 ? 0 : drawn.Max(d => d.Layer.VariantId.Length);
        foreach (var (depth, layer, source) in drawn)
        {
            string id = layer.Ingredient.Manifest.Id.PadRight(idWidth);
            string variantId = layer.VariantId.PadRight(variantWidth);
            string color = layer.ColorSpec ?? "(custom — as-is)";
            string from = source is null ? string.Empty : $"   ← {source}";
            Console.WriteLine($"  {depth,3}  {id}  {variantId}  {color}{from}");
        }
    }

    /// <summary>Creates generation of a new Set, refusing occupied output before rolling.</summary>
    private static Command Generate()
    {
        var path = new Argument<string>("cookbook") { Description = "Path to a .cbk file." };
        var count = new Option<int>("--count") { Description = "Number of assets to generate.", Required = true };
        var seed = new Option<string>("--seed")
        {
            Description = "RNG seed driving generation. The same CookBook plus the same seed "
                + "always produces byte-identical output, including image bytes — pass a "
                + "different seed to get a different roll of the same CookBook.",
            DefaultValueFactory = _ => "nfty",
        };
        var outDir = new Option<string>("--out")
        {
            Description = "New folder for images and private native records. Existing folders are never overwritten.",
            Required = true,
        };
        var pack = new Option<bool>("--pack") { Description = "Also create a sibling .set archive named after the output folder." };
        var recipe = new Option<string?>("--recipe")
        {
            Description = "Restrict generation to one Recipe id (an id, not its display name — "
                + "run inspect on the CookBook to find it), instead of rolling a Recipe per "
                + "asset by the CookBook's own weights.",
        };
        var unlimited = new Option<bool>("--unlimited")
        {
            Description = "Accept every roll instead of requiring each asset to have unique DNA. "
                + "Identity is carried by the sequential token id, per the ERC-721 standard, so "
                + "assets may repeat and any --count is producible regardless of the unique DNA space. "
                + "Skips the dedup and space-counting work — use it for large runs on slow "
                + "machines. Incompatibility rules are still enforced.",
        };
        var maxRerolls = MaxRerollsOption();
        var models = new Option<bool>("--models")
        {
            Description = "Also write a 3D model of every asset into models/: each fully opaque pixel "
                + "becomes a column of voxels, colored with the asset's own pixels. Refused when any "
                + "variant has a partly transparent pixel (nothing is written). An asset with nothing "
                + "fully opaque gets no model and is listed.",
        };
        var modelFormat = ModelFormatOption("--model-format");
        var pivot = ModelPivotOption();
        var voxelSize = ModelVoxelSizeOption();
        var native = NativeOption();
        var rates = RatesOption();
        var id = new Option<string?>("--set-id") { Description = "Stable native Set ID, otherwise derived from this book and run." };
        var json = JsonOption();
        var cmd = new Command("generate", "Generate a new Set of assets from a CookBook.")
            { path, count, seed, outDir, pack, recipe, unlimited, maxRerolls, models, modelFormat, pivot, voxelSize, native, rates, id, json };

        // Options of the other mode are REJECTED, never ignored: without --models nothing is modeled,
        // so a --pivot typed anyway would silently do nothing.
        cmd.Validators.Add(result =>
        {
            if (!result.TryGetValue(models, out var wantModels)) return;
            result.RejectUnless(wantModels,
                "applies only with --models; without it no model is made.", modelFormat, pivot, voxelSize);
            CheckVoxelSize(result, voxelSize);
        });
        cmd.SetAction(parse =>
        {
            var threads = ResolveThreads(parse);
            string dir = parse.GetValue(outDir)!;
            return ItemCommand(parse.GetValue(json), () => CookItems(parse.GetValue(path)!, dir, parse.GetValue(pack),
                new GenerateOptions(parse.GetValue(count), parse.GetValue(seed)!, RecipeId: parse.GetValue(recipe),
                    MaxRerollsPerAsset: parse.GetValue(maxRerolls), EnforceUniqueDna: !parse.GetValue(unlimited), Parallelism: threads),
                parse.GetValue(id), parse.GetValue(rates), parse.GetValue(models) ? new RiseOptions
                {
                    VoxelSize = (float)parse.GetValue(voxelSize), Pivot = ModelTokens.PivotOf(parse.GetValue(pivot)!),
                    Format = ModelTokens.FormatOf(parse.GetValue(modelFormat)!)
                } : null, parse.GetValue(json)));
        });
        return cmd;
    }

    /// <summary>Creates extension with the recorded model settings and already-met-target no-op policy.</summary>
    private static Command Extend()
    {
        var path = new Argument<string>("cookbook") { Description = "Path to the .cbk file the existing Set was generated from." };
        var dir = new Argument<string>("set-dir") { Description = "Directory of an existing Set, previously written by generate." };
        var to = new Option<int>("--to")
        {
            Description = "Target total asset count for the Set. extend rolls only the new, "
                + "non-colliding assets needed to reach it, then recomputes rarity across the "
                + "whole collection — including rewriting existing assets' rarity field, since "
                + "rarity is collection-wide.",
            Required = true,
        };
        var seed = new Option<string>("--seed")
        {
            Description = "RNG seed for the newly rolled assets. Existing assets and their DNA "
                + "are left untouched, aside from their recomputed rarity.",
            DefaultValueFactory = _ => "nfty-extend",
        };
        var unlimited = new Option<bool>("--unlimited")
        {
            Description = "Accept every new roll instead of requiring unique DNA, including against "
                + "the existing Set's DNA. Identity is carried by the sequential token id, per the "
                + "ERC-721 standard. Skips the dedup and space-counting work — use it for large "
                + "extensions on slow machines. Incompatibility rules are still enforced.",
        };
        var pack = new Option<bool>("--pack")
        {
            Description = "Also repackage the extended Set directory into a single .set archive, "
                + "as generate --pack does.",
        };
        var maxRerolls = MaxRerollsOption();
        var native = NativeOption();
        var rates = RatesOption();
        var json = JsonOption();
        var destination = new Option<string?>("--out") { Description = "New Set directory, required when adding items. The original stays unchanged." };
        var cmd = new Command("extend", "Grow an existing Set to a new total asset count, using the same CookBook.")
            { path, dir, to, seed, unlimited, pack, maxRerolls, native, destination, rates, json };
        cmd.SetAction(parse =>
        {
            var threads = ResolveThreads(parse);
            return ItemCommand(parse.GetValue(json), () => GrowItems(parse.GetValue(path)!, parse.GetValue(dir)!,
                parse.GetValue(destination), parse.GetValue(to), parse.GetValue(seed)!, parse.GetValue(pack), parse.GetValue(rates),
                parse.IsGiven(maxRerolls) ? parse.GetValue(maxRerolls) : null, parse.GetValue(unlimited), threads, parse.GetValue(json)));
        });
        return cmd;
    }

    /// <summary>Creates Menu export and reports the archive's recorded art layout.</summary>
    private static Command Menu()
    {
        var path = new Argument<string>("cookbook") { Description = "Path to a .cbk file." };
        var outp = new Option<string>("--out")
        {
            Description = "The .mnu Menu to write.",
            Required = true,
        };
        var art = new Option<string>("--art")
        {
            Description = "How to pack the book's art. atlas (the default) stitches every "
                + "distinct variant image into one PNG, addressed by the rects the manifest "
                + "records — identical art is packed once. loose writes one PNG per variant "
                + "instead, the escape hatch for a book whose art would not fit one atlas.",
            DefaultValueFactory = _ => "atlas",
        };
        art.AcceptOnlyFromAmong("atlas", "loose");

        var cmd = new Command("menu",
            "Write a .mnu Menu: a CookBook's every weight, rule, colorization and art, flattened "
                + "so a runtime host can roll and render an asset with no .cbk present. See serve.")
        { path, outp, art };
        cmd.SetAction(parse =>
        {
            var threads = ResolveThreads(parse);
            using var book = CookBookArchive.ReadForNativeItems(parse.GetValue(path)!, threads);
            string outPath = parse.GetValue(outp)!;
            var mode = parse.GetValue(art) == "loose" ? MenuArtMode.Loose : MenuArtMode.Atlas;

            MenuWriter.Write(book, outPath, new MenuWriteOptions { Art = mode }, parallelism: threads);

            // Re-opened rather than kept from the book that was just read: what gets printed here
            // is what a reader of the FILE would see, and MenuWriter is the only thing that knows
            // the atlas's final packed size and cell count.
            using var menu = MenuArchive.Open(outPath);
            int recipes = menu.Book.Recipes.Count;
            int layers = menu.Book.Recipes.Sum(r => r.Layers.Count);
            int variants = menu.Book.Recipes.Sum(r => r.Layers.Sum(l => l.Variants.Count));
            string artText = menu.Book.Art.Mode == MenuArtMode.Atlas
                ? $"atlas {menu.Book.Art.AtlasWidth}x{menu.Book.Art.AtlasHeight}"
                : "loose";
            Console.WriteLine($"Wrote {outPath} — {Num(recipes)} recipe{(recipes == 1 ? "" : "s")}, "
                + $"{Num(layers)} layer{(layers == 1 ? "" : "s")}, "
                + $"{Num(variants)} variant{(variants == 1 ? "" : "s")}, {artText}, "
                + $"{Num(menu.Book.Art.Cells.Count)} cell{(menu.Book.Art.Cells.Count == 1 ? "" : "s")}");
            return 0;
        });
        return cmd;
    }

    /// <summary>Creates seeded Menu rolling or rendering of an already-rolled ticket.</summary>
    private static Command Serve()
    {
        var path = new Argument<string>("menu") { Description = "Path to a .mnu Menu." };
        var seed = new Option<string?>("--seed")
        {
            Description = "Roll a fresh asset from this RNG seed — the same roll `generate` would "
                + "produce for the first asset of a run seeded the same way. Exactly one of --seed "
                + "or --ticket is required.",
        };
        var ticket = new Option<string?>("--ticket")
        {
            Description = "Render an already-rolled ticket instead of rolling a new one — the "
                + "wire form AssetTicket.ToWire produces. Its DNA is verified against its own "
                + "contents before anything is rendered. The wire contains '|', which an unquoted "
                + "shell reads as a pipe — quote the whole value. Exactly one of --seed or "
                + "--ticket is required.",
        };
        var outp = new Option<string>("--out") { Description = "Output PNG path.", Required = true };
        var maxRerolls = MaxRerollsOption();

        var cmd = new Command("serve",
            "Roll (--seed) or render (--ticket) one asset from a .mnu Menu. Plates the ticket into "
                + "draws, then renders them through Core's own Colorizer and Compositor — the same "
                + "render generate uses, so a client rendering a server's ticket reproduces the "
                + "identical pixels.")
        { path, seed, ticket, outp, maxRerolls };

        // Enforced at parse time, the same rule and the same reason preview's form split states:
        // silently ignoring the option that does not apply is how a user comes to believe it did
        // something.
        cmd.Validators.Add(result =>
        {
            bool hasSeed = result.IsGiven(seed);
            bool hasTicket = result.IsGiven(ticket);
            if (hasSeed == hasTicket)
                result.AddError(hasSeed
                    ? "--seed and --ticket ask for different things — roll a fresh asset, or "
                        + "render an already-rolled one. Pass exactly one."
                    : "serve needs exactly one of --seed (roll a fresh asset) or --ticket (render "
                        + "an already-rolled one).");

            // --max-rerolls governs the ROLL, and --ticket has nothing to roll — it renders a
            // selection that was already made. Rejected rather than quietly ignored, same rule.
            if (hasTicket && result.IsGiven(maxRerolls))
                result.AddError("--max-rerolls applies to a --seed roll; --ticket renders an "
                    + "already-rolled ticket, so there is nothing left to reroll.");
        });

        cmd.SetAction(parse =>
        {
            using var menu = MenuArchive.Open(parse.GetValue(path)!);
            string outPath = parse.GetValue(outp)!;

            string? seedValue = parse.GetValue(seed);
            AssetTicket ticketValue = seedValue is not null
                ? RollTicket(menu, seedValue, parse.GetValue(maxRerolls))
                : AssetTicket.Parse(parse.GetValue(ticket)!);

            using (var asset = MenuRenderer.Render(menu, ticketValue))
                asset.Save(outPath, new PngEncoder());

            Console.WriteLine($"Wrote {outPath} — dna {ticketValue.Dna}, recipe '{ticketValue.RecipeId}'");
            return 0;
        });
        return cmd;
    }

    /// <summary>Rolls one asset from a seed, exactly as <c>Generator</c> rolls the first asset of a
    /// run seeded the same way — same RNG construction, same reroll-on-rule-violation loop.</summary>
    /// <param name="menu">The Menu to roll against.</param>
    /// <param name="seedValue">The RNG seed.</param>
    /// <param name="maxRerolls">Per-asset reroll budget, from <c>--max-rerolls</c>.</param>
    /// <exception cref="InvalidOperationException">The recipe's rules rejected every roll within the
    /// budget.</exception>
    private static AssetTicket RollTicket(MenuArchive menu, string seedValue, int maxRerolls)
    {
        var prepared = Ticketer.Prepare(menu.Book);
        var rng = new SplitMix64Rng(SeedHash.ToUlong(seedValue));

        for (int attempt = 0; attempt < maxRerolls; attempt++)
        {
            var ticket = Ticketer.TryRoll(prepared, rng);
            if (ticket is not null) return ticket;
        }

        throw new InvalidOperationException(
            $"Could not produce a legal asset from seed '{seedValue}' after {maxRerolls} attempts: "
            + "the incompatibility rules rejected every roll.");
    }

    /// <summary>
    /// A fresh <c>--max-rerolls</c> option. Built per command rather than shared, since an Option
    /// instance belongs to one command's symbol tree. The default tracks
    /// <see cref="GenerateOptions.DefaultMaxRerolls"/> so the CLI and library never disagree on it.
    /// </summary>
    private static Option<int> MaxRerollsOption()
    {
        var opt = new Option<int>("--max-rerolls")
        {
            Description = "Per-asset reroll budget before generation gives up finding a legal, "
                + "unique roll. Raise it when a run reports the reroll budget ran out before the "
                + "unique DNA space did; the default suits most CookBooks.",
            DefaultValueFactory = _ => GenerateOptions.DefaultMaxRerolls,
        };
        opt.Validators.Add(result =>
        {
            if (result.TryGetValue<int>(out var value) && value < 1)
                result.AddError("--max-rerolls must be a positive integer.");
        });
        return opt;
    }
}
