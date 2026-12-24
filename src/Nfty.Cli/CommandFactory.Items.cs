using System.CommandLine;
using System.Text.Json;
using System.Text.Json.Serialization;
using Nfty.Core.Editing;
using Nfty.Core.Formats;
using Nfty.Core.Generation;
using Nfty.Core.Items;
using Nfty.Core.Model;
using Nfty.Core.Output;
using Nfty.Core.Stats;
using Nfty.Ticket;
using SixLabors.ImageSharp;

namespace Nfty.Cli;

public static partial class CommandFactory
{
    private static Option<bool> NativeOption() => new("--native") { Description = "Explicitly request the current private item contract (the default when cooking)." };
    private static Option<bool> JsonOption() => new("--json") { Description = "Write one versioned JSON result to stdout." };
    private static Option<int?> ItemOption() => new("--item") { Description = "Logical Set number, starting at 1." };
    private static Option<string?> SelectionOption() => new("--selection") { Description = "Exact selection JSON with format, bookDigest, recipeId and ordered layers, including omissions." };
    private static Option<bool> ForcedOption() => new("--forced-recipe") { Description = "Validate an exact selection under a cook pinned to its recipe, including a shelved recipe." };
    private static Option<string?> TicketOption() => new("--ticket") { Description = "Pinned JSON with format, bookDigest and ticket." };
    private static Option<bool> DryOption() => new("--dry-run") { Description = "Validate and show the plan without writing." };

    private static int ItemCommand(bool json, Func<int> execute)
    {
        try { return execute(); }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException or InvalidDataException
            or ArgumentException or InvalidOperationException or NotSupportedException or FormatException or OverflowException
            or KeyNotFoundException or HttpRequestException or Nfty.Core.Publish.SealedSetException)
        {
            if (!json) throw;
            return Diagnostics([new(e is JsonException ? "request.json" : "request.invalid", "/", "",
                "Cannot complete this request. Check the input format, source and destination.")]);
        }
    }

    private static int Diagnostics(IReadOnlyList<ItemDiagnostic> problems)
    {
        Console.WriteLine(JsonSerializer.Serialize(new ItemOperationResponse<object>(1, null, problems), Json.Options));
        return 1;
    }

    private static int PrintJson<T>(T result)
    {
        Console.WriteLine(JsonSerializer.Serialize(result, Json.Options));
        return 0;
    }

    private static readonly JsonSerializerOptions StrictInput = new(Json.Options)
    {
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    private static T Input<T>(string path) where T : class
    {
        using var input = File.OpenRead(path);
        if (input.Length > new ArchiveReadLimits().ManifestBytes) throw new InvalidDataException("Input exceeds the manifest size limit.");
        byte[] bytes = new byte[checked((int)input.Length)];
        input.ReadExactly(bytes);
        if (input.ReadByte() != -1) throw new InvalidDataException("Input changed while reading.");
        return JsonSerializer.Deserialize<T>(bytes, StrictInput) ?? throw new InvalidDataException("Expected a JSON document.");
    }

    private static IDisposable OpenOwner(string file) => Archives.KindOf(file) switch
    {
        ArchiveKind.CookBook => CookBookArchive.ReadForNativeItems(file),
        ArchiveKind.Recipe => RecipeArchive.ReadForNativeItems(file),
        ArchiveKind.Ingredient => IngredientArchive.ReadForNativeItems(file),
        _ => throw new ArgumentException("Choose a .cbk, .rcp or .igt archive.")
    };

    private static int OwnerBlocks(string file)
    {
        using var source = OpenOwner(file);
        return PrintJson(source switch
        {
            LoadedCookBook b => MetadataOwners.Inspect(b),
            LoadedRecipe r => MetadataOwners.Inspect(r),
            LoadedIngredient i => MetadataOwners.Inspect(i),
            _ => throw new ArgumentException("Invalid archive kind.")
        });
    }

    private static Command SetMetadata()
    {
        var path = new Argument<string>("archive");
        var target = new Option<string?>("--target") { Description = "Owner pointer. Use / for the archive root. Omit for a batch." };
        var from = new Option<string?>("--from") { Description = "Block JSON for --target or a complete inspect --metadata batch." };
        var clear = new Option<bool>("--clear") { Description = "Remove the block at --target." };
        var output = new Option<string?>("--out") { Description = "Write a new archive instead of editing in place." };
        var dry = DryOption();
        var json = JsonOption();
        var cmd = new Command("metadata", "Replace or clear private metadata atomically, by owner pointer or batch.")
            { path, target, from, clear, output, dry, json };
        cmd.SetAction(p => ItemCommand(p.GetValue(json), () =>
        {
            var file = p.GetValue(path)!;
            var owner = p.GetValue(target);
            var input = p.GetValue(from);
            if ((input is null) != p.GetValue(clear) || (input is null && owner is null))
                throw new ArgumentException("Supply --from or --target with --clear.");
            var request = owner is null ? Input<ItemEditRequest>(input!)
                : new ItemEditRequest(1, [new(owner, input is null ? null : Input<ItemMetadataBlock>(input))]);
            var dest = p.GetValue(output) ?? file;
            if (p.IsGiven(output) && (Archives.KindOf(file) != Archives.KindOf(dest) || Path.Exists(dest)))
                throw new ArgumentException("Use a new --out path of the same archive kind.");
            using var source = OpenOwner(file);
            IReadOnlyList<ItemDiagnostic> diagnostics = [];
            bool write = !p.GetValue(dry);
            switch (source)
            {
                case LoadedCookBook book:
                    var result = MetadataEdits.TryApply(book, request);
                    diagnostics = result.Diagnostics;
                    if (result.Result is null) return Diagnostics(diagnostics);
                    AuthoringContract.PrepareNative(result.Result, default);
                    if (write) CookBookArchive.WriteForNativeItems(dest, result.Result);
                    break;
                case LoadedRecipe recipe:
                    var r = MetadataEdits.Apply(recipe, request);
                    AuthoringContract.PrepareNative(r, default);
                    if (write) RecipeArchive.WriteForNativeItems(dest, r);
                    break;
                case LoadedIngredient ingredient:
                    var i = MetadataEdits.Apply(ingredient, request);
                    AuthoringContract.PrepareNative(i, default);
                    if (write) IngredientArchive.WriteForNativeItems(dest, i);
                    break;
            }
            return PrintJson(new { format = 1, written = write, destination = dest, owners = request.Edits.Select(e => e.Owner), diagnostics });
        }));
        return cmd;
    }

    private static int ExactPreview(string path, string? selection, string? ticket, bool explain,
        string? png = null, string? resolved = null, bool odds = false, bool forced = false, bool unique = true)
    {
        if ((selection is null) == (ticket is null)) throw new ArgumentException("Supply one --selection or --ticket.");
        using var book = CookBookArchive.ReadForNativeItems(path);
        ItemSelectionRequest request;
        if (ticket is not null)
        {
            var verified = SelectionValidator.ReadTicketDocument(book, ticket, forced);
            if (verified.Result is null) return Diagnostics(verified.Diagnostics);
            request = verified.Result;
        }
        else request = Input<ItemSelectionRequest>(selection!);
        if (request.Layers.Any(l => l is null)) throw new InvalidDataException("Invalid layer selection.");
        var preview = ItemResolver.Preview(book, request, requireExactColors: png is not null, localInspection: explain, forcedRecipe: forced);
        if (preview.Result is null) return Diagnostics(preview.Diagnostics);
        if (odds)
        {
            var calculator = new NativeRateCalculator(PeekedCookBook.Of(book), unique, forced ? request.RecipeId : null);
            return PrintJson(new { format = 1, generation = calculator.Generation(request.RecipeId, request.Layers), preview.Diagnostics });
        }
        if (resolved is not null && png is not null && Path.GetFullPath(resolved).Equals(Path.GetFullPath(png), StringComparison.OrdinalIgnoreCase))
            throw new IOException("Use separate destinations for the PNG and JSON.");
        if (resolved is not null && Path.Exists(resolved) || png is not null && Path.Exists(png))
            throw new IOException("Select new output paths for the exact preview.");
        // Stage both files before either is made visible. A failed second rename must not
        // leave a purportedly successful one-file preview; never remove a pre-existing file.
        string? stage = null, recordStage = null;
        bool recordCommitted = false;
        try
        {
            if (png is not null)
            {
                using var asset = Generator.RenderSelection(book, request, forcedRecipe: forced);
                stage = AtomicFile.TempBeside(png);
                asset.Image.SaveAsPng(stage);
            }
            if (resolved is not null)
            {
                recordStage = AtomicFile.TempBeside(resolved);
                using var stream = new FileStream(recordStage, FileMode.CreateNew, FileAccess.Write);
                JsonSerializer.Serialize(stream, preview, Json.Options);
            }
            if (resolved is not null)
            {
                File.Move(recordStage!, resolved);
                recordCommitted = true;
            }
            if (png is not null) File.Move(stage!, png);
        }
        catch
        {
            if (recordCommitted) File.Delete(resolved!);
            throw;
        }
        finally
        {
            if (stage is not null) File.Delete(stage);
            if (recordStage is not null) File.Delete(recordStage);
        }
        return PrintJson(preview);
    }

    private static bool LooseItem(string path) => File.Exists(path) &&
        Path.GetExtension(path).Equals(".json", StringComparison.OrdinalIgnoreCase) &&
        !Path.GetFileName(path).Equals(SetLayout.ManifestFile, StringComparison.OrdinalIgnoreCase);

    private static bool IsNativeInput(string path) => Directory.Exists(path) ||
        Path.GetExtension(path).Equals(".json", StringComparison.OrdinalIgnoreCase) ||
        Archives.TryKindOf(path, out var kind) && kind == ArchiveKind.Set;

    private static int ValidateNative(string path)
    {
        if (IsNativeInput(path)) return NativeDetails(path, null, false, true, validate: true);
        var diagnostics = Validator.ValidateItemDeclarations(path);
        if (diagnostics.Any(d => !d.Code.StartsWith("warning.", StringComparison.Ordinal)))
            return Diagnostics(diagnostics);
        using var source = OpenOwner(path);
        var errors = source switch
        {
            LoadedCookBook book => Validator.Validate(book),
            LoadedRecipe recipe => Validator.ValidateRecipe(recipe),
            LoadedIngredient layer => Validator.ValidateIngredient(layer),
            _ => throw new ArgumentException("Invalid archive kind.")
        };
        if (errors.Count > 0) return Diagnostics(errors.Select(_ => new ItemDiagnostic("archive.invalid", "/", "", "Invalid archive.")).ToArray());
        return PrintJson(new { format = 1, valid = true, bookDigest = (source as LoadedCookBook)?.SourceSha256, diagnostics });
    }

    private static int NativeDetails(string path, int? number, bool rates, bool json, bool validate = false)
    {
        if (!IsNativeInput(path))
        {
            if (number is not null) throw new ArgumentException("--item requires a Set.");
            using var book = CookBookArchive.ReadForNativeItems(path);
            return PrintJson(new { format = 1, bookDigest = book.SourceSha256, report = CollectionReport.Render(book) });
        }
        if (rates && !json && (LooseItem(path) || number is not null))
        {
            if (LooseItem(path) && number is not null) throw new ArgumentException("Use --item only with a Set.");
            Console.Write(LooseItem(path) ? NativeRateReport.RenderItem(path)
                : NativeRateReport.RenderSetItemAsync(path, number!.Value).GetAwaiter().GetResult());
            return 0;
        }
        return Collect().GetAwaiter().GetResult();

        async Task<int> Collect()
        {
            bool loose = LooseItem(path);
            int count = 0;
            NftyMetadata? selected = null;
            List<object> summaries = [];
            void Add(NftyMetadata m)
            {
                count++;
                if (number == m.SetNumber || loose) selected = m;
                if (rates && number is null) summaries.Add(new { m.SetNumber, m.DropRates });
            }
            if (LooseItem(path))
            {
                if (number is not null) throw new ArgumentException("Use --item only with a Set.");
                Add(SetReader.ReadNativeItem(path));
            }
            else await foreach (var m in SetReader.StreamNativeAsync(path).ConfigureAwait(false)) Add(m);
            if (number is not null && selected is null) throw new ArgumentException("No such item.");
            if (validate) return PrintJson(new { format = 1, valid = true, count });
            if (rates) return selected is null ? PrintJson(new { format = 1, count, items = summaries })
                : PrintJson(new { format = 1, selected.SetNumber, selected.DropRates });
            if (selected is null) return PrintJson(new { format = 1, count });
            Console.WriteLine(System.Text.Encoding.UTF8.GetString(NativeItemCodec.Encode(selected)));
            return 0;
        }
    }
}
