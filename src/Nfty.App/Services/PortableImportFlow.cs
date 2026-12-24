using System.Globalization;
using System.Text.Json;
using Nfty.App.ViewModels;
using Nfty.Core.Editing;
using Nfty.Core.Formats;

namespace Nfty.App.Services;

// One reviewed copy workflow for both Item Metadata and Explorer. The source paths and target
// are part of Core's approval receipt; neither caller can silently merge declarations, overwrite
// a destination or edit its own open book. Only the caller's status/cancel presentation differs.
internal static class PortableImportFlow
{
    internal static async Task<string?> SaveReviewedCopy(IDialogService dialogs, IFilePickerService picker,
        string bookPath, string partPath, string? target, double weight, Func<bool> isCurrent,
        Func<string, Func<CancellationToken, Task>, Task> run, string? expectedBookDigest = null)
    {
        if (!isCurrent() || await picker.SaveFileAsync("Save new CookBook", ".cbk") is not { } output || !isCurrent()) return null;
        bookPath = Path.GetFullPath(bookPath); partPath = Path.GetFullPath(partPath); output = Path.GetFullPath(output);
        PortableImportReview? plan = null;
        try
        {
            await run("Review import", ct =>
            {
                var reviewed = PortableImportReview.Open(bookPath, partPath, output, target, weight, ct);
                if (expectedBookDigest is not null && reviewed.SourceBookDigest != expectedBookDigest)
                {
                    reviewed.Dispose();
                    throw new InvalidDataException("The open CookBook changed on disk. Reopen it before reviewing a new-copy import.");
                }
                plan = reviewed;
                return Task.CompletedTask;
            });
            if (plan is null || !isCurrent()) return null;
            string text = target is null ? $"Add Recipe with weight {weight.ToString("G", CultureInfo.InvariantCulture)}."
                : $"Add Ingredient to '{target}'.";
            string summary = $"{text} Source: {Path.GetFileName(partPath)}. New CookBook: {output}. "
                + "The original CookBook stays unchanged. Confirm the exact declarations shown.";
            string details = JsonSerializer.Serialize(new {
                schemaIds = plan.MissingSchemas, declarations = plan.Declarations, approvalDigest = plan.ApprovalDigest,
                sourceBook = bookPath, portableSource = partPath, destination = output, targetRecipe = target,
                weight = target is null ? (double?)weight : null
            }, Json.Options);
            if (!await dialogs.ShowAsync<bool>(new ConfirmDialogViewModel(dialogs, "Review portable import", summary, "Approve and import", details))
                || !isCurrent()) return null;
            bool wrote = false;
            await run("Import", ct => { plan.Write(plan.MissingSchemas, plan.ApprovalDigest, ct); wrote = true; return Task.CompletedTask; });
            return wrote ? output : null;
        }
        finally { plan?.Dispose(); }
    }
}
