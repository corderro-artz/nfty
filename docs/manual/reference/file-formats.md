# File formats

nfty's authoring and collection archives are ordinary **ZIP files** with custom extensions. Any
unzip tool can inspect their entries. CookBooks, Recipes, Ingredients, Kitchens and Menus use
`manifest.json`; Sets use `set.json`; sealed exports use `seal.json` and an encrypted payload.
Pictures and glTF models keep their own standard formats.

| Extension | Holds | Contains |
|---|---|---|
| `.cbk` | CookBook | `manifest.json` + `recipes/*.rcp` |
| `.rcp` | Recipe | `manifest.json` + `ingredients/*.igt`. The manifest may carry an optional `canvas` (`{"width":32,"height":48}`): the size of this Recipe's art. Absent, the Recipe follows the book's canvas. |
| `.igt` | Ingredient | `manifest.json` + one PNG per variant + an optional `depth/{variantId}.dep` per variant |
| `.set` | A cooked Set | `set.json` + `images/`, one private `nfty/` record per item, optionally `models/`. Public `metadata/` is a reviewed export, not a current working member. |
| `.ktn` | Kitchen | `manifest.json` only -- an identity, nothing else |
| `.mnu` | Menu | `manifest.json` + art (one atlas PNG, or one PNG per cell) + an optional `depth/{cellKey}.dep` per cell. Each recipe in the manifest may carry the same optional `canvas`. |
| `.tin` | A sealed export | `seal.json` in the clear + an encrypted Set or public review package |

The nesting mirrors the domain: a CookBook archive literally contains Recipe archives, which contain
Ingredient archives, which contain your PNGs.

## The one you cannot read with an unzip tool

A `.tin` is still a ZIP, and `seal.json` inside it is plain text -- deliberately, so a recipient can
be told what they are holding. `payload.bin` beside it holds a package encrypted under a
passphrase, and no tool opens that without the passphrase. It has its own extension rather than
being a `.set` full of ciphertext, because a file whose name says what it is beats one that
announces itself by failing to parse. See
[What sealing does and does not do](../concepts/sealing.md).

## Depth maps

A variant that carries relief for the Rise feature stores it as `depth/{variantId}.dep` beside its
PNG (an `.igt`'s own variant id inside the archive), or `depth/{cellKey}.dep` beside a Menu's art (a
`.mnu`'s cell key). The file is raw bytes, not an image: **width × height × 2 bytes**, row-major with
the top row first and, within a row, left to right -- pixel `(x, y)` lives at byte offset
`(y * width + x) * 2`, **front depth then back depth**, each one byte (0-255).

A variant with no `depth/` entry at all is flat paper -- the same as every pixel in the map reading
zero. An all-zero map is therefore never written; a `depth/` entry, when present, always carries at
least one non-zero byte. An entry whose length disagrees with its variant's (or cell's) width and
height is refused on read, naming the variant or cell, rather than silently misread.

From the command line, `nfty set depth` writes a variant's map from a picture (red front, green back); the built-in demo's relief is authored that way.

## A spritesheet's grid

A spritesheet that nfty writes, or that you set the grid of on the Rise page, carries its grid **inside
the PNG**, as a `tEXt` chunk with the keyword `nfty-grid`. The text is semicolon-separated `key=value`
pairs in a fixed order:

```
cols=8;rows=4;cell=64x64;count=29
```

`count` is how many cells, in reading order, hold a picture; the rest are empty. Numbers are positive
integers, written invariant.

A sheet of a Set whose recipes differ in size adds one more key at the end:

```
cols=8;rows=4;cell=64x96;count=29;anchor=bottom-center
```

The cell is then the largest width by the largest height, and each picture sits in its cell at the
bottom, centered across: offset `((cellW - w) / 2, cellH - h)`, halves rounded down. A sheet whose
pictures are all one size has no `anchor` key, and its pictures fill their cells exactly. A reader ignores keys it does not know, but a missing or malformed number, an empty `anchor`,
or a count past `cols * rows`, makes the whole record count as absent. Other programs skip an
ancillary chunk they do not know, so the sheet is an ordinary picture to them. See
[Rise a spritesheet](../app/spritesheets.md).

## Looking inside one

```bash
cp mybook.cbk mybook.zip
unzip -l mybook.zip
```

## A Kitchen records nothing

A `.ktn` holds only its own name. Which files belong to a Kitchen is worked out by **scanning the
folder it sits in**, every time. Nothing is registered, so nothing can fall out of sync -- move a
file in or out with your file manager and the app agrees immediately.

## The `partialAlpha` flag

Every manifest -- Ingredient, Recipe and CookBook alike -- carries a `partialAlpha` flag. It is a
**listing cache, not authored data**: true when any pixel underneath is neither fully opaque nor
fully transparent (a soft edge), false otherwise. Every writer recomputes it from the actual pixels
before writing, and every reader recomputes it again from what it just decoded -- so a hand-edited
`partialAlpha` in a manifest is silently overwritten rather than trusted. The one deliberate
exception is `ArchivePeek`, which reads manifests only and never decodes a pixel; it hands back
whatever value is stored, on the working assumption that the last write stamped it correctly.

## Versioning

The 3.0 current working contract requires **schemaVersion 4** for CookBooks, Recipes and Ingredients at every level.
This is a breaking change. Earlier files need their matching release. Keep the original
archives and application together. Changing the version number by hand cannot convert a file.
Kitchen markers and Menus have independent version checks.

Version 4 supports optional private item declarations. A Recipe can still specify its own
`canvas`. Omitting it inherits the CookBook default. A native working Set uses `kind`
`native`, `format` 1 and `itemFormat` 1. Its private records live under `nfty/`.
See [Private item metadata](../cli/items.md) before sharing files.

A Menu carries its own schema number, also 3 now, with the same optional `canvas` on each recipe.
A reader that only has the Menu asks `MenuBook.CanvasOf(recipeId)` for a recipe's effective size
(its own canvas, else the Menu's).

!!! note "Editing a manifest by hand"

    It works, and nothing stops you, but the app validates what it reads and will tell you if you
    have produced something it cannot use. Prefer the [authoring commands](cli.md#authoring) if you
    are generating projects programmatically.
