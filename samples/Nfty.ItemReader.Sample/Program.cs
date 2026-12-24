using System.Globalization;
using Nfty.Core.Output;

if (args.Length > 1)
{
    Console.Error.WriteLine("Usage: Nfty.ItemReader.Sample [path-to-native-item.json]");
    return 2;
}

try
{
    var item = NativeItem.Read(args.Length == 1 ? args[0] : Path.Combine(AppContext.BaseDirectory, "data", "gpu.json"));
    var key = item.Item.Key;
    Console.WriteLine(FormattableString.Invariant($"{item.SetId} #{item.SetNumber} | {item.RecipeId} | {item.Canvas.Width}x{item.Canvas.Height}"));
    if (key is not null)
        Console.WriteLine(FormattableString.Invariant($"{key.Family} revision {key.Revision} | {key.ComponentDigest}"));
    foreach (var layer in item.Selection)
        Console.WriteLine($"{layer.IngredientId} = {layer.VariantId ?? "(absent)"}");
    var rates = item.DropRates;
    Console.WriteLine($"Generation before uniqueness = {rates.Generation.Probability?.ToString("R", CultureInfo.InvariantCulture) ?? rates.Generation.Certainty}");
    Console.WriteLine(FormattableString.Invariant($"Observed = {rates.Observed.Count}/{rates.Observed.SetSize}"));
    foreach (var game in rates.Game)
        Console.WriteLine(FormattableString.Invariant($"{game.PoolId} revision {game.PoolRevision} | {game.Eligibility} | {game.Certainty} {game.Probability}"));
    if (rates.Game.Count == 0) Console.WriteLine($"Game rate unavailable | {rates.GameUnavailableReason}");
    foreach (var file in item.ResourceHashes.OrderBy(f => f.Key, StringComparer.Ordinal))
        Console.WriteLine($"{file.Key} | {file.Value}");
    return 0;
}
catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
{
    Console.Error.WriteLine("Cannot read a current native item from this file.");
    return 1;
}
