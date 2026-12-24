using System.IO.Compression;
using Nfty.Core.Formats;
using Nfty.Core.Generation;
using Nfty.Core.Model;
using Nfty.Core.Output;
using Nfty.Core.Publish;
using Nfty.Core.Publish.Profiles;
using Nfty.Model;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace Nfty.Core.Tests;

/// <summary>
/// Publishing a cooked Set: what leaves the machine, and in what shape.
/// </summary>
public class SetExporterTests : IDisposable
{
    private const string Pass = "correct-horse-battery-staple";

    /// <summary>Eight variants on one Custom layer, so the unique space comfortably exceeds every
    /// asset count asked for below - a two-variant book allows exactly two unique DNA and the
    /// generator, correctly, refuses to mint a third.</summary>
    private static LoadedCookBook Book()
    {
        var ids = new[] { "a", "b", "c", "d", "e", "f", "g", "h" };
        var ing = new LoadedIngredient
        {
            Manifest = new IngredientManifest("bg", "Background", LayerKind.Custom, null,
                ids.Select(v => new Variant(v, v.ToUpperInvariant(), 1)).ToList()),
            VariantImages = ids.ToDictionary(v => v,
                v => new Image<Rgba32>(4, 4, new Rgba32((byte)v[0], 2, 3, 255))),
        };
        return new LoadedCookBook
        {
            Manifest = new CookBookManifest("cb", "Chest Demo", new Dimensions(4, 4),
                new Collection("Chest Demo", "d", "CHST"),
                new Dictionary<string, double> { ["chest"] = 100 }),
            Recipes = new[]
            {
                new LoadedRecipe
                {
                    Manifest = new RecipeManifest("chest", "Chest", new[] { "bg" },
                        Array.Empty<IncompatibilityRule>()),
                    Ingredients = new[] { ing },
                },
            },
        };
    }

    private readonly Wave3SliceHarness h=new();
    public void Dispose()=>h.Dispose();
    private string Source(int count=2,ModelFormat? format=null,bool transparent=false)
    {
        using var book=Book();
        if(transparent)foreach(var image in book.Recipes[0].Ingredients[0].VariantImages.Values)
            image.ProcessPixelRows(a=>{for(int y=0;y<a.Height;y++)a.GetRowSpan(y).Clear();});
        string dir=h.PathTo(Guid.NewGuid().ToString("N"));string cb=CurrentSetFixture.Save(book,dir+".cbk");
        SetWriter.CookCurrent(cb,new(count,"launch"),dir,modelerFactory:format is {} f?(b,_)=>new SetModeler(b,new RiseOptions{Format=f}):null);
        return dir;
    }
    private NativePublishRequest R(NativePackage p=NativePackage.AssetPack,string? name=null,bool packed=false)=>
        new(p,new(PublicTarget.OpenSea),h.PathTo(name??Guid.NewGuid().ToString("N"))){Packed=packed};
    private static NativePublishPlan Review(string src,NativePublishRequest r)=>CurrentSetFixture.Review(src,r);
    private static string Write(string src,NativePublishRequest r,string? pw=null)=>CurrentSetFixture.Commit(Review(src,r),pw);
    private static string[] Entries(string zip){using var z=ZipFile.OpenRead(zip);return z.Entries.Select(e=>e.FullName).Order(StringComparer.Ordinal).ToArray();}
    private static string[] Names(NativePublishPlan p)=>p.Entries.Select(e=>e.Name).Order(StringComparer.Ordinal).ToArray();
    private static string[] Files(string root)=>Directory.GetFiles(root,"*",SearchOption.AllDirectories).Select(f=>Path.GetRelativePath(root,f).Replace(Path.DirectorySeparatorChar,'/')).Order(StringComparer.Ordinal).ToArray();
    private static bool Contains(byte[] raw,string s)=>raw.AsSpan().IndexOf(System.Text.Encoding.ASCII.GetBytes(s))>=0;

    [Fact]
    public void Marketplace_excludes_every_working_record_and_ships_only_approved_visual_facts()
    {
        string src=Source();var req=R(NativePackage.Marketplace,packed:true);
        req=req with {Profile=req.Profile with{Files=new("token-id",1)}};
        var names=Entries(Write(src,req));
        Assert.Contains("images/1.png",names);Assert.Contains("metadata/1",names);Assert.Contains("collection.json",names);
        Assert.DoesNotContain("set.json",names);Assert.DoesNotContain(names,f=>f.StartsWith("nfty/")||f.EndsWith(".cbk"));
    }

    [Fact]
    public void An_editable_asset_pack_keeps_real_book_identity_and_seed()
    {
        string src=Source();using var packed=SetReader.ReadCurrent(Write(src,R(packed:true)));
        Assert.Equal("launch",packed.Manifest.Seed);Assert.Equal(Wave3SliceHarness.Digest(src+".cbk"),packed.Manifest.CookbookSha256);
        Assert.Contains("seed",ExportOptions.SummaryOf(ExportPreset.Marketplace));
    }

    [Theory]
    [InlineData(NativePackage.ImagesOnly,true,false,false)]
    [InlineData(NativePackage.PublicAssetPack,true,true,false)]
    [InlineData(NativePackage.AssetPack,true,false,true)]
    [InlineData(NativePackage.ArtOnly,true,false,false)]
    public void Each_recipient_has_exactly_its_image_public_and_private_content_axes(NativePackage package,bool images,bool tokens,bool native)
    {
        string src=Source();var p=Review(src,R(package));var n=Names(p);
        Assert.Equal(images,n.Any(s=>s.StartsWith("images/")));Assert.Equal(tokens,n.Any(s=>s.StartsWith("metadata/")));
        Assert.Equal(native,n.Any(s=>s.StartsWith("nfty/")));Assert.Equal(native,n.Contains("set.json"));Assert.Equal(tokens,n.Contains("collection.json"));
        Assert.DoesNotContain(n,s=>s.Contains("source.cbk"));Assert.All(p.Entries,e=>Assert.True(e.Length>0));
    }

    [Fact]
    public void A_request_with_no_matching_content_fails_before_output()
    {
        string src=Source();var request=R(NativePackage.ModelsOnly);
        Assert.Throws<InvalidDataException>(()=>Review(src,request));Assert.False(Path.Exists(request.Destination));
        Assert.Throws<InvalidDataException>(()=>Review(src,request with{Package=(NativePackage)int.MaxValue}));
    }

    [Fact]
    public void Full_project_alone_can_ship_the_original_matching_authoring_bytes()
    {
        string src=Source();var plain=R(packed:true);var full=R(NativePackage.FullProject,packed:true);
        Assert.DoesNotContain("source.cbk",Names(Review(src,plain)));
        Assert.Throws<InvalidDataException>(()=>Review(src,plain with{CookBookPath=src+".cbk"}));
        Assert.Throws<InvalidDataException>(()=>Review(src,full));
        var p=Review(src,full with{CookBookPath=src+".cbk"});Assert.Contains("source.cbk",Names(p));
        using var zip=ZipFile.OpenRead(CurrentSetFixture.Commit(p));using var actual=zip.GetEntry("source.cbk")!.Open();
        using var memory=new MemoryStream();actual.CopyTo(memory);Assert.Equal(File.ReadAllBytes(src+".cbk"),memory.ToArray());
    }

    [Fact]
    public void Unrelated_missing_or_non_book_attachment_is_refused_before_writing()
    {
        string src=Source();var req=R(NativePackage.FullProject);
        foreach(string path in new[]{h.PathTo("notes.txt"),h.PathTo("missing.cbk"),h.PathTo("other.cbk")}){
            if(!path.EndsWith("missing.cbk"))File.WriteAllText(path,"not the saved cookbook");
            var error=Record.Exception(()=>Review(src,req with{CookBookPath=path}));
            Assert.NotNull(error);Assert.False(Path.Exists(req.Destination));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Explicit_folder_and_archive_destinations_preserve_collection_identity_and_are_both_working_sets(bool packed)
    {
        string src=Source(3);var req=R(name:packed?"chosen-name.set":"chosen-folder",packed:packed);
        string path=Write(src,req);Assert.Equal(req.Destination,path);
        Assert.Equal(packed,File.Exists(path));Assert.Equal(!packed,Directory.Exists(path));
        Assert.Contains("set.json",packed?Entries(path):Files(path));
        using var b=SetReader.ReadCurrent(path);Assert.Equal("Chest Demo",b.Manifest.Name);Assert.Equal(3,b.Items.Count);
        Assert.All(b.Items,i=>Assert.True(File.Exists(i.ImagePath)));
        var cut=Review(path,R(NativePackage.Marketplace));
        Assert.Equal("Chest Demo",cut.Collection);Assert.DoesNotContain(Names(cut),e=>e.StartsWith("nfty/"));
    }

    [Fact]
    public void An_output_can_neither_replace_nor_nest_in_its_input()
    {
        string src=Source();var before=Wave3SliceHarness.Tree(src);var r=R();
        foreach(var dest in new[]{src,Path.Combine(src,"export")})Assert.Throws<InvalidDataException>(()=>Review(src,r with{Destination=dest}));
        Assert.Equal(before,Wave3SliceHarness.Tree(src));Assert.Contains("set.json",Files(src));
    }

    [Fact]
    public void Only_reviewed_members_are_written_with_exact_lengths_and_digests()
    {
        string src=Source(4);var req=R(packed:true);var p=Review(src,req);
        Assert.False(Path.Exists(req.Destination));Assert.Equal("Chest Demo",p.Collection);Assert.Equal(4,p.Count);Assert.All(p.Entries,e=>Assert.True(e.Length>0));
        Assert.Throws<InvalidDataException>(()=>p.Approve(new string('0',64)));Assert.False(Path.Exists(req.Destination));
        string path=CurrentSetFixture.Commit(p);Assert.Equal(Names(p),Entries(path));
        using var zip=ZipFile.OpenRead(path);
        foreach(var e in p.Entries){var member=zip.GetEntry(e.Name)!;Assert.Equal(e.Length,member.Length);using var bytes=member.Open();
            Assert.Equal(e.Sha256,Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)));}
    }

    [Fact]
    public void A_non_set_folder_names_its_missing_manifest()
    {
        string empty=Directory.CreateDirectory(h.PathTo("empty")).FullName;
        var ex=Assert.Throws<InvalidDataException>(()=>Review(empty,R()));Assert.Contains("set.json",ex.Message);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_reviewed_public_set_can_include_or_omit_its_models_without_creating_a_partial_working_set(bool include)
    {
        string src=Source(format:ModelFormat.Glb);var r=R(NativePackage.PublicAssetPack,packed:true) with{IncludeModels=include};
        var p=Review(src,r);var n=Entries(CurrentSetFixture.Commit(p));Assert.Equal(Names(p),n);
        Assert.Equal(include,n.Contains("models/0001.glb"));Assert.Equal(include,n.Contains("models/0002.glb"));
        Assert.DoesNotContain("set.json",n);Assert.DoesNotContain(n,f=>f.StartsWith("nfty/"));
        using(var zip=ZipFile.OpenRead(r.Destination)){using var bytes=zip.GetEntry("metadata/0001.json")!.Open();
            using var doc=System.Text.Json.JsonDocument.Parse(bytes);Assert.Equal(include,doc.RootElement.TryGetProperty("animation_url",out _));}
        Assert.Throws<InvalidDataException>(()=>SetReader.ReadCurrent(r.Destination));
        Assert.Throws<InvalidDataException>(()=>Review(src,R() with{IncludeModels=false}));
        using var work=SetReader.ReadCurrent(src);Assert.All(work.Items,i=>Assert.Contains(i.Native!.ResourceHashes.Keys,r=>r.EndsWith(".glb")));
        Assert.Contains("Models: glb",Nfty.Core.Stats.SetReport.Render(work));Assert.DoesNotContain("not included",Nfty.Core.Stats.SetReport.Render(work));
        Assert.True(ExportOptions.For(ExportPreset.Marketplace).Models);Assert.Null((ExportOptions.For(ExportPreset.Marketplace) with{Models=false}).MatchingPreset());
    }

    [Fact]
    public void Physically_unmodeled_sets_and_all_skipped_models_remain_distinct()
    {
        foreach(bool skipped in new[]{false,true}){
            string src=Source(format:skipped?ModelFormat.Glb:null,transparent:skipped);
            var p=Review(src,R());Assert.DoesNotContain(Names(p),n=>n.StartsWith("models/"));
            using var set=SetReader.ReadCurrent(src);
            if(!skipped){Assert.Null(set.Manifest.Models);continue;}
            Assert.Equal([1,2],set.Manifest.Models!.Skipped);var report=Nfty.Core.Stats.SetReport.Render(set);
            Assert.Contains("2 skipped",report);Assert.DoesNotContain("not included",report);
        }
    }
    [Fact]
    public void A_sealed_critique_discloses_the_review_note_and_only_opens_for_display()
    {
        string src=Source(3,ModelFormat.Glb);var original=Wave3SliceHarness.Tree(src);
        var r=R(NativePackage.SealedCritique,"Chest Demo.tin") with{SealNote="Draft for review"};
        var p=Review(src,r);Assert.DoesNotContain(Names(p),f=>f.StartsWith("nfty/")||f=="set.json"||f.EndsWith(".cbk"));
        foreach(string? wrong in new string?[]{null,"short"}){
            Assert.Throws<InvalidDataException>(()=>CurrentSetFixture.Commit(p,wrong));Assert.False(Path.Exists(r.Destination));}
        string path=CurrentSetFixture.Commit(p,Pass);Assert.True(File.Exists(path));Assert.False(Directory.Exists(path));
        var header=Seal.Peek(path);Assert.Equal(3,header.Count);Assert.Equal("Chest Demo",header.Collection);Assert.Equal("Draft for review",header.Note);Assert.False(header.Policy.AllowExport);
        var before=Files(h.Dir);var view=SealedSetReader.OpenNativePublic(path,Pass,PublicTarget.OpenSea);
        Assert.Equal(3,view.Tokens.Count);Assert.Equal(header.Note,view.Header.Note);
        for(int i=0;i<view.Tokens.Count;i++){using var img=view.OpenImage(i);Assert.Equal(4,img.Width);using var model=view.OpenModelForDisplay(i);Assert.NotNull(model);Assert.NotEmpty(model.Indices);}
        Assert.DoesNotContain(view.GetType().GetProperties(System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.Public|System.Reflection.BindingFlags.NonPublic),p=>p.Name is "SourceDirectory" or "CookbookSearchDirectory" or "Items");
        Assert.Equal(before,Files(h.Dir));Assert.Equal(original,Wave3SliceHarness.Tree(src));
        Assert.Throws<InvalidDataException>(()=>Review(path,R()));Assert.Throws<InvalidDataException>(()=>SetReader.ReadCurrent(path));
        string archive=Write(src,R(NativePackage.PublicAssetPack,packed:true));Assert.True(Contains(File.ReadAllBytes(archive),"models/"));
        var raw=File.ReadAllBytes(path);Assert.False(Contains(raw,"glTF"));Assert.False(Contains(raw,"models/"));Assert.False(Contains(raw,"0001.glb"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Real_recorded_models_only_are_read_or_packed_even_when_user_files_are_locked(bool modeled)
    {
        string src=Source(format:modeled?ModelFormat.Glb:null);
        var unowned=new List<string>{"private-source.txt","models/secret-source.blend","models/0001.blend","models/0099.glb","models/1.glb","models/00002.glb","models/wip/0002.glb","images/0099.png"};
        if(!modeled)unowned.Add("models/0001.glb");
        foreach(var s in unowned){string path=Path.Combine(src,s);Directory.CreateDirectory(Path.GetDirectoryName(path)!);File.WriteAllText(path,"PRIVATE-USER-CONTENT");}
        var initial=Wave3SliceHarness.Tree(src);var locks=new List<FileStream>();
        try{
            foreach(var s in unowned)locks.Add(new FileStream(Path.Combine(src,s),FileMode.Open,FileAccess.Read,FileShare.None));
            var modelEntries=modeled?new[]{"models/0001.glb","models/0002.glb"}:Array.Empty<string>();
            string canonical=h.PathTo("working.set");SetWriter.PackCurrent(src,canonical);
            foreach(var path in unowned)Assert.DoesNotContain(path,Entries(canonical));
            foreach(var package in new[]{NativePackage.AssetPack,NativePackage.PublicAssetPack}){
                var p=Review(src,R(package,packed:true));string output=CurrentSetFixture.Commit(p);var names=Entries(output);
                Assert.Equal(Names(p),names);Assert.Equal(modelEntries,names.Where(f=>f.StartsWith("models/")));
                Assert.All(unowned,f=>Assert.DoesNotContain(f,names));
                using var verified=SetReader.ReadCurrent(src);var paths=SetLayout.ModelFilesIn(verified);
                Assert.Equal(modeled?2:0,paths.Select(Path.GetFileNameWithoutExtension).Distinct(StringComparer.Ordinal).Count());
                Assert.Equal(modelEntries.Select(Path.GetFileName),paths.Select(Path.GetFileName));
                Assert.All(paths,path=>Assert.StartsWith(verified.SourceDirectory+Path.DirectorySeparatorChar,path,StringComparison.OrdinalIgnoreCase));
            }
        }finally{foreach(var f in locks)f.Dispose();}
        Assert.Equal(initial,Wave3SliceHarness.Tree(src));
    }

    [Fact]
    public void Actually_skipped_geometry_does_not_authorize_a_leftover_model()
    {
        string src=Source(format:ModelFormat.Glb,transparent:true);var models=Directory.CreateDirectory(Path.Combine(src,"models")).FullName;
        string stale=Path.Combine(models,"0002.glb");File.WriteAllText(stale,"private draft");
        using var held=new FileStream(stale,FileMode.Open,FileAccess.Read,FileShare.None);
        var plan=Review(src,R());Assert.DoesNotContain(Names(plan),e=>e.StartsWith("models/"));
        using var set=SetReader.ReadCurrent(src);Assert.Empty(SetLayout.ModelFilesIn(set));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Undeclared_archive_members_and_substituted_referenced_media_are_refused_without_a_destination(bool extra)
    {
        string src=Source(format:ModelFormat.Glb),input=src;var req=R();
        if(extra){input=h.PathTo("orphan.set");SetWriter.PackCurrent(src,input);
            using var zip=ZipFile.Open(input,ZipArchiveMode.Update);using var stream=zip.CreateEntry("models/0099.glb").Open();stream.Write("not declared"u8);}
        else{File.Copy(Path.Combine(src,"images","0002.png"),Path.Combine(src,"images","0001.png"),true);}
        var original=Wave3SliceHarness.Tree(src);var archiveBefore=extra?File.ReadAllBytes(input):null;
        var ex=Assert.Throws<InvalidDataException>(()=>Review(input,req));
        Assert.Contains(extra?"undeclared resources":"images/0001.png",ex.Message,StringComparison.Ordinal);
        Assert.False(Path.Exists(req.Destination));Assert.Equal(original,Wave3SliceHarness.Tree(src));
        if(extra)Assert.Equal(archiveBefore,File.ReadAllBytes(input));
    }

    [Fact]
    public void Required_missing_row_never_leaks_its_private_directory_from_publication_preflight()
    {
        string src=Source();File.Move(Path.Combine(src,"nfty","0001.json"),Path.Combine(src,"nfty","0007.json"));
        var req=R();var ex=Assert.Throws<InvalidDataException>(()=>Review(src,req));
        Assert.Contains("nfty/0001.json",ex.Message);Assert.DoesNotContain(h.Dir,ex.ToString(),StringComparison.OrdinalIgnoreCase);Assert.False(Path.Exists(req.Destination));
    }

    [Fact]
    public void Each_real_separate_buffer_companion_counts_as_a_file_but_not_a_second_model()
    {
        string src=Source(4,ModelFormat.GltfWithBin);var p=Review(src,R(NativePackage.ModelsOnly));
        Assert.Equal(8,p.Entries.Count);Assert.Equal(4,p.Count);Assert.Equal(4,p.Entries.Count(e=>e.Name.EndsWith(".gltf")));
        Assert.Equal(4,p.Entries.Count(e=>e.Name.EndsWith(".bin")));
        string output=CurrentSetFixture.Commit(p);
        foreach(var model in Directory.GetFiles(Path.Combine(output,"models"),"*.gltf"))Assert.True(GltfReader.Read(model).Mesh.TriangleCount>0);
    }

    [Fact]
    public void Options_report_which_preset_they_are_and_stop_when_they_stop_being_it()
    {
        // Derived from the content rather than remembered from a click, so a screen cannot go on
        // highlighting "Marketplace" after a box below it was ticked.
        foreach (ExportPreset p in Enum.GetValues<ExportPreset>())
            Assert.Equal(p, ExportOptions.For(p).MatchingPreset());

        Assert.Null((ExportOptions.For(ExportPreset.Marketplace) with { Images = false })
            .MatchingPreset());

        // The note is a message to a person, not part of the export's shape.
        Assert.Equal(ExportPreset.SealedCritique,
            (ExportOptions.For(ExportPreset.SealedCritique) with { Note = "hi" }).MatchingPreset());
    }

    [Fact]
    public void Every_preset_has_a_title_and_a_sentence_saying_who_it_is_for()
    {
        // Stated in Core so the CLI's help and the GUI's tiles cannot describe the same choice
        // differently - the reason every report in Stats/ is rendered here too.
        foreach (ExportPreset p in Enum.GetValues<ExportPreset>())
        {
            Assert.False(string.IsNullOrWhiteSpace(ExportOptions.TitleOf(p)));
            Assert.False(string.IsNullOrWhiteSpace(ExportOptions.SummaryOf(p)));
        }
    }

}
