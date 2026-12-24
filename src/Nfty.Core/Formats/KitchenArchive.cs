using System.IO.Compression;
using Nfty.Core.Model;

namespace Nfty.Core.Formats;

/// <summary>
/// Reads and writes the <c>.ktn</c> workspace file. Same shape as the other three archives — a ZIP
/// with a <c>manifest.json</c> — even though a Kitchen holds no images. Consistency buys the shared
/// <see cref="ArchiveIo"/> path, the schema gate, and one more case in <see cref="Archives.KindOf"/>
/// rather than one more concept; and a future Kitchen-level asset has somewhere to go.
/// </summary>
public static class KitchenArchive
{
    private static int ForWrite(int version) =>
        version is >= KitchenManifest.OldestVersion and <= KitchenManifest.CurrentVersion
            ? KitchenManifest.CurrentVersion : version;

    /// <summary>Writes the manifest into an already-open archive.</summary>
    /// <param name="zip">The open archive.</param>
    /// <param name="manifest">The workspace's identity.</param>
    public static void Write(ZipArchive zip, KitchenManifest manifest) =>
        ArchiveIo.WriteManifest(zip, manifest with { SchemaVersion = ForWrite(manifest.SchemaVersion) });

    /// <summary>Reads the manifest from an already-open archive.</summary>
    /// <exception cref="InvalidDataException">The archive, or a manifest or image inside it, is missing or unreadable.</exception>
    /// <exception cref="UnsupportedSchemaVersionException">A manifest declares a schema this build does not read: newer than <see cref="Schema.Current"/>, or older than <see cref="Schema.Oldest"/>.</exception>
    /// <param name="zip">The open archive.</param>
    /// <returns>The manifest.</returns>
    public static KitchenManifest Read(ZipArchive zip) =>
        ArchiveIo.ReadManifest<KitchenManifest>(zip);

    /// <summary>Creates a <c>.ktn</c>; never overwrites an existing file.</summary>
    /// <param name="path">Destination path.</param>
    /// <param name="manifest">The workspace's identity.</param>
    /// <exception cref="IOException">The destination already exists, or cannot be created.</exception>
    public static void Write(string path, KitchenManifest manifest)
    {
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        Write(zip, manifest);
    }

    /// <summary>Reads a <c>.ktn</c>.</summary>
    /// <exception cref="InvalidDataException">The archive, or a manifest or image inside it, is missing or unreadable.</exception>
    /// <exception cref="UnsupportedSchemaVersionException">A manifest declares a schema this build does not read: newer than <see cref="Schema.Current"/>, or older than <see cref="Schema.Oldest"/>.</exception>
    /// <param name="path">Archive path.</param>
    /// <returns>The manifest.</returns>
    public static KitchenManifest Read(string path)
    {
        using var zip = ZipFile.OpenRead(path);
        return Read(zip);
    }

    /// <summary>Creates a <c>.ktn</c>; never overwrites an existing file.</summary>
    /// <param name="path">Destination path.</param>
    /// <param name="manifest">The workspace's identity.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>A task that completes when it is written.</returns>
    /// <exception cref="IOException">The destination already exists, or cannot be created.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled.
    /// Pre-cancellation leaves the destination untouched.</exception>
    public static async Task WriteAsync(string path, KitchenManifest manifest,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            bufferSize: 4096, useAsync: true);
        await using var fileScope = file.ConfigureAwait(false);
        using var zip = new ZipArchive(file, ZipArchiveMode.Create);
        await ArchiveIo.WriteManifestAsync(zip, manifest with { SchemaVersion = ForWrite(manifest.SchemaVersion) }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Reads a <c>.ktn</c>.</summary>
    /// <exception cref="InvalidDataException">The archive, or a manifest or image inside it, is missing or unreadable.</exception>
    /// <exception cref="UnsupportedSchemaVersionException">A manifest declares a schema this build does not read: newer than <see cref="Schema.Current"/>, or older than <see cref="Schema.Oldest"/>.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled.</exception>
    /// <param name="path">Archive path.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The manifest.</returns>
    public static async Task<KitchenManifest> ReadAsync(string path,
        CancellationToken cancellationToken = default)
    {
        var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 4096, useAsync: true);
        await using var fileScope = file.ConfigureAwait(false);
        using var zip = new ZipArchive(file, ZipArchiveMode.Read);
        return await ArchiveIo.ReadManifestAsync<KitchenManifest>(zip, cancellationToken).ConfigureAwait(false);
    }
}
