# What a Set contains

Every current cook writes a **new working folder**. With Pack selected you also get
a new sibling `.set` archive of exactly its verified members.

```text
collection/
  images/       0001.png, 0002.png, ...
  nfty/         0001.json, 0002.json, ...   one private record per item
  models/       0001.glb, ...             only when cooked with models
  set.json                               collection, provenance and lineage
collection.set                           optional sibling archive
```

A native working Set has `kind: "native"`, `format: 1` and `itemFormat: 1`.
It does **not** write a second marketplace file per item. Keep this folder/pack
private. `nfty validate collection --native --json` validates current records and
referenced media; `nfty inspect collection --item 1 --json` inspects one complete
record. Folder and packed readers check the data before exposing it.
The private [NativeItem reader](api/nfty-core/Nfty.Core.Output.NativeItem.md)
can read a standalone record without the source book; the complete Set reader
verifies its context and resources.

## Public exports are a separate projection

A reviewed [export](../publishing/export.md) makes a new recipient-specific package.
Public profiles project only approved text, categorical and typed numeric display
traits and admitted media. A Marketplace package may contain `metadata/`,
`images/`, approved models and a public collection file. It omits `nfty/`,
private schemas/components, DNA, seeds, generation/observed/game rates,
source CookBook and working manifest. Public and sealed exports are not extension
sources. Trusted AssetPack and FullProject are explicit private disclosures.

## metadata/NNNN.json

The public token schema is selected during review. The OpenSea profile can express
art-derived categories and explicitly mapped typed traits. ERC-721 minimal,
ERC-721 + OpenSea, and ERC-1155 profiles have their own positive field allowlists.
The filename depends on the requested token naming and profile; the working
Set's logical numbering is unchanged. For actual sample public bytes see
`samples/Nfty.ItemReader.Sample/data/Marketplace` and
[Private item metadata](../cli/items.md#review-a-public-export).

### Color traits and None

Art-derived traits include Recipe type, selected visual layers, color buckets
and explicit omissions for optional layers. A present colored layer's label
can be Gray (saturation below 0.12) or one of the twelve hue buckets, with
Pale for saturation from 0.12 to 0.35. Hue boundaries are half-open.
An omitted optional layer contributes no authored variant values, though its
art trait can be `None`. A layer outside the selected recipe is not listed.
Exact hue/saturation remain in the private record. Name collisions between a
layer and a generated color trait or between an optional variant and `None`
are refused by validation.

## nfty/NNNN.json

A current native record includes:

| Field | Meaning |
|---|---|
| `format`, `setId`, `setNumber` | Native item contract and stable collection/logical identity. |
| `recipe`, `selection`, `layers`, `absentLayers` | Stable Recipe and ingredient/variant IDs, exact colors, explicit omissions, and visual compatibility fields. |
| `dna`, `seed`, `bookDigest`, `generatorVersion` | Visual identity and authenticated saved-source/run provenance. |
| `canvas`, `visualTraits`, `rarity` | Per-item canvas, visual labels and observed trait shares. |
| `item` | Resolved typed components, schema declarations and optional definition family/revision/digest. |
| `dropRates` | Generation per legal draw before uniqueness; observed count/scope; supplied matching game contexts or explicit unavailable reason. |
| `resources` | Verified relative artifact names and SHA-256 hashes for the item. |

Read the actual example in `samples/Nfty.ItemReader.Sample/data/gpu.json`. One resolved
game definition can have several appearances. The public projection does not require
a source CookBook or a sibling token file. The legacy visual traits are display
fields within this one record, not a second source for typed compatibility.

## models/

Present only when [cooked with models](../app/cooking.md#cook-with-3d-models).
An item can have a GLB, glTF + BIN, or embedded glTF. The record binds the media
names and hashes. A completely transparent final image has no model and its
number is listed as skipped. Export may rename verified model members and adjust
their references to the chosen public profile; numbering watermarks change only
derivative PNGs, not model textures or source media.

## set.json

Holds the collection name and count, stable Set ID, saved CookBook hash, generator
version, observed recipe and trait shares, model configuration (if used),
native format and item format, and verified run lineage. The run list records
each run's start, count, seed, reroll budget, requested recipe/uniqueness policy
and optional game-rate digest. A current Set cannot silently mix incompatible
lineage.

### Canvases of mixed sizes

Each native item has its actual recipe canvas. When the collection includes
mixed recipe sizes, the manifest also records canvas sizes by recipe ID (e.g.
`"canvases": { "chest": "32x32", "tower": "32x64" }`).
A current extension keeps the saved source and earlier media intact in a fresh copy.
It recomputes observed selection counts and rarity in that copy only.

## Historical collections (2.x)

Older dual-metadata working folders contained `metadata/NNNN.json` and
`nfty/NNNN.json` side by side. They remain historical artifacts, not current
native editable Sets. Keep original archives and their matching application
version. Existing gallery protocol downloads and historical sealed reviews
have separate read-only paths. Current working readers, cooking, extension
and reviewed export do not automatically upgrade or fall back to legacy data.
