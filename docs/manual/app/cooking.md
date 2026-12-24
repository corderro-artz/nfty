# Cook a Set

Cooking rolls a CookBook into a **Set**: a folder of finished, numbered assets with their metadata.
The same dialog adds assets to a verified current Set in a separate new copy. Ordinary art requires no gameplay fields.

**Before you start:** the book must be valid. The CookBook panel's **status** chip says so; click it
to see any problems. The lock does not need to be open.

## Cook a new Set

1. Select the CookBook in the Explorer and click **Cook Set**.

    ![The Cook dialog: count, seed, recipe, packing, repeats, folder naming and 3D models](../images/cook-dialog-light.png#only-light)
    ![The Cook dialog: count, seed, recipe, packing, repeats, folder naming and 3D models](../images/cook-dialog-dark.png#only-dark)

2. Fill in the options:

    | Option | Means |
    |---|---|
    | **COUNT** | How many assets to make. |
    | **SEED** | Any word. Arrives with a random one; the die rolls another. The same book, seed and options cook the same collection. |
    | **RECIPE** | Every Recipe by its weight (the default), or one Recipe only. |
    | **Pack into a single .set** | Also write a sibling `.set` archive beside the new folder. |
    | **Allow repeats** | Accept repeated DNA, removing the uniqueness limit. Rules and bounded retries still apply; identity becomes the token number. See [Allowing repeats](../concepts/uniqueness.md#allowing-repeats). |
    | **Name after CookBook** | Use a book-named child instead of `items`. Off by default. The name uses lowercase letters, numbers and hyphens: **Chests Demo** becomes `chests-demo`. Hover over the option to preview the folder name. |
    | **Include 3D models** | Also write a model of every asset into `models/`. See [below](#cook-with-3d-models). |

3. Click **Cook** and choose the **parent** folder. nfty creates a new child named
   `items` (or the displayed book-derived name when **Name after CookBook** is on).
   An occupied destination is refused; other files in the parent are fine.
   If necessary, first save the source CookBook to a new file.

Packing writes a sibling archive, e.g. `chests-demo.set` beside `chests-demo/`.
**Cancel** stops an unfinished working Set without replacing any existing files.
If optional packing fails after a folder was committed, that folder remains usable.

When the cook finishes, reveal the folder or choose **Open Set** to browse the verified
current collection. See [What a Set contains](../reference/set-contents.md).

## Add assets to an existing Set

Choose the **existing working Set folder itself** in the picker. nfty recognizes the
current manifest and asks for a different parent for a new child named after the
original folder plus `-extended`. Confirm both paths; the original is never modified.

- **COUNT** is the number of assets to add.
- Existing item numbers, exact selections, DNA, seeds and media remain unchanged.
- The recorded recipe, reroll, uniqueness and model policy are preserved. Observed
  counts and rarity are recomputed in the new copy.
- The exact original saved CookBook is required; an edited book is refused.
- Public bundles, historical and sealed Sets cannot be extended.

For packed sources, a private game-rate table or advanced declarations, open
**Metadata…** on Landing and use its Cook and Details tabs.
See [Private item metadata](../cli/items.md) or [the CLI](../cli/cook.md#extend-a-set).

## Cook with 3D models

Tick **Include 3D models** and every asset also gets a glTF model in `models/`, named like its image
(`0001.glb`). Click the chevron beside the box (**Model options** in its tooltip) to open a row for:

| Option | Choices |
|---|---|
| **FORMAT** | GLB (one file, the default), glTF with a `.bin`, or glTF with the data embedded. |
| **PIVOT** | Bottom center (default), center, or min corner. |
| **VOXEL SIZE** | World units per pixel, 0.001 to 1000 (default 1). |

Models use the depth saved on each variant. A variant with no depth is flat paper, one voxel thick,
so paint depth first on the [Rise page](rise.md) if you want relief. An asset with nothing fully
opaque gets no model and is counted in the result.

If **Include 3D models** is dimmed, the book is **2D only**: some variant has partly transparent
pixels. The line below the options says how many; see [Fix a 2D-only book](2d-only.md).

## If the book cannot make enough

Without **Allow repeats**, a request beyond the remaining exact DNA space cannot succeed. A cook
can also reach its retry budget while unused DNA remains, particularly with uneven weights or
restrictive rules. Read the message's count or bound and the number produced. To expand the space:

1. **Widen a hue or saturation range** on a Dynamic layer (COLORIZE tab). No drawing needed.
2. **Make the quantize steps finer.** Smaller steps mean more colors count as different.
3. **Add a variant.** The only one that adds visible variety, not just count.
4. **Loosen a rule.** Every rule removes combinations.

Or tick **Allow repeats** and stop needing the figure. Weights still decide rarity.

!!! note "Colors multiply the count; variants multiply the variety"

    A book with two drawings and a huge hue range can produce a million distinct assets that all look
    like the same two drawings. Push both.

If a cook reaches its reroll budget, review weights, rules and the requested count. A larger
`--max-rerolls` on the command line gives sampling more attempts; it cannot create additional DNA
or make contradictory rules legal.
