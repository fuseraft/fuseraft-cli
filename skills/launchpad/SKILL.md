---
name: launchpad
description: Cut a fuseraft release — the CLI and fuseraft-web from a signed v* tag on a green commit, the VS Code extension from a version-bump PR — then verify the released artifact and add curated notes. Trigger when the user asks to release, cut, tag or ship a version of fuseraft-cli, fuseraft-web or fuseraft-vscode. Only on an explicit ask: a release is never implied by a merge.
compatibility: Requires git with tag signing configured, the gh CLI signed in to the fuseraft org, and npm for the extension.
---

# Launchpad

Every fuseraft release follows the same shape: release from a green commit, let CI build it, prove the
published artifact is the one you meant, then write notes a user can act on. No version file exists for
the CLI or web: MinVer reads the tag.

## Arguments

Text after `$launchpad`, for example `$launchpad cli web 1.49.0 --dry-run`:

| Argument | Meaning |
|---|---|
| `cli`, `web`, `vscode` | The products to release, in the order given. Required: a release is never inferred. |
| `<version>` | The version, without the `v`. Default: the next minor version (patch if the range holds only fixes); say which and why. |
| `--dry-run` | Check CI, pick the version and draft the notes, but don't tag, merge or publish. |

Without a product, it asks which ones; it never guesses. Words that aren't listed here are context for the task, not errors.

## When to Use

Only when the user asks for a release. Merging a PR, or "ship it" about a PR, is not a release ask.
Ask once which products are in it if that isn't clear; the usual order is CLI, then web and the
extension when they depend on it.

## Choose the version

- **Minor** (`v1.49.0`) for anything new or changed, including breaking team-file changes.
- **Patch** (`v1.48.5`) for bug fixes only.
- Read what's in it: `git log vPREV..origin/main --format='%h %s%n%b'`. The release covers every
  commit since the last tag, not only the latest PR.

## CLI and fuseraft-web (tag-driven)

1. **Make sure it's merged.** `gh pr view <n> --json state,mergeCommit`: the user saying "merged" can
   come before the merge lands.
2. **Wait for green CI on the exact commit.** List by branch (`gh run list --branch main --workflow CI`)
   because `--commit` can return nothing right after a push, then
   `gh run watch <id> --exit-status`. A known flake may need `gh run rerun --failed`; anything else is a
   blocker, not a rerun.
3. **Web only: bump the CLI it bundles.** `Dockerfile`'s `FUSERAFT_CLI_VERSION` (both `ARG` lines) goes
   to the latest CLI release, through its own PR, merged and green before the web tag.
4. **Tag the commit explicitly**, signed and annotated, then push it:
   ```bash
   git fetch origin && git tag -a vX.Y.Z <commit> -m "vX.Y.Z" && git push origin vX.Y.Z
   ```
   Tag the merge commit by hash, never `HEAD` of whatever is checked out. If an auto-mode or
   permission check blocks the push, stop and tell the user; don't work around it.
5. **Watch the tag run** to the end: build and test, a publish job per runtime (5 archives; the job
   also fails if the bundled .NET runtime isn't the latest patch), the GitHub release, and for web the
   container image.
6. **Verify the artifact, not the build.** Download one asset into a temp directory under `~/.cache`
   (`/tmp` can hit a quota), check `--version` prints `X.Y.Z+<commit>`, and exercise the feature the
   release is about. The binary is compressed, so grepping it for strings proves nothing. For web,
   run the released server against an isolated home (`FUSERAFT_HOME`, data directory) and check
   `/login`, `/setup` and the static assets return 200; nothing may land in the real `~/.fuseraft`.
7. **Write curated notes** above the auto-generated PR list, with `gh release edit vX.Y.Z --notes-file`:
   a one-paragraph intro, then `## New` / `## Changed` / `## Fixed` (and `## Heads-up` for anything a
   user must do) with bold lead-ins. Keep internal data out: no work hostnames, slides or usage numbers.

## VS Code extension (PR-driven)

1. A release PR with only the version bump, the lockfile synced (`npm install --package-lock-only`)
   and a `CHANGELOG.md` entry (say which CLI version a feature needs).
2. The repo has no PR CI: run `npm test` (it compiles first) locally before merging.
3. Merging to `main` runs `publish.yml`, which publishes to the Marketplace and Open VSX and
   announces on Discord. Watch the run, then check both stores serve the new version (Open VSX
   usually within minutes; the Marketplace can lag).
4. Release the extension after the CLI release it depends on, never before.

## Afterwards

- Report: version, commit, jobs passed, the artifact check, the notes link.
- If the user's installed binary should move to it, `fuseraft update` (note that a dev build earlier
  on `PATH` can shadow it: check `which fuseraft`).

## Rules

- Never tag a commit whose CI isn't green, and never force-push or move a published tag.
- Never release a product the user didn't name.
- Curated notes describe what users get and must do, not how it was built.
