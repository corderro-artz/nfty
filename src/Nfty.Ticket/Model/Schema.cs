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
    /// <remarks>Version 4 adds optional private authored item facts. Older readers cannot
    /// safely edit, cook or disclose those facts; this current-only contract has no implicit
    /// upgrader. Recipe-specific canvas behavior is unchanged.</remarks>
    public const int Current = 4;

    /// <summary>Oldest readable authoring schema. Kitchen and Menu have independent ranges.</summary>
    public const int Oldest = 4;

    /// <summary>Checks whether a version falls in the reader's inclusive supported range.</summary>
    /// <param name="version">The version a manifest declares.</param>
    /// <param name="current">The newest version the reader supports. Explicit so tests can verify
    /// a multi-version range even while <see cref="Oldest"/> equals <see cref="Current"/>.</param>
    /// <returns>True when <paramref name="version"/> is at least <see cref="Oldest"/> and no greater
    /// than <paramref name="current"/>.</returns>
    public static bool IsSupported(int version, int current) => version >= Oldest && version <= current;

    /// <summary>Validates the version stamped by an authoring writer. No implicit upgrades.</summary>
    /// <param name="declared">Version of the supplied book, recipe or ingredient.</param>
    /// <returns>The supported current version.</returns>
    public static int ForWrite(int declared) => IsSupported(declared, Current) ? Current
        : throw new ArgumentOutOfRangeException(nameof(declared), declared, "Unsupported authoring schema version.");
}
