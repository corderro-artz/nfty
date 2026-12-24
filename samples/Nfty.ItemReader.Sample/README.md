# Read a native item without a CookBook

From the repository root, run the compiled consumer with just its bundled GPU record.

    dotnet run --project samples/Nfty.ItemReader.Sample

To inspect another private record, append `-- path/to/nfty/0001.json`. The sample uses
`NativeItem.Read` to validate the record and display the pinned definition, layer IDs,
omissions, rates and media hashes. It opens no sibling files. Check the actual resource
bytes against the hashes before using them. A record cannot prove ownership.

## What to compare

The art is synthetic test artwork. Both hardware.cbk and art.cbk use a 32×32 default,
a 64×32 GPU and a 64×64 case. The art-only book has no authored metadata. The separate
medical.cbk exercises the same typed component system with a field kit.

The hardware book gives the GPU a 1/4 chance. Half of GPUs have a long cooler and half
omit the badge. Their joint event has probability 1/16 before uniqueness. The seed
`native-event-v1` produced that event **once in 20 draws**, at item 2. The separate
constructed example in tests/contracts/rich-items-v1/observed.expected.json uses 2/20.
The supplied standard game pool assigns the pinned definition 1/20 independently of
either count.

| File under data | Use |
| --- | --- |
| hardware.cbk, cooler.igt | Inspect the book and reuse the cooler with its local schemas |
| rates.json | Bind the supplied game pool to the exact definition |
| gpu.json | Read the private item alone |
| GamePack | Join a definition to the selected appearance, PNG and GLB |
| Marketplace | Inspect the public projection with numeric VRAM and example media URLs |

Keep the game package private. The public example uses example.com URLs for illustration.
It excludes component values, seeds, DNA, and all three rate sources.

## Reproduce the data

The sample generator uses Core directly. Set `NFTY_ITEM_SAMPLE` to a new, empty output
directory and run the following command. Without the variable the test uses temporary
storage. The generated native directory contains the entire 20-item Set. The checked-in
sample retains the standalone item, two selected packages, authoring files and rates.

    dotnet test tests/Nfty.Core.Tests --filter FullyQualifiedName~NativeSampleCapture

SHA256SUMS records the checked-in files. A fresh ZIP can carry a different timestamp
and therefore a different source digest. Compare decoded selections and media separately
when regenerating authoring archives.
