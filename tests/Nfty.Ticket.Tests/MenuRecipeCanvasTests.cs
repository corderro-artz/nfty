using System.IO.Compression;
using System.Text;

namespace Nfty.Ticket.Tests;

/// <summary>Schema 3: a recipe may state its own canvas; the reader and validator honor it.</summary>
public class MenuRecipeCanvasTests
{
    private static byte[] Zip(string manifest)
    {
        var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var w = new StreamWriter(zip.CreateEntry("manifest.json").Open(), new UTF8Encoding(false));
            w.Write(manifest);
        }
        return ms.ToArray();
    }

    // One recipe, one custom layer, one loose cell of the given size.
    private static string Manifest(string recipeCanvas, int cellW, int cellH, int version = 3) =>
        "{\"menuSchemaVersion\":" + version + ",\"canvas\":{\"width\":2,\"height\":2},"
        + "\"collectionName\":\"C\",\"collectionSymbol\":\"S\",\"partialAlpha\":false,"
        + "\"recipes\":[{\"id\":\"r\",\"name\":\"R\",\"weight\":1,\"layerOrder\":[\"L\"],"
        + "\"layers\":[{\"id\":\"L\",\"name\":\"L\",\"kind\":\"custom\",\"variants\":[{\"id\":\"v\",\"name\":\"v\",\"weight\":1}]}],"
        + "\"rules\":[],\"absentPercent\":{}" + recipeCanvas + "}],"
        + "\"art\":{\"mode\":\"loose\",\"atlasWidth\":0,\"atlasHeight\":0,\"cells\":["
        + "{\"key\":\"r/L/v\",\"x\":0,\"y\":0,\"width\":" + cellW + ",\"height\":" + cellH + "}]}}";

    [Fact]
    public void A_recipe_canvas_is_read_and_beats_the_menu_canvas()
    {
        using var menu = MenuArchive.Open(new MemoryStream(
            Zip(Manifest(",\"canvas\":{\"width\":3,\"height\":1}", 3, 1))));
        Assert.Equal(new Nfty.Core.Model.Dimensions(3, 1), menu.Book.Recipes[0].Canvas);
        Assert.Equal(new Nfty.Core.Model.Dimensions(3, 1), menu.Book.CanvasOf("r"));
    }

    [Fact]
    public void A_recipe_without_a_canvas_takes_the_menus()
    {
        using var menu = MenuArchive.Open(new MemoryStream(Zip(Manifest("", 2, 2))));
        Assert.Null(menu.Book.Recipes[0].Canvas);
        Assert.Equal(new Nfty.Core.Model.Dimensions(2, 2), menu.Book.CanvasOf("r"));
    }

    [Fact]
    public void A_schema_2_menu_still_reads()
    {
        using var menu = MenuArchive.Open(new MemoryStream(Zip(Manifest("", 2, 2, version: 2))));
        Assert.Equal(2, menu.Book.MenuSchemaVersion);
    }

    [Fact]
    public void A_cell_that_differs_from_its_recipes_canvas_is_refused_and_names_it()
    {
        var ex = Assert.Throws<InvalidDataException>(() => MenuArchive.Open(new MemoryStream(
            Zip(Manifest(",\"canvas\":{\"width\":3,\"height\":1}", 2, 2)))));
        Assert.Contains("recipe's canvas 3x1", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_non_positive_recipe_canvas_is_refused()
    {
        var ex = Assert.Throws<InvalidDataException>(() => MenuArchive.Open(new MemoryStream(
            Zip(Manifest(",\"canvas\":{\"width\":0,\"height\":1}", 2, 2)))));
        Assert.Contains("canvas", ex.Message, StringComparison.Ordinal);
    }
}
