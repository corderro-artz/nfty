namespace Nfty.App.Viewer;

/// <summary>
/// Which tab of the info rail a fact sits under. The rail shows one group at a time, so a long
/// subject (a bundle item with a dozen traits and three links) reads as a few short lists rather than
/// one tall one that scrolls; the extended panel shows every group at once.
/// </summary>
public enum ViewerFactGroup
{
    /// <summary>What the subject IS: its number, name, recipe, size, DNA, description.</summary>
    Item,
    /// <summary>Visual/public traits and recorded rarity, when available.</summary>
    Traits,
    /// <summary>Verified private native typed component attributes.</summary>
    Attributes,
    /// <summary>Private generation, source Set observation and scoped game rate snapshots.</summary>
    Rates,
    /// <summary>Where it points: image fields, links, cover, payee and royalty.</summary>
    Links,
    /// <summary>Where it came from: the file, the archive, how its model was found.</summary>
    File,
}

/// <summary>One label/value line in the viewer's facts panel.</summary>
/// <param name="Label">What the fact is.</param>
/// <param name="Value">Its value, already worded for display.</param>
/// <param name="Banner">A statement about the whole subject ("upload bundle - read only") rather than
/// a label/value pair: drawn as a tinted strip across the card, never squeezed into a value column.
/// A banner belongs to no tab: it stands above them.</param>
/// <param name="Group">The tab the fact is listed under.</param>
public sealed record ViewerFact(string Label, string Value, bool Banner = false,
    ViewerFactGroup Group = ViewerFactGroup.Item)
{
    /// <summary>The tab's name as the rail prints it.</summary>
    /// <param name="group">The group.</param>
    /// <returns>Its caps label.</returns>
    public static string GroupTitle(ViewerFactGroup group) => group switch
    {
        ViewerFactGroup.Traits => "TRAITS",
        ViewerFactGroup.Attributes => "ATTRS",
        ViewerFactGroup.Rates => "RATES",
        ViewerFactGroup.Links => "LINKS",
        ViewerFactGroup.File => "FILE",
        _ => "ITEM",
    };

    /// <summary>Keep case-sensitive native field paths exactly as recorded in Copy info.</summary>
    public bool PreserveLabelCase { get; init; }

    /// <summary>Path under the component heading, including any intermediate object names.</summary>
    public string? FieldPath { get; init; }

    /// <summary>Component headings pair the schema ID with its version.</summary>
    public bool IsComponent => Group == ViewerFactGroup.Attributes && PreserveLabelCase && FieldPath is null;

    /// <summary>The privacy note reads as a sentence above the component headings.</summary>
    public bool ShowLabel => Group != ViewerFactGroup.Attributes || Label != "SCOPE";

    /// <summary>Use the existing subject glyphs without repeating a diamond on every field.</summary>
    public bool ShowIcon => Group is ViewerFactGroup.Item or ViewerFactGroup.File or ViewerFactGroup.Links;

    /// <summary>The short label on screen. The tooltip retains the complete path.</summary>
    public string LabelText => FieldPath ?? (PreserveLabelCase ? Label : Label.ToUpperInvariant());

    /// <summary>Reserve the full row for either half of a long pair.</summary>
    public bool IsInline => !Banner && Value.Length <= 15 && LabelText.Length <= (ShowIcon ? 10 : 13);

    /// <summary>Use the reading face for sentences and descriptions.</summary>
    public bool IsProse => !IsInline && Value.Contains(' ', StringComparison.Ordinal);

    /// <summary>
    /// Turns a one-line fact written for a page ("seed viewer", "canvas 64 × 64", "picture · 32 × 32")
    /// into a label and a value: the first word names it, the rest is the value. A line that does not
    /// open with a word ("1 → paints first, furthest back") becomes a NOTE, so no line is dropped and
    /// none is shown with an empty half.
    /// </summary>
    /// <param name="line">The page's own wording.</param>
    /// <returns>The fact.</returns>
    public static ViewerFact FromLine(string line)
    {
        ArgumentNullException.ThrowIfNull(line);
        var text = line.Trim();
        int space = text.IndexOf(' ');
        if (space > 0 && char.IsLetter(text[0]))
        {
            var rest = text[(space + 1)..].TrimStart('·', ' ');
            if (rest.Length > 0) return new ViewerFact(text[..space].ToUpperInvariant(), rest);
        }
        return new ViewerFact("NOTE", text);
    }

    /// <summary>
    /// The facts as text ready to paste: the subject's name, a rule under it, then one
    /// <c>Label:  value</c> line per fact with the values aligned in one column, so it reads the
    /// same in a chat, an issue or a plain-text file. Hashes stay whole on one line.
    /// </summary>
    /// <param name="title">The subject's name, the heading.</param>
    /// <param name="facts">The facts.</param>
    /// <returns>The text.</returns>
    public static string AsText(string title, IEnumerable<ViewerFact> facts)
    {
        ArgumentNullException.ThrowIfNull(facts);
        var all = facts.ToList();
        var rows = all.Where(f => !f.Banner).Select(f => (Label: (f.PreserveLabelCase ? f.Label : Word(f.Label)) + ":", f.Value)).ToList();
        int width = rows.Count == 0 ? 0 : rows.Max(r => r.Label.Length);
        var lines = new List<string>();
        if (!string.IsNullOrWhiteSpace(title))
        {
            lines.Add(title.Trim());
            lines.Add(new string('-', title.Trim().Length));
        }
        lines.AddRange(all.Where(f => f.Banner).Select(f => f.Value));   // a banner is a line of its own
        lines.AddRange(rows.Select(r => r.Label.PadRight(width + 2) + r.Value));
        return string.Join(Environment.NewLine, lines);
    }

    // RECIPE -> Recipe, DNA stays DNA: an initialism reads as itself.
    private static string Word(string label) =>
        label.Length <= 3 ? label : char.ToUpperInvariant(label[0]) + label[1..].ToLowerInvariant();
}
