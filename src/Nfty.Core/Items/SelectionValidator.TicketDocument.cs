using System.Text.Json;
using System.Text.Json.Serialization;
using Nfty.Core.Formats;
using Nfty.Ticket;

namespace Nfty.Core.Items;

public static partial class SelectionValidator
{
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record TicketDocument(int Format, string BookDigest, AssetTicket Ticket);

    /// <summary>Read a bounded pinned ticket document and verify its complete selection against the supplied saved book.</summary>
    /// <param name="book">A book decoded from its saved source. A matching digest is not proof of ticket issuance or ownership.</param>
    /// <param name="path">Local JSON document containing format, bookDigest and ticket.</param>
    /// <param name="forcedRecipe">True only when the original roll used an explicitly chosen recipe.</param>
    /// <param name="ct">Cancels reading and verification.</param>
    /// <returns>The exact ordered selection, or redacted diagnostics. No files are written.</returns>
    public static ItemOperationResponse<ItemSelectionRequest> ReadTicketDocument(LoadedCookBook book, string path,
        bool forcedRecipe = false, CancellationToken ct = default)
    {
        static ItemOperationResponse<ItemSelectionRequest> Fail(string code, string message) =>
            new(ItemOperations.Format, null, [new(code, "/", "/ticket", message)]);
        ct.ThrowIfCancellationRequested();
        try
        {
            using var input = File.OpenRead(path);
            long length = input.Length;
            if (length < 1 || length > new ArchiveReadLimits().ManifestBytes)
                return Fail("ticket.document", "Expected a bounded pinned ticket document.");
            byte[] data = new byte[checked((int)length)];
            input.ReadExactly(data);
            if (input.ReadByte() != -1) return Fail("ticket.document", "The ticket document changed during reading.");
            ct.ThrowIfCancellationRequested();
            var document = JsonSerializer.Deserialize<TicketDocument>(data, Json.Options);
            if (document?.Format != ItemOperations.Format)
                return Fail("ticket.format", "Expected pinned ticket document format 1.");
            var ticket = document.Ticket;
            if (ticket is null || string.IsNullOrWhiteSpace(ticket.RecipeId) || string.IsNullOrWhiteSpace(ticket.Dna)
                || ticket.Layers is null || ticket.Layers.Any(l => string.IsNullOrEmpty(l.IngredientId) || string.IsNullOrEmpty(l.VariantId)))
                return Fail("ticket.document", "Expected a recipe, DNA and present layers.");
            var verified = FromTicket(book, document.BookDigest, ticket, forcedRecipe);
            ct.ThrowIfCancellationRequested();
            return new(ItemOperations.Format, verified.Result is null ? null :
                new ItemSelectionRequest(ItemOperations.Format, document.BookDigest, ticket.RecipeId, verified.Result), verified.Diagnostics);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return Fail("ticket.document", "Cannot read this pinned ticket document.");
        }
    }
}
