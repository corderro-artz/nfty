using Nfty.Core.Formats;
using Nfty.Core.Generation;
using Nfty.Core.Output;
using Nfty.Core.Publish.Profiles;
using Nfty.Core.Publish;

namespace Nfty.Core.Tests;

// Always save and reopen actual current authoring bytes; never issue a pin in a test or
// reconstruct a book from cooked pixels. The caller owns its source graph and temporary root.
internal static class CurrentSetFixture
{
    internal static string Save(LoadedCookBook book,string path)
    {
        CookBookArchive.WriteForNativeItems(path,book);
        return path;
    }

    internal static string Cook(LoadedCookBook book, GenerateOptions options,string directory,Func<LoadedCookBook,SetModels?,IAssetModeler?>? modelerFactory=null)
    {
        var parent=Path.GetDirectoryName(directory)!;
        string source=Save(book,Path.Combine(parent,Guid.NewGuid().ToString("N")+".cbk"));
        SetWriter.CookCurrent(source,options,directory,modelerFactory:modelerFactory);
        return source;
    }

    internal static NativePublishPlan Review(string directory,NativePublishRequest request) =>
        SetExporter.PlanCurrentAsync(directory,request).GetAwaiter().GetResult();

    // The test accepts the exact independently observable plan, never reconstructed options/content.
    internal static string Commit(NativePublishPlan plan,string? password=null) =>
        SetExporter.CommitCurrentAsync(plan,plan.Approve(plan.DisclosureDigest),password).GetAwaiter().GetResult();

    internal static string ExtractPreCutoverCommunity(string directory)
    {
        string archive=Wave3SliceHarness.RepoFile("tests","contracts","community-precutover","v4-vaporpets-3.set");
        Assert.Equal("72286c7bed59459dab93635297c7d196a00c41b44e0b6bafeeb667661f7a726d",Wave3SliceHarness.Digest(archive));
        System.IO.Compression.ZipFile.ExtractToDirectory(archive,directory);
        return directory;
    }

    internal static byte[] PublicToken(string directory,int number)
    {
        string path=Path.Combine(directory,"nfty",SetLayout.Stem(number)+".json");
        var row=SetReader.ReadNativeItem(path);
        return SetReader.ProjectNative(row,new PublicProfile(PublicTarget.OpenSea)).Token.ToUtf8();
    }
}
