# Browse a Set

The Set browser shows a cooked collection as a grid, with the rarity of each asset's traits on the
right. Open it from the Cook dialog's **Open Set**, from **Open a cooked .set…** on the opening
screen, or from a Recent row. It opens verified current packed `.set` archives and Set folders. Sealed `.tin` files open the view-only reviewer after a passphrase (choose the sender’s public profile for a current critique). While a large Set opens, the card counts the assets as it reads them
("Reading 1,234 of 10,000 assets…"); unpacking a `.set` comes first and shows a moving bar.

![The Set browser: a row washes on hover, the tile under the pointer washes further, and the selected one keeps its accent caption](../images/set-browser-light.png#only-light)
![The Set browser: a row washes on hover, the tile under the pointer washes further, and the selected one keeps its accent caption](../images/set-browser-dark.png#only-dark)

## The page

| Part | Shows |
|---|---|
| **Header** | **ASSETS**, **RECIPES** and **SEED**; a **SEALED · view only** badge on a `.tin`; the **% / 1 in N** toggle; **Rise** and **Export…**. |
| **Grid** | Every verified current asset in set-number order. A missing or changed required image is refused by the current reader. |
| **Rail** | The asset you are pointing at (or the selected one): its picture, number, **DNA**, its rarest trait, its combined chance, and the **RARITY** table of its traits. |
| **Save image…** | At the foot of the rail: copies the selected asset's PNG somewhere, byte for byte. |

The rail follows the pointer, so you can scan the grid without clicking. **Right-click** a tile to
keep it in the rail without opening it; the line under the picture says whether the rail is showing
the **selected** asset or the one you are **hovering**.

The **% / 1 in N** toggle changes display units. The generation rate is the item's
stored exact, bounded or unavailable rate before uniqueness. The rarity table is
observed trait frequency; a game rate is separate and supplied by game data.
Open **Metadata…** on Landing for the typed facts and full rate report.
See [Rarity and weights](../concepts/rarity.md#an-assets-combined-chance).

When a Set mixes sizes, every tile is drawn at one common scale, so the largest assets fill their tile
and smaller ones show smaller, bottom-anchored. Relative size stays visible.

## Look closely at one asset

Click a tile to open the **inspector**: the asset full size over the dimmed browser.

![The asset inspector, showing one asset full size over the dimmed browser](../images/inspector-light.png#only-light)
![The asset inspector, showing one asset full size over the dimmed browser](../images/inspector-dark.png#only-dark)

| Do this | To |
|---|---|
| Wheel, **+ / −**, or the slider | Zoom, from fitted to 16× |
| Drag | Pan, once zoomed in. Panning stops at the asset's edges. |
| Double-click | Toggle between 1× and 4× |
| ++left++ / ++right++, or **‹ ›** | Previous or next asset; each arrives fitted |
| **Fit**, or ++0++ | Back to the whole asset |
| **Save** | Copy this asset's PNG somewhere |
| ++esc++ | Close |

The ground is a checkerboard so transparency reads honestly, and scaling is always nearest-neighbor.
Whatever you last looked at stays selected when you close.

## Other things you can do from here

- **Export…** writes a copy for somebody else: see [Export a Set](../publishing/export.md).
- **Rise** opens the asset in the rail on the [Rise page](rise.md), with the Set's other assets in
  its list. A Set is read-only there.
- **Open in viewer**: ++ctrl++-click or middle-click a tile, or use the inspector's pop-out button.
  See [The viewer](viewer.md).
- **Add assets**: extend with the exact original saved book into a different new folder; see
  [Add assets to an existing Set](cooking.md#add-assets-to-an-existing-set).

A **sealed public critique** exposes verified public images, traits and available
3D display geometry. Saving, copying or exporting are refused.
See [What sealing does and does not do](../concepts/sealing.md).
