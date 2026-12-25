# Personal Windows build

The workflow in `../workflows/build-windows.yml` builds a signed sideload MSIX for this fork, and
the workflow in `../workflows/sync-upstream.yml` keeps it current with the upstream project.

## Installer

Each run uploads `WinoMail-<version>-x64` as an artifact, kept for 30 days. Every merge to `main`
also publishes that artifact as a release, so the download page outlives it:

https://github.com/Mohamed010hosen/Wino-Mail/releases

Unzip the download and run `Install.ps1`. The package installs beside the Store app and updates in place.

## The signing certificate

Without a stable certificate the workflow makes a new self-signed one on every run, so every update
needs `Install.ps1` again and the MSIX cannot be installed by double-clicking it.

To fix that once, create a self-signed code-signing certificate with the subject `CN=WinoMailPersonal`
(valid for about ten years), export it as a password-protected PFX plus its public CER, keep the PFX
private, and add these two repository secrets:

- `WINO_SIGNING_PFX_BASE64`: the PFX bytes as base64.
- `WINO_SIGNING_PFX_PASSWORD`: the PFX password.

The workflow fails when only one of the two exists, instead of silently going back to a new certificate.
`Install.ps1` trusts the bundled CER once; later updates signed with the same certificate skip the
trust step.

## Upstream sync

`sync-upstream.yml` checks `bkaankose/Wino-Mail` every Monday at 06:00 UTC and on demand from
the Actions tab. It opens a pull request from `sync/upstream-<date>` only when there are new
commits and the merge succeeds. Conflicts leave `main` untouched. If Issues is disabled,
the reporting step fails. Check the **Merge upstream** log for the conflicting files.

A pull request opened by the repository token does not start workflows, so its build runs from the
Actions tab with "Run workflow" on that branch. Adding a personal access token as the `SYNC_TOKEN`
repository secret removes that step, because the push then starts the build itself.

## Sync run summary

Every run of `sync-upstream.yml` writes a job summary with the new upstream commits. On a conflict
the summary also lists the conflicting files, and `main` stays untouched. The workflow skips issue
creation when the repository has Issues disabled, so the run summary is always the conflict report.
The workflow never merges or pushes directly to `main`.
