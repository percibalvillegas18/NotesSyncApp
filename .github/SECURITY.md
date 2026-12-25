# Security policy

## Supported versions

Only the latest release receives security fixes.

| Version | Supported |
| --- | --- |
| 1.6.x (latest) | Yes |
| 1.5.x and older | No |

## Reporting a vulnerability

Please do not open a public issue for security problems.

Report privately through GitHub: open the **Security** tab of this repository and click
**Report a vulnerability**. That opens a private advisory that only you and the maintainer can see.

Please include:

- the app version (shown in the release you downloaded),
- steps to reproduce and what an attacker could do,
- any logs or screenshots you think help (remove personal data — your notes and tokens are not needed).

You can expect an initial reply within about a week. A fix is released as a new version, and the
advisory is published once a fixed release is available.

## Scope

In scope:

- Google sign-in and token storage (`SecureTokenStore.cs`, `GoogleDriveSyncService.cs`)
- Google Drive sync, file handling and attachment downloads (`NotesSyncApp.Core/Sync/`)
- The Markdown preview (HTML injection, script execution inside WebView2)
- SQLite handling, backups and restore (`LocalStore*.cs`, `AppServices.cs`)

Out of scope:

- Attacks that require an attacker to already control your Windows account, your local files or
  your Google account
- The Google Cloud project and OAuth client you created yourself (that is your own configuration)
- Missing code signing, or updates: the app has no auto-updater — releases are downloaded manually

## How the app protects your data

- The OAuth refresh token is encrypted with Windows DPAPI (current-user scope) and stored in
  `%LocalAppData%\NotesSyncApp\GoogleAuthToken\*.dpapi`; it cannot be reused on another PC or
  Windows account.
- Only the `drive.file` scope is requested: the app can see only files it created in your Drive.
- The app talks only to Google APIs. There is no telemetry and no other network traffic.
- The Markdown preview disables raw HTML and strips active URLs. Wiki links use the internal
  `notesync://` scheme, which the app intercepts and never sends to the network.
- Attachments are downloaded to a temporary file first, and file names are sanitized, so a crafted
  Drive file name cannot write outside the attachments folder.
- Notes are stored unencrypted in the local SQLite database, protected by your Windows account.
