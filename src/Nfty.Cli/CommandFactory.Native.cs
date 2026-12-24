using System.CommandLine;
using System.Text.Json;
using System.Text.Json.Serialization;
using Nfty.Core;
using Nfty.Core.Editing;
using Nfty.Core.Formats;
using Nfty.Core.Generation;
using Nfty.Core.Output;
using Nfty.Core.Publish;
using Nfty.Core.Publish.Ipfs;
using Nfty.Core.Publish.Profiles;
using Nfty.Core.Stats;
using Nfty.Model;

namespace Nfty.Cli;

public static partial class CommandFactory
{
    private static Option<string?> RatesOption() => new("--rates") { Description = "Private game-rate manifest for this run or a new game-pack." };
    private static Option<string?> ProfileOption() => new("--profile")
    {
        Description = "Public target for token JSON or sealed display packages. Choose openSea, erc721, erc721OpenSea or erc1155."
    };

    private static int ValidatePublic(string path, string profile, bool lint, bool erc721)
    {
        var target = PublicTargetOf(profile);
        var token = PublicToken.Read(NativePublication.Read(path, PublicToken.MaxBytes), target);
        if (erc721 && (!lint || target == PublicTarget.Erc1155))
            throw new ArgumentException("--erc721-collection requires --open-rarity and a compatible profile.");
        return PrintJson(new { format = 1, valid = true, profile = target,
            warnings = lint ? PublicTokenLint.OpenRarity(token, erc721) : [] });
    }

    private static int InspectPublicSeal(string path, string? profile, string? key)
    {
        if (key is null)
        {
            if (profile is not null) throw new ArgumentException("Specify --key to verify the sealed profile.");
            var header = Seal.Peek(path);
            return PrintJson(new { format = 1, verified = false, header.Collection, header.Count, header.Note });
        }
        var view = SealedSetReader.OpenNativePublic(path, Passphrase.Read(key, "Passphrase"), PublicTargetOf(profile));
        return PrintJson(new { format = 1, verified = true, view.Header.Collection, view.Header.Count, view.Header.Policy,
            view.Header.Note, names = view.Tokens.Select(t => t.Name) });
    }

    private static string? PackPath(string dir, bool pack)
    {
        if (!pack) return null;
        var archive = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir)) + ".set";
        if (Path.Exists(archive)) throw new IOException("Choose a new .set archive destination.");
        return archive;
    }

    private static (SetManifest Manifest, string? Archive) WriteWorkingSet(string directory, bool pack,
        Func<string, SetManifest> write)
    {
        string target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        if (Path.Exists(target))
            throw new InvalidOperationException($"'{directory}' already exists. Choose a new output folder, or use extend with --out to grow an existing Set.");
        string? archive = PackPath(target, pack);
        if (archive is null) return (write(target), null);
        // Prepare both artifacts beside their final paths before exposing either.
        string stage = AtomicFile.TempBeside(target), zip = AtomicFile.TempBeside(archive);
        bool placedZip = false;
        try
        {
            var manifest = write(stage);
            SetWriter.PackCurrent(stage, zip);
            File.Move(zip, archive);
            placedZip = true;
            Directory.Move(stage, target);
            return (manifest, archive);
        }
        catch
        {
            if (placedZip) File.Delete(archive);
            throw;
        }
        finally
        {
            if (Directory.Exists(stage)) Directory.Delete(stage, true);
            if (File.Exists(zip)) File.Delete(zip);
        }
    }

    private static int CookItems(string source, string dir, bool pack, GenerateOptions opts,
        string? id, string? rates, RiseOptions? rise, bool json)
    {
        var (manifest, archive) = WriteWorkingSet(dir, pack, path => SetWriter.CookCurrent(source, opts, path, id, rates,
            rise is null ? null : (book, _) => new SetModeler(book, rise)));
        if (json) return PrintJson(new { format = 1, manifest.SetId, manifest.Count, directory = dir, archive });
        Console.WriteLine($"Generated {Num(manifest.Count)}: {dir}");
        if (archive is not null) Console.WriteLine($"Packed: {archive}");
        if (manifest.Models is not null) PrintModelsMade(manifest.Models, 1);
        return 0;
    }

    private static int GrowItems(string bookPath, string source, string? destination, int total, string seed,
        bool pack, string? rates, int? maxRerolls, bool unlimited, Parallelism threads, bool json)
    {
        using var verified = SetReader.ReadCurrent(source);
        var previous = verified.Manifest;
        var run = previous.Lineage?.Runs[0] ?? throw new InvalidDataException("This Set has no verified run lineage.");
        if (total <= previous.Count)
        {
            if (json) return PrintJson(new { format = 1, previous.SetId, previous.Count, written = false });
            Console.WriteLine($"Already at {Num(previous.Count)}.");
            return 0;
        }
        if (destination is null) throw new ArgumentException("Extension requires --out <new folder>; the original Set stays unchanged.");
        if (unlimited && previous.UniqueDna == true)
            throw new ArgumentException("The original Set required unique DNA. Re-cook to a new Set to change this policy.");
        var opts = new GenerateOptions(checked(total - previous.Count), seed, RecipeId: run.Policy.ForcedRecipeId,
            MaxRerollsPerAsset: maxRerolls ?? run.MaxRerollsPerAsset, EnforceUniqueDna: previous.UniqueDna == true, Parallelism: threads);
        var (manifest, archive) = WriteWorkingSet(destination, pack, path => SetWriter.ExtendCurrent(bookPath, source, path,
            opts, rates, previous.Models is null ? null : (book, recorded) => new SetModeler(book, ModelTokens.OptionsOf(recorded!))));
        if (json) return PrintJson(new { format = 1, manifest.SetId, manifest.Count, directory = destination, archive });
        Console.WriteLine($"Extended by {Num(opts.Count)}: {Num(manifest.Count)} total at {destination}.");
        if (archive is not null) Console.WriteLine($"Packed: {archive}");
        if (manifest.Models is not null) PrintModelsMade(manifest.Models, previous.Count + 1);
        return 0;
    }

    private static int ExtractPart(string file, string recipe, string? ingredient, string destination, bool dry)
    {
        using var book = CookBookArchive.ReadForNativeItems(file);
        if (Path.Exists(destination)) throw new IOException("Choose a new destination.");
        if (ingredient is null)
        {
            if (Archives.KindOf(destination) != ArchiveKind.Recipe) throw new ArgumentException("Expected a .rcp path.");
            using var part = PortableAssetEdits.ExtractRecipe(book, recipe);
            if (!dry) RecipeArchive.WriteForNativeItems(destination, part);
        }
        else
        {
            if (Archives.KindOf(destination) != ArchiveKind.Ingredient) throw new ArgumentException("Expected an .igt path.");
            using var part = PortableAssetEdits.ExtractIngredient(book, recipe, ingredient);
            if (!dry) IngredientArchive.WriteForNativeItems(destination, part);
        }
        return PrintJson(new { format = 1, recipe, ingredient, destination, written = !dry });
    }

    private sealed class PortableImportOptions
    {
        private readonly Option<bool> native = NativeOption();
        private readonly Option<bool> dry = DryOption();
        private readonly Option<string?> output = new("--out") { Description = "New .cbk for the imported graph. The inputs stay unchanged." };
        private readonly Option<string?> receipt = new("--approve-import") { Description = "Exact approvalDigest from the portable import dry run. Required when adding schemas." };
        private readonly Option<string[]> accept = new("--approve-schema")
        {
            Description = "Approve one missing schema ID reported by --dry-run. Repeat for each ID."
        };
        internal Option<bool> Json { get; } = JsonOption();
        private Option[] Options => [native, dry, output, accept, receipt, Json];
        internal bool Given(ParseResult parse) => Options.Any(o => parse.IsGiven(o));
        internal void AddTo(Command cmd)
        {
            foreach (var option in Options) cmd.Options.Add(option);
        }

        internal int Import(ParseResult parse, string path, string source, string? recipe, double? weight)
        {
            var destination = parse.GetValue(output) ?? throw new ArgumentException("Portable import requires --out <new.cbk>.");
            using var plan = PortableImportReview.Open(path, source, destination, recipe, weight ?? 1);
            bool review = parse.GetValue(dry);
            if (review && (parse.IsGiven(receipt) || parse.IsGiven(accept)))
                throw new ArgumentException("Review declarations first, then approve them in a separate import.");
            if (!review) plan.Write(parse.GetValue(accept) ?? [], parse.GetValue(receipt));
            return PrintJson(new { format = 1, written = !review, destination, plan.MissingSchemas,
                plan.Declarations, plan.ApprovalDigest });
        }
    }

    private static readonly Dictionary<string, NativePackage> NativePresets = new(StringComparer.Ordinal)
    {
        ["marketplace"] = NativePackage.Marketplace, ["public-asset-pack"] = NativePackage.PublicAssetPack,
        ["assetpack"] = NativePackage.AssetPack, ["fullproject"] = NativePackage.FullProject,
        ["sealedcritique"] = NativePackage.SealedCritique, ["standalone"] = NativePackage.Standalone,
        ["game-pack"] = NativePackage.GamePack, ["images-only"] = NativePackage.ImagesOnly,
        ["models-only"] = NativePackage.ModelsOnly, ["sprite-sheet"] = NativePackage.SpriteSheet, ["art-only"] = NativePackage.ArtOnly,
    };

    private static PublicTarget PublicTargetOf(string? name) => name?.ToLowerInvariant() switch
    {
        null or "opensea" => PublicTarget.OpenSea,
        "erc721" => PublicTarget.Erc721,
        "erc721opensea" => PublicTarget.Erc721OpenSea,
        "erc1155" => PublicTarget.Erc1155,
        _ => throw new ArgumentException("Unknown public profile.")
    };

    private static PublicProfile ReadProfile(string path)
    {
        var bytes = NativePublication.Read(path, PublicToken.MaxBytes);
        var options = new JsonSerializerOptions(Json.Options) { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };
        options.Converters.Add(new TraitNames());
        options.Converters.Insert(0, new JsonStringEnumConverter<PublicTarget>(JsonNamingPolicy.CamelCase, allowIntegerValues: false));
        var profile = JsonSerializer.Deserialize<PublicProfile>(bytes, options);
        if (profile is null || profile.AwaitingTokenDirectoryPin) throw new InvalidDataException("Invalid profile.");
        return profile;
    }

    // PublicProfile exposes a frozen IReadOnlySet. The JSON reader needs a concrete collection
    // to build first, and a duplicate name should be diagnosed before freezing the selection.
    private sealed class TraitNames : JsonConverter<IReadOnlySet<string>>
    {
        public override IReadOnlySet<string> Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        {
            var names = JsonSerializer.Deserialize<string[]>(ref reader, options) ?? throw new JsonException();
            var set = names.ToHashSet(StringComparer.Ordinal);
            if (set.Count != names.Length || names.Any(string.IsNullOrWhiteSpace)) throw new JsonException("Invalid trait names.");
            return set;
        }

        public override void Write(Utf8JsonWriter writer, IReadOnlySet<string> value, JsonSerializerOptions options) =>
            JsonSerializer.Serialize(writer, value.Order(StringComparer.Ordinal).ToArray(), options);
    }

    private static int PublishItems(string source, NativePublishRequest request, bool dry, string? approved,
        string? key, PinningOptions? pin, ParseResult parse, bool requireModels, bool json)
    {
        if (dry == (approved is not null))
            throw new ArgumentException("Use --dry-run first, then --approve with the reviewed disclosureDigest.");
        if (request.Package == NativePackage.SealedCritique !=
            Path.GetExtension(request.Destination).Equals(".tin", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Only a sealed critique can be written as .tin, and sealing requires that extension.");
        using var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        var service = pin?.Build(parse, client);
        var plan = (service is null ? SetExporter.PlanCurrentAsync(source, request)
            : MarketplaceUpload.PlanNativeAsync(source, request, service)).GetAwaiter().GetResult();
        if (requireModels || request.Profile.ModelBaseUri is not null)
        {
            if (!plan.Entries.Any(e => e.Name.StartsWith("models/", StringComparison.Ordinal)))
                throw new InvalidOperationException(requireModels ? "This Set has no 3D models; it was cooked without --models."
                    : "--model-base-uri has no 3D models to link in this selection.");
        }
        if (request.Public && !request.VisualOnly && request.Profile.ImageBaseUri is null && !json && service is null)
            Console.Error.WriteLine("warning: Token images use relative links. Supply --image-base-uri after hosting the approved art.");
        // The receipt records normalized options as well as each transformed member's hash.
        // A seal note is cleartext; the passphrase is never included.
        var visuals = new
        {
            plan.Request.NumberWatermark, plan.Request.WatermarkCorner,
            plan.Request.SpriteSheet, plan.Request.SpriteSheetColumns, plan.Request.SpriteSheetRows,
            plan.Request.SealNote, sealNoteIsPublic = plan.Request.SealNote is not null
        };
        if (dry)
        {
            var tokens = plan.Entries.Where(e => e.Name.StartsWith("metadata/", StringComparison.Ordinal)).Take(10)
                .Select(e => new { e.Name, json = System.Text.Encoding.UTF8.GetString(plan.ReadEntry(e.Name)) });
            return PrintJson(new { format = 1, plan.DisclosureDigest, plan.Summary, plan.RecoveryPolicy, plan.Count,
                plan.Request.Destination, plan.Request.Package, visuals, plan.Entries, plan.Conversions, provider = service?.Provider, tokens });
        }
        var approval = plan.Approve(approved!);
        if (service is not null)
        {
            var result = MarketplaceUpload.UploadNativeAsync(plan, approval, service).GetAwaiter().GetResult();
            return PrintJson(new { format = 1, result.Provider, result.ImageCid, result.ModelCid, result.MetadataCid, result.BaseUri, result.ContractUri });
        }
        var password = request.Package == NativePackage.SealedCritique
            ? Passphrase.Read(key, "Passphrase") : null;
        var output = SetExporter.CommitCurrentAsync(plan, approval, password).GetAwaiter().GetResult();
        return PrintJson(new { format = 1, plan.DisclosureDigest, plan.Summary, plan.Count, plan.Request.Package, visuals, output });
    }
}
