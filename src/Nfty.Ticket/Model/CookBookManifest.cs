namespace Nfty.Core.Model;

/// <summary>The top-level container: canvas, collection identity, and the per-Recipe roll weights.</summary>
/// <param name="Id">Stable identifier, used as the archive's own name and in output metadata.</param>
/// <param name="Name">Display name.</param>
/// <param name="Canvas">The single source of truth for asset dimensions — every variant image in
/// every nested Recipe is validated against it.</param>
/// <param name="Collection">Marketplace-facing name, description and symbol.</param>
/// <param name="RecipeWeights">Roll weight per Recipe id. Zero shelves a Recipe without deleting it.</param>
/// <param name="SchemaVersion">The manifest format version; see <see cref="Schema"/>.</param>
/// <param name="TargetSupply">How many assets this collection intends to mint, or null when the
/// author has not committed to a number. A stated target is between 1 and <see cref="MaxTargetSupply"/>.
/// Purely declarative: nothing in the generation pipeline
/// reads it — <c>generate</c> takes its count from the caller — so setting it can never change what
/// a cook produces. It exists so the book can state its intent, and so a UI can hold that intent up
/// against <c>UniqueSpace</c>'s count and say whether it is actually achievable.
///
/// Added after schemaVersion 1 and therefore OPTIONAL with a null default — the pattern that let a
/// v1 archive missing the field still read as valid back when v1 was still accepted (it is now
/// refused outright; see UnsupportedSchemaVersionException.Require and Schema.Oldest). Schema.Current
/// was deliberately NOT bumped for it: the change is purely additive, System.Text.Json ignores
/// unknown properties so older builds read these archives fine, and a bump would instead make every
/// already shipped build reject them.</param>
/// <param name="Palette">The swatches this collection carries, as prefixed color specs
/// (<c>hex:d6249f</c>), or null when the book has never saved one. Book-scoped so a collection's
/// colors travel with it when it is handed to someone else — the app-wide palette in the
/// <c>.nfty</c> store sits beneath these, see <c>Palette.Combine</c>.
///
/// Specs rather than a color record because that is already how a manifest spells a color
/// (<see cref="ColorEntry.Fixed"/>), so a palette reads the same as everything around it and
/// <c>ColorSpec</c> stays the single parser. This is the ten-slot ramp's <em>saved swatches</em>
/// only: the ramp itself is computed and the painting mode is editor state, so neither belongs in a
/// file that describes a collection.
///
/// Added after schemaVersion 1, and therefore OPTIONAL with a null default, for exactly the reasons
/// spelled out for <see cref="TargetSupply"/> above — Schema.Current is deliberately NOT bumped.</param>
/// <param name="RecipeOrder">The order the Recipes are listed in, by id, or null to list them
/// ordinally by id — which is what every book written before this field did, and still does.
///
/// It is PRESENTATION AND NOTHING ELSE, and that is worth being exact about, because the layer order
/// one level down is the opposite. <see cref="Generation.WeightedRoller.Prepare"/> sorts its keys
/// with <c>StringComparer.Ordinal</c> before it builds the cumulative table, so which Recipe a given
/// random number lands on cannot depend on the order they happen to be listed in — that ordinal sort
/// is the same one that makes a seed reproducible across machine locales, and it makes this field
/// unable to change a single asset. Reordering a Recipe therefore does NOT reroll the collection, and
/// reordering a Recipe's LAYERS very much does.
///
/// Unknown ids are ignored and unlisted Recipes sort after the listed ones, ordinally — so an entry
/// left behind by a deleted Recipe is not an error and cannot hide one that is really there. This is
/// the one place the file's order is allowed to be wrong without the book being wrong.
///
/// Added after schemaVersion 1, and therefore OPTIONAL with a null default, for exactly the reasons
/// spelled out for <see cref="TargetSupply"/> above — Schema.Current is deliberately NOT bumped.</param>
/// <param name="PartialAlpha">Whether any variant under this manifest carries a partial-alpha
/// pixel — the book-level value is what the UI calls "2D only". A listing cache: writers stamp it
/// from the pixels on every write, and anything that decoded the pixels recomputes it rather than
/// reading it.</param>
public record CookBookManifest(
    string Id,
    string Name,
    Dimensions Canvas,
    Collection Collection,
    IReadOnlyDictionary<string, double> RecipeWeights,
    int SchemaVersion = Schema.Current,
    int? TargetSupply = null,
    IReadOnlyList<string>? Palette = null,
    IReadOnlyList<string>? RecipeOrder = null,
    bool PartialAlpha = false) : ISchemaVersioned
{
    /// <summary>Optional item component authoring declarations. Never part of rolling, DNA or pixels.</summary>
    public ItemMetadataBlock? ItemMetadata { get; init; }
    /// <summary>The largest intended supply: nine decimal digits.</summary>
    public const int MaxTargetSupply = 999_999_999;
}
