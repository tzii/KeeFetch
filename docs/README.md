# KeeFetch documentation

Start with the [user guide](https://tzii.github.io/KeeFetch/getting-started.html), [privacy details](https://tzii.github.io/KeeFetch/privacy.html) or [contributor guide](../CONTRIBUTING.md).

## Release and engineering records

- [v1.3.0 release notes](releases/v1.3.0.md)
- [Published release verification](validation/2026-09-11-v1.3-publication.md)
- [Release validation and accepted packages](validation/v1.3-release-validation.md)
- [Native-host acceptance](validation/2026-09-10-v1.3-manual-host-results.md)
- [Provider study and scoring limitations](benchmarks/v1.3-provider-study.md)
- [Repository cleanup and archive record](validation/2026-09-11-repository-cleanup.md)

Dated plans and validation reports describe the state at the time they were written. The [latest release](https://github.com/tzii/KeeFetch/releases/latest) and current user guide describe the shipped product.

## Files

| File | Description |
|------|-------------|
| `assets/keefetch-banner.svg` | Original, code-authored README banner matching the official website; no external assets or scripts |
| `../site/assets/media/*.png` | Native 150% DPI v1.4/v1.4.1 first-run, settings, menus, populated groups, confirmation, and results captures shared with the website |
| `../site/assets/media/*.mp4` | Native v1.4 MP4 walkthrough clips (`first-run-and-group.mp4`, `single-entry.mp4`, `undo-a-run.mp4`) for the website |
| `demo-single-entry.gif` | v1.4 README demo: single-entry right-click favicon fetch (< 2 MB) |
| `demo-first-run-group.gif` | v1.4 README demo: first-run profile choice and group fetch (< 2 MB) |
| `demo-undo.gif` | v1.4 README demo: group fetch followed by Undo this run (< 2 MB) |
| `usage-single.gif` | Legacy pre-1.3 single entry demo (retained for archive) |
| `usage-group.gif` | Legacy pre-1.3 bulk group demo (retained for archive) |
| `usage-android.gif` | Legacy pre-1.3 Android `androidapp://` mapping demo (retained for archive) |
| `usage-maintenance.png` | Legacy pre-1.3 database-wide maintenance screenshot (retained for archive) |
| `availability-first-reliability-implementation.md` | File-by-file implementation summary for the reliability redesign |
| `availability-first-reliability-validation.md` | Build/test/packaging validation commands and outcomes |
| `availability-first-reliability-regression.md` | Regression corpus and test coverage summary |

## Recording Guidelines

The three GIFs and the maintenance image above show the pre-1.3 interface and are no longer used in the README. Current screenshots live in `site/assets/media/` so the README and website use the same files.

If updating or re-recording demos:

1. **Theme:** Use standard Windows theme (works for both dark/light mode users)
2. **Tool:** Use [ScreenToGif](https://www.screentogif.com/) or similar
3. **Specs:** 800px width, <2MB per GIF, 30fps
4. **Cursor:** Highlight clicks with cursor effects
