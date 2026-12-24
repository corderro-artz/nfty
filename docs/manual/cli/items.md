# Private item metadata

Use metadata when an image needs typed properties, such as a component's dimensions
or a medical kit's contents. The ordinary art workflow needs no new declarations.
For the advanced workflow, choose **Metadata…** on the landing page. Open a CookBook,
Recipe or Ingredient to edit its declarations. Open a native Set or item JSON to inspect
the saved facts.

**Keep the working files private.** The book, the editable batch below, the resolved
preview and the native Set can contain game rules and values. Share only a reviewed
public export. A Menu carries the art and rolling inputs without private item declarations.

## Trace a value

The repository includes a working example under `samples/Nfty.ItemReader.Sample/data`.
Run these commands from a writable copy of that directory. Use a build of this branch.
Authoring archives require [version 4](../reference/file-formats.md#versioning).

```bash
nfty validate hardware.cbk --native --json
nfty inspect hardware.cbk --metadata --json > owners.json
nfty set metadata art.cbk --from owners.json --out copy.cbk --dry-run --json
nfty set metadata art.cbk --from owners.json --out copy.cbk --json
```

The batch has a version and an array of whole-block edits. Each owner is a stable ID
path. The root is `/`. For a loose Ingredient the long variant is `/variants/long`.
A null block removes the local declaration. Use a batch when a new schema and its
first use must be saved together. A duplicate owner or an invalid final result stops
the edit. Without `--out`, a successful edit replaces the original archive.

In **Selection**, choose the GPU, the long cooler and no badge, then **Resolve**.
The cooler sets the length to 199 mm. Its long variant overrides it to 285 mm.
The omitted badge contributes no component value. To reproduce this in the CLI,
save the following as `selection.json`. The digest identifies the exact sample archive.
For another book, use the `bookDigest` from its validation result.

```json
{
  "format": 1,
  "bookDigest": "b4ef761b2c568926f3fc494b36650faf8e65ee94cbed7481fc8a033dcbef34ce",
  "recipeId": "gpu",
  "layers": [
    { "ingredientId": "cooler", "variantId": "long" },
    { "ingredientId": "badge", "variantId": null }
  ]
}
```

List every layer in paint order. For a colorized layer, supply `exactH` and `exactS`
when rendering. A ticket document instead carries `format` 1, `bookDigest` and `ticket`.
The ticket must agree with the source, including its DNA and appearance settings.

```bash
nfty inspect hardware.cbk --selection selection.json --explain --json
nfty preview hardware.cbk --selection selection.json --out gpu.png --resolved facts.json --json
nfty set metadata hardware.cbk --target /recipes/gpu/ingredients/cooler/variants/long --clear --out reset.cbk --json
nfty validate reset.cbk --native --json
```

Update the selection's digest for `reset.cbk` and run the same inspection on it.
The length is now 199 mm. Reusing the old digest returns `selection.source`.
In **Declarations**, use **Reset to inherited** to clear the entire selected block.
**Undo save** restores the previous declarations.

## Reuse a part

```bash
nfty export hardware.cbk --recipe gpu --ingredient cooler --out part.igt --json
nfty inspect part.igt --metadata --json
nfty add ingredient destination.cbk --recipe gpu --igt part.igt --out imported.cbk --dry-run --json
```

Supply a compatible destination with no cooler layer. The part includes the schema
it uses. The receiving recipe still needs to supply any required parent values.
Review the missing schemas and complete declarations. Repeat the exact import with
`--approve-schema pc:gpu` (one flag per requested ID) and `--approve-import` followed
by the exact `approvalDigest` returned by the dry run, without `--dry-run`.
The original inputs stay unchanged; `--out imported.cbk` must be a new path.
Changing an input, schema definition, destination or recipe requires a fresh review.
If no schema is missing, no schema approval is needed. A conflicting definition
with the same version must be resolved before import. Omit `--ingredient` and use a
`.rcp` destination to extract a whole Recipe.

## Cook and compare odds

```bash
nfty generate hardware.cbk --native --out bench --seed native-event-v1 --count 20 --unlimited --set-id test:clockout --rates rates.json --pack --json
nfty stats bench --item 2 --json
nfty inspect bench --item 2 --json
nfty extend hardware.cbk bench.set --out bigger --to 21 --rates rates.json --json
```

The original folder and archive stay intact. The extension goes into a new folder.
Supply the same game rate table for extension. Omit `--rates` on a new cook if no
game table exists. Missing probabilities stay unavailable.

| Question | Sample result |
| --- | --- |
| How often does a legal draw select this recipe, cooler and omission before uniqueness? | 1/4 × 1/2 × 1/2 = 1/16 |
| How often did the event occur in this seeded Set? | 1/20 |
| What does the supplied game pool assign to this definition? | 1/20 for standard eligibility, one draw with replacement |

A definition uses the family, revision and canonical component digest. Two appearances
can share a definition. Exact color rolls do not enter the event counted above. Game
odds come only from a supplied matching table. A revised table can be applied to a new
private game pack without rewriting the cooked items.

## Review a public export

```bash
nfty export bench --native --out market --folder --preset marketplace --token-names padded --item 2 --image-base-uri https://example.com/images/ --dry-run --json
```

Review the destination, entry names, lengths, hashes, conversions and token preview.
The example URI is for illustration. Set the actual media location before release.
The explicit marketplace preset defaults to token IDs (e.g. `metadata/2`);
the example pins padded names (e.g. `metadata/0002.json`).
Repeat the same command, replacing `--dry-run` with `--approve` followed by the returned
`disclosureDigest`. Changing the selected bytes or destination requires a fresh review.
The sample's VRAM value remains the number 8. Private components, DNA, seed and all
three rate sources stay out of the marketplace files.

For visual delivery only, use `--art-only` (images and available models, no token
or collection JSON), `--preset images-only`, or `--preset models-only`. Add
`--sheet --sheet-cols 4 --sheet-rows 5` to a local public image-bearing export of
the 20-item bench; use `--preset sprite-sheet` for just the sheet. Add
`--watermark --watermark-corner bottom-left` to stamp the derivative PNGs only.
The receipt lists the requested visual options and transformed member hashes.
The working source files and model textures do not change. A revised grid or stamp
location needs a fresh review.

For a local view-only critique, use `--preset sealedcritique --out critique.tin`
and optionally `--note "Review the fan"`. The note appears in the review and is
readable before unlocking, so never put secrets in it. A seal admits no sheet or
native working records. Supply the passphrase through a supported `--key` source
or at the terminal, never through a literal command argument. Review and approve
the exact digest before entering the passphrase.

Use `--preset game-pack` for a **private** game definition package, or `standalone`
with `--item` for one trusted record and its media. The sample reader can inspect a
record without its book, public metadata or media. From the repository root run
`dotnet run --project samples/Nfty.ItemReader.Sample`. Verify the actual media hashes
separately before using the files.

Gallery submissions are paused for this build. Browsing and verified downloads remain
available. The local `share check --json` command does not authorize publication.
