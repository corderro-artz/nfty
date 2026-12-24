using System.IO.Compression;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using Nfty.Core.Formats;
using Nfty.Core.Generation;
using Nfty.Core.Output;
using Nfty.Core.Publish;
using Nfty.Core.Publish.Community;

namespace Nfty.Core.Tests.Community;

public sealed class RichCommunityAdmissionTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory();
    public void Dispose() => root.Delete(true);

    private string Ordinary(bool pack = false)
    {
        string folder = CurrentSetFixture.ExtractPreCutoverCommunity(root.CreateSubdirectory(Guid.NewGuid().ToString("N")).FullName);
        return pack ? SetExporter.Export(folder,root.CreateSubdirectory("packed").FullName,new ExportOptions()).Path : folder;
    }

    // On the isolated pre-D base the closed ordinary parser still refuses every marker.
    // Once the genuine native wire declaration is installed the verified marker must get the specific reason.
    private static string RichReason => typeof(SetManifest).GetProperty("ItemFormat",BindingFlags.Instance|BindingFlags.NonPublic)
        is null ? ShareRules.NotASet : ShareRules.RichNative;
    private static ShareRequest Request(string path) => new(path,false,null,false,"Collection","",[],null,false);
    private sealed class StageObserver(Action<ShareProgress> observer) : IProgress<ShareProgress>
    {
        public void Report(ShareProgress progress) => observer(progress);
    }

    private static Task<ShareResult> Run(FakeGitHub fake,string work,ShareRequest request,IProgress<ShareProgress>? progress=null) =>
        CommunityShare.RunAsync(new GitHubShareClient(fake.Client(),"test",FakeGitHub.Staging),
            new GitHubUser(7,"me",DateTimeOffset.UnixEpoch),request,FakeGitHub.Staging,work,progress,default,[]);

    [Fact]
    public async Task Shipped_gallery_refuses_even_an_ordinary_submission_before_staging_or_network()
    {
        using var fake = new FakeGitHub();
        using var http = fake.Client();
        var endpoints = CommunityEndpoints.Default;
        string work = Path.Combine(root.FullName, "unused");
        var error = await Assert.ThrowsAsync<CommunityException>(() => CommunityShare.RunAsync(
            new GitHubShareClient(http, "offline", endpoints), new GitHubUser(7, "me", DateTimeOffset.UnixEpoch),
            Request(Ordinary()), endpoints, work, null, default, []));
        Assert.Equal(ShareRules.SubmissionsPaused, error.Message);
        Assert.Empty(fake.Requests);
        Assert.False(Directory.Exists(work));
    }

    [Theory]
    [InlineData(false,"rich")]
    [InlineData(true,"rich")]
    [InlineData(false,"future")]
    [InlineData(true,"naming")]
    [InlineData(false,"naming")]
    [InlineData(false,"unknown")]
    [InlineData(true,"unknown")]
    [InlineData(false,"half")]
    [InlineData(false,"null")]
    [InlineData(false,"missing")]
    [InlineData(false,"duplicate")]
    [InlineData(false,"loose-header")]
    public async Task Invalid_or_native_envelopes_refuse_before_any_request_or_staging(bool packed,string kind)
    {
        string source = Ordinary();
        string header = Path.Combine(source,"set.json");
        var m = JsonNode.Parse(File.ReadAllBytes(header))!.AsObject();
        if (kind == "rich") { m["itemFormat"]=1; m["setId"]="fixture-id"; }
        if (kind == "future") m["format"]=8;
        if (kind == "naming") m["files"]=new JsonObject {["naming"]="future"};
        if (kind == "unknown") m["unexpected"]=new JsonArray("private-unapproved");
        if (kind == "half") m["itemFormat"]=1;
        if (kind == "null") m["itemFormat"]=null;
        if (kind == "missing") File.Delete(header); else File.WriteAllText(header,m.ToJsonString());
        if (kind == "duplicate") File.WriteAllText(header, "{\"kind\":\"unknown\"," + m.ToJsonString()[1..]);
        if (kind == "loose-header") source = header;
        if (packed)
        {
            string path = Path.Combine(root.FullName,"input.set");
            ZipFile.CreateFromDirectory(source,path); source=path;
        }
        string work = Path.Combine(root.FullName,"no-stage");
        using var fake = new FakeGitHub();
        var reason = await Assert.ThrowsAsync<CommunityException>(()=>Run(fake,work,Request(source)));
        Assert.Equal(kind == "rich" ? RichReason : ShareRules.NotASet,reason.Message);
        Assert.Empty(fake.Requests);
        Assert.False(Directory.Exists(work));
        if (packed)
        {
            var checkedPackage = await ShareCheck.CheckAsync(source);
            Assert.Equal([kind == "rich" ? RichReason : ShareRules.NotASet], checkedPackage.Problems);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Genuine_ordinary_package_reaches_only_the_in_process_fake_repo(bool packed)
    {
        string path=Ordinary(packed), work=root.CreateSubdirectory("work").FullName;
        using var fake=new FakeGitHub();
        fake.On(HttpMethod.Get,"/repos/me/nfty-public",HttpStatusCode.Forbidden,"{}");
        Assert.Null(ShareRules.SourceRefusal(path));
        await Assert.ThrowsAsync<CommunityException>(()=>Run(fake,work,Request(path)));
        Assert.Equal("/repos/me/nfty-public",Assert.Single(fake.Requests).Path);
        Assert.Empty(Directory.EnumerateFileSystemEntries(work));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Optional_source_is_checked_as_an_ordinary_book_before_share(bool rich)
    {
        string set=Ordinary(), file=Path.Combine(AppContext.BaseDirectory,"fixtures","v4","VaporPets.cbk");
        if (rich)
        {
            string path=Path.Combine(root.FullName,"source.cbk"); File.Copy(file,path); file=path;
            using var zip=ZipFile.Open(file,ZipArchiveMode.Update);
            var e=zip.GetEntry("manifest.json")!;
            JsonObject m; using(var source=e.Open()) m=JsonNode.Parse(source)!.AsObject();
            m["itemMetadata"]=new JsonObject {["format"]=1}; e.Delete();
            using var output=zip.CreateEntry("manifest.json").Open();
            output.Write(Encoding.UTF8.GetBytes(m.ToJsonString()));
        }
        string work=Path.Combine(root.FullName,"work");
        var request=Request(set) with { IncludeCookBook=true,CookBookPath=file };
        using var fake=new FakeGitHub();
        fake.On(HttpMethod.Get,"/repos/me/nfty-public",HttpStatusCode.Forbidden,"{}");
        var ex=await Assert.ThrowsAsync<CommunityException>(()=>Run(fake,work,request));
        if (rich) { Assert.Equal(ShareRules.NotASet,ex.Message); Assert.Empty(fake.Requests); Assert.False(Directory.Exists(work)); }
        else { Assert.Single(fake.Requests); Assert.Empty(Directory.EnumerateFileSystemEntries(work)); }
    }

    [Fact]
    public async Task Excessive_packed_entry_count_keeps_the_gallery_diagnostic()
    {
        string path = Path.Combine(root.FullName, "large-directory.set");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
            for (int i = 0; i <= ShareRules.MaxZipEntries; i++) zip.CreateEntry("empty-" + i.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal([ShareRules.UnsafeArchive(ShareRules.ReasonTooManyFiles)], (await ShareCheck.CheckAsync(path)).Problems);
    }

    [Fact]
    public async Task Packed_checker_and_ordinary_manifest_reject_even_a_hash_matching_rich_attachment()
    {
        string source = Path.Combine(AppContext.BaseDirectory, "fixtures", "v4", "VaporPets.cbk");
        string path = Ordinary(pack: true), owned = Path.Combine(root.FullName, "copy.cbk");
        File.Copy(source, owned);
        using (var book = ZipFile.Open(owned, ZipArchiveMode.Update))
        {
            var e = book.GetEntry("manifest.json")!;
            JsonObject m; using (var input = e.Open()) m = JsonNode.Parse(input)!.AsObject();
            m["itemMetadata"] = new JsonObject { ["format"] = 1 };
            e.Delete();
            using var output = book.CreateEntry("manifest.json").Open();
            output.Write(Encoding.UTF8.GetBytes(m.ToJsonString()));
        }
        var bytes = File.ReadAllBytes(owned);
        using (var packed = ZipFile.Open(path, ZipArchiveMode.Update))
        {
            var e = packed.GetEntry("set.json")!;
            JsonObject m; using (var input = e.Open()) m = JsonNode.Parse(input)!.AsObject();
            m["cookbookSha256"] = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
            e.Delete();
            using (var output = packed.CreateEntry("set.json").Open()) output.Write(Encoding.UTF8.GetBytes(m.ToJsonString()));
            using var entry = packed.CreateEntry("source.cbk").Open();
            entry.Write(bytes);
        }
        Assert.Equal([ShareRules.NotASet], (await ShareCheck.CheckAsync(path)).Problems);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Unrelated_ordinary_book_or_absent_provenance_refuses_before_any_work(bool packed, bool missingProvenance)
    {
        string set = Ordinary(), header = Path.Combine(set, "set.json");
        string fixture = missingProvenance ? "VaporPets.cbk" : "Mixed.cbk";
        if (missingProvenance)
        {
            var m = JsonNode.Parse(File.ReadAllBytes(header))!.AsObject();
            m["cookbookSha256"] = null;
            File.WriteAllText(header, m.ToJsonString());
        }
        if (packed)
        {
            string path = Path.Combine(root.FullName, "input.set");
            ZipFile.CreateFromDirectory(set, path);
            set = path;
        }
        string work = Path.Combine(root.FullName, "no-stage");
        var request = Request(set) with { IncludeCookBook = true, CookBookPath = Path.Combine(AppContext.BaseDirectory, "fixtures", "v4", fixture) };
        using var fake = new FakeGitHub();
        var err = await Assert.ThrowsAsync<CommunityException>(() => Run(fake, work, request));
        Assert.Equal(ShareRules.ForeignBook, err.Message);
        Assert.Empty(fake.Requests);
        Assert.False(Directory.Exists(work));
    }

    [Fact]
    public async Task Changing_the_export_before_full_check_and_preview_before_upload_does_not_change_either_body()
    {
        string set = Ordinary(), work = root.CreateSubdirectory("work").FullName;
        const string repo = "/repos/me/nfty-public", assets = repo + "/releases/11/assets";
        using var fake = new FakeGitHub();
        byte[]? checkedSet = null, checkedPreview = null;
        fake.On(HttpMethod.Get, repo, _ =>
        {
            string preview = Directory.GetFiles(work, "preview.png", SearchOption.AllDirectories).Single();
            checkedPreview = File.ReadAllBytes(preview);
            File.WriteAllText(preview, "updated after check");
            return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}") };
        });
        string index = Encoding.UTF8.GetString(CommunityIndex.Write(new CommunityIndex(CommunitySchema.Current, DateTimeOffset.UtcNow, [])));
        fake.Ok(HttpMethod.Get, "/nfty-gallery/index.json", index).Ok(HttpMethod.Get, "/repos/vaporsoft-dev/nfty-gallery/pulls", "[]");
        fake.On(HttpMethod.Post, "/user/repos", HttpStatusCode.Created, """{"full_name":"me/nfty-public","private":false,"default_branch":"main","size":10}""")
            .On(HttpMethod.Post, repo + "/releases", HttpStatusCode.Created, """{"id":11,"tag_name":"test-v1","assets":[]}""")
            .On(HttpMethod.Post, assets, HttpStatusCode.Created, "{}")
            .On(HttpMethod.Post, assets, HttpStatusCode.Forbidden, "{}");
        var progress = new StageObserver(step =>
        {
            if (step.Stage != ShareStage.Checking) return;
            string original = Directory.GetFiles(work, "*.set", SearchOption.AllDirectories).Single();
            checkedSet = File.ReadAllBytes(original);
            File.Move(original, original + ".previous");
            File.WriteAllText(original, "a different working version");
        });
        await Assert.ThrowsAsync<CommunityException>(() => Run(fake, work, Request(set), progress));
        var sent = fake.Requests.Where(r => r.Path == assets).ToArray();
        Assert.Equal(2, sent.Length);
        Assert.NotNull(checkedSet);
        Assert.NotNull(checkedPreview);
        Assert.Equal(checkedSet, sent[0].BodyBytes);
        Assert.Equal(checkedPreview, sent[1].BodyBytes);
        Assert.Empty(Directory.EnumerateFileSystemEntries(work));
    }
}
