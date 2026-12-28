# Memory: personal Wino Mail build

Read this file at the start of a new chat so you can pick up the work where it left off.
Last updated 15 Dec 2026.

## Who and what

- Owner: Mohamed (GitHub `Mohamed010hosen`). Reply to him in **Egyptian Arabic**.
- This repository is a fork of `bkaankose/Wino-Mail`, built only for his own use on **Windows**.
- Every mail account is **IMAP** (Gmail too, over IMAP). Do not spend effort on Google or Microsoft OAuth.
- Build Windows installers on **GitHub Actions** only. The [Windows workflow](.github/workflows/build-windows.yml)
  builds pull requests and pushes to `main`. A successful push build on `main` publishes the installer
  zip under [Releases](https://github.com/Mohamed010hosen/Wino-Mail/releases).
- The package has its own identity (`.github/personal/release-profile.json`, publisher `CN=WinoMailPersonal`),
  so it installs beside the Store app and updates in place. Builds `2.2.19.34` and `2.2.19.35`
  used the same signing certificate.
- He had a Wino subscription until about early January 2027. Keep the Wino Intelligence provider available
  next to the custom providers.

## Personal fork workflow

1. Start each feature or fix on its own branch from the latest `main` in `Mohamed010hosen/Wino-Mail`.
   Open a pull request against this fork's `main`. Keep all writes in the fork.
2. Build the PR with GitHub Actions. Fix failed checks and reported bugs on the same branch.
   Rebuild and give Mohamed the installer from the latest passing commit.
3. **Wait for Mohamed to confirm that he installed and tested that build successfully.**
   If he rejects the change, leave it out of `main`.
4. Once he confirms success, verify that the PR still points to the tested commit and its checks
   passed, then merge it into the fork's `main` and verify the merge on GitHub.

### Weekly upstream check

The [sync workflow](.github/workflows/sync-upstream.yml) checks `bkaankose/Wino-Mail` every Monday
at 06:00 UTC. It exits if there are no new commits. A clean merge opens a PR from
`sync/upstream-YYYYMMDD` for the same build and test process. If the build does not start, run
the Windows workflow manually on that branch.

On conflict, the workflow aborts the merge and tries to open an issue. With Issues disabled,
check the [sync runs](https://github.com/Mohamed010hosen/Wino-Mail/actions/workflows/sync-upstream.yml)
for the conflict list. Resolve conflicts on a separate branch and preserve the personal changes.

## Merged

- **PR #1**: the Actions workflow that builds the signed sideload MSIX.
- **PR #2** (Phase 1): click the selected folder to go back to the list, one-click Translate, chips on the
  collapsed Intelligence row, "All unread" folder, no 3-account limit, faster IMAP sync.
- **PR #3** (Phase 2): own AI provider (ChatGPT Codex login or OpenAI-compatible), Store account import,
  copy-code buttons, All unread above Inbox with Mark all as read, Calendar and People removed,
  no usage meter or upgrade prompt.
- **PR #4** (pipeline): every `main` merge also publishes a release with the installer zip
  (https://github.com/Mohamed010hosen/Wino-Mail/releases), the build fails when only one of the two
  signing-certificate secrets is set, and `sync-upstream.yml` checks upstream weekly.
  See the [personal build notes](.github/personal/README.md).
- **PR #5** (local AI): smart labels and the daily briefing through the user's own AI provider.
  `CustomAiMailClassifier` asks the provider for JSON and imports the same artifacts the server route
  produced, so labels and the briefing work without the add-on. Needs *semantic indexing* and *automatic
  indexing* on per account. The release for it is v2.2.19.18.
- [PR #11](https://github.com/Mohamed010hosen/Wino-Mail/pull/11) was merged after Mohamed tested
  build `2.2.19.35`. It reduced background work, fixed unread counts and foreground priority,
  and added copy-and-mark-read actions for verification codes.

## Decisions that must not be undone

- The ChatGPT sign-in is the **Codex (legacy)** login (Codex OAuth client, PKCE, callback on
  `localhost:1455`, then `chatgpt.com/backend-api/codex/responses`). He chose it knowingly for one test
  account. Do not switch it to OpenAI's official "Sign in with ChatGPT".
- The Codex `client_version` in `CustomAiService` must stay current: the backend hides models newer than it,
  which is what once emptied the model list.
- Personal Windows build is mail only by request. Keep the native tray icon, Inbox alerts,
  on-demand message reading, local search, translation and summaries. Do not restart the
  archive downloader, automatic classification, companion, widgets, task or calendar loops.
  Saved mail and the existing search index stay in place. A new body becomes searchable
  after it is fetched and indexed with the window open.
- Settings are not imported from the Store build; only the database and the encrypted credential folders are.

## Still open

- Importing app settings from the Store build (he asked for it).
- Smart labels need *semantic indexing* and *automatic indexing* on per account; they are off by default.

## Rules for working in this repo

- Read `AGENTS.md` and the folder's `AGENTS.md` before editing.
- Mark personal-build changes with a short `// Personal build: ...` comment.
- To hide a mode use `AppModeVisibility.All` / `IsAvailable(...)`; do not delete shared Calendar or Contacts code.
- Shared code check on Linux: `dotnet build src/Wino.Mail.ViewModels/Wino.Mail.ViewModels.csproj -p:WinoTargetPlatform=MacOS`.
  WinUI and XAML are only checked by the Actions build.
- Push with an explicit refspec to the pull request branch. Never push to `main` directly.
