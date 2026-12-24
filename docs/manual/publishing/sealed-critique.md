# Send a sealed copy for critique

A current `.tin` encrypts a reviewed **public display package** under a passphrase and
marks it view-only. Private native facts, DNA, seeds, rates and the source book
are deliberately absent. The recipient can view admitted images, public traits
and available verified 3D geometry in nfty, but cannot save, copy or export them.
See [What sealing does and does not do](../concepts/sealing.md).

## In the app

1. Open the current Set, press **Export…**, choose **SealedCritique** and its public profile.
2. Enter a passphrase of at least 12 characters and confirm it in the second field.
3. Optionally add a **cleartext note**. It is readable without unlocking, so put no secrets there.
4. Choose **Review plan…**, a new `.tin` destination and review the exact disclosed note and members.
   Only then choose **Approve and write**.

## From the command line

```bash
nfty export ./collection --out ./critique.tin --preset sealedcritique --note "Draft for review" --dry-run --json
nfty export ./collection --out ./critique.tin --preset sealedcritique --note "Draft for review" --approve "$DIGEST" --key prompt --json
```

Set `DIGEST` to the exact dry-run disclosure digest before the second command. `--key` names a source
(`env:NAME`, `file:PATH`, `stdin` or `prompt`), never a literal secret.
A sealed critique admits no private working records or sprite sheet.

## Rules worth following

- Send the passphrase separately from the file.
- Keep the original. There is no unseal command or lost-password recovery.
- View-only is a product restriction against a passphrase holder, not DRM.

## Opening one

Use **Open a cooked .set…** (accepts `.tin`), a registered file association or
`nfty inspect file.tin --profile openSea --key prompt --json`, substituting the
profile the sender selected. The header states collection, count and cleartext
note before the passphrase. Historical seals explicitly use the cooked Set
reader; a failed current validation does not trigger a fallback.
