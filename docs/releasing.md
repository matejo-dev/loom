# Releasing loom

Packages are built and published by `.github/workflows/release.yml`, which runs only when someone with write access
starts it: the **Actions** tab, **Release**, **Run workflow**, on `main`.

| Input | Meaning |
|---|---|
| `version` | `X.Y.Z`, not yet used by a tag. `0.Y.Z` is published as a pre-release. |
| `platform` | `all`, `windows` or `linux`. |
| `publish` | Off: a trial, whose packages stay on the run's page for two days. On: the release is published; it needs `all`. |

Run it without `publish` first.

## What it does

1. **Check**: the version's form, the branch, and that the version is new.
2. **Gate**: `gate.yml`, on the same commit.
3. **Build**: `scripts/package.sh` in the gate's container, with no cache. It stops when a package holds a file not on its
   list, a path of the build, or a NuGet package with no row in `THIRD-PARTY-NOTICES.md`.
4. **Verify**: `scripts/verify-linux.sh` in an Ubuntu container with no .NET and no network, and
   `scripts/verify-windows.ps1` on a Windows runner. Both install the package in a new folder, start it and ask it for the
   panel and a reading.
5. **Publish**, only when asked, and only after a reviewer of the environment `release` approves it on the run's page:
   the packages and `SHA256SUMS` on a draft release of the commit that was verified, then the release, which creates the
   tag `vX.Y.Z`. Approve within two days: after that the built packages are deleted and a new run is needed. A run that
   fails in between leaves a draft: delete it and run again.

The tray's windows are not checked by any of this: look at them on Windows before publishing.

## Keep it safe to be public

Run logs, packages and release notes are public as soon as the repository is. So:

- the workflow uses no secret, and only its last job, which runs no code of the repository, can write;
- actions are pinned by commit, and Dependabot updates them;
- the release notes are a fixed text in the workflow: GitHub's generated notes would list people and pull request titles;
- a published version is never replaced: fix it with a new version.

## On your computer

The same scripts run locally, from the repository, in a shell with Docker:

```sh
mkdir -p out
docker run --rm -v "$PWD:/src:ro" -v "$PWD/out:/out" mcr.microsoft.com/dotnet/sdk:10.0.403 sh /src/scripts/package.sh 0.1.0
docker run --rm --init --network none -v "$PWD/out:/packages:ro" -v "$PWD/scripts:/scripts:ro" \
    ubuntu:24.04 bash /scripts/verify-linux.sh 0.1.0
```

On Windows, with loom closed, since one tray runs at a time:

```powershell
powershell -ExecutionPolicy Bypass -File scripts\verify-windows.ps1 -Version 0.1.0 -Packages out
```
