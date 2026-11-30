# Contributing to CTRL+Z

Thanks for helping improve CTRL+Z. The project is local-first and stays that way: no telemetry, no
account, no server component.

## License of your contributions

First-party material outside `pro/` is licensed under **AGPL-3.0-only**, and first-party material in
`pro/` under the **Elastic License 2.0**. Third-party components and assets keep their own terms.
See [`LICENSE`](LICENSE), [`pro/LICENSE`](pro/LICENSE), [`THIRD_PARTY.md`](THIRD_PARTY.md) and
[`LICENSING.md`](LICENSING.md).

**Outside contributions to `pro/` are not accepted yet.** They need a Contributor License Agreement,
which has not been written. You may also be asked to sign one for changes outside `pro/` (see below).

By submitting a contribution outside `pro/` — a pull request, patch, or any other change — you agree
that your contribution is licensed under AGPL-3.0-only, and that you have the right to license it on
those terms. Do not submit code you cannot license this way, including code copied from a project
whose license is incompatible with AGPL-3.0.

Every first-party source file outside `pro/` must carry this SPDX header at the top, in the comment
syntax for that file type. A test checks C#, XAML, PowerShell, Inno Setup and JavaScript files:

```csharp
// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1
```

XAML uses `<!-- SPDX-License-Identifier: AGPL-3.0-only -->`, PowerShell uses `#`, and Inno Setup
scripts use `;`. New files need the header; generated output under `bin/` and `obj/` does not.

## Workflow

1. Branch from `main` with a focused name, for example `fix/winget-parser`.
2. Keep the change scoped; avoid unrelated reformatting.
3. Add or update tests for behaviour changes.
4. Run the build and the test suite:

   ```powershell
   dotnet build CTRL+Z.sln -c Release
   dotnet test
   ```

5. Open a pull request with a short summary and the test evidence. Do not merge it yourself.

## Keeping the README roadmap in sync

`README.md` has a "What's coming" block that is **generated** from the "Sections" list in
`ROADMAP.md`. Do not edit the lines between `<!-- roadmap:start -->` and `<!-- roadmap:end -->`
by hand. Change the status or title in `ROADMAP.md`, then regenerate:

```powershell
pwsh -File build/sync-readme-roadmap.ps1
```

On Windows PowerShell use `powershell -File build/sync-readme-roadmap.ps1` instead. CI runs the same
script with `-Check` and fails the pull request if the block is stale.

## Adding or fixing a translation

The app's English text lives in `src/CtrlZ.App/Resources/Strings.resx` (screens and messages) and
`src/CtrlZ.Core/Resources/CoreStrings.resx` (install, preview, readiness and safety messages). A
translation is a copy of each named for the language, for example `Strings.fr.resx` and
`CoreStrings.fr.resx`, with the same keys and translated values.

- Keep every `{0}`, `{1:N0}` and similar placeholder; you may move it within the sentence.
- Keep leading and trailing spaces: many values are joined to the next one.
- Line breaks are real line breaks in the file, never `\n`.
- Keys ending in `_One` and `_Other` are plural forms. Languages with more forms add `_Zero`,
  `_Two`, `_Few` or `_Many` (the Unicode CLDR categories); a missing form falls back to `_Other`.
- A key you leave out shows in English, so a partial translation still works.
- Add the language code to `AppLanguage.Supported` in `src/CtrlZ.App/Localization/AppLanguage.cs`
  and to `SatelliteResourceLanguages` in `build/publish.ps1`. A test checks that the three agree,
  and that every value keeps English's keys, placeholders and edge spacing.
- A right-to-left language (such as Arabic) mirrors every window by itself. Paths, ids, commands
  and logs stay left to right: give any new window `FlowDirection="{x:Static l:AppLanguage.FlowDirection}"`,
  and any new text in the code font `FlowDirection="LeftToRight"`. A test checks both.

## What not to submit

- Secrets of any kind: private keys, signing secrets, certificates, tokens, or real license keys.
- Anything in `pro/`, for now (see [`LICENSING.md`](LICENSING.md)), or a dependency from the app on
  that folder.
- Production server code or customer data. Those never belong in this repository.
- Telemetry or analytics.
- Weakening the free core, moving an existing feature behind a paywall, or moving AGPL code into
  `pro/`.

## Third-party code

New dependencies outside `pro/` must have an AGPL-3.0-compatible license and must be recorded in
[`THIRD_PARTY.md`](THIRD_PARTY.md) with their version and license. Do not vendor third-party source
without documenting its license. `pro/` has no dependencies today; any future one must be reviewed
for every license it would be combined with.

## Contributor License Agreement (placeholder)

<!-- TODO(owner): replace this section with the real CLA before it is needed. The text below is a
     placeholder description only and is deliberately not a license grant. -->

The project owner may ask contributors to sign a Contributor License Agreement (CLA) before their
contribution is accepted, whether it is for the AGPL-3.0-only app or, later, for `pro/`. The purpose
is to make clear which other terms, if any, the project owner may offer that contribution under.
Those terms have not been decided, including any extra AGPL-3.0 permission for combining the app
with `pro/`. A CLA would not change the rule that AGPL code is never moved into `pro/` (see
[`LICENSING.md`](LICENSING.md)).

**TODO — CLA text not yet written.** The CLA document itself has not been drafted or reviewed yet.
Until it is added to this repository, this section is a placeholder and grants no rights beyond the
AGPL-3.0-only license described above. Contributors will be told explicitly, in the pull request,
if a signed CLA is required for their change.
