using Nfty.Core.Formats;
using Nfty.Core.Output;
using Nfty.Core.Publish;
using Nfty.Core.Publish.Profiles;

namespace Nfty.Core.Tests;

public sealed class NativeLocalPathTests
{
    [Theory]
    [InlineData("/var/folders/session/output", "private/var", true, "/private/var/folders/session/output")]
    [InlineData("/var/folders/session/output", "/private/var", true, "/private/var/folders/session/output")]
    [InlineData("/tmp/output", "private/tmp", true, "/private/tmp/output")]
    [InlineData("/tmp/output", "/private/tmp", true, "/private/tmp/output")]
    [InlineData("/var", "private/var", true, "/private/var")]
    [InlineData("/tmp", "private/tmp", true, "/private/tmp")]
    [InlineData("/var/output", "/outside/var", true, "/var/output")]
    [InlineData("/tmp/output", "private/var", true, "/tmp/output")]
    [InlineData("/var/output", "/private/var", false, "/var/output")]
    [InlineData("/var/output", "./private/var", true, "/var/output")]
    [InlineData("/var/output", null, true, "/var/output")]
    public void Exact_system_alias_and_directory_target_are_required(string full,string? linkTarget,bool directoryExists,string expected)
    {
        int probes=0;
        var result=NativeLocalPath.CanonicalizeMacAlias(full,alias=>
        {
            probes++;
            Assert.Equal(full.StartsWith("/var",StringComparison.Ordinal)?"/var":"/tmp",alias);
            return linkTarget;
        },target=>
        {
            Assert.Equal(full.StartsWith("/var",StringComparison.Ordinal)?"/private/var":"/private/tmp",target);
            return directoryExists;
        });
        Assert.Equal(1,probes);
        Assert.Equal(expected,result);
    }

    [Theory]
    [InlineData("/private/var/record")]
    [InlineData("/private/tmp")]
    [InlineData("/various/record")]
    [InlineData("/tmp2/record")]
    [InlineData("/home/user/var/record")]
    [InlineData("/Volumes/temp/tmp/record")]
    [InlineData("/VAR/record")]
    [InlineData("/etc/record")]
    public void Arbitrary_paths_and_nonmatching_prefixes_never_probe_or_resolve_links(string full)
    {
        Assert.Equal(full,NativeLocalPath.CanonicalizeMacAlias(full,
            _=>throw new InvalidOperationException("Unexpected link lookup"),
            _=>throw new InvalidOperationException("Unexpected directory lookup")));
    }

    [Fact]
    public async Task Platform_native_temp_directory_can_cook_pack_read_and_export_without_rewriting_environment()
    {
        using var h=new Wave3SliceHarness();
        string source=h.PathTo("source.cbk"), setPath=h.PathTo("native"), archive=h.PathTo("native.set");
        using(var book=Wave3SliceHarness.Hardware()) CookBookArchive.WriteForNativeItems(source,book);
        var cooked=await SetWriter.CookCurrentAsync(source,Wave3SliceHarness.Options(3),setPath);
        Assert.Equal(3,cooked.Count);
        await SetWriter.PackCurrentAsync(setPath,archive);
        using(var read=await SetReader.ReadCurrentAsync(archive))
        {
            Assert.Equal(3,read.Items.Count);
            Assert.All(read.Items,i=>Assert.NotNull(i.Native));
        }
        var plan=await SetExporter.PlanCurrentAsync(archive,
            new(NativePackage.Marketplace,new(PublicTarget.OpenSea),h.PathTo("public")));
        string exported=await SetExporter.CommitCurrentAsync(plan,plan.Approve(plan.DisclosureDigest));
        using var bundle=MarketplaceBundle.Read(exported);
        Assert.Equal(3,bundle.Items.Count);
        Assert.All(bundle.Items,i=>Assert.NotNull(i.TypedToken));
        Assert.False(Directory.Exists(Path.Combine(exported,"nfty")));
    }

    [Theory]
    [InlineData("/var","/private/var")]
    [InlineData("/tmp","/private/tmp")]
    public void MacOS_only_actual_platform_system_directory_aliases_are_recognized(string alias,string expected)
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS(),"Requires the actual macOS system filesystem.");
        Assert.Equal(FileAttributes.ReparsePoint,File.GetAttributes(alias)&FileAttributes.ReparsePoint);
        Assert.Contains(new[]{expected,expected[1..]},target=>target==new DirectoryInfo(alias).LinkTarget);
        Assert.True(Directory.Exists(expected));
        Assert.Equal(expected,NativeLocalPath.Canonicalize(alias));
        SetLayout.NoLinks(alias);
        NativePublication.Local(alias);
        Assert.True(NativePublication.Below(alias,expected));
        Assert.True(NativePublication.Below(expected,alias));
        // Verify both spellings for containment under each actual platform alias without
        // creating anything at a system root: NewDestination must refuse before writing.
        string name="nfty-never-created-"+Guid.NewGuid().ToString("N");
        string aliasChild=Path.Combine(alias,name),physicalChild=Path.Combine(expected,name);
        Assert.True(NativePublication.Below(aliasChild,expected));
        Assert.True(NativePublication.Below(physicalChild,alias));
        Assert.Throws<IOException>(()=>SetLayout.NewDestination(aliasChild,expected));
        Assert.Throws<IOException>(()=>SetLayout.NewDestination(physicalChild,alias));
        Assert.False(Path.Exists(aliasChild));
    }

    [Fact]
    public void MacOS_only_new_destination_with_other_system_alias_spelling_cannot_be_inside_source()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS(),"Requires actual macOS system aliases.");
        // /tmp is a writable system alias even if a caller has configured a different TMPDIR.
        // This does not change TMPDIR or permit any arbitrary linked child.
        string alias=Path.Combine("/tmp","nfty-alias-test-"+Guid.NewGuid().ToString("N"));
        var own=Directory.CreateDirectory(alias);
        try
        {
            string physical=NativeLocalPath.Canonicalize(alias);
            Assert.Equal("/private"+alias,physical);
            string nestedAlias=Path.Combine(alias,"child"),nestedPhysical=Path.Combine(physical,"child");
            Assert.True(NativePublication.Below(nestedAlias,physical));
            Assert.True(NativePublication.Below(nestedPhysical,alias));
            Assert.Throws<IOException>(()=>SetLayout.NewDestination(nestedAlias,physical));
            Assert.Throws<IOException>(()=>SetLayout.NewDestination(nestedPhysical,alias));
            Assert.False(Path.Exists(nestedAlias));
            Assert.False(Path.Exists(nestedPhysical));
        }
        finally { own.Delete(true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Arbitrary_nested_link_or_dangling_link_is_not_a_native_destination(bool dangling)
    {
        using var h=new Wave3SliceHarness();
        string target=h.PathTo("real"),link=h.PathTo("linked"),child=Path.Combine(link,"child");
        if(!dangling)Directory.CreateDirectory(target);
        try { Directory.CreateSymbolicLink(link,target); }
        catch(Exception e) when(e is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
        { Assert.Skip("This host does not permit test symbolic links."); }
        Assert.Contains("link",Assert.Throws<InvalidDataException>(()=>SetLayout.NoLinks(link)).Message,StringComparison.OrdinalIgnoreCase);
        Assert.Contains("link",Assert.Throws<InvalidDataException>(()=>NativePublication.Local(link)).Message,StringComparison.OrdinalIgnoreCase);
        Assert.Throws<InvalidDataException>(()=>SetLayout.NewDestination(link));
        Assert.Throws<InvalidDataException>(()=>SetLayout.NewDestination(child));
        Assert.False(Path.Exists(Path.Combine(target,"child")));
        Assert.Equal(!dangling,Directory.Exists(target));
        // Delete only the link made inside our owned temp fixture.
        if (dangling && !OperatingSystem.IsWindows()) File.Delete(link);
        else Directory.Delete(link);
    }

    [Fact]
    public void Arbitrary_linked_leaf_is_refused_for_read_and_publication()
    {
        using var h=new Wave3SliceHarness();
        string target=h.PathTo("real.json"),link=h.PathTo("linked.json");
        File.WriteAllText(target,"sentinel");
        try { File.CreateSymbolicLink(link,target); }
        catch(Exception e) when(e is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
        { Assert.Skip("This host does not permit test symbolic links."); }
        Assert.Contains("link",Assert.Throws<InvalidDataException>(()=>SetLayout.NoLinks(link)).Message,StringComparison.OrdinalIgnoreCase);
        Assert.Contains("link",Assert.Throws<InvalidDataException>(()=>NativePublication.Local(link)).Message,StringComparison.OrdinalIgnoreCase);
        Assert.Equal("sentinel",File.ReadAllText(target));
        File.Delete(link);
    }
}
