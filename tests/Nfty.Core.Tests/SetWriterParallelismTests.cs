using Nfty.Core.Generation;
using Nfty.Core.Model;
using Nfty.Core.Output;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Xunit;

namespace Nfty.Core.Tests;

/// <summary>Writing a Set at any thread count lands the same bytes, and the sync twin can be stopped.</summary>
public class SetWriterParallelismTests
{
    private static string Archive(string root)
    {
        using var authored=Wave3SliceHarness.Hardware(false);
        return CurrentSetFixture.Save(authored,Path.Combine(root,"art.cbk"));
    }

    private static Dictionary<string, byte[]> Snapshot(string dir) =>
        Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)
            .ToDictionary(f => Path.GetRelativePath(dir, f).Replace('\\', '/'), File.ReadAllBytes,
                StringComparer.Ordinal);

    [Fact]
    public void SetWriter_writes_identical_bytes_at_one_and_many_threads()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            string book=Archive(root.FullName);
            var options=Wave3SliceHarness.Options(40);
            SetWriter.CookCurrent(book,options with {Parallelism=Parallelism.Sequential},Path.Combine(root.FullName,"one"));
            SetWriter.CookCurrent(book,options with {Parallelism=Parallelism.All},Path.Combine(root.FullName,"many"));

            var one = Snapshot(Path.Combine(root.FullName, "one"));
            var many = Snapshot(Path.Combine(root.FullName, "many"));
            Assert.Equal(one.Keys.Order(StringComparer.Ordinal), many.Keys.Order(StringComparer.Ordinal));
            Assert.Equal(40,one.Keys.Count(k=>k.StartsWith("images/",StringComparison.Ordinal)));
            Assert.Equal(40,one.Keys.Count(k=>k.StartsWith("nfty/",StringComparison.Ordinal)));
            Assert.DoesNotContain(one.Keys,k=>k.StartsWith("metadata/",StringComparison.Ordinal));
            foreach (var (path, bytes) in one) Assert.True(bytes.SequenceEqual(many[path]), path);
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void SetWriter_Write_honours_cancellation_and_reports_progress()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            string book=Archive(root.FullName);
            var opts=Wave3SliceHarness.Options(30) with {Parallelism=Parallelism.All};
            var seen = new List<int>();
            SetWriter.CookCurrent(book,opts,Path.Combine(root.FullName, "ok"),
                progress: new SyncProgress(p => seen.Add(p.Completed)));
            Assert.Equal(Enumerable.Range(1, 30), seen);

            using var cts = new CancellationTokenSource();
            cts.Cancel();
            string stopped=Path.Combine(root.FullName,"stopped");
            Assert.ThrowsAny<OperationCanceledException>(()=>SetWriter.CookCurrent(book,opts,stopped,ct:cts.Token));
            Assert.False(Path.Exists(stopped));
        }
        finally { root.Delete(true); }
    }

    /// <summary>Calls back inline, so ordering is the writer's, not the thread pool's.</summary>
    private sealed class SyncProgress(Action<WriteProgress> on) : IProgress<WriteProgress>
    {
        public void Report(WriteProgress value) => on(value);
    }
}
