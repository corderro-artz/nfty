using Nfty.Core.Imaging;
using System.Globalization;
using Nfty.App.Services;
using Nfty.App.ViewModels;
using Nfty.Core.Formats;
using Nfty.Core.Model;
using Nfty.Core.Output;
using Nfty.Core.Publish;
using Nfty.Ticket;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;

namespace Nfty.App.Viewer;

/// <summary>
/// Builds the galleries the viewer shows for each kind of archive. Every builder reads manifests
/// (or a Set's metadata) and decodes no picture: a tile's loader runs only when a view realizes it.
/// </summary>
public static class GalleryBuilder
{
    private static ThumbnailGate DefaultGate() => ThumbnailGate.For(Nfty.Core.Parallelism.Default);

    // These are verified public tokens and pixels only. Never attach a book, discover neighboring
    // files, open external URIs or reconstruct a private working Set from this review copy.
    internal static ArchiveGalleryViewModel ForCritique(NativeSealedView view)
    {
        var gate = DefaultGate();
        var tiles = view.Tokens.Select((token, index) =>
        {
            byte[] Thumbnail()
            {
                using var image = view.OpenImage(index);
                using var stream = new MemoryStream();
                image.SaveAsPng(stream);
                return stream.ToArray();
            }

            ViewerSubject OpenTile()
            {
                using var image = view.OpenImage(index);
                var facts = new List<ViewerFact> { new("POLICY", "View only"), new("DESCRIPTION", token.Description) };
                foreach (var trait in token.GetTraits())
                    facts.Add(new(trait.Name, trait.Value.Text ?? trait.Value.Number!.Value.ToString(CultureInfo.InvariantCulture),
                        Group: ViewerFactGroup.Traits));
                using var model=view.OpenModelForDisplay(index);
                Nfty.Model.Mesh? mesh=model is null ? null : new(model.Positions,model.Normals,model.TexCoords,model.Indices,model.Texture.Width,model.Texture.Height);
                // The subject clones the decoded texture; the sealed view never returns encoded
                // model bytes or an extracted path to any caller. Every export/copy is refused.
                return new SnapshotSubject(token.Name,facts,image,mesh is null ? null : new ViewerModel(mesh,model!.Texture,null)) { AllowExport=false };
            }

            return new GalleryItem(token.Name, Thumbnail, () => Task.Run(OpenTile), gate);
        }).ToArray();
        return new(view.Header.Collection, [new("POLICY", "View only"), new("CONTENTS", "Verified public critique")],
            tiles, gate, allowExport:false);
    }

    private static string Inv(double v) => v.ToString("0.##", CultureInfo.InvariantCulture);

    /// <summary>A CookBook: one tile per variant of every ingredient of every recipe.</summary>
    /// <param name="path">The <c>.cbk</c>.</param>
    /// <param name="gate">The decode limit; null for the app default.</param>
    /// <returns>The gallery; the caller disposes it.</returns>
    public static ArchiveGalleryViewModel ForCookBook(string path, ThumbnailGate? gate = null)
    {
        gate ??= DefaultGate();
        var source = ArchivePeek.OpenCookBookForViewer(path);
        try
        {
            var tree = source.Tree;
            var items = new List<GalleryItem>();
            foreach (var recipe in tree.Recipes)
                AddRecipe(items, path, recipe, recipe.Manifest.Id, tree.Manifest.Name, gate, source.VariantPng);
            var facts = new List<ViewerFact>
            {
                new("COOKBOOK", tree.Manifest.Name),
                new("RECIPES", tree.Recipes.Count.ToString(CultureInfo.InvariantCulture)),
                // Every distinct recipe canvas: a book whose recipes state their own sizes is several.
                new("CANVAS", string.Join(", ", CookBookCanvas.Distinct(tree)
                    .Select(c => string.Create(CultureInfo.InvariantCulture, $"{c.Width} x {c.Height}")))),
                new("VARIANTS", items.Count.ToString(CultureInfo.InvariantCulture)),
            };
            return new ArchiveGalleryViewModel(tree.Manifest.Name, facts, items, gate, [source]);
        }
        catch { source.Dispose(); throw; }
    }

    /// <summary>A Recipe: one tile per variant of every ingredient.</summary>
    /// <param name="path">The <c>.rcp</c>.</param>
    /// <param name="gate">The decode limit; null for the app default.</param>
    /// <returns>The gallery; the caller disposes it.</returns>
    public static ArchiveGalleryViewModel ForRecipe(string path, ThumbnailGate? gate = null)
    {
        gate ??= DefaultGate();
        var source = ArchivePeek.OpenRecipeForViewer(path);
        try
        {
            var recipe = source.Tree;
            var items = new List<GalleryItem>();
            AddRecipe(items, path, recipe, null, null, gate, source.VariantPng);
            var facts = new List<ViewerFact>
            {
                new("RECIPE", recipe.Manifest.Name),
                new("LAYERS", recipe.Manifest.LayerOrder.Count.ToString(CultureInfo.InvariantCulture)),
                new("VARIANTS", items.Count.ToString(CultureInfo.InvariantCulture)),
            };
            return new ArchiveGalleryViewModel(recipe.Manifest.Name, facts, items, gate, [source]);
        }
        catch { source.Dispose(); throw; }
    }

    /// <summary>An Ingredient: one tile per variant.</summary>
    /// <param name="path">The <c>.igt</c>.</param>
    /// <param name="gate">The decode limit; null for the app default.</param>
    /// <returns>The gallery; the caller disposes it.</returns>
    public static ArchiveGalleryViewModel ForIngredient(string path, ThumbnailGate? gate = null)
    {
        gate ??= DefaultGate();
        var source = ArchivePeek.OpenIngredientForViewer(path);
        try
        {
            var ing = source.Tree;
            var items = new List<GalleryItem>();
            AddIngredient(items, path, null, null, ing, ing.Name, gate, source.VariantPng);
            var facts = new List<ViewerFact>
            {
                new("LAYER", ing.Name),
                new("KIND", ing.Kind.ToString()),
                new("VARIANTS", ing.Variants.Count.ToString(CultureInfo.InvariantCulture)),
            };
            return new ArchiveGalleryViewModel(ing.Name, facts, items, gate, [source]);
        }
        catch { source.Dispose(); throw; }
    }

    private static void AddRecipe(List<GalleryItem> items, string path, PeekedRecipe recipe, string? recipeId,
        string? bookName, ThumbnailGate gate, Func<string?, string?, string, byte[]> readVariant)
    {
        // Paint order where the recipe names the layer; an ingredient it does not name goes last.
        var order = recipe.Manifest.LayerOrder.ToList();
        foreach (var ing in recipe.Ingredients.OrderBy(i =>
                 { var at = order.IndexOf(i.Id); return at < 0 ? int.MaxValue : at; }))
            AddIngredient(items, path, recipeId, ing.Id, ing, recipe.Manifest.Name, gate, readVariant);
    }

    private static void AddIngredient(List<GalleryItem> items, string path, string? recipeId,
        string? ingredientId, IngredientManifest ing, string context, ThumbnailGate gate,
        Func<string?, string?, string, byte[]> readVariant)
    {
        foreach (var v in ing.Variants)
        {
            var variant = v;
            string caption = recipeId is null && ingredientId is null
                ? variant.Name
                : $"{ing.Name} / {variant.Name}";   // the recipe is the rail's and the tooltip's business
            items.Add(new GalleryItem(caption,
                () => readVariant(recipeId, ingredientId, variant.Id),
                () => Task.Run<ViewerSubject>(() =>
                {
                    using var art = ImageFormats.Load(readVariant(recipeId, ingredientId, variant.Id));
                    var facts = new List<ViewerFact>
                    {
                        new("VARIANT", variant.Name),
                        new("LAYER", ing.Name),
                        new("KIND", ing.Kind.ToString()),
                        new("WEIGHT", Inv(variant.Weight)),
                        new("SIZE", $"{art.Width} x {art.Height}"),
                        new("ARCHIVE", Path.GetFileName(path), Group: ViewerFactGroup.File),
                    };
                    if (ing.Kind != LayerKind.Custom)
                        facts.Add(new("SHOWN AS", "its stored gray value-map", Group: ViewerFactGroup.File));
                    return new SnapshotSubject($"{ing.Name} / {variant.Name}", facts, art, null);
                }), gate));
        }
    }

    /// <summary>A cooked Set: one tile per asset in Set numbering.</summary>
    /// <param name="set">The Set; the gallery takes ownership and disposes it.</param>
    /// <param name="gate">The decode limit; null for the app default.</param>
    /// <param name="bookCandidates">CookBook paths the app can name, for a tile's model.</param>
    /// <returns>The gallery. Over a sealed Set every tile's viewer refuses export.</returns>
    public static ArchiveGalleryViewModel ForSet(LoadedSet set, ThumbnailGate? gate = null,
        Func<IEnumerable<string>>? bookCandidates = null)
    {
        gate ??= DefaultGate();
        var items = new List<GalleryItem>();
        // By the NUMBER, never the file name: the stem stops padding at 9,999 and 10000 sorts
        // before 9999 as text.
        foreach (var it in set.Items.OrderBy(i => i.Number))
        {
            var item = it;
            items.Add(new GalleryItem("#" + SetLayout.Stem(item.Number),
                () => File.ReadAllBytes(item.ImagePath),
                async () => await ModelSubjects.ForSetAssetAsync(set, item, bookCandidates), gate));
        }
        bool sealedSet = set is SealedSet;
        var facts = new List<ViewerFact>
        {
            new("COLLECTION", set.Manifest.Name),
            new("ASSETS", set.Manifest.Count.ToString(CultureInfo.InvariantCulture)),
            new("SEED", set.Manifest.Seed),
        };
        if (sealedSet) facts.Add(new("SEALED", "view only", Group: ViewerFactGroup.File));
        return new ArchiveGalleryViewModel(set.Manifest.Name, facts, items, gate, [set], allowExport: !sealedSet);
    }

    /// <summary>A marketplace upload bundle (no <c>set.json</c>): one tile per metadata item, each showing its
    /// picture, name and traits as facts, and the bundle's <c>collection.json</c> as the rail's facts.
    /// Marked as an upload bundle, never as a Set.</summary>
    /// <param name="bundle">The bundle; the gallery takes ownership and disposes it.</param>
    /// <param name="gate">The decode limit; null for the app default.</param>
    /// <returns>The gallery. Exporting from a tile is allowed: the bundle is the user's own files.</returns>
    public static ArchiveGalleryViewModel ForBundle(LoadedBundle bundle, ThumbnailGate? gate = null)
    {
        gate ??= DefaultGate();
        var items = new List<GalleryItem>();
        foreach (var it in bundle.Items)
        {
            var item = it;
            items.Add(new GalleryItem("#" + item.Number.ToString(CultureInfo.InvariantCulture),
                () => item.ImagePath is null ? null : File.ReadAllBytes(item.ImagePath),
                () => Task.Run<ViewerSubject>(() =>
                {
                    var facts = new List<ViewerFact>
                    {
                        new("BUNDLE", "Upload bundle · read only", Banner: true),
                        new("NAME", item.Name),
                    };
                    if (item.Description.Length > 0) facts.Add(new("ABOUT", item.Description));
                    foreach (var a in item.Attributes) facts.Add(new(a.Trait_type.ToUpperInvariant(), a.Value, Group: ViewerFactGroup.Traits));
                    facts.Add(new("IMAGE", item.ImageField, Group: ViewerFactGroup.Links));
                    if (item.ExternalUrl is { Length: > 0 }) facts.Add(new("LINK", item.ExternalUrl, Group: ViewerFactGroup.Links));
                    if (item.AnimationUrl is { Length: > 0 }) facts.Add(new("MODEL URL", item.AnimationUrl, Group: ViewerFactGroup.Links));
                    facts.Add(new("FILE", SetLayout.MetadataDir + "/" + item.File, Group: ViewerFactGroup.File));
                    Image<Rgba32>? art = null;
                    try { if (item.ImagePath is not null) art = ImageFormats.Load(item.ImagePath); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                                   or UnknownImageFormatException or InvalidImageContentException) { }
                    // The item's own model, when its animation_url names a file in the bundle's models/.
                    var model = item.AnimationUrl is { Length: > 0 } link
                        && MarketplaceBundle.ResolveModel(bundle.SourceDirectory, link) is { } modelPath
                            ? ModelSubjects.TryModel(modelPath) : null;
                    using (art)
                    using (model?.Texture)
                        return new SnapshotSubject(item.Name, facts, art, model) { ImageMissing = art is null };
                }), gate));
        }

        var rail = new List<ViewerFact>
        {
            new("BUNDLE", "Upload bundle · read only", Banner: true),
            new("COLLECTION", bundle.Collection?.Name is { Length: > 0 } cn ? cn : bundle.Name),
            new("ITEMS", bundle.Items.Count.ToString(CultureInfo.InvariantCulture)),
            new("IMAGES", string.Create(CultureInfo.InvariantCulture,
                $"{bundle.Items.Count(i => i.ImagePath is not null)} of {bundle.Items.Count}")),
        };
        if (bundle.Collection is { } c)
        {
            if (c.Symbol is { Length: > 0 }) rail.Add(new("SYMBOL", c.Symbol));
            if (c.Description.Length > 0) rail.Add(new("ABOUT", c.Description));
            if (c.SellerFeeBasisPoints is { } bps)
                rail.Add(new("ROYALTY", string.Create(CultureInfo.InvariantCulture, $"{bps / 100m:0.##}%"), Group: ViewerFactGroup.Links));
            if (c.FeeRecipient is { Length: > 0 }) rail.Add(new("PAYEE", c.FeeRecipient, Group: ViewerFactGroup.Links));
            if (c.ExternalLink is { Length: > 0 }) rail.Add(new("LINK", c.ExternalLink, Group: ViewerFactGroup.Links));
            if (c.Image is { Length: > 0 }) rail.Add(new("COVER", c.Image, Group: ViewerFactGroup.Links));
        }
        else rail.Add(new("FILE", "no collection.json", Group: ViewerFactGroup.File));
        if (bundle.Problems.Count > 0)
            rail.Add(new("PROBLEMS", string.Create(CultureInfo.InvariantCulture, $"{bundle.Problems.Count}: ")
                + string.Join("; ", bundle.Problems.Take(3)), Group: ViewerFactGroup.File));
        return new ArchiveGalleryViewModel(bundle.Name, rail, items, gate, [bundle]);
    }

    /// <summary>A Menu: one tile per art cell, cropped by its rect.</summary>
    /// <param name="path">The <c>.mnu</c>.</param>
    /// <param name="gate">The decode limit; null for the app default.</param>
    /// <returns>The gallery; the caller disposes it.</returns>
    public static ArchiveGalleryViewModel ForMenu(string path, ThumbnailGate? gate = null)
    {
        gate ??= DefaultGate();
        var menu = MenuArchive.Open(path);
        try
        {
            var cells = new MenuCells(menu);
            var items = new List<GalleryItem>();
            foreach (var c in menu.Book.Art.Cells)
            {
                string key = c.Key;
                items.Add(new GalleryItem(key, () => cells.Png(key),
                    () => Task.Run<ViewerSubject>(() =>
                    {
                        using var art = ImageFormats.Load(cells.Png(key));
                        var facts = new List<ViewerFact>
                        {
                            new("CELL", key),
                            new("SIZE", $"{art.Width} x {art.Height}"),
                            new("ARCHIVE", Path.GetFileName(path), Group: ViewerFactGroup.File),
                        };
                        return new SnapshotSubject(key, facts, art, null);
                    }), gate));
            }
            var facts = new List<ViewerFact>
            {
                new("MENU", Path.GetFileNameWithoutExtension(path)),
                new("ART", menu.Book.Art.Mode.ToString()),
                new("CELLS", items.Count.ToString(CultureInfo.InvariantCulture)),
                new("RECIPES", menu.Book.Recipes.Count.ToString(CultureInfo.InvariantCulture)),
            };
            return new ArchiveGalleryViewModel(Path.GetFileNameWithoutExtension(path), facts, items, gate,
                [cells, menu]);
        }
        catch { menu.Dispose(); throw; }
    }

    /// <summary>A Kitchen: one tile per archive its folder holds; a tile opens that archive's gallery.</summary>
    /// <param name="path">The <c>.ktn</c>.</param>
    /// <param name="openPath">Opens an archive by path (the opener's own routing); null result means
    /// the opener already said why it could not.</param>
    /// <param name="gate">The decode limit; null for the app default.</param>
    /// <returns>The gallery; the caller disposes it.</returns>
    public static ArchiveGalleryViewModel ForKitchen(string path,
        Func<string, Task<ViewerSubject?>> openPath, ThumbnailGate? gate = null)
    {
        gate ??= DefaultGate();
        var k = Kitchen.Open(path);
        var items = new List<GalleryItem>();
        foreach (var p in k.CookBooks.Concat(k.Recipes).Concat(k.Ingredients))
        {
            string archive = p;
            items.Add(new GalleryItem(Path.GetFileName(archive), null,
                async () => await openPath(archive) ?? throw new OperationCanceledException(), gate));
        }
        var facts = new List<ViewerFact>
        {
            new("KITCHEN", k.Manifest.Name),
            new("COOKBOOKS", k.CookBooks.Count.ToString(CultureInfo.InvariantCulture)),
            new("RECIPES", k.Recipes.Count.ToString(CultureInfo.InvariantCulture)),
            new("INGREDIENTS", k.Ingredients.Count.ToString(CultureInfo.InvariantCulture)),
        };
        return new ArchiveGalleryViewModel(k.Manifest.Name, facts, items, gate);
    }

    /// <summary>Serializes reads of one Menu (a zip is not thread-safe) and keeps the decoded atlas, so
    /// forty tiles cost one decode of the atlas rather than forty.</summary>
    private sealed class MenuCells(MenuArchive menu) : IDisposable
    {
        private readonly object _sync = new();
        private Image<Rgba32>? _atlas;

        public byte[] Png(string key)
        {
            lock (_sync)
            {
                var cell = menu.Cell(key);
                if (menu.Book.Art.Mode != MenuArtMode.Atlas) return menu.ArtBytes(key);
                _atlas ??= ImageFormats.Load(menu.ArtBytes(key));
                using var crop = _atlas.Clone(c => c.Crop(new Rectangle(cell.X, cell.Y, cell.Width, cell.Height)));
                using var ms = new MemoryStream();
                crop.SaveAsPng(ms);
                return ms.ToArray();
            }
        }

        public void Dispose()
        {
            lock (_sync) { _atlas?.Dispose(); _atlas = null; }
        }
    }
}
