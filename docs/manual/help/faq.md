# Frequently asked questions

**Does nfty need an account or a network connection?**
nfty runs entirely on your machine with no account. Uploading to Pinata needs a Pinata account; a
local IPFS node needs none. The [community gallery](../app/community.md) needs a network connection;
browsing and downloading need no account, sharing needs a GitHub account at least 30 days old.

**What does sharing to the community gallery put on GitHub?**
The packed `.set` and a preview picture in a Release, and a listing, all in a `nfty-public` repository
under your account, plus an entry in the gallery's index. The CookBook goes only if you tick **Include
source CookBook**. Your GitHub name shows beside the share. See
[the community gallery](../app/community.md#what-is-public).

**How many collections can I share, and how big?**
Three per account, each up to 512 × 512 pixels, 1,000 assets and 200 MB packed. See
[Limits](../app/community.md#limits), or check a Set with [`nfty share check`](../reference/cli.md#share-check).

**Can I share a sealed Set?**
No. `Sealed Sets can't be shared or come from the gallery.`

**Does nfty mint, deploy a contract, or list on a marketplace?**
No. It produces the files a drop needs, can upload them to IPFS, and gives you the `baseURI` and
`contractURI` for your contract. See [Publishing](../publishing/index.md).

**Can one collection mix sizes?**
Yes. Each Recipe can state its own canvas: pick it in the New Recipe wizard, use **Change size…** on
an empty Recipe, or run `nfty set recipe --canvas <WxH>`. Recipes without one use the book's default
canvas. Every drawing inside a Recipe still shares that Recipe's size, and nfty never resizes art.
A spritesheet uses the largest cell and anchors smaller assets bottom-center.
To merge books you had split by size, use **Import recipe** to bring each Recipe into one book. An
odd-sized Recipe keeps its size. Then re-weight the Recipes: weights were relative within each old
book, so they mean something different in the merged one.

**Does the same seed always give the same collection?**
Yes: the same book, seed and generation options give byte-identical output on any machine, locale, CPU
and thread count. See [Why a seed reproduces a collection](../concepts/seeds.md).

**I reordered my layers and the same seed gave different assets. Is that a bug?**
No. Layers consume a random stream in stack order, including Dynamic color draws and skips for
always-absent layers. Moving a layer can change the draws reaching other choices; treat the reordered
book as a different collection.

**Why are my layers drawn in gray?**
Gray is lightness; nfty supplies the hue per asset, so one drawing becomes many colors with your
shading intact. Use a Custom layer when the colors are the art. See
[Layer kinds and value-maps](../concepts/layer-kinds.md).

**The unique DNA figure says "more than" or "at most". Why not a number?**
Some books cannot be counted exactly, and the wording says which way the figure is bounded. See
[How uniqueness is decided](../concepts/uniqueness.md#when-the-figure-is-a-bound-not-a-count).

**Why is the count not just the product of my variants?**
It counts distinct fingerprints: legal variant combinations (rules remove some) times each colored
layer's quantized color buckets, with each optional layer adding its "absent" case.

**Can a collection have duplicates?**
Only if you tick **Allow repeats** (or pass `--unlimited`). Weights still decide rarity.

**Why can't I make a 3D model from soft-edged art?**
A voxel is solid or empty, and a partly transparent pixel has no honest answer. nfty names it rather
than rounding. Snap it with **Make voxel-ready** or `nfty set voxel-ready`. See
[Fix a 2D-only book](../app/2d-only.md).

**Can I resize my art in nfty?**
Imports must match the Recipe's canvas (the book's default unless the Recipe states its own); nfty refuses a wrong-sized picture rather than silently
resizing it. Display scaling and integer-scale viewer exports use nearest-neighbor. See
[Why nfty never resizes your art](../concepts/no-resizing.md).

**How strong is a sealed `.tin`?**
The encryption (AES-256-GCM) is real against anyone without the passphrase. The view-only mark is
policy: someone with the passphrase can get the files. A lock on a door, not a wall. See
[Sealing](../concepts/sealing.md).

**Can I recover a lost passphrase?**
No. There is no backdoor and no `unseal` command. Keep your original Set.

**Can my game roll assets without the CookBook?**
Yes: write a Menu (`.mnu`) and roll tickets with the dependency-free `Nfty.Ticket` library. See
[Menus and tickets](../embedding/menus-and-tickets.md).

**Are the libraries on NuGet?**
Not yet. Reference the projects from the repository. See [Embedding](../embedding/index.md).

**My canvas is large. Is cooking slow?**
Cooking and exporting scale with canvas area and asset count. Raise the worker threads in
[Settings](../app/settings.md#performance) or with `--threads`. A spritesheet is limited to 16,384 pixels
a side, and nfty says so before starting.

**Where is my work stored?**
Books and Sets are the files you chose. Recents, palettes and settings are in a `.nfty` folder; see
[Settings files](../reference/settings.md).

**Why won't nfty open my old archives?**
Current CookBooks, Recipes and Ingredients require schema version 4 at every level. Earlier and
later versions are refused rather than misread; keep older archives with their matching release.
Changing the version number by hand does not upgrade a file. Kitchen markers and Menus have their
own version checks. See [File formats](../reference/file-formats.md#versioning).

**Ctrl+click does not open the viewer on my Mac.**
On macOS, Ctrl+click is a right click. Use middle-click or the pop-out button.

**Why is the image library version fixed?**
nfty pins ImageSharp 3.1.11 on purpose; later versions need a build-time license key. Building with a
different version is not supported.

**What are the four downloads?**
Portable (unzip and run), single-file (one executable, slower first launch), framework-dependent (needs
.NET 10) and single-file-net10 (one small executable, needs .NET 10). See
[Install nfty](../get-started/install.md#choose-a-download).
