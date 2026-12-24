# Cook, extend and model

`generate` cooks a current Set from a saved version-4 CookBook; `extend` grows
a verified Set into a separate copy. Both can write 3D models. Ordinary art requires
no gameplay fields and uses the same private native item record. Historical
dual-metadata output is not silently upgraded.

## Generate a Set

```bash
nfty generate book.cbk --count 500 --seed launch --out ./collection
nfty generate book.cbk --count 500 --seed launch --out ./packed-collection --pack
nfty generate book.cbk --count 50 --seed test --out ./cats --recipe cat
nfty generate book.cbk --count 100000 --seed big --out ./big --unlimited
```

| Option | Does |
|---|---|
| `--count` | How many assets. Required. |
| `--out` | New folder with an existing parent. Required; occupied paths are refused. |
| `--seed` | The seed (default `nfty`). Same book and seed give byte-identical output. |
| `--pack` | Also write the sibling `.set`; both destinations must be new. |
| `--recipe <id>` | Roll only this Recipe instead of choosing one per asset by weight. |
| `--unlimited` | Allow repeated DNA, removing the uniqueness limit. Identity becomes the token number. Validation, rules and bounded retries still apply. |
| `--max-rerolls` | Per-asset budget for finding a legal, unique roll (default 10,000). |
| `--set-id` | Optional stable private Set identifier. |
| `--rates` | Optional private supplied game-rate table. |
| `--json` | Versioned private result. |

The book is validated first. Generation samples within a per-asset retry budget; failure reports
the known count or bound, and can occur before all legal DNA has been found. A failed fresh cook does not publish a partial output. What the folder holds is in
[What a Set contains](../reference/set-contents.md). Check the run afterward with `nfty inspect
./collection`.

## Write 3D models while cooking

```bash
nfty generate book.cbk --count 500 --seed launch --out ./collection --models
nfty generate book.cbk --count 500 --seed launch --out ./collection --models \
    --model-format gltf --pivot center --voxel-size 0.5
```

| Option | Does |
|---|---|
| `--models` | Write `models/`, one model per asset named like its image (`0001.glb`). |
| `--model-format` | `glb` (default), `gltf` (with a `.bin` beside each), or `gltf-embedded`. |
| `--pivot` | `bottom-center` (default), `center` or `min-corner`. |
| `--voxel-size` | World units per pixel, 0.001 to 1000 (default 1). |

The three model options are refused without `--models`. A book with any partly transparent pixel is
refused before anything is written (see [Fix a 2D-only book](../app/2d-only.md)). An asset with
nothing fully opaque gets no model and is listed (`skipped (nothing fully opaque): #0007`). The
options are recorded in `set.json`.

## Extend a Set

```bash
nfty extend book.cbk ./collection --to 750 --out ./collection-expanded
nfty extend book.cbk ./packed-collection.set --to 750 --out ./new-drop --seed second-drop --pack
```

The original folder or packed Set stays intact. Choose a fresh destination outside
the original working Set. If the requested total is already met, the command reports
the verified count and writes nothing.

| Option | Does |
|---|---|
| `--to` | Target total, required. |
| `--out` | New destination, required when adding assets. |
| `--seed` | New draw seed, default `nfty-extend`. |
| `--pack` | Write a new sibling .set too. |
| `--rates` | Supply the original private table if the original run used one. |
| `--max-rerolls`, `--unlimited` | Must not change the recorded roll/uniqueness policy. |

Existing IDs, DNA, selections, seeds and media are retained. Observed counts and rarity
are recomputed only in the new copy. A mismatched saved CookBook, incompatible policy or
lineage is refused; cook a changed design into a new Set instead. The recorded recipe
mix and model configuration follow the original. Public bundles, historical Sets and sealed
copies cannot be extended. See [Add assets to an existing Set](../app/cooking.md#add-assets-to-an-existing-set).

## Next

[Models, depth and sheets](models.md) · [Export a Set](../publishing/export.md)
