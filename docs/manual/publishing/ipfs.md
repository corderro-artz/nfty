# Upload to IPFS

nfty can prepare and upload an approved Marketplace projection to a local IPFS
node or Pinata. It does not deploy a contract or mint. Choose explicit token naming
and the correct public profile; leave base URIs empty for integrated upload.

## Choose a provider

| Provider | Setup |
|---|---|
| Local IPFS | Run Kubo/IPFS Desktop. Configure the RPC URL in **Settings → Publishing → IPFS API**. |
| Pinata | Choose Pinata in **Settings → Publishing**, save the JWT in the credential store. |

## App review and upload

Open **Export…** from a current Set, select Marketplace, enable **Upload marketplace
to IPFS**, then **Review plan…**. Review the provider, exact media and token projection,
including the naming, destination and public-only disclosure. At review there is no
upload; **Approve and upload** authorizes the reviewed plan. The acquired CIDs replace
the preview directory addresses. The result provides token/base and contract URIs.

Only explicitly admitted public media and token/collection metadata are uploaded.
No private native records, source files, sheets or watermarked derivatives are sent.
On cancellation/failure nfty attempts to unpin only folders positively confirmed as
newly acquired by that operation, with a bounded best-effort cleanup.

## CLI

```bash
nfty ipfs status
nfty export ./collection --out ./drop --folder --preset marketplace --upload --dry-run --json
nfty export ./collection --out ./drop --folder --preset marketplace --upload --approve "$DIGEST" --json
```

Set `DIGEST` to the exact reviewed disclosure digest before committing. For Pinata use `--pinata --pinata-key file:./pinata.jwt`
with the same provider in both steps. For an external RPC address use `--api <url>`.
Keep secrets out of command arguments: [Where a secret comes from](../reference/cli.md#where-a-secret-comes-from).
A failed service check cannot authorize upload. No release is implied by a local export.

## Upload by hand

1. Review and approve an ArtOnly package for the visual files:

    ```bash
    nfty export ./collection --out ./dist-art --folder --art-only --token-names token-id --dry-run --json
    ```

2. After approving that digest, upload the images and available models to your
   chosen service as folders. Note the CIDs.
3. Review a separate Marketplace package with the exact addresses and naming:

    ```bash
    nfty export ./collection --out ./dist --folder --preset marketplace --image-base-uri ipfs://<imagesCID>/ --token-names token-id --dry-run --json
    ```

   If models are included, set the admitted model base URI too. Substitute your
   actual addresses, review the new digest, then approve the exact plan.
4. Upload the public metadata folder together with its collection file. Use your
   contract's matching baseURI/contractURI pattern from the service result.

Relative links are for local previews, not a release. The reviewed plan lists
all members and warns about applicable URI/naming conditions.
