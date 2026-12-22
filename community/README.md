# Shared sources

`shared-sources.json` lists install sources that CTRL+Z users shared for apps that winget does not
know. CTRL+Z reads it only when **Suggest sources other users shared** is on in Settings (it is off
by default), and only to suggest a source in Find source. A suggestion is never used until you
choose it.

## How a source gets here

1. A user turns on **Offer to share the sources I choose** in Settings (off by default).
2. After they choose a source in Find source, CTRL+Z opens a new GitHub issue in their browser,
   filled in with the app's name, its publisher and the source. They check it and send it from
   their own account. CTRL+Z itself sends nothing.
3. The maintainer checks that the source is the right app and adds it here.

## Format

```json
{ "name": "App name", "publisher": "Publisher", "source": "winget", "id": "Publisher.App" }
```

- `source` is `winget`, `scoop` (`main/name` or `extras/name`), `chocolatey` or `github`
  (`owner/project`).
- Only ids are allowed, never download links. CTRL+Z drops any entry it cannot check.
- `publisher` may be left out. When both the app and the entry have one, they must match.
