using Nfty.Core.Model;

namespace Nfty.Core.Formats;

/// <summary>
/// A manifest declares a schema this build cannot read. Raised instead of letting an unknown
/// format deserialize into whatever happens to fit. (Not an <see cref="InvalidDataException"/>
/// only because that type is sealed — the archive is well-formed, just too new to support.)
/// </summary>
public class UnsupportedSchemaVersionException : NotSupportedException
{
    /// <summary>The schema version the manifest declared.</summary>
    public int Found { get; }
    /// <summary>The newest version this build can read.</summary>
    public int Supported { get; }

    /// <summary>Creates the exception.</summary>
    /// <param name="found">The version the manifest declared.</param>
    /// <param name="supported">The newest version this build reads.</param>
    /// <param name="message">The message shown to the user verbatim.</param>
    public UnsupportedSchemaVersionException(int found, int supported, string message)
        : base(message)
    {
        Found = found;
        Supported = supported;
    }

    /// <summary>Accepts any schema this build understands — <see cref="Schema.Oldest"/> through
    /// <see cref="Schema.Current"/> — and rejects anything outside that range, older or newer alike.
    ///
    /// This used to demand EXACT equality with <see cref="Schema.Current"/>, which made the format
    /// unevolvable: bumping Current by one would have made every .cbk, .rcp and .igt already written
    /// unreadable, including the tests/fixtures archives that exist to catch precisely that. A
    /// version gate whose only safe value is the one it already has is not a gate.
    ///
    /// Reading an older-but-still-supported version is sound because of a contract this project
    /// keeps deliberately: **every field added after the floor schema is optional and carries a
    /// default that means "absent"**. A floor-schema archive is therefore a valid vN archive with
    /// those fields unset. A change that cannot honour that — a renamed field, a changed meaning, a
    /// new REQUIRED field — is a breaking change, and needs a real migration here rather than a bump.
    ///
    /// Newer is still refused outright: a future field this build does not know about could change
    /// what the archive means, and silently ignoring it would produce confidently wrong output.
    ///
    /// Rise, 2026-09-25: <see cref="Schema.Oldest"/> moved from 1 to 2 — v1 is dropped by the
    /// author's decision, no archives kept (see CLAUDE.md) — so a schemaVersion below the floor is
    /// now refused too, by the same exception type and the same "name it, don't misparse it" reason
    /// as a too-new one, distinguished from a version below 1 (which was never a schema at all).</summary>
    /// <typeparam name="T">The manifest type; its name (minus "Manifest") appears in the message.</typeparam>
    /// <param name="manifest">The manifest whose <see cref="ISchemaVersioned.SchemaVersion"/> to check.</param>
    /// <exception cref="UnsupportedSchemaVersionException">The version is newer than <see cref="Schema.Current"/>, older than <see cref="Schema.Oldest"/>, or not a schema at all.</exception>
    public static void Require<T>(T manifest) where T : ISchemaVersioned
    {
        var (oldest, current) = manifest switch
        {
            KitchenManifest => (KitchenManifest.OldestVersion, KitchenManifest.CurrentVersion),
            Publish.SealManifest => (Publish.SealManifest.OldestVersion, Publish.SealManifest.CurrentVersion),
            _ => (Schema.Oldest, Schema.Current)
        };
        if (manifest.SchemaVersion >= oldest && manifest.SchemaVersion <= current) return;

        string kind = typeof(T).Name.Replace("Manifest", string.Empty);
        string why = manifest.SchemaVersion > current
            ? $"this build of nfty supports up to schemaVersion {current}."
            : manifest.SchemaVersion < 1
                ? $"schemaVersion must be at least 1; {manifest.SchemaVersion} is not a valid schema."
                : $"this build of nfty no longer reads schemaVersion {manifest.SchemaVersion}; "
                  + $"the oldest supported is {oldest}.";
        throw new UnsupportedSchemaVersionException(manifest.SchemaVersion, current,
            $"{kind} manifest declares schemaVersion {manifest.SchemaVersion}; {why}");
    }
}
