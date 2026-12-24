using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Nfty.App.Viewer;
using Nfty.App.ViewModels;
using Nfty.App.Views;
using Nfty.Core.Generation;
using Nfty.Core.Output;
using Nfty.Core.Publish;
using Nfty.Core.Publish.Profiles;
using Nfty.Model;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Xunit;

namespace Nfty.App.Tests;

public sealed class LooseMetadataViewerTests : IDisposable
{
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("nfty-loose-viewer-");
    private string Here(string name) => Path.Combine(_temp.FullName, name);
    private static string Sample(string file)
    {
        var root = Path.GetDirectoryName(Path.GetDirectoryName(CurrentSetFixtures.ProtocolFixture("fixtures"))!)!;
        return Path.Combine(root, "samples", "Nfty.ItemReader.Sample", "data", file);
    }
    private static async Task<ViewerSubject> Open(string path)
    {
        var dialogs = new ArchiveGalleryTests.Scripted();
        var result = await ViewerOpener.OpenAsync(path, dialogs);
        Assert.True(result is SnapshotSubject, string.Join(" | ", dialogs.Errors));
        Assert.Empty(dialogs.Errors);
        return result!;
    }
    private static void Fact(ViewerSubject subject, string label, string value) =>
        Assert.Contains(subject.Facts, f => f.Label == label && f.Value == value);

    private string Cook(ModelFormat format = ModelFormat.Glb)
    {
        string source = Here("native");
        SetWriter.CookCurrent(Sample("hardware.cbk"), new GenerateOptions(20, "native-event-v1", EnforceUniqueDna:false),
            source, "test:clockout", Sample("rates.json"), (book, _) => new SetModeler(book, new RiseOptions { Format = format }));
        return source;
    }

    [AvaloniaFact]
    public async Task Open_current_native_row_and_detached_record_without_book_or_public_sibling()
    {
        string source = Cook();
        string row = Path.Combine(source, "nfty", "0002.json");
        string loose = Here("single.json");
        File.Copy(row, loose);
        using var inSet = await Open(row);
        using var detached = await Open(loose);
        Assert.Equal(64, inSet.Art!.Width);
        Assert.NotNull(inSet.Model);
        Assert.Null(detached.Art);
        Assert.Null(detached.Model);
        Assert.True(detached.ImageMissing);
        foreach (var subject in new[] { inSet, detached })
        {
            Fact(subject, "COOLER", "Long (20%)");
            Fact(subject, "pc:gpu / memoryGB", "8 GB");
            Fact(subject, "GENERATION", "6.25%");
            Fact(subject, "OBSERVED", "1 of 20 (5%)");
            Fact(subject, "GAME / fixture:parts", "5%");
            Fact(subject, "SOURCE SET", "test:clockout");
        }
        Assert.DoesNotContain(detached.Facts, f => f.Label == "MODEL" && f.Value.Contains("recorded"));
    }

    [AvaloniaFact]
    public async Task Actual_public_export_through_single_file_and_bare_token_name_never_joins_private()
    {
        string source=Cook();
        var plan = await SetExporter.PlanCurrentAsync(source,
            new(NativePackage.Marketplace, new(PublicTarget.OpenSea), Here("marketplace")));
        string bundle=await SetExporter.CommitCurrentAsync(plan,plan.Approve(plan.DisclosureDigest));
        // Deliberately present unrelated private/source files: public viewing must not open them.
        Directory.CreateDirectory(Path.Combine(bundle,"nfty"));
        File.WriteAllText(Path.Combine(bundle,"nfty","0002.json"), "not a native record");
        File.WriteAllText(Path.Combine(bundle,"set.json"), "not a native manifest");
        string path=Path.Combine(bundle,"metadata","0002.json");
        string bare=Path.Combine(bundle,"metadata","2");
        File.Copy(path,bare);
        foreach (string file in new[] {path,bare})
        {
            using var asset=await Open(file);
            Fact(asset,"TYPE","GPU");
            Fact(asset,"VRAM (GB)","8");
            Assert.NotNull(asset.Art);
            Assert.DoesNotContain(asset.Facts, f=>f.Group is ViewerFactGroup.Attributes or ViewerFactGroup.Rates);
            string info=ViewerFact.AsText(asset.Title,asset.Facts);
            Assert.DoesNotContain("pc:gpu",info);
            Assert.DoesNotContain("fixture:parts",info);
            Assert.DoesNotContain("285 mm",info);
        }
    }

    private string Token(string name, string json)
    {
        string path=Here("metadata");
        Directory.CreateDirectory(path);
        path=Path.Combine(path,name);
        File.WriteAllText(path,json);
        return path;
    }

    [AvaloniaTheory]
    [InlineData("1.json")]
    [InlineData("1")]
    public async Task Current_public_text_and_numeric_values_display_without_coercion(string name)
    {
        string token=Token(name,"""{"name":"Public #1","description":"d","image":"images/1.png","attributes":[{"trait_type":"Count","value":8},{"trait_type":"Serial","value":"008"},{"trait_type":"Ratio","value":1.25}]}""");
        using var subject=await Open(token);
        Fact(subject,"COUNT","8");
        Fact(subject,"SERIAL","008");
        Fact(subject,"RATIO","1.25");
    }

    [AvaloniaTheory]
    [InlineData("""{"name":"Public","description":"d","image":"images/1.png","attributes":[{"trait_type":"Count","value":true}]}""")]
    [InlineData("""{"name":"Public","description":"d","image":"images/1.png","attributes":[{"trait_type":"Count","value":null}]}""")]
    [InlineData("""{"name":"Public","description":"d","image":"images/1.png","attributes":[{"trait_type":"Count","value":{"private":1}}]}""")]
    [InlineData("""{"name":"Public","description":"d","image":"images/1.png","attributes":[{"trait_type":"Count","value":8}],"dropRates":{}}""")]
    public async Task Malformed_or_unsupported_typed_token_is_refused(string json)
    {
        var dialogs=new ArchiveGalleryTests.Scripted();
        Assert.Null(await ViewerOpener.OpenAsync(Token("1.json",json),dialogs));
        Assert.Single(dialogs.Errors);
    }

    [AvaloniaFact]
    public async Task Legacy_string_public_item_does_not_read_an_image_outside_images_folder()
    {
        string other=Here("other");
        Directory.CreateDirectory(other);
        using(var art=new Image<Rgba32>(7,7))
            art.SaveAsPng(Path.Combine(other,"1.png"));
        string path=Token("1.json","""{"name":"Public","description":"d","image":"other/1.png","attributes":[{"trait_type":"Lock","value":"Brass"}]}""");
        var dialogs=new ArchiveGalleryTests.Scripted();
        using var subject=await ViewerOpener.OpenAsync(path,dialogs);
        if(subject is not null)
        {
            Assert.Null(subject.Art);
            Assert.True(subject.ImageMissing);
        }
        else Assert.Single(dialogs.Errors);
    }

    [AvaloniaFact]
    public async Task No_legacy_fallback_for_malformed_current_native_record()
    {
        string source=Cook();
        var node=JsonNode.Parse(File.ReadAllText(Path.Combine(source,"nfty","0002.json")))!.AsObject();
        node.Remove("dropRates");
        string path=Path.Combine(source,"nfty","0002.json");
        File.WriteAllText(path,node.ToJsonString());
        var dialogs=new ArchiveGalleryTests.Scripted();
        Assert.Null(await ViewerOpener.OpenAsync(path,dialogs));
        Assert.Single(dialogs.Errors);
    }

    [AvaloniaFact]
    public async Task Current_gltf_public_token_reads_only_its_admitted_model_companion()
    {
        string source=Cook(ModelFormat.GltfWithBin);
        var plan=await SetExporter.PlanCurrentAsync(source,
            new(NativePackage.Marketplace,new(PublicTarget.OpenSea),Here("market-gltf")));
        string bundle=await SetExporter.CommitCurrentAsync(plan,plan.Approve(plan.DisclosureDigest));
        string token=Path.Combine(bundle,"metadata","0002.json");
        string gltf=Path.Combine(bundle,"models","0002.gltf");
        using(var asset=await Open(token))
        {
            Assert.NotNull(asset.Model);
            Assert.NotNull(asset.Art);
            Assert.Equal(2,asset.Model!.Files!.Count);
        }
        // The only allowed external companion is the matching public model buffer.
        var document=JsonNode.Parse(File.ReadAllText(gltf))!;
        document["buffers"]![0]!["uri"]="other.bin";
        File.Copy(Path.Combine(bundle,"models","0002.bin"),Path.Combine(bundle,"models","other.bin"));
        File.WriteAllText(gltf,document.ToJsonString());
        using var missing=await Open(token);
        Assert.NotNull(missing.Art);
        Assert.Null(missing.Model);
    }

    [AvaloniaFact]
    public async Task Minimal721_and_1155_properties_are_public_only_even_when_standalone()
    {
        string file=Here("erc721.json");
        File.WriteAllText(file,"""{"name":"Minimal","description":"d","image":"images/1.png"}""");
        using(var item=await Open(file))
        {
            Assert.DoesNotContain(item.Facts,f=>f.Group==ViewerFactGroup.Traits);
            Assert.True(item.ImageMissing);
        }
        file=Here("erc1155.json");
        File.WriteAllText(file,"""{"name":"Properties","description":"d","image":"images/1.png","decimals":0,"properties":{"Count":8,"Serial":"008"}}""");
        using var props=await Open(file);
        Fact(props,"COUNT","8");
        Fact(props,"SERIAL","008");
        Assert.DoesNotContain(props.Facts,f=>f.Group is ViewerFactGroup.Attributes or ViewerFactGroup.Rates);
    }

    [AvaloniaFact]
    public async Task Oversized_individual_documents_are_refused_before_deserialization()
    {
        string file=Here("large.json");
        using(var stream=File.Create(file)) stream.SetLength(2*1024*1024+1);
        var dialogs=new ArchiveGalleryTests.Scripted();
        Assert.Null(await ViewerOpener.OpenAsync(file,dialogs));
        Assert.Single(dialogs.Errors);
    }

    private string LegacyRow(string extra = "")
    {
        var dir=Here("legacy");
        Directory.CreateDirectory(Path.Combine(dir,"nfty"));
        Directory.CreateDirectory(Path.Combine(dir,"images"));
        string row=Path.Combine(dir,"nfty","0001.json");
        File.WriteAllText(row,"""{"setNumber":1,"recipe":"chest","dna":"abc123","seed":"s","rarity":[{"trait_type":"Lock","value":"Brass","rarityPct":12.5}],"layers":[]}""".TrimEnd('}')+extra+"}");
        return row;
    }

    private const string HistoricalHeader = """
        {"name":"Older chest collection","count":1,"seed":"s","cookbookSha256":null,"generatorVersion":"2.12.0","distribution":[{"recipe":"chest","count":1,"percent":100}],"rarity":[{"trait_type":"Lock","value":"Brass","rarityPct":100}],"files":{"naming":"token-id","start":0}}
        """;

    [AvaloniaTheory]
    [InlineData(""","canvas":{"width":6,"height":5}""")]
    [InlineData(""","displayPrefix":"A native prefix" """)]
    [InlineData(""","name":"Native #1" """)]
    [InlineData(""","description":"Private native declaration" """)]
    public async Task Detached_legacy_looking_record_with_native_only_residue_is_not_admitted(string extra)
    {
        string row=LegacyRow(extra);
        using(var image=new Image<Rgba32>(6,5))
            image.SaveAsPng(Here("legacy/images/0001.png"));
        var dialogs=new ArchiveGalleryTests.Scripted();
        Assert.Null(await ViewerOpener.OpenAsync(row,dialogs));
        Assert.Single(dialogs.Errors);
    }

    [AvaloniaFact]
    public async Task Genuine_pre_native_header_is_used_for_legacy_single_record_filename_only()
    {
        string row=LegacyRow();
        File.WriteAllText(Here("legacy/set.json"),HistoricalHeader);
        using(var image=new Image<Rgba32>(6,5))
            image.SaveAsPng(Here("legacy/images/0.png"));
        using var item=await Open(row);
        Assert.Equal(6,item.Art!.Width);
        Fact(item,"LOCK","Brass (12.5%)");
        Assert.DoesNotContain(item.Facts,f=>f.Group is ViewerFactGroup.Attributes or ViewerFactGroup.Rates);
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Legacy_single_record_does_not_follow_linked_manifest_or_image(bool manifest)
    {
        string row=LegacyRow();
        string outside=Here(manifest?"some-header.json":"some-picture.png");
        string link=Here(manifest?"legacy/set.json":"legacy/images/0001.png");
        if(manifest) File.WriteAllText(outside,HistoricalHeader);
        else { using var image=new Image<Rgba32>(6,5);image.SaveAsPng(outside); }
        try { File.CreateSymbolicLink(link,outside); }
        catch(Exception e) when(e is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        { Assert.Skip("This host does not permit a test symbolic file link."); }
        var dialogs=new ArchiveGalleryTests.Scripted();
        using var item=await ViewerOpener.OpenAsync(row,dialogs);
        if(manifest) { Assert.Null(item);Assert.Single(dialogs.Errors); }
        else { Assert.NotNull(item);Assert.Null(item.Art);Assert.True(item.ImageMissing);Assert.Empty(dialogs.Errors); }
    }

    [AvaloniaTheory]
    [InlineData(""","unknown":true""")]
    [InlineData(""","itemFormat":1""")]
    [InlineData(""","setId":"not-a-historical-header" """)]
    public async Task Historical_header_must_not_accept_nonlegacy_properties(string extra)
    {
        string row=LegacyRow();
        File.WriteAllText(Here("legacy/set.json"),HistoricalHeader.Trim().TrimEnd('}')+extra+"}");
        var dialogs=new ArchiveGalleryTests.Scripted();
        Assert.Null(await ViewerOpener.OpenAsync(row,dialogs));
        Assert.Single(dialogs.Errors);
    }

    [AvaloniaTheory]
    [InlineData("unsupported",1)]
    [InlineData("token-id",5)]
    public async Task Historical_header_rejects_unknown_filename_schemes_and_token_starts(string scheme,int start)
    {
        string row=LegacyRow();
        var header=JsonNode.Parse(HistoricalHeader)!;
        header["files"]!["naming"]=scheme;
        header["files"]!["start"]=start;
        File.WriteAllText(Here("legacy/set.json"),header.ToJsonString());
        var dialogs=new ArchiveGalleryTests.Scripted();
        Assert.Null(await ViewerOpener.OpenAsync(row,dialogs));
        Assert.Single(dialogs.Errors);
    }

    [AvaloniaFact]
    public async Task Historical_writer_output_can_open_its_real_legacy_metadata_and_art()
    {
        string? root=Environment.GetEnvironmentVariable("NFTY_LOOSE_HISTORICAL_PROOF");
        Assert.SkipUnless(root is not null,"Supply a locally generated ordinary pre-native Set.");
        string row=Path.Combine(root!,"nfty","0001.json");
        using var item=await Open(row);
        using var expected=Nfty.Core.Imaging.ImageFormats.Load(Path.Combine(root!,"images","0001.png"));
        Assert.Equal(expected.Size,item.Art!.Size);
        for(int y=0;y<expected.Height;y++)
        for(int x=0;x<expected.Width;x++) Assert.Equal(expected[x,y],item.Art[x,y]);
        var old=JsonNode.Parse(File.ReadAllText(row))!;
        Fact(item,"DNA",old["dna"]!.GetValue<string>());
        Fact(item,"RECIPE",old["recipe"]!.GetValue<string>());
        Assert.DoesNotContain(item.Facts,f=>f.Group is ViewerFactGroup.Attributes or ViewerFactGroup.Rates);
    }

    [AvaloniaFact]
    public async Task Exact_real_clockout_native_and_public_files_at_actual_viewer_entry()
    {
        string? root=Environment.GetEnvironmentVariable("NFTY_LOOSE_CLOCKOUT_PROOF");
        Assert.SkipUnless(root is not null,"Set NFTY_LOOSE_CLOCKOUT_PROOF to the immutable final proof folder.");
        string file=Path.Combine(root!,"native","nfty","0001.json");
        string detached=Path.Combine(root!,"source-free-records","0001.json");
        string publicFile=Path.Combine(root!,"opensea-local","metadata","0001.json");
        string[] paths=[file,detached,publicFile];
        string receiptPath=Environment.GetEnvironmentVariable("NFTY_LOOSE_CLOCKOUT_RECEIPT")
            ?? throw new InvalidOperationException("Supply the local proof receipt outside the repository.");
        var receipt=JsonNode.Parse(File.ReadAllText(receiptPath))!;
        var before=paths.Select(p=>Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(p)))).ToArray();
        Assert.Equal(new[]{receipt["nativeSha"]!.GetValue<string>(),receipt["detachedSha"]!.GetValue<string>(),
            receipt["publicSha"]!.GetValue<string>()},before);
        string marker=receipt["privateMarker"]!.GetValue<string>();
        string sourceSet=receipt["sourceSet"]!.GetValue<string>();
        using var native=await Open(file);
        using var loose=await Open(detached);
        using var token=await Open(publicFile);
        foreach(var item in new[]{native,loose})
        {
            Fact(item,"TYPE","CPU (50%)");
            Fact(item,"pc:cpu / cores","8 count");
            Fact(item,"pc:cpu / tdp","95 W");
            Fact(item,"GENERATION","25%");
            Fact(item,"OBSERVED","1 of 4 (25%)");
            Fact(item,"GAME","Not configured (no game rate manifest)");
            Fact(item,"SOURCE SET",sourceSet);
            Assert.Contains(item.Facts,f=>f.Value==marker);
        }
        Assert.NotNull(native.Model);
        Assert.Null(loose.Art);
        Assert.NotNull(token.Art);
        Assert.NotNull(token.Model);
        Fact(token,"CORES","8");
        Fact(token,"TDP (W)","95");
        Assert.DoesNotContain(token.Facts,f=>f.Group is ViewerFactGroup.Attributes or ViewerFactGroup.Rates);
        Assert.DoesNotContain(marker,ViewerFact.AsText(token.Title,token.Facts));
        Assert.DoesNotContain(sourceSet,ViewerFact.AsText(token.Title,token.Facts));
        Assert.Equal(before,paths.Select(p=>Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(p)))).ToArray());
        foreach(var (which, subject) in new[]{("native",native), ("detached",loose), ("public",token)})
        foreach(var theme in new[]{ThemeVariant.Light,ThemeVariant.Dark})
        {
            using var snap=new SnapshotSubject(subject.Title,subject.Facts,subject.Art,subject.Model);
            var vm=ViewerViewTests.Vm(snap);
            var view=new ViewerView{DataContext=vm};
            var window=new Window{Content=view,Width=1100,Height=760,RequestedThemeVariant=theme};
            try
            {
                window.Show();
                vm.IsInfoExtended=true;
                Dispatcher.UIThread.RunJobs();
                Assert.True(view.FindControl<Border>("InfoPanel")!.IsVisible);
                Assert.Contains(view.GetVisualDescendants().OfType<SelectableTextBlock>(), t=>t.Text=="95 W" || t.Text=="95");
                if(Environment.GetEnvironmentVariable("NFTY_LOOSE_CAPTURE_DIR") is {} captures)
                {
                    Directory.CreateDirectory(captures);
                    using var frame=window.CaptureRenderedFrame()!;
                    frame.Save(Path.Combine(captures,$"{which}-{theme.Key}.png"),PngBitmapEncoderOptions.Default);
                }
            }
            finally{window.Content=null;window.Close();vm.Dispose();}
        }
    }
    public void Dispose()=>_temp.Delete(true);
}
