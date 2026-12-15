# Memory: personal Wino Mail build

Read this file at the start of a new chat so you can pick up the work where it left off.
Last updated: 10 Dec 2026.

## Who and what

- Owner: Mohamed (GitHub `Mohamed010hosen`). Reply to him in **Egyptian Arabic**.
- This repository is a fork of `bkaankose/Wino-Mail`, built only for his own use on **Windows**.
- Every mail account is **IMAP** (Gmail too, over IMAP). Do not spend effort on Google or Microsoft OAuth.
- Nothing is built on his machine. **GitHub Actions** builds the Windows installer
  (`build-windows.yml`) on every pull request and on every push to `main`. Every merge to `main` also
  publishes a release with the installer zip at https://github.com/Mohamed010hosen/Wino-Mail/releases.
- The package has its own identity (`.github/personal/release-profile.json`, publisher `CN=WinoMailPersonal`),
  so it installs beside the Store app and updates in place.
- He had a Wino subscription until about early January 2027. Keep the Wino Intelligence provider available
  next to the custom providers.
- **Never merge a pull request until he says he tested it.**

## Merged

- **PR #1**: the Actions workflow that builds the signed sideload MSIX.
- **PR #2** (Phase 1): click the selected folder to go back to the list, one-click Translate, chips on the
  collapsed Intelligence row, "All unread" folder, no 3-account limit, faster IMAP sync.
- **PR #3** (Phase 2): own AI provider (ChatGPT Codex login or OpenAI-compatible), Store account import,
  copy-code buttons, All unread above Inbox with Mark all as read, Calendar and People removed,
  no usage meter or upgrade prompt.
- **PR #4** (pipeline): every `main` merge also publishes a release with the installer zip
  (https://github.com/Mohamed010hosen/Wino-Mail/releases), the build fails when only one of the two
  signing-certificate secrets is set, and `sync-upstream.yml` opens a weekly upstream pull request (or an
  issue on a conflict). `.github/personal/README.md` explains all three.
- **PR #5** (local AI): smart labels and the daily briefing through the user's own AI provider.
  `CustomAiMailClassifier` asks the provider for JSON and imports the same artifacts the server route
  produced, so labels and the briefing work without the add-on. Needs *semantic indexing* and *automatic
  indexing* on per account. The release for it is v2.2.19.18.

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
- The signing-certificate secrets (`WINO_SIGNING_PFX_BASE64`, `WINO_SIGNING_PFX_PASSWORD`) do not exist yet,
  so each build still signs with a fresh self-signed certificate.

## Rules for working in this repo

- Read `AGENTS.md` and the folder's `AGENTS.md` before editing.
- Mark personal-build changes with a short `// Personal build: ...` comment.
- To hide a mode use `AppModeVisibility.All` / `IsAvailable(...)`; do not delete shared Calendar or Contacts code.
- Shared code check on Linux: `dotnet build src/Wino.Mail.ViewModels/Wino.Mail.ViewModels.csproj -p:WinoTargetPlatform=MacOS`.
  WinUI and XAML are only checked by the Actions build.
- Push with an explicit refspec to the pull request branch. Never push to `main` directly.
