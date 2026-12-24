using System.Text.Json;
using Nfty.Core.Formats;
using Nfty.Core.Items;
using Nfty.Ticket;

namespace Nfty.Core.Tests;

public sealed class CurrentTicketDocumentTests
{
    [Fact]
    public void Forced_source_mode_can_preview_and_render_a_shelved_recipe_without_enabling_it_for_normal_rolls()
    {
        using var scratch=new Wave3SliceHarness();
        using var authored=Wave3SliceHarness.Hardware();
        var shelf=new LoadedCookBook{Manifest=authored.Manifest with {RecipeWeights=new Dictionary<string,double>{{"gpu",0},{"case",1}}},
            Recipes=authored.Recipes};
        string source=scratch.PathTo("shelved.cbk");
        CookBookArchive.WriteForNativeItems(source,shelf);
        using var book=CookBookArchive.ReadForNativeItems(source);
        var request=new ItemSelectionRequest(1,book.SourceSha256!,"gpu",[new("cooler","long"),new("badge",null)]);
        Assert.Null(ItemResolver.Preview(book,request).Result);
        Assert.NotNull(ItemResolver.Preview(book,request,forcedRecipe:true).Result);
        Assert.Throws<InvalidDataException>(()=>Nfty.Core.Generation.Generator.RenderSelection(book,request));
        using var art=Nfty.Core.Generation.Generator.RenderSelection(book,request,forcedRecipe:true);
        Assert.Equal(64,art.Image.Width);
        Assert.Equal(32,art.Image.Height);
        var rate=new Nfty.Core.Stats.NativeRateCalculator(PeekedCookBook.Of(book),true,"gpu").Generation("gpu",request.Layers);
        Assert.Equal(0.25,rate.Probability);
    }

    [Fact]
    public void Saved_source_and_ticket_resolve_omissions_and_reject_stale_or_inconsistent_documents()
    {
        using var scratch = new Wave3SliceHarness();
        string path = scratch.PathTo("hardware.cbk"), doc = scratch.PathTo("ticket.json");
        using var author = Wave3SliceHarness.Hardware();
        CookBookArchive.WriteForNativeItems(path, author);
        using var book = CookBookArchive.ReadForNativeItems(path);
        TicketLayer[] present = [new("cooler", "long", null, null, null, Nfty.Core.Model.LayerKind.Custom, 0, 0)];
        var ticket = new AssetTicket(AssetTicket.ComputeDna("gpu", present), "gpu", present);
        void Write(object input) => File.WriteAllBytes(doc, JsonSerializer.SerializeToUtf8Bytes(input, Json.Options));
        Write(new { format=1,bookDigest=book.SourceSha256,ticket });
        var result = SelectionValidator.ReadTicketDocument(book, doc);
        Assert.Empty(result.Diagnostics);
        Assert.Collection(result.Result!.Layers, a => Assert.Equal("long", a.VariantId), b => Assert.Null(b.VariantId));
        Write(new { format=1,bookDigest=new string('0',64),ticket });
        Assert.Equal("selection.source", Assert.Single(SelectionValidator.ReadTicketDocument(book,doc).Diagnostics).Code);
        Write(new { format=1,bookDigest=book.SourceSha256,ticket=ticket with { Dna = new string('0',64) } });
        Assert.Equal("ticket.dna", Assert.Single(SelectionValidator.ReadTicketDocument(book,doc).Diagnostics).Code);
        Write(new { format=2,bookDigest=book.SourceSha256,ticket });
        Assert.Equal("ticket.format", Assert.Single(SelectionValidator.ReadTicketDocument(book,doc).Diagnostics).Code);
        File.WriteAllText(doc, "{\"ticket\":null,\"format\":1,\"bookDigest\":\"PRIVATE\"}");
        var bad = SelectionValidator.ReadTicketDocument(book,doc);
        Assert.Null(bad.Result);
        Assert.DoesNotContain("PRIVATE", Assert.Single(bad.Diagnostics).Message);
        Assert.Throws<OperationCanceledException>(() => SelectionValidator.ReadTicketDocument(book,doc,ct:new(true)));
    }
}
