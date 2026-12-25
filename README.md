# NotesSyncApp

[![CI](https://github.com/percibalvillegas18/NotesSyncApp/actions/workflows/ci.yml/badge.svg)](https://github.com/percibalvillegas18/NotesSyncApp/actions/workflows/ci.yml)
[![CodeQL](https://github.com/percibalvillegas18/NotesSyncApp/actions/workflows/codeql.yml/badge.svg)](https://github.com/percibalvillegas18/NotesSyncApp/actions/workflows/codeql.yml)
[![Latest release](https://img.shields.io/github/v/release/percibalvillegas18/NotesSyncApp)](https://github.com/percibalvillegas18/NotesSyncApp/releases/latest)

A Windows desktop notes app that keeps everything locally in SQLite and syncs it to your own Google Drive.
Write Markdown notes, tag them, attach files, and use the same notes on every machine you sign in on.

## Features

- **Markdown notes** with live preview (WebView2 + Markdig), tags, external links and file attachments
- **Quick open (Ctrl+K / Ctrl+P)** — jump to any note by typing part of its title, text or tags
- **[[Wiki links]] and backlinks** — `[[Note title]]` in a note becomes a clickable link in the preview;
  the **Backlinks** button lists the notes that link to the note you are reading
- **Recently deleted with undo** — deleting a note is reversible: an **Undo Delete** button appears in
  the toolbar and **File → Recently deleted...** lets you restore (or permanently remove) any deleted note
- **Markdown export / import** — export every note as a `.md` file with front matter, or import `.md`
  files back as notes
- **Sync badge in the note list** — each note shows whether it is only local, waiting to sync, synced or
  a conflict copy
- **Conflict diff** — the conflict window shows a line-by-line diff between the Drive version and this
  device's copy (plus title/tags differences) instead of just listing lines
- **Local first** — all data lives in a SQLite database on your PC; sync is optional
- **Google Drive sync** using the limited `drive.file` scope (the app only sees files it created)
- **Three-way merge** — when the same note changed on two devices, edits to different lines, titles or
  tags are merged automatically; only genuinely overlapping changes fall back to a conflict copy and
  the dedicated resolution window
- **Change-feed aware polling** — idle background polls query Drive's change feed instead of re-listing
  every note, and back off up to 5 minutes when nothing is happening
- **Robust sync** — one failing note never blocks the rest of a run; failures are classified (sign-in
  expired, offline, rate limit) so the app can react; a sync stops cleanly when the app quits
- **Fast full-text search** over title, body and tags (SQLite FTS5)
- **Consistent backups** — one click creates a zip with a transactionally consistent database snapshot
  and your attachments; restore is built in
- **Tray icon, start with Windows, light / dark theme, activity log**
- **Single-file release** — self-contained `win-x64` zip published from a git tag
- **Unit tests** — the sync engine, merge, SQLite store and renderer are covered by xUnit tests that
  run on any platform

## Requirements

- Windows 10 or 11 (x64)
- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) for building from source
- [Microsoft Edge WebView2 Runtime](https://developer.microsoft.com/microsoft-edge/webview2/) for the
  Markdown preview (already present on up-to-date Windows 10/11)
- A Google account and your own OAuth client (see below) if you want Google Drive sync

## Google Drive setup

The app ships with no credentials. You create an OAuth client in your own Google Cloud project; this
keeps you in control of the app's access and avoids distributing a shared secret.

1. Open the [Google Cloud Console](https://console.cloud.google.com/) and create (or select) a project.
2. **APIs & Services → Library** → search for **Google Drive API** → **Enable**.
3. **APIs & Services → OAuth consent screen**: choose **External**, fill in the app name and contact
   e-mail, and add your own Google account under **Test users** (or publish the app).
   The app only requests `https://www.googleapis.com/auth/drive.file`.
4. **APIs & Services → Credentials → Create credentials → OAuth client ID**:
   application type **Desktop app**. Create it and **Download JSON**.
5. Rename the downloaded file to `credentials.json` and either
   - put it next to `NotesSyncApp.exe`, or
   - keep it anywhere and pick it from the file dialog the first time you click
     **Connect Google Drive** (the app copies it to `%LocalAppData%\NotesSyncApp\credentials.json`).
6. Click **Connect Google Drive** and finish the sign-in in your browser.

After connecting, the app creates a `My Notes App` folder in your Drive with `Notes/` (one JSON file
per note) and `Attachments/`.

## Build and run

```powershell
dotnet restore
dotnet build -c Release
dotnet run -c Release
```

Publish the self-contained single-file build:

```powershell
dotnet publish NotesSyncApp.csproj -c Release -r win-x64 --self-contained true ^
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o publish
```

Pushing a `v*` tag (for example `v1.6.0`) runs the GitHub Actions release workflow, which runs the
unit tests, checks that the tag matches `<Version>` in `NotesSyncApp.csproj` (the release fails if you
forgot to bump the version), publishes the app with the version taken from the tag, writes a
`SHA256SUMS.txt` file and attaches `NotesSyncApp-win-x64.zip` and `SHA256SUMS.txt` to the release.
The version shown by the app comes from the assembly (see `NotesSyncApp.csproj` / the tag), so do not
hard-code it in source.

Verify a downloaded release before running it:

```powershell
(Get-FileHash .\NotesSyncApp-win-x64.zip -Algorithm SHA256).Hash.ToLower() -eq (Get-Content .\SHA256SUMS.txt).Split(' ')[0]
```

```bash
sha256sum -c SHA256SUMS.txt
```

The project targets `net8.0-windows` (WPF), so it builds and runs on Windows only. The sync engine,
SQLite store and renderer live in the platform-neutral `NotesSyncApp.Core` project, so the tests
(and the app compile check) also run on Linux/macOS:

```bash
dotnet test NotesSyncApp.Tests/NotesSyncApp.Tests.csproj -c Release
dotnet build NotesSyncApp.csproj -c Release -p:EnableWindowsTargeting=true
```

## Where the data lives

Everything is stored under `%LocalAppData%\NotesSyncApp`:

| Path | Purpose |
| --- | --- |
| `notes.db` | SQLite database (WAL mode): notes, links, attachments, settings |
| `Attachments\` | Local copies of attached files |
| `GoogleAuthToken\*.dpapi` | Google OAuth token, encrypted with Windows DPAPI (current-user scope) |
| `credentials.json` | Your OAuth client file, copied only if you picked one in the app |
| `ActivityLog.txt` | Plain-text activity / sync log (rotated at 512 KB) |
| `Backups\pre-restore-*.zip` | Automatic safety copies taken before a restore |
| `WebView2\` | WebView2 user-data folder for the Markdown preview |

## Backup and restore

- **File → Backup notes...** writes a zip containing `notes.db` (snapshotted with SQLite's online backup
  API, so the copy is consistent even while the app is writing), `attachments/`, and `backup-info.txt`.
- **File → Restore backup...** validates the zip (integrity check + `Notes` table), saves a safety copy
  of the current data to `%LocalAppData%\NotesSyncApp\Backups\`, then replaces the database and
  attachments and reloads the UI. Restored notes keep their sync flags, so local changes are pushed on
  the next sync and conflicts are reported as usual.

## How sync works

- Each note is stored on Drive as `Notes/<noteId>.json` with its title, content, tags, links and
  attachment metadata; the remote modification timestamp is mirrored in the file's
  `appProperties.noteUpdatedUtc`.
- A local note has `IsDirty` (edited but not uploaded), `LastSyncedUtc` (the remote timestamp seen at
  the last successful sync) and `SyncBase` (a snapshot of title, content and tags at that sync, used as
  the common ancestor for merging). Deletes are tombstones (`IsDeleted`).
- The reconciliation logic lives in `SyncEngine` and talks to the remote through `ISyncBackend`;
  `GoogleDriveSyncService` is the Drive implementation and `LocalFolderSyncBackend` mirrors notes into
  a plain folder (used by the tests, handy for a shared drive or network folder).
- On sync: local-only edits are pushed and remote-only edits are pulled. If both sides changed, the
  engine performs a three-way merge against `SyncBase`: title is a scalar, tags are a set, and the body
  is merged line by line (diff3). When the result is clean it is saved and pushed; when the same lines
  were changed differently (or links/attachments changed on both sides) the local version is kept as a
  conflict copy and uploaded, and the remote version becomes the note.
- Deletion vs. edit on two devices is settled by the newer change. If this device edited or restored
  the note *after* another device deleted it, the note is uploaded again (resurrected). If the remote
  deletion is newer than the local edit, the deletion wins and the local edit is kept as a conflict
  copy. A local deletion loses to a remote edit (the note comes back with the remote text).
- Every note is processed inside its own error guard: a problem with one note is counted and logged
  without stopping the rest of the sync.
- Background polling every *N* seconds (default 30, configurable) first asks Drive's change feed
  whether any note file changed. If nothing changed locally or remotely, the full sync is skipped.
- Polling slows down when there is nothing to do: after three consecutive idle or failed polls the
  interval grows by 1.5× per poll, up to 5 minutes; any local edit, change or manual sync resets it.
- Failures are classified. An expired sign-in stops background polling and asks you to connect again;
  offline and rate-limit failures simply retry on the next poll.
- Syncing stops promptly when you exit the app instead of being cut off mid-write.
- Signing out (**Disconnect Google Drive**) removes the encrypted token and the stored change cursor.

## Search

Typing in the search box runs a full-text query (SQLite FTS5) over title, body and tags; each word is
matched as a prefix, so `ban banana` finds notes containing both. Results are then narrowed by the tag
dropdown. The index is kept in sync by database triggers and back-filled automatically for databases
created by older versions.

## Settings

**Tools → Settings...**: start with Windows (minimized to tray), minimize to tray on close,
connect & sync on startup, background sync interval (15–120 s), view the sync log.

## Quick open

Press **Ctrl+K** (or **Ctrl+P**, or use **Tools → Quick open...**) to open the quick-open palette. Type
any part of a note's title, text or tags; the list filters as you type (the same FTS5 search as the
search box). **Enter** or a double-click opens the selected note, **Esc** closes the palette.

## Recently deleted and undo

Deleting a note soft-deletes it: it disappears from the list but stays in the database so the deletion
can be synced to Drive. An **Undo Delete** button appears in the toolbar for 15 seconds after a delete.

**File → Recently deleted...** lists every soft-deleted note with a preview. **Restore** brings the note
back (it is marked as a local change and pushed on the next sync; a restoration made after another
device deleted the note wins, see *How sync works*). **Delete permanently** removes the note from this
computer immediately and cannot be undone.

## Wiki links and backlinks

Write `[[Note title]]` (or `[[Note title|shown text]]`) inside a note to link to another note in your
library. In the Markdown preview this becomes a link; clicking it opens the note with that title (if
no note has that title yet, the app offers to create it). Wiki links inside code blocks and inline
code are left alone. The **Backlinks** button next to the preview toggle shows how many notes link to
the current note and opens the list; pick one to jump to it.

## Markdown export and import

- **File → Export notes as Markdown...** asks for a folder and writes one `.md` file per note. Each file
  starts with a small front-matter block (`title`, `tags`, `updated`) followed by the note content.
  File names come from the note title; duplicates become `Name (2).md` and so on.
- **File → Import Markdown files...** imports one or more `.md` files as new notes. Front matter is read
  when present; otherwise the title comes from the first `# Heading` or, failing that, the file name.
  Imported notes are new local notes and sync to Drive like any other.

## Project layout

| Path | Responsibility |
| --- | --- |
| `NotesSyncApp.Core/` | Platform-neutral library (also referenced by the tests) |
| `NotesSyncApp.Core/Models.cs` | Data models, remote DTOs, sync base snapshot |
| `NotesSyncApp.Core/LocalStore*.cs` | SQLite schema, CRUD, conflicts, FTS5 index |
| `NotesSyncApp.Core/Sync/` | `ISyncBackend` / `ISyncLocalStore`, `SyncEngine`, `NoteMerger`, `LocalFolderSyncBackend`, failure classification |
| `NotesSyncApp.Core/MarkdownRenderer.cs` | Markdown → HTML for the WebView2 preview (raw HTML disabled, active URLs removed) |
| `NotesSyncApp.Core/Text/` | `WikiLinks` ([[links]], backlinks, `notesync://` URIs), `TextDiff` (line diff), `MarkdownExchange` (`.md` export/import) |
| `NotesSyncApp.Tests/` | xUnit tests for the merger, sync engine, local folder backend, store, FTS, renderer, wiki links, diff and Markdown exchange (no WPF needed) |
| `App.xaml(.cs)` | Application entry, `--minimized` argument |
| `MainWindow.*` | Editor UI, search/tag filter, tray icon, timers, backup/restore, undo delete, quick open, backlinks, Markdown export/import |
| `GoogleDriveSyncService.cs` | Drive auth, Drive implementation of `ISyncBackend`, change-feed polling, attachments |
| `SecureTokenStore.cs` | DPAPI-encrypted `IDataStore` + migration of legacy plain-text tokens |
| `AppServices.cs` | Activity log, startup registration, backup/restore, settings model |
| `ConflictWindow.*`, `SettingsWindow.*`, `LogWindow.*` | Dialogs |
| `QuickOpenWindow.*`, `TrashWindow.*`, `BacklinksWindow.*` | Quick-open palette, Recently deleted manager, backlinks list |
| `ThemeManager.cs`, `AppInfo.cs` | Theming, version |
| `.github/workflows/ci.yml` | Runs the unit tests and a Windows compile check on every push and pull request (cached NuGet, superseded runs cancelled) |
| `.github/workflows/codeql.yml` | CodeQL static analysis for C# on pushes / PRs to `main` and weekly |
| `.github/workflows/release.yml` | Tag-triggered release: checks tag vs project version, publishes, adds `SHA256SUMS.txt` |
| `.github/dependabot.yml` | Weekly Dependabot updates for NuGet packages and GitHub Actions |
| `.github/SECURITY.md` | How to report a vulnerability privately, scope, and what the app does to protect data |

## Security notes

Please report security problems privately - see [SECURITY.md](.github/SECURITY.md).

- The OAuth token is encrypted with Windows DPAPI and can only be decrypted by the same Windows user
  on the same machine; it cannot be copied to another PC and reused.
- Only the `drive.file` scope is requested: the app can access files it created and nothing else in
  your Drive.
- The app talks only to Google APIs. Nothing is sent to any other server.
- Notes are stored unencrypted in the local SQLite database (protected by your Windows account).

## Known limitations

- Windows only; one Google account per Windows user profile.
- Attachment removals are not propagated to Drive, and remote attachment files are not deleted.
- Files in Drive that were not created by this app are invisible to it (`drive.file` scope).
- Automatic merging is line-based. Two devices editing the same line — or both changing links or
  attachments — still produce a conflict copy, and notes that were never synced since this version
  have no common ancestor, so their first two-sided conflict also falls back to a conflict copy.
- Deletion vs. edit conflicts on different devices: the newer change wins (a restore or edit made after
  a remote deletion resurrects the note; an older local edit is kept as a conflict copy while the
  remote deletion wins).
- Wiki links match notes by title, so renaming a note breaks links that use the old title (and two
  notes with the same title are ambiguous — the first match is opened).
- Recently deleted keeps soft-deleted notes locally; it is not a separate synced folder, and
  **Delete permanently** only removes the note on this computer.
- The local-folder backend is part of the core library and the tests; the desktop UI syncs with Google
  Drive only.

## License

MIT — see [LICENSE](LICENSE).
