# Prepare marketplace metadata

The current working Set is private and contains no authoritative public token JSON.
Choose **Marketplace** in **Export…**, the desired public profile, and real media
addresses. Review the exact public projection before writing it. The source never changes.

## The fields

| Field | CLI option | Writes |
|---|---|---|
| **FILE NAMES**: Padded / Token id | `--token-names padded\|token-id` | How files are named. See [below](#name-files-the-way-your-contract-counts). |
| **FIRST ID**: 1 / 0 | `--start-id 1\|0` | The first asset's token id. |
| **IMAGE BASE URI** | `--image-base-uri` | Each item's `image`: this plus the file name. |
| **MODEL BASE URI** | `--model-base-uri` | Each item's `animation_url`, for glb models. |
| **EXTERNAL URL** | `--external-url` | Each item's `external_url`: this plus its token id. |
| **collection.json** | `--collection` / `--no-collection` | OpenSea's contract-level file. |
| **EXTERNAL LINK** | `--external-link` | `collection.json`'s `external_link`. |
| **ROYALTY %** | `--royalty` | `seller_fee_basis_points` (2.5% becomes `250`). 0 to 100, at most two decimals. Needs a fee recipient. |
| **FEE RECIPIENT** | `--fee-recipient` | `0x` and 40 hexadecimal digits. |
| Cover item number | `--cover-item N` | Logical source item for the collection cover. |

**Art only** (`--art-only`) is step one of a by-hand upload: see
[Upload by hand](ipfs.md#upload-by-hand). If you choose **Upload marketplace to IPFS**, leave base URIs empty; the approved upload substitutes acquired addresses.

Each base URI must be absolute (`ipfs`, `https`, `http` or `ar`) and **end with a slash**. nfty refuses
anything else and names the rule, rather than repairing it. An uploaded folder's CID addresses its
*contents*, so the link is `ipfs://<CID>/1.png`, with no `images/` in it.

## Name files the way your contract counts

A contract builds a token's address as `baseURI + tokenId`. With **Token id** names the files are
named by that id alone: `metadata/1` with **no extension**, `images/1.png`, `models/1.glb`, and the
`#n` in each item's `name` and every link follow. **FIRST ID** is `1` (the default) or `0`, as your
contract counts; id = set number − 1 + first id.

The Marketplace preset starts at **Token id**. **Padded** (`0001.json`, `0001.png`) is the Set's own
naming, byte for byte. `nfty/` always keeps the Set's names.

Public exports do not carry a working `set.json` or private native records.
Repeat from the original current Set to change naming or publish a new projection.
Models cooked as glTF + BIN use matching renamed resources and validated references.
The explicit Marketplace preset uses token-ID naming; the ordinary default public
profile without an explicit preset keeps padded names. ERC-1155 uses its selected
profile's template rules.

## Describe the collection for the contract

With **collection.json** ticked, nfty writes OpenSea's `contractURI` file:

```json
{
  "name": "Chest Demo",
  "description": "A demo collection that ships with nfty: layered chests to open, edit and cook. Nothing here is precious - break it and rebuild it.",
  "image": "ipfs://<imagesCID>/1.png",
  "external_link": "https://example.com/",
  "seller_fee_basis_points": 500,
  "fee_recipient": "0x1234567890abcdef1234567890abcdef12345678",
  "symbol": "CHST"
}
```

Name, description and symbol come from the Set. The `image` is the first token's image when an image
base URI is set and the art is included, unless you give one. Empty fields are left out.

## Keep the seed to yourself

Every public projection excludes working manifest, seed, DNA, private schema and
component facts, and generation, observed and game rates. Explicitly allowed typed
display traits may be numeric; an unsupported target/value or unclear conversion
is refused. A sealed critique is also public-display-only.

## What a finished item looks like

`metadata/1` exported from the demo with the options above:

```json
{
  "name": "Chest Demo #1",
  "description": "A demo collection that ships with nfty: layered chests to open, edit and cook. Nothing here is precious - break it and rebuild it.",
  "image": "ipfs://<imagesCID>/1.png",
  "external_url": "https://example.com/chest/1",
  "attributes": [
    { "trait_type": "Type", "value": "Chest" },
    { "trait_type": "Feet", "value": "Skids" },
    { "trait_type": "Body", "value": "Plated" },
    { "trait_type": "Body Color", "value": "Orange" },
    { "trait_type": "Bands", "value": "Straps" },
    { "trait_type": "Bands Color", "value": "Gray" },
    { "trait_type": "Lock", "value": "Latch" },
    { "trait_type": "Lock Color", "value": "Yellow" },
    { "trait_type": "Glow", "value": "None" },
    { "trait_type": "Trim", "value": "None" }
  ]
}
```

`Type` is the Recipe; the `… Color` traits and `None` are explained in
[Color traits and None](../reference/set-contents.md#color-traits-and-none). The current OpenSea profile supports both art-derived categories and explicitly mapped typed numeric traits.

## Check the bundle before you upload it

Review the exact public token bytes, complete member inventory, hashes, notices
and disclosure digest. Relative link warnings mean the local preview is not a
release URI configuration. Use a fresh destination and approve only that plan.
For a local OpenSea bundle, open the resulting folder in nfty's viewer gallery
to review the admitted display fields and local images; it is not a working Set.
Other profiles should be checked by their intended consumers. Validate an exact
public token via `nfty validate path.json --profile openSea --json`.

## Next

[Upload to IPFS →](ipfs.md)
