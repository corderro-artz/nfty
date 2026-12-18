# Per-recipe canvas: one CookBook, recipes of different sizes

**Date:** 2026-12-17
**Status:** Design approved; not yet implemented.

## Problem

The CookBook's canvas is the one size every asset in the collection has. A collection whose
items are naturally different sizes (the gacha collection: small charms, mid-size creatures,
tall banners) has to be split into one book per size. The split has nothing to do with how the
author thinks about the collection. It costs one Set per size, one export, one gallery entry, one
rarity table, and one Menu. The odds across the whole collection also stop being expressible,
because a recipe weight only means something against the other recipes in its own book.

The aspect-ratio unlink (`CanvasSizeField` / `AspectLink`) already allows a non-square canvas.
This feature is its neighbour. It does not replace it.

## Goal

A Recipe may state its own canvas. A CookBook whose recipes differ in size cooks **one** Set of
mixed-size assets, with one rarity table, one export, one Menu and one gallery entry.

## Non-goals

- **Resampling, ever.** nfty does not resample (`concepts/no-resizing.md`). Changing a recipe's
  canvas while it holds art is refused, not scaled.
- **Per-ingredient or per-variant sizes.** Every layer of a recipe stays at that recipe's size.
  Compositing is still one canvas per asset, so nothing in `Compositor`/`StackDepth` changes.
- **Backward compatibility in the community gallery.** The author deletes the one existing entry
  and reshares. The gallery gains no compat branch (author ruling, 2026-12-17).
- **A stored "mixed sizes" flag.** Mixed is **derived**: it is true when any recipe's effective
  canvas differs from another's. The same rule applies as for `partialAlpha` and 2D-only: it is
  a property of the data, never a setting that can disagree with it.

## The rule

```
effective canvas(recipe) = recipe.Canvas ?? book.Canvas
```

There is one function for this, `CookBookCanvas.Of(book, recipeId)` (Core, beside
`Dimensions`). No call site works it out inline. Every current `book.Manifest.Canvas` read that
means "the size of this asset" goes through it. The ones that mean "the size a NEW recipe
starts at" keep reading the book.

`CookBookManifest.Canvas` keeps its meaning and its name. It is the **default**: the size a new
recipe starts at, and the size of every recipe that states none. A book where no recipe states a
canvas is exactly today's book.

`Dimensions`' doc claim ("a Set cannot contain two assets of different sizes") is rewritten to:
every asset of one **recipe** has one size.

## Data model and schema

### Archives (`Schema.Current` 2 → 3, `Oldest` stays 2)

- `RecipeManifest` gains `Dimensions? Canvas = null` (JSON `canvas`, omitted when null).
- The field is additive and optional. A v2 archive reads unchanged (absent means the book
  canvas), so `Oldest` stays at 2 and no migration code is written.
- **Why bump anyway**, when the additive rule says no bump is needed: an older build reading a
  v3 book would ignore `canvas` and validate every recipe against the book canvas. It would then
  either refuse valid art with a size message that makes no sense, or, worse, cook a loose
  `.rcp` at the wrong size. CLAUDE.md says a field that changes meaning should make older
  builds refuse. This one changes what the book canvas means, so the bump is the honest
  signal.
- Writers always stamp `Current`. Every rewritten book becomes v3 and its `cookbookSha256`
  changes. That is accepted: `extend` already warns on a hash mismatch and refuses nothing.
- Every writer writes `canvas` only when it is set. A v3 book with no overrides differs from v2
  only in `schemaVersion`.

### Menu (`MenuSchema.Current` 2 → 3, `Oldest` stays 2)

- `MenuRecipe` gains `Dimensions? Canvas = null`. `MenuBook.Canvas` stays as the default.
- `MenuJson` (the hand-rolled netstandard2.1 reader) reads an optional `canvas` object on each
  recipe, with the same shape as the root's.
- `MenuCell` already carries `Width`/`Height`, so no cell format change is needed.

### Set (`set.json`, additive, no bump)

- `SetManifest` gains optional `Canvases`: `{ "<recipeId>": "WxH" }`. It is written **only when
  the Set is mixed** (`JsonIgnore WhenWritingNull`). A single-size Set's `set.json` is
  byte-identical to today's.
- `extend` checks the book's effective canvases against the recorded ones. A recipe whose size
  changed since the Set was cooked is **refused** by `SetWriter.CheckModels`'s sibling,
  `SetWriter.CheckCanvases`. One Set must not hold two sizes for one recipe, and the rarity
  table would merge them silently. The sentence names the recipe and both sizes. A Set with no
  `canvases` block is read as "every recipe at the size of the first image", which is today's
  invariant, so old Sets extend unchanged.

### Community gallery (`CommunitySchema` Oldest = Current = **2**)

- `CommunityEntry.Canvas` (single `CommunityCanvas`) is **replaced** by
  `Canvases: IReadOnlyList<CommunityCanvas>`. It is distinct sizes, sorted (width, then height),
  never empty. A single-size Set has one element.
- Oldest moves to 2, so a v1 entry is refused by name exactly like a too-new one. The author
  deletes their one v1 entry through the existing remove flow and reshares. No v1 reader is kept.
- `tools/gallery/gallerylib.py` gets `SCHEMA = 2`, and the entry parser reads `canvases`
  (a list of `{width, height}`, non-empty, each within `MAX_CANVAS`).
  `tests/gallery_fixtures/index_entries/*` and `index.expected.json` are regenerated at v2. That
  regeneration is deliberate here: it is the gallery's schema change, not a test being
  laundered.

## Validation (`Validator`, `ManifestStructure`, `MenuValidation`)

- `Validator.Validate`: `CheckRecipe(problems, r, CookBookCanvas.Of(book, r.Id))`. Every variant
  check already takes the canvas as a parameter, so only the argument changes.
- A stated recipe canvas must be positive and within `Dimensions.MaxPixels`. The book's default canvas
  is checked for positive sides only (`CheckCookBook`), so the recipe check is the stricter one.
- `Validator.ValidateRecipe` (loose `.rcp`): a recipe that states a canvas validates every
  variant **against it**, with a message saying "the recipe's canvas WxH". A recipe that states
  none keeps `CheckUniformSize` (all variants equal). Its message stops saying "match the
  CookBook canvas" and says "match each other", because a loose recipe has no book.
- **Adding a recipe to a book** (`add recipe`, Explorer Import, Kitchen pull-in): a recipe
  carrying a canvas keeps it. A recipe carrying none but whose art is not the book canvas used
  to be refused. Now it is **adopted at its art's size**: the importer stamps `Canvas` from
  `CheckUniformSize`'s common size, so a loose part of any size joins a book without a picture
  being touched. This is the "seamless" half of the feature. Where the art equals the book
  canvas, nothing is stamped (null), which keeps the book override-free.
- `ManifestStructure`: the recipe case accepts an optional `canvas` with the same `Present`
  checks as the book's.
- `MenuValidation`: a cell's size is checked against **its recipe's** effective canvas, not
  `book.Canvas`. A cell shared by two recipes of different sizes cannot occur, because
  ingredients nest per recipe and content-hash dedup only merges identical pixels, which have
  one size. The validator still refuses it by name if a hand-built Menu claims otherwise.
- Not validated: whether a book is mixed. Mixed is legal.

## Engine (Core / Ticket / Model)

| Area | Change |
|---|---|
| `Generator` (parallel `Generate` and the `Stream` oracle, lines ~70 and ~288) | `Render(CookBookCanvas.Of(book, ticket.RecipeId), ...)`. The roll is untouched. |
| `Ticketer` / DNA / `UniqueSpace` / `SelectionOdds` / `RarityCalculator` / RNG | **No change.** Size is not part of a roll. The recipe id is already in every DNA, so two recipes at different sizes can never collide. `TicketFreezeTests` is unaffected. |
| `MenuProjection` | Projects `recipe.Manifest.Canvas` onto `MenuRecipe.Canvas`. |
| `MenuRenderer` (line ~81) | `Compositor.Composite(effective canvas of the rolled recipe, ...)`. |
| `MenuWriter` atlas | Grid slot = the **largest** cell width × the largest cell height. Each cell is written at its own size at the slot's top-left, and its `MenuCell` rect keeps its own `Width`/`Height` (the reader already crops by rect, so atlas and loose modes still share one code path). `CheckAtlasFits` receives the max slot; its doc stops saying "the book's canvas width". A single-size book packs byte-identically to today. Loose mode: no change. |
| `StackRoll.ForRecipe` / `StackPreview` | Take the recipe's effective canvas. `StackRoll` builds its throwaway `MenuBook` as today. |
| `IngredientDraft` / `ValueMap.ForCanvas` / `ColorMap.ForCanvas` | Callers pass the recipe's canvas. Docs say "the recipe's canvas". |
| `CookBookEdits` | `UpsertRecipe` keeps a recipe's `Canvas`. New `SetRecipeCanvas(book, recipeId, Dimensions?)` is **refused** when any variant of the recipe would mismatch. That covers both directions: null (back to the book default) is allowed only when the art already equals the book canvas. An empty recipe changes freely. |
| Book default canvas | Stays fixed after creation, as today (no edit exists in Core, CLI or the Book settings card). Out of scope here; if it is ever added, it must refuse while any recipe that states no canvas holds art. |
| `Nfty.Model` (`Riser`, `StackDepth`, `FaceAtlas`, `ModelWriter`, `SetModeler`) | **No change.** Everything is per asset. A bigger canvas gives a bigger model at the same `VoxelSize`, which is correct because pixels are voxels. `BottomCenter` pivot keeps every model standing on one floor. |
| `NumberStamp` / watermark | **No change.** Per image. |
| `VoxelReport`, `KitchenReport`, `CollectionReport` | `CollectionReport` prints a per-recipe size column when mixed and the single size line when not. `SetReport` prints the `canvases` block. |

## Set, export, spritesheet

### Spritesheet (`SpriteSheet`, `SheetGrid`, `SetExporter.SheetLayoutFor`)

- **Cell = max width × max height over the Set** (from `set.json` `canvases` when present, else
  one header read as today). Cell `n` is still asset `n + 1`: addressability survives, which
  is what makes the sheet a sheet.
- Each asset is drawn at an **anchor** inside its cell. Default **`bottom-center`**: the same
  point the model pivot uses, so a sheet of mixed-height creatures stands them on one floor
  line, which is what a sprite engine expects. Offset =
  `((cellW - w) / 2, cellH - h)`, integer division, left-biased. That is deterministic and
  stated in one function.
- `nfty-grid` gains an `anchor=bottom-center` key, written **only when the sheet is mixed**. The
  parser is already lenient on keys, so an older reader slices a mixed sheet into correctly
  addressed (padded) cells. A single-size sheet's chunk is byte-identical.
- `SheetGrid.Detect` is unaffected: it finds the max cell, because padding is transparent.
- The pixel ceilings (16,384 a side, area) apply to the max cell. A mixed Set whose largest
  recipe dwarfs the rest pays for it in sheet area, and the refusal names the numbers as today.
- `ExportPlan.SpriteSheet` describes the grid as `cell WxH (largest), anchor bottom-center` when
  mixed.

### Export, marketplace, models

- No other change. Every file is per asset. `collection.json`'s image is author-chosen.

## Community gallery (Core + tools)

| Piece | Change |
|---|---|
| `ShareCheck.Judge` | Stops refusing a second size. Each image is checked against **its recipe's** size from `set.json` `canvases` (or against the first image when there is no block). Each distinct size must be ≤ `MaxCanvas` (512). `ImageWrongSize` stays and now means "differs from its recipe's recorded size". |
| `ShareFacts` | `Width`/`Height` → `Canvases` (distinct, sorted). |
| `CommunityShare` | Builds `CommunityEntry.Canvases`. The README line becomes `N assets, 32 x 32` or `N assets, 3 sizes (16 x 16 to 64 x 96)`. Both are worded in `ShareRules`, so C# and Python agree. |
| `CommunityPreview` | Uses the ordinary mixed sheet (max cell, bottom-center). `CellCount` takes the max cell. `Check(png, canvases)` compares the grid cell with the max of the entry's canvases. |
| `CommunityDownload` | Compares facts' `Canvases` with the entry's list (set equality). |
| `CommunitySearch` | No change (it does not search size). |
| `tools/gallery/check.py` | `_compare` compares lists. `_check_preview` requires the cell = max canvas. `test_gallery.py` and the fixtures move to v2. The sentences stay tested equal to `ShareRules`. |
| `nfty-gallery` repo | Receives the updated `tools/gallery/repo` copy as part of the release. The author removes the v1 entry **before** the new Action goes live, so the index never holds an entry the Action refuses. |

## CLI

| Command | Change |
|---|---|
| `new recipe` | The manifest JSON may carry `canvas`. Validation as above. |
| `new cookbook` | No change (recipes bring their canvas). |
| `add recipe` | Adopts a canvas-less recipe at its art's size (the stamp rule above) and prints `(adopted at WxH)` when it stamps one. |
| `set recipe` | New `--canvas WxH` / `--canvas default`. It uses `CookBookEdits.SetRecipeCanvas` and is refused with art present. |
| `inspect` `.cbk` | Header prints `(WxH)` when uniform and `(default WxH, mixed: 3 sizes)` when mixed. Each recipe row gains its size when mixed. `.rcp`: prints the stated canvas or `canvas: from book`. `.mnu`: same per recipe. Set: prints `canvases`. |
| `preview .rcp` / `model .rcp` | Use the stated canvas when there is one, else today's `CanvasOf(recipe)`. Still no `--canvas` flag. |
| `generate` / `extend` / `serve` / `menu` | No new options; they inherit through Core. `extend` prints `CheckCanvases`' refusal. |
| `export --sheet` / `sheet grid` | `sheet grid` reads and writes `anchor`. `--anchor` is **not** added in v1 of this feature (see open decisions). |
| `share check` | Inherits `ShareCheck`. |

## GUI

| Screen | Change |
|---|---|
| **New Recipe wizard** (`NewRecipeViewModel`) | Gains a `CanvasSizeField` (the same control the other wizards use, with link toggle), pre-filled with the book default. It sits in the split card's second column under a muted line: `Book default 32 × 32`. Leaving it at the default writes null. Measured against `ModalFitTests` at 1067×526. |
| **Recipe pane** (`RecipeDetailViewModel`) | Hero carries a size chip (`32 × 48`, muted `default` suffix when inherited). The blank frame (line ~758) uses the recipe canvas. A "Change size…" action is enabled only on an empty recipe, with the reason on the tooltip otherwise ("Remove the layers first: nfty never resizes art"). |
| **CookBook card** (`CookBookDetailViewModel`) | `CanvasText` → `32 × 32` or `3 sizes`, with each size per recipe on the tooltip. The recipe table gains no column: the size is on the recipe pane, and the card stays within its measured page. |
| **Book settings card** | Shows the default canvas read-only ("Default canvas 32 × 32 · new recipes start at this size"); it is not editable, as today. |
| **Explorer** add ingredient / import image / import recipe | `result.Build(...)`, `ImportImageViewModel(...)` and the wrong-size check use the **target recipe's** canvas. Import recipe adopts per the stamp rule and says so in the status line. |
| **Ingredient editor** (`IngredientEditorViewModel`, `.References`) | `BuildDraft` / brush ceiling / import check use the recipe's canvas. The Kitchen section (FROM THE KITCHEN) lists a loose `.igt` whose art is another size than the recipe's, or of mixed sizes, as **unavailable** (dimmed, size on the row, not a Tab stop): nfty never resizes, so it cannot line up. Offering it anchored bottom-center is deferred; see `BACKLOG.md`. |
| **Rise** (`RecipeRiseSource`) | Lines ~127, 242, 429, 579 use the recipe canvas. |
| **Kitchen shelf / Landing recents** (`KitchenShelfViewModel` ~285, `LandingViewModel` ~465) | `N recipes · WxH` or `N recipes · mixed sizes`. This reads from `ArchivePeek` manifests, so it costs nothing. |
| **Set browser** (tiles, rail, inspector) | Tiles keep a fixed square. Art is drawn **fit to the tile at a common scale**: the largest canvas fills the tile, and smaller assets show smaller, bottom-anchored. Relative size is information, so the browser shows it. Nearest-neighbour as always. The rail preview does the same. The inspector shows each asset at its own integer zoom. The rail gains a `size` fact when mixed. |
| **Viewer** (`GalleryBuilder`, `BookSubjects`) | CANVAS fact lists sizes. `BookSubjects` renders each recipe at its own canvas, not `any` variant's. |
| **Share dialog** | The CANVAS limit row checks every distinct size against 512 and names the first one over. |
| **Community tiles / detail** | `32 × 32` or `3 sizes`, with the list on the tooltip. |
| **Validity dialog** | Wording "canvas sizes" → "recipe canvas sizes". |
| **Quick reference** (`HelpCatalog` ~197) | "CookBook holds the default canvas; each recipe may set its own." |

## Docs and project notes

- `docs/manual`:
  - `concepts/no-resizing.md`: one canvas per **recipe**.
  - `concepts/vocabulary.md` and both glossaries: CookBook "default canvas", Recipe "canvas".
  - `get-started/first-collection*.md`: one sentence.
  - `app/explorer.md`: Recipe pane size chip.
  - `app/ingredient-editor.md` and `app/import-art.md`: "the recipe's canvas".
  - `reference/cli.md`: `set recipe --canvas`; inspect output.
  - Formats reference: `canvas` on `.rcp`, Menu recipe `canvas`, `set.json` `canvases`, `nfty-grid` `anchor`.
  - `publishing/share-to-the-gallery.md` and `app/community.md`: sizes list.
  - FAQ: "Can one collection mix sizes?"
- API pages: regenerate with `python tools/api-docs/build.py` and commit.
- CLAUDE.md:
  - Rewrite "CookBook canvas — single source of truth for dims" to the effective-canvas rule.
  - Domain table: CookBook "default canvas"; Recipe "canvas (optional)".
  - Spritesheet paragraph: max cell + `anchor`.
  - Schema paragraph: v3 = `recipe.canvas`, why bumped.
  - Gallery: CommunitySchema 2.
- The `nfty-cookbooks` skill (author's, outside repo): drop "group by canvas into separate
  books". One book per collection now.

## Tests

Follows house style: in-memory fixtures, exact-pixel, round-trip, no golden images.

- **Round trip:** a `.rcp`/`.cbk` with and without `canvas`. A v2 archive (existing
  `tests/fixtures/`) still reads, with `Canvas` null. Existing fixtures are **not** regenerated.
  A new `tests/fixtures/v3/` mixed-size book is added **beside** them (README updated).
- **Determinism:** a book with no overrides cooks byte-identically before and after (same
  seed: images, `set.json`, `metadata/`). A mixed book cooks each asset at its recipe's size
  (exact-pixel on 2×2 vs 3×1 fills).
- **Validator:** variant vs recipe canvas; recipe canvas non-positive/over `MaxPixels`; loose
  `.rcp` with stated canvas; adoption stamp on add.
- **`CookBookEdits.SetRecipeCanvas`:** refused with art, free when empty, null allowed only
  when the art equals the default.
- **Menu:** projection carries the canvas; atlas max-slot packing; per-cell rects; the renderer
  composites at the recipe size; `MenuJson` reads `canvas`; a single-size Menu is byte-identical
  (pinned); `Nfty.Ticket.NetStandard.Tests` covers the reader.
- **Spritesheet:** a mixed sheet places a 2×2 asset in a 3×4 cell at the exact bottom-center
  offset (pixel read); `anchor` is written only when mixed; a single-size sheet's chunk is
  unchanged; `SheetGrid.Parse` accepts and ignores unknown keys.
- **Set:** `canvases` written only when mixed; `extend` refuses a recipe whose size changed;
  an old Set with no block extends as today.
- **Gallery:** `ShareCheck` accepts mixed and refuses a size > 512 and an image off its recipe's
  size; v1 entry refused by name; the Python sentences are equal to `ShareRules`;
  `check.py` preview rule.
- **GUI:**
  - Wizard field present and saveable at default.
  - Recipe pane chip.
  - Set browser common-scale tile measured off the frame.
  - `ModalFitTests` / `MinimumWindowFitTests` sweeps stay green.
  - Capture `VisualCapture` frames for the wizard, recipe pane and Set browser with a mixed
    fixture, then **look**.
- **Demo:** the demo stays single-size. `build-demo.py --check` drifts only in `schemaVersion`,
  so the demo is rebuilt once and `DemoCookBookTests` is re-run. `7,155,000` is unchanged.

## Order of work

1. Core model + schema bump + `CookBookCanvas.Of` + Validator + round-trip/determinism tests.
2. Generator + StackRoll/Preview + `CookBookEdits` + CLI authoring/inspect.
3. Menu (Ticket + MenuWriter/Renderer), netstandard tests.
4. Set `canvases` + extend guard + spritesheet/`SheetGrid` anchor.
5. Gallery (Core + Python, schema 2). Then the author deletes the v1 entry, deploys the gallery
   repo, and reshares.
6. GUI: wizard, recipe pane, card, editor/Explorer/Rise call sites, Set browser, viewer,
   share/community.
7. Docs, CLAUDE.md, API pages, demo rebuild, full suite, capture.

## Open decisions (recommendations)

1. **Spritesheet anchor: `bottom-center`, fixed.** It matches the model pivot and how sprite
   engines stand characters. `--anchor`/a dialog choice can come later if someone asks; it
   would be one more key value, not a format change. *Recommended: ship fixed.*
2. **Set browser thumbnail scale: common scale** (largest fills the tile), not fit-each-to-tile.
   Fit-each makes a 16px charm and a 64px banner the same size, which hides the one thing a
   mixed collection is about. *Recommended: common scale; inspector at per-asset integer zoom.*
3. **Merging books that are already split (the gacha collection).** Not a feature: the author
   imports each book's recipes into one book through Import recipe (the adoption stamp makes
   that one action per recipe) and re-weights. The weights must be re-thought, because they were
   relative within each old book; the import does not try to convert them. *Recommended: a
   manual FAQ entry describing the steps; no merge command.*
