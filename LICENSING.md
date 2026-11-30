# CTRL+Z licensing

This repository uses two licenses. Each one covers its own part:

| Part | License | Open source? |
| --- | --- | --- |
| First-party material **outside** `pro/` | [AGPL-3.0-only](LICENSE) | Yes |
| First-party material **inside** [`pro/`](pro/) | [Elastic License 2.0](pro/LICENSE) (`Elastic-2.0`) | No, it is **source-available** |

"First-party" means work made for the CTRL+Z project, including accepted contributions.
Contributors keep the copyright in their work unless they agree otherwise. Third-party components and assets, such as the
full-colour app icons, keep their own terms (see [`THIRD_PARTY.md`](THIRD_PARTY.md)). The license
texts themselves belong to their publishers.

**There is no Pro code today.** `pro/` holds only its license and a README, and nothing in it is
part of any build. The CTRL+Z app, its command line and its installers do not include anything
from `pro/`.

This document explains how the licenses apply. It does not replace or change the license texts.

## The app: AGPL-3.0-only

CTRL+Z is free software licensed under the **GNU Affero General Public License, version 3.0 only**
(`AGPL-3.0-only`). The full text is in [`LICENSE`](LICENSE). That file is the official, unmodified
license text published by the Free Software Foundation and is the authoritative version.

This covers the whole application as it is today: scanning, profiles, the install engine, install
sources, the catalog, browser backup and restore, the pre-wipe checklist, Keep your files, tweaks,
the command line, the UI, and the tests.

AGPL-3.0 is a strong copyleft license with a network clause. If you run a modified version as a
network service, you must offer the corresponding source to that service's users. CTRL+Z is a
local-first Windows desktop application: it has no telemetry and no server component, so in normal
use the ordinary GPL obligations apply — if you distribute a build, modified or not, you must make
its corresponding source available under the same license, as the license describes.

Every first-party source file outside `pro/` carries the SPDX identifier at the top, in the comment
syntax native to that file type:

```csharp
// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1
```

Rendered in XAML as `<!-- SPDX-License-Identifier: AGPL-3.0-only -->` and in PowerShell and Inno
Setup scripts with `#` and `;` respectively.

## The `pro/` folder: Elastic License 2.0

`pro/` is reserved for future Pro features. First-party material in it is licensed under the
**Elastic License 2.0**, and its licensor is the CTRL+Z copyright holder (`iam-groot1`). The full
text is in [`pro/LICENSE`](pro/LICENSE). That file is Elastic's official, unmodified text and is not
CTRL+Z's own work. CTRL+Z is not affiliated with or endorsed by Elastic.

Source-available means anyone can read the code, and can use, change and share it within the
license's limits. Those limits include not bypassing license-key functionality and not offering the
software as a hosted or managed service. Because of these limits it is not an open-source license,
and Pro code must not be described as open source.

Source files in `pro/` use this header instead:

```csharp
// SPDX-License-Identifier: Elastic-2.0
// Copyright (c) 2026 iam-groot1
```

## Rules that keep the two parts separate

- **What is free stays free.** An existing free feature is never moved into `pro/` or put behind a
  paywall, and code released under AGPL-3.0-only is not moved into `pro/`. People who already have
  that code keep their AGPL-3.0 rights.
- **The app never depends on `pro/`.** It must build, pass its tests and work without that folder.
- **No Pro code yet.** AGPL-3.0 and the Elastic License 2.0 cannot simply be combined in one
  program. Before any code is added to `pro/`, or anything from it is combined with the app, the
  project must first publish clear, legally reviewed terms that allow that combination. **This
  document is not that permission.** Until then, tests fail if `pro/` holds anything other than its
  license and README. They also look for common ways a build, release or installer file could refer
  to it, including some wildcards over a parent folder. They cannot catch every reference, so
  reviews must check for them too.
- **Never in this repository:** private signing keys, signing secrets, real license keys,
  production server code, or customer data.

## Earlier releases and history

Versions up to and including **v1.1.3** were published under the MIT License. Those releases, their
git tags, and their source archives are unchanged and remain available under the MIT terms. You may
continue to use, fork, and redistribute any release up to and including v1.1.3 under MIT.

Every version from **v1.2.0** on is under AGPL-3.0-only. The license changed in commit `a5a98c0`
(16 November 2026). Earlier commits, including those between v1.1.3 and that change, remain under
MIT. Adding `pro/` does not change the license of any earlier version, and no earlier license grant
is revoked. Copies and commits published earlier keep
the license they were published under. The public repository history is preserved as-is.

## Contributions

Contributions outside `pro/` are accepted under AGPL-3.0-only. **Outside contributions to `pro/` are
not accepted yet.** See [`CONTRIBUTING.md`](CONTRIBUTING.md).

## Third-party components

See [`THIRD_PARTY.md`](THIRD_PARTY.md) for every dependency and its license, and for the AGPL-3.0
compatibility assessment of each one.
