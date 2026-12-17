namespace Nfty.Core.Model;

/// <summary>
/// A manifest that declares the schema it was written against. Every archive manifest carries
/// one so a future format can be rejected explicitly instead of silently misparsing.
/// </summary>
public interface ISchemaVersioned
{
    /// <summary>The schema version this manifest was written against.</summary>
    int SchemaVersion { get; }
}

/// <summary>The manifest schema range this build can read and write.</summary>
public static class Schema
{
    /// <summary>The schema version this build writes. It reads the inclusive range
    /// <see cref="Oldest"/> through this version.</summary>
    /// <remarks>Schema 3 adds a recipe's optional <c>canvas</c>. By the additive-field rule an
    /// optional field needs no bump, but this one changes what the book canvas MEANS: it stops being
    /// every asset's size and becomes the default for recipes that state none. An older build
    /// reading a schema-3 book would ignore the field and validate (or cook) every recipe at the
    /// book's size, refusing valid art with a nonsensical message or rendering a loose recipe at
    /// the wrong size. Bumping makes that build refuse the archive by name instead. Schema 2 still
    /// reads: an absent <c>canvas</c> means the book's.</remarks>
    public const int Current = 3;

    /// <summary>The oldest schema this build reads. Schema 1 support was deliberately dropped
    /// when schema 2 introduced depth maps and the <c>partialAlpha</c> listing cache; older and
    /// newer versions are both refused rather than silently misparsed.</summary>
    public const int Oldest = 2;

    /// <summary>Checks whether a version falls in the reader's inclusive supported range.</summary>
    /// <param name="version">The version a manifest declares.</param>
    /// <param name="current">The newest version the reader supports. Explicit so tests can verify
    /// a multi-version range even while <see cref="Oldest"/> equals <see cref="Current"/>.</param>
    /// <returns>True when <paramref name="version"/> is at least <see cref="Oldest"/> and no greater
    /// than <paramref name="current"/>.</returns>
    public static bool IsSupported(int version, int current) => version >= Oldest && version <= current;

    /// <summary>The version a writer stamps on a manifest it writes: <see cref="Current"/> for any
    /// version this build reads, so a schema-2 book opened, given a schema-3 field and saved is
    /// never written claiming schema 2 (an older build would read it and ignore the field).</summary>
    /// <param name="declared">The version the manifest record carries.</param>
    /// <returns><see cref="Current"/> when <paramref name="declared"/> is readable; otherwise
    /// <paramref name="declared"/> unchanged. A manifest read from an archive is always readable
    /// (the reader refuses the rest), so only a deliberately forged record — how the tests write
    /// an archive the reader must refuse — keeps an out-of-range version.</returns>
    public static int ForWrite(int declared) => IsSupported(declared, Current) ? Current : declared;
}
