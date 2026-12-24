# Export a Set

An export is a reviewed recipient-specific copy of a verified current working
Set or supported standalone item. It never changes the working source. Public
exports do not include private item records, schemas, DNA, seeds or game rates.
A sealed file cannot be exported.

## In the app

1. In the current [Set browser](../app/set-browser.md), press **Export…**.
2. Choose the package from [the recipient choices](index.md#the-four-presets) and,
   for public metadata, its target profile. Choose the selected item or the Set,
   folder or ZIP, media and collection fields. For public release, set the real
   URI bases with matching token names.
3. For visual work, request **Number watermark** (choose corner), **Add sprite sheet**
   (optional columns and rows), or a visual-only package. These are derivative
   images; no source image or model texture changes.
4. Press **Review plan…**, choose a new destination, and inspect the summary,
   warnings, exact public JSON, member names, lengths, hashes and disclosure digest.
   For the complete private project, explicitly approve the matching source book.
5. Press **Approve and write**. Changing scope, profile, grid, naming, note or other
   reviewed settings invalidates that approval.

For a public IPFS operation select Marketplace and **Upload marketplace to IPFS**,
review the provider and public media disclosure, then press **Approve and upload**.
No upload starts at review. For a sealed critique see [Send a sealed copy](sealed-critique.md).

## From the command line

```bash
nfty export ./collection --out ./private.zip --preset assetpack --dry-run --json
nfty export ./collection --out ./private.zip --preset assetpack --approve "$DIGEST" --json
nfty export ./collection --out ./pub --folder --preset marketplace --dry-run --json
nfty export ./collection --out ./sheet --folder --preset art-only --sheet --sheet-cols 10 --watermark --watermark-corner top-left --dry-run --json
```

Set `DIGEST` to the exact disclosure digest printed by the
corresponding dry run. Repeat the same request, removing `--dry-run` and adding
`--approve DIGEST`; any change needs another review. Each preview and commit uses
the exact new destination specified by `--out`. A CLI dry run lists all member
receipts and up to ten token previews; use `--item N` to review one token.

The **FullProject** preset requires a matching `--book book.cbk`, not a different
or updated book. **GamePack** may receive a revised private rates table; neither
that table nor the native declarations belongs in a public projection.
See [Command reference](../reference/cli.md#export).

## Opening what somebody sent you

Current working `.set` files reopen in the Set browser after validation.
Public local OpenSea bundles can be viewed independently; they are not editable
working Sets. Other public profiles may need their consuming application.
A `.tin` is a view-only public critique: open it, read the header and choose the
sender's public profile before entering the passphrase.

```bash
nfty inspect critique.tin
nfty inspect critique.tin --profile openSea --key prompt --json
```

Older gallery and sealed protocol readers are limited historical compatibility;
current exports and extension never reinterpret their old records as native.
