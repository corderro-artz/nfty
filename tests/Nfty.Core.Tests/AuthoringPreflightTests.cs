using System.IO.Compression;
using Nfty.Core.Formats;
using Nfty.Core.Model;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace Nfty.Core.Tests;

public class AuthoringPreflightTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Book_and_recipe_file_writers_refuse_a_nested_unsupported_ingredient_before_creating_output(bool asynchronous)
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var variant = new Variant("v", "V", 1);
            using var ing = new LoadedIngredient
            {
                Manifest = new IngredientManifest("i","I", LayerKind.Custom,null,[variant]) { SchemaVersion=Schema.Current + 1 },
                VariantImages = new Dictionary<string, Image<Rgba32>> { ["v"] = new(2,2) }
            };
            var recipe = new LoadedRecipe { Manifest = new("r","R",["i"],[]), Ingredients = [ing] };
            var book = new CookBookManifest("b","B",new(2,2),new("B","D","B"),new Dictionary<string,double> { ["r"]=1 });
            string path = Path.Combine(dir.FullName,"output");
            if (asynchronous)
            {
                await Assert.ThrowsAsync<UnsupportedSchemaVersionException>(() => CookBookArchive.WriteAsync(path,book,[recipe]));
                await Assert.ThrowsAsync<UnsupportedSchemaVersionException>(() => RecipeArchive.WriteAsync(path,recipe.Manifest,[ing]));
            }
            else
            {
                Assert.Throws<UnsupportedSchemaVersionException>(() => CookBookArchive.Write(path,book,[recipe]));
                Assert.Throws<UnsupportedSchemaVersionException>(() => RecipeArchive.Write(path,recipe.Manifest,[ing]));
            }
            Assert.False(File.Exists(path));
        }
        finally { dir.Delete(true); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Rich_variant_refuses_before_a_caller_owned_zip_receives_an_entry(bool asynchronous)
    {
        using var memory = new MemoryStream();
        using var image = new Image<Rgba32>(2,2);
        var ing = new IngredientManifest("i","I",LayerKind.Custom,null,[
            new Variant("v","V",1) { ItemMetadata=new ItemMetadataBlock() }]);
        var imgs = new Dictionary<string, Image<Rgba32>> { ["v"]=image };
        using (var writer = new ZipArchive(memory,ZipArchiveMode.Create,true))
        {
            if (asynchronous)
                await Assert.ThrowsAsync<InvalidOperationException>(() => IngredientArchive.WriteAsync(writer,ing,imgs,DepthMaps.None));
            else
                Assert.Throws<InvalidOperationException>(() => IngredientArchive.Write(writer,ing,imgs,DepthMaps.None));
        }
        memory.Position = 0;
        using var verify = new ZipArchive(memory);
        Assert.Empty(verify.Entries);
    }
}
