# Memory: personal Wino Mail build

Read this file at the start of a new chat so you can pick up the work where it left off.
Last updated: 10 Dec 2026.

## Who and what

- Owner: Mohamed (GitHub `Mohamed010hosen`). Reply to him in **Egyptian Arabic**.
- This repository is a fork of `bkaankose/Wino-Mail`, built only for his own use on **Windows**.
- Every mail account is **IMAP** (Gmail too, over IMAP). Do not spend effort on Google or Microsoft OAuth.
- Nothing is built on his machine. **GitHub Actions** builds the Windows installer
  (`.github/workflows/build-windows.yml`) on every PR and push. The installer is the run's artifact
  `WinoMail-<version>-x64`: unzip it and run `Install.ps1`. Each run bumps the revision so the app updates in place.
- The package uses its own identity (`.github/personal/release-profile.json`, publisher `CN=WinoMailPersonal`,
  package `WinoMail.Beta`), so it installs beside the Store app.
- He still has a Wino subscription for a few weeks (until about early Jan 2027). Keep the Wino Intelligence
  provider available next to the custom providers.
- **Never merge a PR until he says he has tested it and it works.**

## Done and merged

- **PR #1** – Actions workflow that builds a signed sideload MSIX.
- **PR #2** (Phase 1):
  - Clicking the selected folder while a message is open goes back to the list.
  - One-click Translate into the default language; right-click picks another language.
  - Translate and Summarize chips on the collapsed Intelligence row.
  - "All unread" virtual folder.
  - No 3-account limit.
  - Faster IMAP sync: IDLE re-sync rate limit 15s → 3s, full pass every 5 intervals.

## Open: PR #3, branch `hoplite/sestos-75385d1c--phase1--phase2`

Commits on top of `main`:

1. Own AI provider, Store account import, copy-code buttons.
2. ChatGPT sign-in and model picker; All unread above Inbox with *Mark all as read*; Calendar, People and the
   Wino Account page hidden.
3. Build: `System.Text.Json` 11.0.0 → 11.0.1, because the NuGet audit failed restore on a CVE.
4. ChatGPT login switched to the **Codex (legacy)** login, the way pi and opencode do it.
   - Codex OAuth client and PKCE, callback on `localhost:1455`.
   - Calls `chatgpt.com/backend-api/codex/responses`.
   - **He chose this on purpose, knowing the risk, for one test account. Do not switch it to OpenAI's official
     "Sign in with ChatGPT".**
5. `031c5444`:
   - **Model list fix:** the app reported Codex `client_version` 0.99.0, so the server hid every newer model and
     the list came back empty. It now reports 0.175.0 (the Codex release on 10 Dec 2026). If the server still
     returns nothing, the app shows a built-in list (`CodexFallbackModels` in `src/Wino.Services/CustomAiService.cs`).
     Raise the version when Codex releases newer models.
   - **Calendar and People removed everywhere else:**
     - Start-menu entries, widgets and live tile: removed from `Package.appxmanifest`.
     - Companion popup buttons and its calendar and favourite-contact sections.
     - Calendar sections in Companion, Notifications and Widgets settings.
     - "Use for calendar/contacts" when adding an account; new accounts keep both off.
     - Calendar badge, Calendar reminders and People notifications.
   - To Do was kept because he did not ask to remove it. Ask him before removing it.

### What he confirmed on Windows (build `2.2.19.9`, before commit 5)

Everything worked except the ChatGPT model list. The ChatGPT connection works, and *Load models* works with
another OpenAI-compatible provider. He also asked to remove Calendar, People and the other removed features from
Start, notifications, settings and the companion; commit 5 does that.

### Next steps

1. Wait for the Windows build of PR #3 to pass, or fix it (`gh run view <id> --log-failed`).
2. Ask him to test:
   - ChatGPT → *Load models* shows a list.
   - Start menu has only Wino Mail and Wino To Do.
   - The companion popup shows only Mail and To Do.
   - No Calendar or People options are left in settings.
3. Merge PR #3 only after he confirms.

## Known gaps and parked ideas

- **Settings import:** the Store import copies the database (`Wino210.db`) and the encrypted `secure\` and
  `credentials\` folders, but **not app settings**. He asked for settings too; this is still open.
- **Smart labels:** parked. They show "unavailable" because per-account semantic indexing is off by default.
- **Gemini:** works through the OpenAI-compatible provider with Google's OpenAI-compatible base URL.

## Rules for working in this repo

- Read `AGENTS.md` and the folder's `AGENTS.md` before editing.
- Mark personal-build changes with a short `// Personal build: ...` comment so upstream merges are easy to spot.
- To hide a mode, use `AppModeVisibility.All` / `IsAvailable(...)` (`src/Wino.Core.Domain/Models/Accounts/AppModeVisibility.cs`).
  Do not delete shared Calendar or Contacts code, because the other platforms and the backend still use it.
- To check shared code on Linux:
  `dotnet build src/Wino.Mail.ViewModels/Wino.Mail.ViewModels.csproj -p:WinoTargetPlatform=MacOS`.
  WinUI and XAML can only be checked through the Actions build.
- Push with an explicit refspec to the PR branch. Never push to `main` directly.
