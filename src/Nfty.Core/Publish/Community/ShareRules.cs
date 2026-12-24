using System.Globalization;
using System.Text.Json;
using Nfty.Core.Output;
using Nfty.Core.Formats;
using Nfty.Core.Model;

namespace Nfty.Core.Publish.Community;

/// <summary>The community gallery's limits and every sentence that refuses a share or a download, so each surface says the same thing.</summary>
public static class ShareRules
{
    /// <summary>Largest canvas side, in pixels.</summary>
    public const int MaxCanvas = 512;
    /// <summary>Most assets in a shared Set.</summary>
    public const int MaxAssets = 1000;
    /// <summary>Most collections one account shares.</summary>
    public const int MaxShares = 3;
    /// <summary>Longest share name, in characters.</summary>
    public const int MaxNameLength = 64;
    /// <summary>Longest description, in characters.</summary>
    public const int MaxDescriptionLength = 500;
    /// <summary>Most tags on a share.</summary>
    public const int MaxTags = 5;
    /// <summary>Most entries in a Set's archive.</summary>
    public const int MaxZipEntries = 6000;
    /// <summary>Largest allowed expansion of one archive entry (uncompressed to compressed).</summary>
    public const int MaxEntryRatio = 100;
    /// <summary>Longest preview picture side, in pixels.</summary>
    public const int MaxPreviewSide = 2048;
    /// <summary>Largest repository history, in KB as GitHub reports it.</summary>
    public const int MaxHistoryKb = 5120;
    /// <summary>Youngest GitHub account that may share, in days.</summary>
    public const int MinAccountAgeDays = 30;
    /// <summary>Largest packed <c>.set</c>, in bytes (200 MB).</summary>
    public const long MaxSetBytes = 209_715_200;
    /// <summary>Most a Set's archive may expand to, in bytes (1 GiB).</summary>
    public const long MaxUncompressedBytes = 1_073_741_824;
    /// <summary>Largest preview picture, in bytes (2 MB).</summary>
    public const long MaxPreviewBytes = 2_097_152;

    internal const string SubmissionsPaused = "Gallery submissions are paused until the gallery supports this release.";

    /// <summary>Native item Sets need a reviewed public package before the gallery can accept them.</summary>
    public const string RichNative = "This native item Set cannot be shared with the community gallery yet.";

    /// <summary>Local, header-only admission for Community. Performs no network or staging operations.</summary>
    /// <param name="path">Ordinary Set folder or packed Set.</param>
    /// <param name="presented">Optional previously opened manifest. A private document shown in the UI cannot authorize another path.</param>
    /// <param name="ct">Stops the local check.</param>
    /// <returns>Null for an ordinary supported envelope, otherwise the user-facing refusal.</returns>
    public static string? SourceRefusal(string path, SetManifest? presented = null, CancellationToken ct = default) =>
        InspectSource(path, presented, ct, out _);

    private static string? InspectSource(string path, SetManifest? presented, CancellationToken ct, out SetManifest? admitted)
    {
        admitted = null;
        ct.ThrowIfCancellationRequested();
        if (presented is not null && PresentedRefusal(presented) is { } refusal) return refusal;
        if (string.Equals(Path.GetExtension(path), Archives.SealedExtension, StringComparison.OrdinalIgnoreCase)) return Sealed;
        try
        {
            admitted = NativeSetContract.AdmitCommunitySource(path, MaxZipEntries, ct);
            CheckOrdinaryRecords(path, admitted, ct);
            return null;
        }
        catch (NativeSetContract.PrivateItemFormat) { return RichNative; }
        catch (Exception ex) when (ex is CorruptSetException or JsonException or InvalidDataException or IOException
            or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return NotASet; }
    }

    // A copied ordinary header does not make native payloads ordinary. Prove the actual local
    // per-item bytes before any stage/auth, and independently recheck held packed bytes later.
    internal static void CheckOrdinaryRecords(string path, SetManifest m, CancellationToken ct)
    {
        NativePublication.Check(m.Count is >=0 and <= MaxAssets);
        long total=0;
        void CheckItem(Stream s,long length,int n,string name,bool native)
        {
            ct.ThrowIfCancellationRequested();
            NativePublication.Check(length is >0 and <= NativeItemCodec.MaxBytes && (total+=length)<=MaxSetBytes);
            var bytes=new byte[(int)length];s.ReadExactly(bytes);NativePublication.Check(s.ReadByte()==-1);
            string json=new System.Text.UTF8Encoding(false,true).GetString(bytes);
            using var doc=JsonDocument.Parse(json);
            if(native)
            {
                var item=SetItemFile.ReadNfty(name,json);
                // Shared DTOs also deserialize private fields. Project only ordinary fields
                // at both levels so an isolated native property cannot approve itself.
                NativePublication.Check(item.SetNumber == n && item.Layers.All(layer => layer is not null));
                var layers = item.Layers.Select(layer => new LayerColor(layer.Layer, layer.Kind, layer.Model,
                    layer.H, layer.S, layer.ExactH, layer.ExactS)).ToArray();
                var ordinary = new NftyMetadata(item.SetNumber, item.Recipe, item.Dna, item.Seed,
                    item.Rarity, layers, item.AbsentLayers);
                NativePublication.Check(JsonElement.DeepEquals(doc.RootElement, JsonSerializer.SerializeToElement(ordinary, Json.Options)));
            }
            else
            {
                var item=SetItemFile.ReadOpenSea(name,json);
                NativePublication.Check(JsonElement.DeepEquals(doc.RootElement,JsonSerializer.SerializeToElement(item,Json.Options)));
            }
        }
        var expected=new HashSet<string>(StringComparer.Ordinal);
        for(int n=1;n<=m.Count;n++)
            foreach(var dir in new[]{"nfty","metadata"})expected.Add(dir+"/"+m.FileNaming.MetadataFile(n));
        if(Directory.Exists(path))
        {
            foreach(var dir in new[]{"nfty","metadata"})
            {
                string d=Path.Combine(path,dir);NativePublication.Local(d);
                NativePublication.Check(Directory.Exists(d) && Directory.EnumerateFileSystemEntries(d).Take(m.Count+1).Count()==m.Count);
            }
            for(int n=1;n<=m.Count;n++)
                foreach(var dir in new[]{"nfty","metadata"})
                {
                    string file=Path.Combine(path,dir,m.FileNaming.MetadataFile(n));NativePublication.Local(file);
                    using var input=File.OpenRead(file);CheckItem(input,input.Length,n,file,dir=="nfty");
                }
        }
        else
        {
            using var file=File.OpenRead(path);
            var budget=new ArchiveInputBudget(path,new ArchiveReadLimits(Entries:MaxZipEntries));
            using var zip=budget.Open(file,ct,leaveOpen:true);
            foreach(var e in zip.Entries.Where(e=>e.FullName.StartsWith("nfty/",StringComparison.OrdinalIgnoreCase)||e.FullName.StartsWith("metadata/",StringComparison.OrdinalIgnoreCase)))
                NativePublication.Check(expected.Remove(e.FullName));
            NativePublication.Check(expected.Count==0);
            for(int n=1;n<=m.Count;n++)
                foreach(var dir in new[]{"nfty","metadata"})
                {
                    var e=zip.GetEntry(dir+"/"+m.FileNaming.MetadataFile(n))!;using var input=e.Open();
                    CheckItem(input,e.Length,n,e.FullName,dir=="nfty");
                }
        }
    }

    /// <summary>Explains if an already-opened envelope cannot be offered for sharing; does not authorize its current source path.</summary>
    /// <param name="manifest">The displayed Set header.</param>
    /// <returns>Null for an ordinary header, otherwise the reason the share is disabled.</returns>
    public static string? PresentedRefusal(SetManifest manifest)
    {
        try { NativeSetContract.RequirePresented(manifest, "displayed Set"); return null; }
        catch (NativeSetContract.PrivateItemFormat) { return RichNative; }
        catch (CorruptSetException) { return NotASet; }
    }

    /// <summary>Refuses an unsupported, missing or private source before starting a share operation.</summary>
    /// <param name="path">Local Set to check.</param>
    /// <param name="presented">Optional already-opened manifest.</param>
    /// <param name="ct">Stops the local check.</param>
    public static void RequireSource(string path, SetManifest? presented = null, CancellationToken ct = default)
    {
        if (SourceRefusal(path, presented, ct) is { } reason) throw new CommunityException(reason);
    }

    /// <summary>Checks a share's working Set and any explicitly included original CookBook before account or transport work.</summary>
    /// <param name="request">The local source and optional attachment.</param>
    /// <param name="ct">Stops admission.</param>
    /// <returns>Verified digest of the ordinary source CookBook when attached, otherwise null.</returns>
    public static Task<string?> RequireRequestAsync(ShareRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        return RequireOptionSourcesAsync(request.SetPath, null, request.IncludeCookBook, request.CookBookPath, ct);
    }

    /// <summary>Checks the sources chosen by the share card before preparing an option preview.</summary>
    /// <param name="path">Working Set to admit.</param>
    /// <param name="presented">Previously shown header, if any; it cannot override the current source.</param>
    /// <param name="includeBook">Whether a source CookBook is requested.</param>
    /// <param name="bookPath">Its local path when included.</param>
    /// <param name="ct">Stops the check.</param>
    /// <returns>The admitted Set's recorded source digest for a matching attachment; otherwise null when none is requested.</returns>
    public static async Task<string?> RequireOptionSourcesAsync(string path, SetManifest? presented, bool includeBook, string? bookPath, CancellationToken ct)
    {
        if (InspectSource(path, presented, ct, out var manifest) is { } refusal) throw new CommunityException(refusal);
        if (!includeBook) return null;
        if (string.IsNullOrWhiteSpace(bookPath)) throw new CommunityException(NotASet);
        await RequireOrdinaryBookAsync(bookPath, manifest!.CookbookSha256, ct).ConfigureAwait(false);
        return manifest.CookbookSha256;
    }

    internal static async Task RequireOrdinaryBookAsync(string path, string? expected, CancellationToken ct)
    {
        try
        {
            var budget = new ArchiveInputBudget(path);
            using var source = await budget.OpenBookSource(true, ct).ConfigureAwait(false);
            await RequireOrdinaryBookAsync(source, expected, ct, budget).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException or UnsupportedSchemaVersionException)
        { throw new CommunityException(NotASet); }
    }

    internal static async Task RequireOrdinaryBookAsync(Stream held, string? expected, CancellationToken ct, ArchiveInputBudget? scope = null)
    {
        scope ??= new ArchiveInputBudget("attached CookBook");
        using (var zip = scope.Open(held, ct, leaveOpen: true))
            await ArchivePeek.RequireTreeAsync<CookBookManifest>(zip, scope, ct).ConfigureAwait(false);
        string actual = await ArchiveIo.HashSnapshotAsync(held, ct).ConfigureAwait(false);
        if (!string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase))
            throw new CommunityException(ForeignBook);
    }

    private static string N(long n) => n.ToString("N0", CultureInfo.InvariantCulture);

    // Megabytes to one decimal, ROUNDED UP (so 209,715,201 B never reads as the 200 MB limit it is over), and a whole
    // number prints whole ("214 MB", not "214.0 MB"). Integer arithmetic: no floating point can tip a boundary.
    private static string Size(long bytes)
    {
        if (bytes < 1024L * 1024) return SizeText.Of(bytes);
        long tenths = (bytes * 10 + 1024L * 1024 - 1) / (1024L * 1024);
        long whole = tenths / 10, frac = tenths % 10;
        return frac == 0
            ? string.Create(CultureInfo.InvariantCulture, $"{whole} MB")
            : string.Create(CultureInfo.InvariantCulture, $"{whole}.{frac} MB");
    }

    /// <summary>The canvas is past the limit.</summary>
    /// <param name="width">The canvas width in pixels.</param>
    /// <param name="height">The canvas height in pixels.</param>
    /// <returns>The sentence shown to the person, naming both canvas sizes and the limit.</returns>
    public static string CanvasTooLarge(int width, int height) =>
        $"The canvas is {N(width)} x {N(height)}; the gallery takes up to {MaxCanvas} x {MaxCanvas}.";

    /// <summary>The Set has too many assets.</summary>
    /// <param name="count">The number of assets in the Set.</param>
    /// <returns>The sentence shown to the person, naming the count and the limit.</returns>
    public static string TooManyAssets(int count) =>
        $"This Set has {N(count)} assets; the gallery takes up to {N(MaxAssets)}.";

    /// <summary>The packed Set is too big; names the 3D models' share when leaving them out would help.</summary>
    /// <param name="bytes">The packed Set size in bytes.</param>
    /// <param name="modelsBytes">The part of it that is 3D models, in bytes; 0 when there are none.</param>
    /// <returns>The sentence shown to the person, naming the size and, when it applies, the models share.</returns>
    public static string SetTooLarge(long bytes, long modelsBytes)
    {
        var head = $"{Size(bytes)} — the gallery takes up to {Size(MaxSetBytes)}.";
        return modelsBytes > 0
            ? $"{head} Leave out 3D models (−{Size(modelsBytes)}) or share fewer assets."
            : $"{head} Share fewer assets.";
    }

    /// <summary>A sealed Set.</summary>
    public static string Sealed => "Sealed Sets can't be shared or come from the gallery.";

    /// <summary>The file is not a Set.</summary>
    public static string NotASet => "This file isn't a Set nfty can open.";

    /// <summary>The archive is unsafe to open.</summary>
    /// <param name="reason">What makes the archive unsafe, as a phrase.</param>
    /// <returns>The sentence shown to the person, naming the reason.</returns>
    public static string UnsafeArchive(string reason) => $"This Set's archive is unsafe to open: {reason}.";

    /// <summary>Reason: too many entries.</summary>
    public const string ReasonTooManyFiles = "too many files";
    /// <summary>Reason: expands past the limits.</summary>
    public const string ReasonExpandsTooFar = "it expands too far";
    /// <summary>Reason: an entry name escapes the archive.</summary>
    public const string ReasonNameLeaves = "a file name leaves the archive";
    /// <summary>Reason: two entries share one name.</summary>
    public const string ReasonDuplicateName = "a file name appears twice";
    /// <summary>Reason: a link entry.</summary>
    public const string ReasonHoldsLink = "it holds a link";

    /// <summary>The file was modified while it was being checked.</summary>
    public static string FileChanged => "The file changed while it was being checked.";

    /// <summary>An entry no Set holds.</summary>
    /// <param name="path">The path of the entry no Set holds.</param>
    /// <returns>The sentence shown to the person, naming that path.</returns>
    public static string UnexpectedFile(string path) => $"'{path}' isn't part of a Set.";

    /// <summary>The CookBook inside is not the one that made the Set.</summary>
    public static string ForeignBook => "The CookBook inside isn't the one that made this Set.";

    /// <summary>A marketplace export with renamed files.</summary>
    public static string RenamedExport => "This is a marketplace export with renamed files, not a Set.";

    /// <summary>An asset picture can't be read.</summary>
    /// <param name="file">The picture file name.</param>
    /// <returns>The sentence shown to the person, naming the picture.</returns>
    public static string ImageUnreadable(string file) => $"The picture '{file}' is missing or can't be read.";

    /// <summary>An asset picture is not the size its recipe was cooked at (<c>set.json</c>'s <c>canvases</c>, else the first picture's).</summary>
    /// <param name="file">The picture file name.</param>
    /// <returns>The sentence shown to the person, naming the picture.</returns>
    public static string ImageWrongSize(string file) => $"The picture '{file}' isn't the size of its recipe's canvas.";

    /// <summary>A Set's canvas sizes in a few words: <c>32 x 32</c>, or <c>3 sizes (16 x 16 to 64 x 64)</c> when its recipes differ.</summary>
    /// <param name="canvases">The sizes, distinct and sorted (<see cref="CommunityCanvas.ListOf"/>); at least one.</param>
    /// <returns>The words, invariant; the range runs from the first size to the last.</returns>
    public static string CanvasWords(IReadOnlyList<CommunityCanvas> canvases)
    {
        ArgumentNullException.ThrowIfNull(canvases);
        if (canvases.Count == 0) return "";
        var first = canvases[0];
        if (canvases.Count == 1) return string.Create(CultureInfo.InvariantCulture, $"{first.Width} x {first.Height}");
        var last = canvases[^1];
        return string.Create(CultureInfo.InvariantCulture,
            $"{canvases.Count} sizes ({first.Width} x {first.Height} to {last.Width} x {last.Height})");
    }

    /// <summary>The README and pull-request line: <c>600 assets, 32 x 32</c> or <c>600 assets, 3 sizes (16 x 16 to 64 x 64)</c>.</summary>
    /// <param name="assets">How many assets.</param>
    /// <param name="canvases">The sizes, distinct and sorted.</param>
    /// <returns>The line, invariant.</returns>
    public static string AssetsAndCanvases(int assets, IReadOnlyList<CommunityCanvas> canvases) =>
        string.Create(CultureInfo.InvariantCulture, $"{assets} assets, {CanvasWords(canvases)}");

    /// <summary>The Set's asset count disagrees with its files.</summary>
    public static string CountMismatch => "The number of assets doesn't match the pictures and metadata in this Set.";

    /// <summary>The canvas disagrees with the pictures.</summary>
    public static string CanvasMismatch => "The canvas size doesn't match the size of the pictures in this Set.";

    /// <summary>The name is empty or too long.</summary>
    public static string NameLength => $"A name takes 1 to {MaxNameLength} characters.";

    /// <summary>The description is too long.</summary>
    public static string DescriptionLength => $"A description takes up to {MaxDescriptionLength} characters.";

    /// <summary>A link in a name or description.</summary>
    public static string NoLinks => "Names and descriptions can't contain links.";

    /// <summary>The sentence refusing a share that carries more tags than the limit.</summary>
    public static string TooManyTags => $"A share takes up to {MaxTags} tags.";

    /// <summary>A tag outside the list.</summary>
    /// <param name="tag">The tag that is not on the list.</param>
    /// <returns>The sentence shown to the person, naming that tag.</returns>
    public static string UnknownTag(string tag) => $"'{tag}' isn't one of the gallery's tags.";

    /// <summary>The preview picture is unusable.</summary>
    public static string PreviewBad => "The preview picture is missing, too big or unreadable.";

    /// <summary>A download that doesn't match its listed hash.</summary>
    public static string HashMismatch => "The download doesn't match what the gallery lists, so it was not opened.";

    /// <summary>Someone already shares this Set.</summary>
    /// <param name="login">The GitHub login of the account that already shares the Set.</param>
    /// <returns>The sentence shown to the person, naming that account.</returns>
    public static string AlreadyListed(string login) => $"This Set is already in the gallery, shared by @{login}.";

    /// <summary>The user already shares this Set.</summary>
    /// <param name="name">The name the person already shares the Set under.</param>
    /// <returns>The sentence shown to the person, naming that name.</returns>
    public static string AlreadySharedAs(string name) => $"You already share this Set as \"{name}\".";

    /// <summary>The card's note that the account already shares the collection being looked at.</summary>
    public static string AlreadySharedThis => "You already share this collection.";

    /// <summary>The card's note at the share limit: a swap is the way in, and nothing happens until Share.</summary>
    public static string ReplaceOneToShare => "Replace one to share this. Nothing is removed until you press Share.";

    /// <summary>Unsharing is not wired on this page (no sharing service).</summary>
    public static string UnshareUnavailable => "Unsharing isn't available here.";

    /// <summary>The share would change nothing.</summary>
    /// <param name="name">The name the Set is shared as.</param>
    /// <param name="date">When it was last shared.</param>
    /// <returns>The sentence shown to the person, naming the share and the date.</returns>
    public static string NothingChanged(string name, DateTimeOffset date) =>
        $"Nothing changed since you shared \"{name}\" on {date.ToString("d MMM yyyy", CultureInfo.InvariantCulture)}.";

    /// <summary>An update needs the replace box ticked.</summary>
    public static string ReplaceNotChosen => "Tick Replace the shared version to update it.";

    /// <summary>The user is at the share limit.</summary>
    public static string AtShareLimit => "You share 3 collections, the most the gallery takes. Pick one to replace.";

    /// <summary>The slug is taken by a different collection of the user's.</summary>
    /// <param name="name">The name of the different collection already using the slug.</param>
    /// <returns>The sentence shown to the person, naming that name.</returns>
    public static string SlugTaken(string name) =>
        $"You already share a different collection as \"{name}\". Rename this one to share it too.";

    /// <summary>A repository named nfty-public that nfty did not make.</summary>
    public static string RepoNotOurs =>
        "You already have a repository called nfty-public that nfty didn't make. Rename or remove it on GitHub, then share again.";

    /// <summary>The nfty-public repository is private.</summary>
    public static string RepoPrivate => "Your nfty-public repository is private; the gallery reads only public ones.";

    /// <summary>The repository holds things the gallery doesn't allow.</summary>
    public static string RepoExtras => "Your nfty-public holds things the gallery doesn't allow. Remove them to share.";

    /// <summary>A submodule sits in nfty-public; nfty can't delete it.</summary>
    /// <param name="path">The submodule path.</param>
    /// <returns>The sentence shown to the person, naming that path.</returns>
    public static string RepoSubmodule(string path) => $"'{path}' is a submodule; remove it on GitHub, then share again.";

    /// <summary>Two releases carry one tag the repository lists.</summary>
    /// <param name="tag">The tag two releases carry.</param>
    /// <returns>The sentence shown to the person, naming that tag.</returns>
    public static string RepoDuplicateRelease(string tag) =>
        $"Your nfty-public has two releases for \"{tag}\". Remove one on GitHub, then share again.";

    /// <summary>nfty-public.json lists a share whose Release tag nfty would not have written.</summary>
    public static string RepoManifestDamaged => "Your nfty-public.json lists a release nfty didn't make, so nfty can't tell which files are yours. Restore it on GitHub, then share again.";

    /// <summary>The repository changed between the scan and the removal.</summary>
    public static string RepoChanged => "Your nfty-public changed. Check it again.";

    /// <summary>nfty-public.json is nfty's own, from a schema older than the gallery reads (the
    /// gallery dropped v1 outright, no migration): the way out is a fresh repository.</summary>
    public static string RepoOlderNfty =>
        "Your nfty-public was made by an older nfty the gallery no longer reads. Delete the repository on GitHub and share again; nfty will make a fresh one.";

    /// <summary>nfty-public.json was written by a newer nfty.</summary>
    public static string RepoNewerNfty => "Your nfty-public was written by a newer nfty. Update nfty to share.";

    /// <summary>The repository history is past the limit.</summary>
    /// <param name="kb">The repository size in kilobytes.</param>
    /// <returns>The sentence shown to the person, naming the history size in megabytes.</returns>
    public static string HistoryTooLarge(long kb) =>
        $"Your nfty-public's history holds about {N((kb + 512) / 1024)} MB of deleted files. Delete the repository on GitHub and share again; nfty will make a fresh one.";

    /// <summary>Sharing needs a GitHub account and none is connected.</summary>
    public static string NotConnected => "Connect GitHub to share.";

    /// <summary>A size as a person reads it against a limit: whole megabytes print whole ("214 MB").</summary>
    /// <param name="bytes">The count.</param>
    /// <returns>The size, invariant.</returns>
    public static string SizeWords(long bytes) => Size(bytes);

    /// <summary>The GitHub token is gone or refused.</summary>
    public static string Reconnect => "Reconnect GitHub to share.";

    /// <summary>GitHub can't be reached; a cached list is shown.</summary>
    /// <param name="time">When the cached list was saved.</param>
    /// <returns>The sentence shown to the person, naming the time of the cached list.</returns>
    public static string Offline(DateTime time) =>
        $"GitHub can't be reached. Showing the list from {time.ToString("HH:mm", CultureInfo.InvariantCulture)}.";

    /// <summary>GitHub is limiting requests; says how long to wait.</summary>
    /// <param name="minutes">How long to wait, in minutes.</param>
    /// <returns>The sentence shown to the person, naming the wait in minutes.</returns>
    public static string RateLimited(int minutes) =>
        $"GitHub is limiting requests. Try again in {minutes} {(minutes == 1 ? "minute" : "minutes")}.";

    /// <summary>GitHub answered no to a request.</summary>
    public static string GitHubRefused => "GitHub refused the request.";

    /// <summary>GitHub can't be reached.</summary>
    public static string Unreachable => "GitHub can't be reached. Check your connection and try again.";

    /// <summary>A gallery entry's link is not an https address nfty will fetch.</summary>
    public static string LinkNotOpened => "This gallery entry's link isn't one nfty opens.";

    /// <summary>The download arrived but could not be written to this machine.</summary>
    public static string SaveFailed => "nfty couldn't save the download. Check free disk space and try again.";

    /// <summary>GitHub sent a bigger answer than any real one.</summary>
    public static string GitHubTooMuch => "GitHub sent more than expected.";

    /// <summary>The file being uploaded could not be read.</summary>
    public static string UploadSourceFailed => "The file couldn't be read while uploading.";

    /// <summary>GitHub did not answer in time.</summary>
    public static string TimedOut => "GitHub didn't answer in time. Try again.";

    /// <summary>GitHub's answer was not what nfty expects.</summary>
    public static string GitHubUnexpected => "GitHub's answer wasn't what nfty expected. Try again.";

    /// <summary>The user refused the GitHub sign-in.</summary>
    public static string SignInCanceled => "GitHub sign-in was canceled.";

    /// <summary>The sign-in code ran out before it was used.</summary>
    public static string SignInExpired => "The sign-in code expired. Try again.";

    /// <summary>This build has no GitHub OAuth app to sign in with.</summary>
    public static string NotSetUp => "GitHub sharing isn't set up in this build.";

    /// <summary>GitHub answered the sign-in in a way nfty doesn't expect.</summary>
    public static string SignInFailed => "GitHub sign-in failed. Try again.";

    /// <summary>The index is newer than this build understands.</summary>
    public static string IndexTooNew => "The community gallery needs a newer nfty. Update to see the latest list.";

    /// <summary>The entry's dates disagree with its history.</summary>
    public static string DatesMismatch => "The share's dates don't match its history.";

    /// <summary>A pull request touches files other than its author's own entries.</summary>
    public static string EntryFilesNotAllowed => "A share can only add, update or remove your own entries in the gallery.";

    /// <summary>An entry file the gallery's checker can't read.</summary>
    public static string EntryUnreadable => "The share's entry file isn't one the gallery can read.";

    /// <summary>An entry's slug disagrees with its file name.</summary>
    public static string EntryNameMismatch => "The share's name doesn't match its file name in the gallery.";

    /// <summary>An entry names an owner other than the account that submitted it.</summary>
    public static string EntryOwnerMismatch => "The share names a different owner than the account that submitted it.";

    /// <summary>The GitHub account is too young to share.</summary>
    public static string AccountTooYoung =>
        $"Your GitHub account is under {MinAccountAgeDays} days old; the gallery takes shares from older accounts.";

    /// <summary>The account or Set is on the gallery's block list.</summary>
    public static string Blocked => "The gallery can't list this share.";

    /// <summary>A second new share inside a day.</summary>
    public static string OneNewShareADay => "The gallery takes one new share a day. Try again tomorrow.";

    /// <summary>The entry's repository is not the author's nfty-public.</summary>
    public static string RepoNotYours => "The share's repository isn't your nfty-public.";

    /// <summary>The repository's nfty-public.json does not list the share as submitted.</summary>
    public static string ManifestMismatch => "Your nfty-public.json doesn't list this share as it was submitted.";

    /// <summary>A file the entry points at is not attached to the release.</summary>
    /// <param name="file">The file the entry points at.</param>
    /// <returns>The sentence shown to the person, naming the missing file.</returns>
    public static string ReleaseFileMissing(string file) => $"'{file}' is missing from the share's release.";

    /// <summary>The entry's facts differ from what the Set says about itself.</summary>
    public static string EntryDetailsMismatch => "The share's details don't match its Set.";

    /// <summary>The list or file the gallery fetched is not readable.</summary>
    public static string ListDamaged => "The community gallery list is damaged.";

    /// <summary>The list is older than this nfty reads.</summary>
    /// <param name="version">The schema version the list was written against.</param>
    /// <returns>The sentence shown to the person, naming the list as too old for this nfty.</returns>
    public static string ListTooOld(int version) =>
        $"The community gallery list is in an old format (version {version}) this nfty no longer reads.";
}
