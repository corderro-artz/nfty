# Command reference

Every command and option of the nfty command line, as `nfty <command> --help` defines them. For
task-oriented guides see [The command line](../cli/index.md). This page writes the program as `nfty`;
see [Running it](../cli/index.md#running-it).

```text
nfty [command] [options]
```

## Global options

Every command accepts these.

| Option | Does |
|---|---|
| `--threads <n\|max>` | Worker threads for heavy work. `max` (or `0`) uses every logical processor. Default: two thirds of them; `NFTY_THREADS` sets it when this is absent. A count above the machine's runs at the machine's and says so. The count never changes what is written. |
| `--verbose` | On error, print the full stack trace as well as the message. |
| `-h`, `-?`, `--help` | Show help for the command. |
| `--version` | Print the version (top level only). |

A failed command prints one sentence on stderr and exits `1`.

## Commands at a glance

| Command | Does |
|---|---|
| [`demo`](#demo) | Write the built-in demo CookBook. |
| [`inspect`](#inspect) | Print what any nfty file or Set holds. |
| [`validate`](#validate) | Report every problem in a CookBook, Recipe or Ingredient. |
| [`stats`](#stats) | The odds a CookBook's weights imply, and its unique DNA space. |
| [`preview`](#preview) | Render one variant, or a rolled Recipe, as a PNG. |
| [`model`](#model) | Rise an asset into a 3D model. |
| [`generate`](#generate) | Cook a new Set. |
| [`extend`](#extend) | Grow an existing Set. |
| [`menu`](#menu) | Write a `.mnu` Menu from a CookBook. |
| [`serve`](#serve) | Roll or render one asset from a Menu. |
| [`export`](#export) | Publish a cooked Set: presets, marketplace metadata, upload, seal. |
| [`ipfs status`](#ipfs-status) | Check the IPFS service an upload would use. |
| [`share check`](#share-check) | Check a Set against the community gallery's rules. |
| [`sheet grid`](#sheet-grid) | Read or set the grid a spritesheet carries. |
| [`new`](#new) | Create an `.igt`, `.rcp`, `.cbk` or `.ktn`. |
| [`add`](#add) | Add a variant, layer, Recipe or rule to an archive. |
| [`move`](#move) | Move a layer in its stack, or a Recipe in its listing. |
| [`remove`](#remove) | Remove a rule, layer, variant or Recipe. |
| [`set`](#set) | Change weights, chances, depth, book metadata; snap soft edges. |

Options that belong to another form of a command, or that depend on an option you did not give, are
**refused**, not ignored.

## Native items

See [Private item metadata](../cli/items.md) for a complete example.
Current cooking and publication use the native item contract by default. `--native` explicitly requests that same contract, not a second writer. `--json` requests structured output; keep native results private.

| Operation | Options |
|---|---|
| `inspect` | `--metadata` returns the editable batch. Use `--selection FILE` or `--ticket FILE` with `--explain` for an exact trace. Use `--item N` for a native Set. |
| `set metadata ARCHIVE` | `--from BATCH` or `--target OWNER` with `--from BLOCK` or `--clear`. Optional `--out PATH`, `--dry-run`. |
| `validate`, `stats` | `--native` for a supported native input. Stats also accepts `--item N` or an exact `--selection` or `--ticket`. |
| `preview` | `--selection FILE` or `--ticket FILE`, separate `--out PNG` and `--resolved JSON` paths. Exact selection/inspect/stats/preview accept `--forced-recipe` to use the pinned-recipe roll policy. |
| `generate`, `extend` | Optional `--rates FILE`, `--pack`. Use `--set-id ID` when generating and `--out NEW_FOLDER` when adding items. No in-place extension. |
| `export` | `--native`, `--item N`, `--profile` or `--policy FILE`, `--cover-item N`, `--dry-run` then `--approve DIGEST`. For reusable parts use `--recipe ID` and optionally `--ingredient ID`. |
| `add ingredient`, `add recipe` | Portable import to a new `--out FILE.cbk`. Review with `--dry-run`; approve each missing ID using `--approve-schema ID` and the exact `--approve-import DIGEST`. |

## Reading

### demo

```text
nfty demo [<directory>] [--force]
```

Writes `ChestDemo.cbk` into the folder (default `.`, created if missing). The archive is inside the
program, so this needs nothing else.

| Option | Does |
|---|---|
| `--force` | Overwrite an existing `ChestDemo.cbk`. Without it an existing copy is left untouched. |

### inspect

```text
nfty inspect <file> [--voxel] [--key <source>]
```

`<file>`: a `.cbk`, `.rcp`, `.igt`, `.ktn`, `.mnu`, `.set` or `.tin`, a cooked Set folder, or an upload
bundle folder. Prints the tree with every part's `[id]`, rules with their positions, absent chances and
the book's palette; a CookBook whose Recipes differ in size prints `(default WxH, mixed: N sizes)` and
each Recipe's own size (`canvas=WxH`), a loose `.rcp` prints its stated `canvas:` or `canvas: from book`,
and a `.mnu` follows the same rule per Recipe; for a Set, what the run produced (seed, CookBook hash, uniqueness mode, models,
observed trait shares); for a `.tin`, its header, and with a key, its contents.

| Option | Does |
|---|---|
| `--voxel` | Also list every variant with partly transparent pixels. Scans every image. Refused on a Kitchen or a Set. |
| `--key <source>` | Passphrase for a `.tin`. See [sources](#where-a-secret-comes-from). |

### validate

```text
nfty validate <file>
```

`<file>` can be a current authoring archive, current native Set or item, or a public token specified with `--profile`. Authoring validation prints `OK — no problems.` and exits `0`, or prints every problem
on stderr and exits `1`. A loose `.rcp` or `.igt` is checked for everything that needs no canvas.

### stats

```text
nfty stats <cookbook>
```

Each Recipe's share, every variant's overall share by Recipe (with `<Layer> Color` and `None` rows),
each optional layer's chance, and the unique DNA space, all predicted from the weights.

### preview

```text
nfty preview <file.igt> --variant <id> [--color <spec>] [--model hsv|hsl] [--out <png>]
nfty preview <file.rcp> [--seed <text>] [--only a,b] [--with <igt>] [--with-variant <id>] [--out <png>]
```

| Option | Form | Does |
|---|---|---|
| `--out <png>` | both | Output path. Default `preview.png`. |
| `--variant <id>` | `.igt` | The variant to render. Required. |
| `--color <spec>` | `.igt` | The [color spec](color-specs.md) for a Dynamic or Static layer. Required for those; omit for Custom. |
| `--model hsv\|hsl` | `.igt` | Preview as if the layer used the other color model. |
| `--seed <text>` | `.rcp` | The roll. Default `nfty`. |
| `--only <ids>` | `.rcp` | Draw only these layers, at their real depths. The whole Recipe is still rolled. |
| `--with <igt>` | `.rcp` | Composite a loose layer on top. Must match the canvas. |

A `.rcp` that states its own canvas previews at it; one that states none previews at the size its art
shares. There is no `--canvas` option on `preview`.
| `--with-variant <id>` | `.rcp` | Which variant of `--with`. Default: its highest-weight one. |

### model

```text
nfty model <input> --out <file> [options]
```

`<input>`: a `.png`, an `.igt` with `--variant`, or a `.rcp` with `--seed`. Every fully opaque pixel
becomes a column of voxels. A partly transparent pixel is refused by name.

| Option | Does |
|---|---|
| `--out <file>` | The model to write. Required. `.glb` for `glb`, `.gltf` for the others. |
| `--variant <id>` | The `.igt` variant to rise (its stored depth is used). Refused for a `.png`. |
| `--seed <text>` | Roll the `.rcp` and rise the whole stack. Required for, and only for, an `.rcp`. |
| `--front <n>` / `--back <n>` | Fill-all depth, 0 to 255, replacing stored depth. Both or neither; not on an `.rcp`. |
| `--format` | `glb` (default), `gltf` (plus a `.bin`), `gltf-embedded`. |
| `--pivot` | `bottom-center` (default), `center`, `min-corner`. |
| `--voxel-size` | World units per pixel, 0.001 to 1000. Default 1. |

## Cooking

### generate

```text
nfty generate <cookbook> --count <n> --out <dir> [options]
```

| Option | Does |
|---|---|
| `--count <n>` | How many assets. Required. |
| `--out <dir>` | New output folder, required; the parent must exist. |
| `--seed <text>` | Default `nfty`. Same book and seed give byte-identical output. |
| `--pack` | Also write its sibling `.set`; neither path may exist. |
| `--recipe <id>` | Roll only this Recipe. |
| `--unlimited` | Allow repeats: no unique-DNA requirement; identity is the token number. Rules still apply. |
| `--max-rerolls <n>` | Per-asset reroll budget. Default 10000. |
| `--models` | Also write `models/`. Refused, with nothing written, for a book with partial alpha. |
| `--model-format` | With `--models`: `glb` (default), `gltf`, `gltf-embedded`. |
| `--pivot`, `--voxel-size` | With `--models`: as for [`model`](#model). |

### extend

```text
nfty extend <cookbook> <set-dir-or-pack> --to <n> --out <new-folder> [options]
```

Checks the original current Set and its matching saved CookBook. Adds only the
number required to attain the target total, preserving original item identities,
seeds, exact selections and media. Recomputes observed counts and rarity in a new
copy. A target already met writes nothing. Historical/public/sealed sources and
changed source hash or run policy are refused.

| Option | Does |
|---|---|
| `--to <n>` | Required target total. |
| `--out <dir>` | New destination, required when adding items. |
| `--seed <text>` | New draw seed; default `nfty-extend`. |
| `--rates <file>` | Original game-rate table if one was used. |
| `--unlimited` / `--max-rerolls <n>` | Must not change the recorded policy. |
| `--pack` | Also make a new sibling pack. |
| `--json` | Versioned result. |

## Menus

### menu

```text
nfty menu <cookbook> --out <file.mnu> [--art atlas|loose]
```

| Option | Does |
|---|---|
| `--out` | The Menu to write. Required. |
| `--art` | `atlas` (default): every distinct image in one PNG. `loose`: one PNG per variant. |

### serve

```text
nfty serve <menu> (--seed <text> | --ticket "<wire>") --out <png> [--max-rerolls <n>]
```

| Option | Does |
|---|---|
| `--seed <text>` | Roll a fresh asset, the same roll `generate` makes first for that seed. |
| `--ticket "<wire>"` | Render an already-rolled ticket. Its DNA is checked first. Quote it: it contains `\|`. |
| `--out <png>` | Output PNG. Required. |
| `--max-rerolls <n>` | With `--seed` only. Default 10000. |

Exactly one of `--seed` and `--ticket`. Prints the DNA and Recipe.

## Publishing

### export

```text
nfty export <set> --out <new-path> --preset <name> --dry-run --json [options]
nfty export <set> --out <new-path> --preset <name> --approve <disclosureDigest> [same options]
```

Review then approve exactly the same request. The dry run lists every admitted
member's name, length and hash, selected public token previews (up to ten) and the
disclosure digest. A destination, option or source-byte change requires another
review. A current working folder, `set.json`, packed `.set` or supported detached
item is the source. No in-place overwrite or sealed/historical/public source
fallback.

| Option | Does |
|---|---|
| `--preset` | `marketplace`, `public-asset-pack`, `assetpack`, `fullproject`, `sealedcritique`, `standalone`, `game-pack`, `images-only`, `models-only`, `sprite-sheet`, `art-only`. Choose the intended disclosure. |
| `--item N` | One logical Set item (one-based). |
| `--book <cbk>` | Only for FullProject; explicitly selected exact saved-source match. |
| `--folder` / `--pack` | Exact folder or archive path; archive is default. A seal requires `.tin`. |
| `--profile` | `openSea`, `erc721`, `erc721OpenSea` or `erc1155`. |
| `--policy FILE` | Complete public profile JSON instead of separate profile/naming/link options. |
| `--models` / `--no-models` | Require or omit models where the selected package permits it. |
| `--art-only` | Visual delivery, images plus available models only. |
| `--sheet` / `--sheet-cols N` / `--sheet-rows N` | Local public image-bearing package only; grid sizes need `--sheet`. |
| `--watermark` / `--watermark-corner` | Derivative PNG logical-number stamp; top-left, top-right, bottom-left or bottom-right. Local public image-bearing exports only. |
| `--seal` / `--key SOURCE` / `--note TEXT` | Sealed public critique, passphrase source and optional cleartext note. No sheet or private working records. |
| `--rates FILE` | Revised supplied game rate table for a new private GamePack. |
| `--dry-run` / `--approve DIGEST` | Mutually exclusive review and commit. |

**Public profile options**

| Option | Does |
|---|---|
| `--image-base-uri` / `--model-base-uri` | Approved absolute URI prefix ending in `/` for images or admitted models. |
| `--token-names padded\|token-id` | Working-style padded names, or decimal token-ID filenames. Explicit Marketplace defaults to token IDs; untouched default profile is padded. |
| `--start-id 0\|1` | Token numbering origin, default 1. |
| `--external-url` | Token website prefix. |
| `--collection` / `--no-collection` | Public collection record where allowed. |
| `--external-link` / `--cover-item N` | Collection website and logical cover item. |
| `--royalty` / `--fee-recipient` | Positive royalty requires recipient; percent 0–100, receiver 0x plus 40 hexadecimal digits. |

Legacy content switches cannot override a package's privacy and validation boundaries.
Unsupported combinations are refused rather than silently discarded.

**Upload**

Marketplace `--upload` reviews the public projection before any pins. Then the
approved operation pins admitted images/models, substitutes acquired CIDs, pins
public metadata and returns the addresses. Use `--api URL` or `--pinata` with the
named `--pinata-key SOURCE`. A sheet or watermark needs a separate local export;
do not supply explicit URI bases for integrated upload.

**Portable extraction**

For a CookBook source, `nfty export book.cbk --recipe ID [--ingredient ID] --out part.rcp`
(or `part.igt` for an ingredient) writes a new reusable part with schema closure.
`--dry-run` previews the extraction. This is not Set publication.

### ipfs status

```text
nfty ipfs status [--api <url>] [--pinata --pinata-key <source>]
```

Prints the provider and a one-line state (`connected · kubo 0.29.0`, `not reachable`, `key refused`),
and exits `1` when the service cannot be reached.

### share check

```text
nfty share check <file.set> [--json]
```

Runs the check the app's **Share…** card and the gallery's Action run: canvas, asset count, size,
archive safety, sealed or not, and the preview. Prints each problem on its own line and exits `1`, or
prints `ok: <assets> assets · <w> x <h>` and exits `0`. `--json` prints the facts (problems, assets,
canvas, fingerprint, file hash) instead, with the same exit code. Limits are in
[the community gallery](../app/community.md#limits).

### sheet grid

```text
nfty sheet grid <png> [--cols <n> --rows <n> | --cell <WxH> | --clear]
```

With no options, prints the embedded grid (or none) and the one detected from the pixels. `--cols`
with `--rows`, or `--cell` (`64x64`), writes a grid into the file keeping every pixel; `--clear` removes
it.

### Where a secret comes from

`--key` (a passphrase) and `--pinata-key` (a Pinata JWT) never take the secret itself. They name its
source:

| Source | Reads |
|---|---|
| `env:NAME` | An environment variable. Usual for CI. Inherited by child processes; readable from `/proc` by the same user on Linux. |
| `file:PATH` | The first line of a file (trailing newline dropped). The file can be mode 600. |
| `stdin` | One line from standard input. Leaves nothing behind. |
| `prompt` | Asks at the terminal without echo. The default when the option is omitted. |

An unprefixed value is an error: `--key hunter2` is refused rather than putting your secret in the
process list, shell history and CI logs. There is deliberately no `--passphrase`.

```bash
printf '%s' "$PASS" | nfty export ./set --out ./review.tin --preset sealedcritique --approve "$DIGEST" --key stdin
```

## Authoring

Every authoring command validates its result and replaces the file atomically. Files resolve by id:
variant `glow` is `glow.png`, layer `aura` is `aura.igt`, Recipe `cat` is `cat.rcp`. See
[Build a project from a script](../cli/build-a-project.md) for the manifest formats.

### new

| Command | Options |
|---|---|
| `nfty new ingredient <out.igt>` | `--manifest <json>` and `--images <dir>` (required); `--keep-profile` keeps a picture's non-sRGB color profile instead of converting. |
| `nfty new recipe <out.rcp>` | `--manifest <json>` and `--ingredients <dir>` (required). The manifest may carry a `canvas` (`{"width":32,"height":48}`); every variant must then match it. |
| `nfty new cookbook <out.cbk>` | `--manifest <json>` and `--recipes <dir>` (required); `--force` writes despite validation problems. |
| `nfty new kitchen <out.ktn>` | `--name <text>` (default: the file name). Its folder becomes the workspace. |

### add

| Command | Options |
|---|---|
| `nfty add variant <igt>` | `--id`, `--weight` (0 or more) and `--image <png>` (required); `--name`; `--keep-profile`. |
| `nfty add ingredient <rcp>` | `--igt <file>` (required); `--index <n>`, the 0-based position (default: the top). |
| `nfty add recipe <cbk>` | `--rcp <file>` and `--weight` (required); `--force`. A Recipe that states no canvas and whose art is not the book's size joins at its art's size, and the command prints `adopted at WxH`. |
| `nfty add rule <rcp>` | `--type exclude\|require`, `--when layer:variant`, `--then layer:variant` (repeat for more targets). *Exclude*: none of the targets with the trigger. *Require*: all of them. |

### move

| Command | Options |
|---|---|
| `nfty move ingredient <rcp>` | `--id` and one of `--to <depth>` (1 is the bottom; past the top clamps), `--up` (toward the front), `--down`. |
| `nfty move recipe <cbk>` | `--id` and `--to <position>` (1-based). Listing only; the same seed cooks the same Set. |

### remove

| Command | Options |
|---|---|
| `nfty remove rule <rcp>` | `--at <n>`, 1-based as `inspect` lists. Later rules shift down. |
| `nfty remove ingredient <cbk\|rcp>` | `--id`; `--recipe` required on a `.cbk`, refused on a `.rcp`. Also drops its absent chance and every rule naming it. |
| `nfty remove variant <cbk\|igt>` | `--id`; `--recipe` and `--ingredient` on a `.cbk`. A layer's last variant is refused. |
| `nfty remove recipe <cbk>` | `--id`. Also drops its weight. |

### set

| Command | Options |
|---|---|
| `nfty set variant <igt\|cbk>` | `--id`, `--weight` (above zero); `--recipe` and `--ingredient` on a `.cbk`. |
| `nfty set recipe <cbk>` | `--id`, and at least one of `--weight` (`0` shelves the Recipe) and `--canvas <WxH\|default>`. `--canvas` is refused while the Recipe holds art of another size: nfty never resizes art. `default` returns it to the book's canvas, and is allowed only when its art already is that size. |
| `nfty set chance <rcp>` | `--id`, `--absent <percent>`. `0` always present, `100` never. |
| `nfty set cookbook <cbk>` | At least one of `--name`, `--collection-name`, `--symbol`, `--description`, `--target-supply <n\|none>`. |
| `nfty set depth <igt>` | `--variant`, `--map <png>`: red front, green back, 0 to 255; same size as the variant; all zero clears. |
| `nfty set voxel-ready <cbk>` | Snap partial alpha: 50% or more becomes solid, less becomes clear. `--dry-run` lists and writes nothing. |

## Environment variables

| Variable | Does |
|---|---|
| `NFTY_THREADS` | Thread count (`n` or `max`) when `--threads` is absent. |
| `NFTY_PERF` | `1` enables the built-in timing scopes for embedding code. Never changes output. |
