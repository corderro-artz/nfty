using System.Text;
using System.Text.Json;
using Nfty.Core.Formats;
using Nfty.Core.Generation;
using Nfty.Core.Items;
using Nfty.Core.Model;
using Nfty.Core.Stats;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace Nfty.Core.Tests;

public class NativeDropRateTests
{
    private static readonly ExactLayerSelection[] LongBare = [new("cooler", "long"), new("badge", null)];
    private static readonly ExactLayerSelection[] ShortBadge = [new("cooler", "short"), new("badge", "on")];
    private static readonly DefinitionKey Gpu = new("clockout:gpu", 1, Fixture("canonical.vectors.json")
        .EnumerateArray().Single(x => x.GetProperty("id").GetString() == "gpu").GetProperty("sha256").GetString()!);

    private static JsonElement Fixture(string name)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "tests", "contracts", "rich-items-v1", name);
            if (!File.Exists(path)) continue;
            using var doc = JsonDocument.Parse(File.ReadAllBytes(path));
            return doc.RootElement.Clone();
        }
        throw new FileNotFoundException("Missing frozen contract fixture.", name);
    }

    private static IngredientManifest Ingredient(string id, params (string, double)[] variants) =>
        new(id, id, LayerKind.Custom, null, variants.Select(v => new Variant(v.Item1, v.Item1, v.Item2)).ToArray());

    private static PeekedCookBook Book(double gpuWeight = 1, bool excludeLongBare = false)
    {
        var cooler = Ingredient("cooler", ("long", 1), ("short", 1));
        var badge = Ingredient("badge", ("on", 1));
        var plate = Ingredient("plate", ("black", 1));
        var rules = excludeLongBare
            ? new[] { new IncompatibilityRule(RuleType.Require, new("cooler", "long"), [new("badge", "on")]) }
            : [];
        return new(new("book", "Bench", new(2, 2), new("Bench", "Fixture", "BEN"),
            new Dictionary<string, double> { ["gpu"] = gpuWeight, ["case"] = 3 }),
            [new(new("gpu", "GPU", ["cooler", "badge"], rules, AbsentPercent:
                new Dictionary<string, double> { ["badge"] = 50 }), [cooler, badge]),
             new(new("case", "Case", ["plate"], []), [plate])]);
    }

    private static GameDropRate Rate(decimal value = 0.05m) =>
        new("fixture:parts", 1, "standard", 1, true, "none", "pinnedDefinition", "exact", value);
    private static GameRateManifest Manifest(params GameRateRow[] rows) =>
        new(1, "fraction", [Gpu], rows, []);

    [Fact]
    public void Frozen_hardware_fixture_keeps_three_distinct_events_and_no_fabricated_pool()
    {
        var frozen = Fixture("observed.expected.json");
        var rows = frozen.GetProperty("rows").EnumerateArray().SelectMany(row =>
        {
            var layers = new List<ExactLayerSelection>();
            if (row.TryGetProperty("selected", out var selected))
                layers.AddRange(selected.EnumerateObject().Select(v => new ExactLayerSelection(v.Name, v.Value.GetString())));
            if (row.TryGetProperty("omitted", out var omitted))
                layers.AddRange(omitted.EnumerateArray().Select(v => new ExactLayerSelection(v.GetString()!, null)));
            if (row.GetProperty("recipe").GetString() == "case") layers.Add(new("plate", "black"));
            return Enumerable.Repeat(new SelectionObservation(row.GetProperty("recipe").GetString()!, layers),
                row.GetProperty("count").GetInt32());
        });
        var observed = ObservedSelections.Count("constructed-20", rows);
        var calc = new NativeRateCalculator(Book(), uniqueDna: false);
        var target = frozen.GetProperty("target");
        var game = target.GetProperty("game");
        var odds = game.GetProperty("numerator").GetDecimal() / game.GetProperty("denominator").GetDecimal();
        var manifest = Manifest(new GameRateRow(Gpu, Rate(odds)));
        var table = GameRateManifest.Read(JsonSerializer.SerializeToUtf8Bytes(manifest, Json.Options), [Gpu]);
        var rates = calc.Snapshot("gpu", LongBare, observed, Gpu, table);
        Assert.Equal(target.GetProperty("generation").GetProperty("numerator").GetDouble() /
            target.GetProperty("generation").GetProperty("denominator").GetDouble(), rates.Generation.Probability);
        Assert.Equal(0.0625, rates.Generation.Probability);
        Assert.Equal("exact", rates.Generation.Certainty);
        Assert.Equal(2, rates.Observed.Count);
        Assert.Equal(20, rates.Observed.SetSize);
        Assert.Equal(0.1, rates.Observed.Frequency);
        Assert.Equal(0.05m, Assert.Single(rates.Game).Probability);
        Assert.Null(rates.GameUnavailableReason);
        var json = JsonSerializer.SerializeToElement(rates, Json.Options);
        Assert.False(json.GetProperty("generation").TryGetProperty("lowerBound", out _));
        Assert.False(json.TryGetProperty("gameUnavailableReason", out _));
        Assert.Equal("recipeVariantsAndOmissions", rates.Observed.Event);
        Assert.Equal("noGameRateManifest", calc.Snapshot("gpu", LongBare, observed, Gpu).GameUnavailableReason);
        Assert.Equal("noMatchingGameRate", calc.Snapshot("gpu", LongBare, observed, Gpu with { Revision = 2 }, table).GameUnavailableReason);
        Assert.Equal("noDefinitionKey", calc.Snapshot("gpu", LongBare, observed).GameUnavailableReason);
    }

    [Fact]
    public void ID_price_is_unaffected_by_duplicate_display_labels_or_color()
    {
        var book = Book();
        var recipe = book.Recipes[0];
        var ingredient = recipe.Ingredients[0];
        var twins = ingredient with { Variants = ingredient.Variants.Select(v => v with { Name = "same" }).ToArray() };
        var sameNames = book with { Recipes = [recipe with { Ingredients = [twins, recipe.Ingredients[1]] }, book.Recipes[1]] };
        var calc = new NativeRateCalculator(sameNames, true);
        var renamed = new[] { LongBare[1], LongBare[0] with { ExactH = 18, ExactS = 30 } };
        Assert.Equal(0.0625, calc.Generation("gpu", renamed).Probability);
        Assert.True(calc.Generation("gpu", renamed).UniqueDna);
        Assert.Equal("legalDrawBeforeUniqueness", calc.Generation("gpu", renamed).Scope);
        var legacy = SelectionOdds.Prepare(sameNames).Of("gpu", new Dictionary<string, string> { ["cooler"] = "same" }, ["badge"]);
        Assert.Equal(0.125, legacy.Probability);
    }

    [Fact]
    public void Forced_shelved_recipe_and_ruled_normalization_use_actual_draw_mode()
    {
        var forced = new NativeRateCalculator(Book(0), true, "gpu");
        Assert.Equal(0.25, forced.Generation("gpu", LongBare).Probability);
        Assert.Equal("forcedRecipe", forced.Policy.RecipeMode);
        Assert.Equal("gpu", forced.Policy.ForcedRecipeId);
        Assert.Equal("unknown", forced.Generation("case", [new("plate", "black")]).Certainty);
        Assert.Equal("unknown", new NativeRateCalculator(Book(0), false).Generation("gpu", LongBare).Certainty);
        Assert.Throws<ArgumentException>(() => new NativeRateCalculator(Book(), false, "missing"));
        var book = Book(excludeLongBare: true);
        var calc = new NativeRateCalculator(book, false);
        Assert.Equal(1.0 / 15.0, calc.Generation("gpu", ShortBadge).Probability!.Value, 12);
        var limited = new NativeRateCalculator(book, false, enumerationBudget: 1);
        var floor = limited.Generation("gpu", ShortBadge);
        Assert.Equal("atLeast", floor.Certainty);
        Assert.Equal(1.0 / 16.0, floor.LowerBound);
        Assert.False(JsonSerializer.SerializeToElement(floor, Json.Options).TryGetProperty("probability", out _));
        Assert.Throws<OperationCanceledException>(() => new NativeRateCalculator(book, false,
            cancellationToken: new CancellationToken(true)));
    }

    [Fact]
    public void Native_combination_budget_is_shared_across_all_eligible_rolled_recipes()
    {
        var book = Book(excludeLongBare: true);
        var first = book.Recipes[0];
        var second = first with { Manifest = first.Manifest with { Id = "second" } };
        book = book with { Manifest = book.Manifest with { RecipeWeights = new Dictionary<string, double>
            { ["gpu"] = 1, ["second"] = 1 } }, Recipes = [first, second] };
        // Each ruled recipe alone fits exactly four combinations, both together need eight.
        Assert.Equal("atLeast", new NativeRateCalculator(book, false, enumerationBudget: 4)
            .Generation("gpu", ShortBadge).Certainty);
        Assert.Equal("exact", new NativeRateCalculator(book, false, enumerationBudget: 8)
            .Generation("gpu", ShortBadge).Certainty);
    }

    [Fact]
    public void Unknown_is_not_a_numeric_zero_and_rejects_partial_duplicate_extra_or_wrong_IDs()
    {
        var calc = new NativeRateCalculator(Book(), false);
        foreach (ExactLayerSelection[] bad in new ExactLayerSelection[][]
            { [new("cooler", "long")], [new("cooler", "long"), new("cooler", null)],
              [.. LongBare, new("other", null)], [new("cooler", "nonexistent"), new("badge", null)],
              [new("cooler", null), new("badge", null)] })
        {
            var rate = calc.Generation("gpu", bad);
            Assert.Equal("unknown", rate.Certainty);
            var json = JsonSerializer.SerializeToElement(rate, Json.Options);
            Assert.True(json.TryGetProperty("reason", out _));
            Assert.False(json.TryGetProperty("probability", out _));
            Assert.False(json.TryGetProperty("lowerBound", out _));
        }
        var precision = new NativeRateCalculator(Book(double.Epsilon), false).Generation("gpu", LongBare);
        Assert.Equal("weightPrecisionUnavailable", precision.Reason);
    }

    [Fact]
    public void Extension_recounts_all_events_and_exported_snapshot_retains_prior_denominator()
    {
        var baseItem = new SelectionObservation("gpu", LongBare);
        var colored = new SelectionObservation("gpu", [LongBare[1], LongBare[0] with { ExactH = 42, ExactS = 65 }]);
        var initial = ObservedSelections.Count("Set-1", [baseItem, new("gpu", ShortBadge)]);
        var snapshot = initial.Of("gpu", LongBare);
        var extended = ObservedSelections.Count("Set-1", [baseItem, new("gpu", ShortBadge), colored]);
        Assert.Equal((1, 2), (snapshot.Count, snapshot.SetSize));
        Assert.Equal((2, 3), (extended.Of("gpu", LongBare).Count, extended.SetSize));
        Assert.Equal(0, extended.Of("gpu", [new("cooler", "long"), new("badge", "on")]).Count);
        Assert.Throws<InvalidDataException>(() => ObservedSelections.Count("Set-1", []));
        Assert.Throws<InvalidDataException>(() => extended.Of("gpu", [LongBare[0], LongBare[0]]));
    }

    [Fact]
    public void Local_template_is_deduplicated_blank_and_rejects_missing_or_conflicting_bindings()
    {
        var template = GameRateManifest.Template([Gpu, Gpu]);
        Assert.Single(template.Targets);
        Assert.Empty(template.Rows);
        Assert.Empty(template.Bind([Gpu]).For(Gpu));
        var row = new GameRateRow(Gpu, Rate());
        Assert.Throws<InvalidDataException>(() => Manifest(row).Bind([]));
        Assert.Throws<InvalidDataException>(() => Manifest(row, row).Bind([Gpu]));
        Assert.Throws<InvalidDataException>(() => (Manifest(row) with { Format = 2 }).Bind([Gpu]));
        Assert.Throws<InvalidDataException>(() => (Manifest(row) with { Units = "percent" }).Bind([Gpu]));
        Assert.Throws<InvalidDataException>(() => Manifest(row with { Target = Gpu with { Revision = 2 } }).Bind([Gpu]));
        var old = Manifest(row).Bind([Gpu]).For(Gpu);
        var newer = Manifest(row with { Rate = Rate(0.12m) with { PoolRevision = 2 } }).Bind([Gpu]).For(Gpu);
        Assert.Equal(0.05m, old.Single().Probability);
        Assert.Equal(0.12m, newer.Single().Probability);
    }

    [Fact]
    public void Only_explicit_exhaustive_exclusive_contexts_are_summed_without_normalization()
    {
        var other = Gpu with { Revision = 2 };
        var c = new GameRateContext("fixture:parts", 1, "standard", 1, true, "none");
        var rows = new GameRateRow[] { new(Gpu, Rate(.4m)), new(other, Rate(.6m)) };
        var complete = new GameRateManifest(1, "fraction", [Gpu, other], rows, [c]);
        Assert.Equal(.4m, complete.Bind([Gpu, other]).For(Gpu).Single().Probability);
        Assert.Throws<InvalidDataException>(() => new GameRateManifest(1, "fraction", [Gpu], [rows[0]], [c]).Bind([Gpu]));
        var independent = new GameRateManifest(1, "fraction", [Gpu], [new(Gpu, Rate(.8m)),
            new(Gpu, Rate(.9m) with { Eligibility = "alternate" })], []);
        var separate = independent.Bind([Gpu]).For(Gpu);
        Assert.Equal(new[] { "alternate", "standard" }, separate.Select(x => x.Eligibility));
        Assert.Equal(.9m, separate[0].Probability);
    }

    [Fact]
    public void Game_input_requires_explicit_certainty_context_valid_ranges_units_and_evidence()
    {
        var zero = Rate(0m);
        Assert.Equal(0m, Manifest(new GameRateRow(Gpu, zero)).Bind([Gpu]).For(Gpu).Single().Probability);
        foreach (var rate in new[] { zero with { Certainty = "probably" }, zero with { Certainty = "unknown" },
            zero with { Probability = 2 }, zero with { Draws = 0 }, zero with { LowerBound = .1m },
            zero with { Pity = "after3" }, zero with { Replacement = false }, zero with { Draws = 2 },
            zero with { PoolRevision = 0 }, zero with { PoolId = " " }, zero with { Event = "anyCosmetic" } })
            Assert.Throws<InvalidDataException>(() => Manifest(new GameRateRow(Gpu, rate)).Bind([Gpu]));
        foreach (var rate in new[] { zero with { Certainty = "unknown", Probability = null, Reason = "not supplied" },
            zero with { Certainty = "atLeast", Probability = null, LowerBound = .03m },
            zero with { Pity = "after3", Reason = "Server table for this state only." } })
            Assert.Single(Manifest(new GameRateRow(Gpu, rate)).Bind([Gpu]).For(Gpu));
        var input = JsonSerializer.Serialize(Manifest(new GameRateRow(Gpu, Rate())), Json.Options);
        foreach (var malformed in new[] { input.Replace("0.05", "0.0500000000000000000000000000001", StringComparison.Ordinal),
                input.Replace("\"fraction\"", "\"fraction\", \"surprise\": true", StringComparison.Ordinal),
                input.Replace("\"fraction\"", "\"fraction\", \"units\": \"fraction\"", StringComparison.Ordinal) })
            Assert.Throws<JsonException>(() => GameRateManifest.Read(Encoding.UTF8.GetBytes(malformed), [Gpu]));
    }

    [Fact]
    public void Fixed_seed_actual_cook_counts_are_separate_from_the_constructed_fixture()
    {
        var peek = Book();
        using var book = new LoadedCookBook
        {
            Manifest = peek.Manifest,
            Recipes = peek.Recipes.Select(r => new LoadedRecipe
            {
                Manifest = r.Manifest, Ingredients = r.Ingredients.Select(i => new LoadedIngredient
                {
                    Manifest = i, VariantImages = i.Variants.ToDictionary(v => v.Id,
                        _ => new Image<Rgba32>(2, 2, new Rgba32(25, 80, 30, 255))),
                }).ToArray(),
            }).ToArray(),
        };
        var options = new GenerateOptions(512, "native-event-v1", EnforceUniqueDna: false);
        using var set = Generator.Generate(book, options);
        SelectionObservation Extract(GeneratedAsset a) => new(a.RecipeId, a.Traits.Select(t =>
            new ExactLayerSelection(t.IngredientId, t.VariantId)).Concat(a.AbsentLayers.Select(t =>
                new ExactLayerSelection(t.IngredientId, null))).ToArray());
        var observed = ObservedSelections.Count(set.Seed, set.Assets.Select(Extract));
        var calc = new NativeRateCalculator(peek, false);
        var rate = calc.Snapshot("gpu", LongBare, observed);
        int direct = set.Assets.Count(a => a.RecipeId == "gpu" && a.AbsentLayers.Any(l => l.IngredientId == "badge")
            && a.Traits.Any(t => t.IngredientId == "cooler" && t.VariantId == "long"));
        Assert.Equal(31, direct); // measured by the real seeded generator; separate from the constructed 2/20.
        Assert.Equal(direct, rate.Observed.Count);
        Assert.Equal(512, rate.Observed.SetSize);
        Assert.Equal(0.0625, rate.Generation.Probability);
        using var repeat = Generator.Generate(book, options);
        Assert.Equal(set.Assets.Select(a => a.Dna), repeat.Assets.Select(a => a.Dna));
        TestContext.Current.TestOutputHelper!.WriteLine($"Seed native-event-v1: {direct}/512 exact observed, theoretical 1/16.");
    }
    private static PeekedCookBook PrecisionBook(int layers, bool ruled, double recipeWeight, int? finalExponent = null)
    {
        var book = Book(gpuWeight: recipeWeight);
        var rare = Enumerable.Range(0, layers).Select(i => Ingredient("l" + i,
            ("rare", 1), ("usual", Math.ScaleB(1d, i == layers - 1 && finalExponent is int last ? last : i == 21 ? 24 : 50) - 1))).ToArray();
        IncompatibilityRule[] rules = ruled ? [new(RuleType.Require, new("l0", "rare"), [new("l1", "rare")])] : [];
        var recipe = new PeekedRecipe(new("gpu", "GPU", rare.Select(l => l.Id).ToArray(), rules), rare);
        return book with { Recipes = [recipe, book.Recipes[1]] };
    }

    [Theory]
    [InlineData(false, 9.0)] // 3/4 of the smallest positive double rounds up.
    [InlineData(true, 3.0)]  // The lower-bound attempt rounds 1/2 of it to zero.
    public void Unrepresentable_positive_mass_is_neither_exact_nor_a_numeric_floor(bool ruled, double weight)
    {
        var book = PrecisionBook(22, ruled, weight);
        var selection = book.Recipes[0].Ingredients.Select(x => new ExactLayerSelection(x.Id, "rare")).ToArray();
        var result = new NativeRateCalculator(book, false, enumerationBudget: 1).Generation("gpu", selection);
        Assert.Equal("unknown", result.Certainty);
        Assert.Equal("probabilityPrecisionUnavailable", result.Reason);
        var json = JsonSerializer.SerializeToElement(result, Json.Options);
        Assert.False(json.TryGetProperty("probability", out _));
        Assert.False(json.TryGetProperty("lowerBound", out _));
        // A tiny but normally representable probability must still be reported.
        var smaller = PrecisionBook(20, false, weight);
        var ordinary = new NativeRateCalculator(smaller, false).Generation("gpu", selection[..20]);
        Assert.Equal("exact", ordinary.Certainty);
        Assert.Equal(Math.ScaleB(weight / (weight + 3), -1000), ordinary.Probability);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Applying_recipe_weight_to_a_normal_event_can_itself_lose_precision(bool ruled)
    {
        var book = PrecisionBook(21, ruled, 3, finalExponent: 22);
        var layers = book.Recipes[0].Ingredients.Select(x => new ExactLayerSelection(x.Id, "rare")).ToArray();
        // 2^(-20*50-22) is still the smallest normal double. Halving it through the
        // book's recipe share is where subnormal arithmetic begins, not in the layer walk.
        var forced = new NativeRateCalculator(book, false, "gpu", 1).Generation("gpu", layers);
        Assert.Equal(Math.ScaleB(1d, -1022), ruled ? forced.LowerBound : forced.Probability);
        var weighted = new NativeRateCalculator(book, false, enumerationBudget: 1).Generation("gpu", layers);
        Assert.Equal("unknown", weighted.Certainty);
        Assert.Equal("probabilityPrecisionUnavailable", weighted.Reason);
        Assert.Null(weighted.Probability);
        Assert.Null(weighted.LowerBound);
    }

    [Fact]
    public void Precision_lost_in_legal_normalizer_makes_even_an_ordinary_other_recipe_unknown()
    {
        // All-rare branch is legal and subnormal, so even a normally sized case numerator
        // cannot substantiate a normalized book price. This is not a rule-budget floor.
        var book = PrecisionBook(22, true, 3);
        var calc = new NativeRateCalculator(book, false, enumerationBudget: 1L << 22);
        var rate = calc.Generation("case", [new("plate", "black")]);
        Assert.Equal("probabilityPrecisionUnavailable", rate.Reason);
        Assert.Equal("unknown", rate.Certainty);
        Assert.Null(rate.Probability);
        Assert.Null(rate.LowerBound);
    }

    [Fact]
    public void Blank_templates_and_direct_bind_obey_the_same_actual_UTF8_budget_as_read()
    {
        var many = Enumerable.Range(1, 16_000).Select(i => Gpu with { Revision = i }).ToArray();
        Assert.Throws<InvalidDataException>(() => GameRateManifest.Template(many));
        var few = many[..100];
        var template = GameRateManifest.Template(few);
        using var bytes = new MemoryStream();
        template.Write(bytes, few);
        Assert.Equal(JsonSerializer.SerializeToUtf8Bytes(template, Json.Options), bytes.ToArray());
        Assert.Empty(GameRateManifest.Read(bytes.ToArray(), few).For(few[0]));
        var rows = Enumerable.Range(0, 600).Select(i => new GameRateRow(Gpu, Rate() with
            { Eligibility = "case" + i, Reason = new string('x', 4000) })).ToArray();
        Assert.Throws<InvalidDataException>(() => Manifest(rows).Bind([Gpu]));
        // Size uses actual encoded bytes including escapes, not managed string length.
        rows = rows.Take(100).Select(x => x with { Rate = x.Rate with { Reason = new string('\u20ac', 4000) } }).ToArray();
        Assert.Throws<InvalidDataException>(() => Manifest(rows).Bind([Gpu]));
    }

    [Theory]
    [InlineData("family")]
    [InlineData("pool")]
    [InlineData("eligibility")]
    [InlineData("pity")]
    [InlineData("reason")]
    public void Malformed_authored_text_rejects_bind_and_write_without_leaking_or_touching_output(string field)
    {
        foreach (var malformed in new[] { "\uD800", "\uDC00", "\uD800x", "\uDC00\uD800" })
        {
            var text = "private-sentinel:" + malformed;
            var key = field == "family" ? Gpu with { Family = text } : Gpu;
            var rate = field switch
            {
                "pool" => Rate() with { PoolId = text },
                "eligibility" => Rate() with { Eligibility = text },
                "pity" => Rate() with { Pity = text, Reason = "basis" },
                "reason" => Rate() with { Reason = text },
                _ => Rate(),
            };
            var manifest = new GameRateManifest(1, "fraction", [key], [new(key, rate)], []);
            if (field == "family") Assert.Throws<InvalidDataException>(() => GameRateManifest.Template([key]));
            var error = Assert.Throws<InvalidDataException>(() => manifest.Bind([key]));
            Assert.DoesNotContain("private-sentinel", error.Message);
            using var stream = new MemoryStream();
            stream.Write([42, 21]);
            stream.Position = 1;
            Assert.Throws<InvalidDataException>(() => manifest.Write(stream, [key]));
            Assert.Equal(1, stream.Position);
            Assert.Equal(new byte[] { 42, 21 }, stream.ToArray());
        }
    }

    [Fact]
    public void Distinct_scopes_cannot_collapse_to_replacement_character_but_valid_scalars_round_trip()
    {
        var text = "state\U0001F680\uFFFD";
        var key = Gpu with { Family = text };
        var valid = Rate(1m) with { Eligibility = text, PoolId = text, Pity = text, Reason = text };
        var template = GameRateManifest.Template([key]);
        Assert.Equal(key, Assert.Single(template.Targets));
        var exhaustive = new GameRateContext(text, 1, text, 1, true, text);
        var manifest = new GameRateManifest(1, "fraction", [key], [new(key, valid)], [exhaustive]);
        using var stream = new MemoryStream();
        manifest.Write(stream, [key]);
        Assert.Equal(valid, Assert.Single(GameRateManifest.Read(stream.ToArray(), [key]).For(key)));

        var collision = Manifest(new(Gpu, Rate() with { Eligibility = "state\uD800" }),
            new(Gpu, Rate() with { Eligibility = "state\uFFFD" }));
        using var output = new MemoryStream();
        output.WriteByte(81);
        Assert.Throws<InvalidDataException>(() => collision.Write(output, [Gpu]));
        Assert.Equal(new byte[] { 81 }, output.ToArray());
    }

    [Fact]
    public void Budget_at_the_wire_limit_round_trips_one_byte_over_never_touches_destination()
    {
        const int ceiling = 2 * 1024 * 1024;
        var rows = Enumerable.Range(0, 600).Select(i => new GameRateRow(Gpu, Rate() with
            { Eligibility = "state-" + i, Reason = "x" })).ToArray();
        var remaining = ceiling - JsonSerializer.SerializeToUtf8Bytes(Manifest(rows), Json.Options).Length;
        for (int i = 0; i < rows.Length && remaining != 0; i++)
        {
            var add = Math.Min(remaining, 4095);
            rows[i] = rows[i] with { Rate = rows[i].Rate with { Reason = new string('x', 1 + add) } };
            remaining -= add;
        }
        Assert.Equal(0, remaining);
        using var ok = new MemoryStream();
        Manifest(rows).Write(ok, [Gpu]);
        Assert.Equal(ceiling, ok.Length);
        Assert.Equal(rows.Length, GameRateManifest.Read(ok.ToArray(), [Gpu]).For(Gpu).Count);
        rows[^1] = rows[^1] with { Rate = rows[^1].Rate with { Reason = rows[^1].Rate.Reason + "x" } };
        using var target = new MemoryStream();
        target.WriteByte(81);
        Assert.Throws<InvalidDataException>(() => Manifest(rows).Write(target, [Gpu]));
        Assert.Equal(new byte[] { 81 }, target.ToArray());
        // Compact input fits, but cannot reopen if written with the standard wire options.
        var compact = JsonSerializer.SerializeToUtf8Bytes(Manifest(rows), new JsonSerializerOptions(Json.Options)
            { WriteIndented = false });
        Assert.True(compact.Length < ceiling);
        Assert.Throws<InvalidDataException>(() => GameRateManifest.Read(compact, [Gpu]));
    }

}
