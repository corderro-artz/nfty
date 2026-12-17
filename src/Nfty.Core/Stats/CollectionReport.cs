using System.Globalization;
using System.Text;
using Nfty.Core.Formats;
using Nfty.Core.Generation;

namespace Nfty.Core.Stats;

/// <summary>
/// The <c>stats</c> report as data plus a plain-text rendering: the odds a CookBook's weights imply,
/// and the size of the unique-DNA space they admit.
///
/// The CLI printed this straight to the console, so the GUI could only have re-derived it. Both now
/// call this, which also means the text a user copies out of the GUI is byte-identical to what the
/// command prints — the same report, not a similar one.
/// </summary>
public static class CollectionReport
{
    /// <summary>Renders the report. Every number is formatted with
    /// <see cref="CultureInfo.InvariantCulture"/>: this is a report a user copies, pastes into an
    /// issue and compares against someone else's, so a decimal comma on one machine and a point on
    /// another would make two identical collections look different.</summary>
    /// <param name="book">The cookbook to describe.</param>
    /// <returns>The report text, invariant-culture formatted.</returns>
    public static string Render(LoadedCookBook book)
    {
        var report = RarityCalculator.Compute(book);
        var sb = new StringBuilder();

        sb.AppendLine("Recipes:");
        foreach (var r in report.Recipes)
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"  {r.RecipeName,-16} {Pct(r.Percent)}"));

        // Printed only for a mixed book, so a uniform one renders byte-identically to before
        // recipes could state a canvas (these reports are diffed between machines).
        if (CookBookCanvas.IsMixed(book))
        {
            sb.AppendLine("Canvas sizes:");
            foreach (var r in report.Recipes)
            {
                var size = CookBookCanvas.Of(book, r.RecipeId);
                sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                    $"  {r.RecipeName,-16} {size.Width}x{size.Height}"));
            }
        }

        sb.AppendLine("Traits (overall):");
        foreach (var t in report.Traits)
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"  {t.RecipeName,-12} {t.IngredientName,-14} {t.VariantName,-14} {Pct(t.OverallPercent)}"));

        AppendOptionalLayers(sb, book);
        sb.AppendLine(UniqueDnaLine(book));
        return sb.ToString();
    }

    /// <summary>
    /// One share, in the fixed six-wide column this report has always used.
    /// </summary>
    /// <param name="percent">The share, out of 100.</param>
    /// <returns>e.g. <c>"  4.17%"</c>, or <c>" &lt;0.01%"</c> for a share too small to print.</returns>
    /// <remarks>
    /// <b>Every line this has ever printed is byte-identical</b>: <c>"4.17".PadLeft(6)</c> is what
    /// <c>{x,6:0.00}</c> produced, and the only input whose rendering changes is one that used to
    /// come out as <c>"  0.00%"</c> — indistinguishable from a trait no asset carries. These reports
    /// are diffed between machines, so the floor had to be added without moving the column.
    /// </remarks>
    private static string Pct(double percent)
    {
        string figure = percent > 0 && percent < RarityText.Smallest
            ? string.Create(CultureInfo.InvariantCulture, $"<{RarityText.Smallest:0.##}")
            : percent.ToString("0.00", CultureInfo.InvariantCulture);
        return figure.PadLeft(6) + "%";
    }

    /// <summary>
    /// The layers that may be left out, and how often. Printed only when a book uses them, so a
    /// book that does not renders byte-identically to before the feature existed — these reports
    /// get copied between machines and compared, and a new empty heading would make two identical
    /// collections look different.
    /// </summary>
    /// <remarks>
    /// It earns its place beside the trait table rather than duplicating it. The trait percentages
    /// above already fold absence in, so a chase item reads correctly there — but they cannot say
    /// WHY it is rare, and "this variant is one of two on a layer that shows up 10% of the time" is
    /// a different fact from "this variant has a low weight". This section is the second one.
    /// </remarks>
    private static void AppendOptionalLayers(StringBuilder sb, LoadedCookBook book)
    {
        var rows = new List<(string Recipe, string Layer, double Percent)>();
        foreach (var r in book.Recipes)
        {
            var ingById = RecipeLayers.ById(r);

            // In layerOrder, like every other per-layer listing in this product, so the same layers
            // are not shuffled between two reports one command apart.
            foreach (var id in r.Manifest.LayerOrder)
            {
                double pct = r.Manifest.AbsentPercentOf(id);
                if (pct <= 0) continue;
                string name = ingById.TryGetValue(id, out var ing) ? ing.Manifest.Name : id;
                rows.Add((r.Manifest.Name, name, pct));
            }
        }

        if (rows.Count == 0) return;

        sb.AppendLine("Optional layers:");
        foreach (var (recipe, layer, pct) in rows)
            sb.AppendLine(pct >= 100
                ? string.Create(CultureInfo.InvariantCulture,
                    $"  {recipe,-12} {layer,-14} never appears")
                : string.Create(CultureInfo.InvariantCulture,
                    $"  {recipe,-12} {layer,-14} absent {pct,6:0.00}%  present {100 - pct,6:0.00}%"));
    }

    /// <summary>The largest number of unique-DNA assets this CookBook can produce — the figure
    /// generate reports only on failure, surfaced so a run can be sized before it starts.
    ///
    /// <para>Four outcomes, not two, and <see cref="SpaceText"/> is where they are worded — the
    /// same formatter the GUI's card uses, so the two surfaces cannot drift. This file used to carry
    /// its own copy of the decision and the CookBook card carried another, worded differently.</para>
    ///
    /// <para>The uncountable case adds a hint the card has no room for, and keeps
    /// <see cref="SpaceText.Unknown"/> as its opening words rather than restating them.
    /// <see cref="UniqueSpace.Count"/> is documented never to throw; the catch below is
    /// belt-and-braces, not the mechanism. It used to be the mechanism, which meant the no-throw
    /// contract was asserted in one file and quietly worked around in this one.</para></summary>
    /// <param name="book">The CookBook to size.</param>
    /// <returns>A single line, always — this never throws and never omits the line.</returns>
    public static string UniqueDnaLine(LoadedCookBook book)
    {
        try
        {
            var space = UniqueSpace.Count(book);
            if (!space.IsCountable)
                return $"Unique DNA space: {SpaceText.Unknown} (the CookBook has problems; run validate)";
            return $"Unique DNA space: {SpaceText.Describe(space)}";
        }
        catch (Exception ex)
        {
            return $"Unique DNA space: cannot be counted ({ex.Message})";
        }
    }
}
