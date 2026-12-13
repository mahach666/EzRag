# Releasing

A release is a tag `vX.Y.Z`. The tag starts [`release.yml`](https://github.com/mahach666/EzRag/blob/main/.github/workflows/release.yml), which checks the version, builds, runs the
tests, packs the `EzRag` .NET tool, starts the installed tool once as a smoke test, creates a GitHub Release with the
package and `SHA256SUMS.txt`, and then pushes the package to nuget.org. A second workflow, [`images.yml`](https://github.com/mahach666/EzRag/blob/main/.github/workflows/images.yml),
builds the two Docker images and pushes them to `ghcr.io/mahach666/ezrag` and `ghcr.io/mahach666/ezrag-docling`
(tags `X.Y.Z` and `latest`, `linux/amd64`), then starts them once as a smoke test.

Only the `EzRag` tool package is published. `EzRag.Core` is a project of the tool, not a package of its own: it depends
on a prerelease of Lucene.Net, which nuget.org does not accept in a stable package (`NU5104`).

## One-time setup

1. **Repository name.** The Trusted Publishing policy checks the repository, so it must be `mahach666/EzRag`.
2. **Trusted Publishing policy** on nuget.org (account menu / Trusted Publishing). Package owner `mahach`, scope "Push new
   packages and package versions", package glob `EzRag*`, publisher GitHub Actions, repository owner `mahach666`,
   repository `EzRag`, workflow file `release.yml`, no environment. A policy for a private repository is active for 7 days
   and becomes permanent after the first successful push (use "Activate for 7 days" again if the first release is late).
   No API key is stored anywhere: the workflow exchanges its OIDC token for a short-lived key.
3. **Environment `nuget`** (Settings / Environments). The nuget job uses it. GitHub creates it on the first run without
   rules; add **Required reviewers** if every push to nuget.org should wait for a click.
4. **GitHub Actions must be able to run.** If the account's billing is blocked, jobs end with zero steps and "recent account
   payments have failed or your spending limit needs to be increased": fix Billing & plans first.
5. **GHCR packages.** A package that a workflow creates is private. After the first run open the profile's Packages, then
   `ezrag` and `ezrag-docling`, Package settings, Change visibility, Public (GitHub has no API for it). Do it once for each
   of the two packages; later versions keep the setting. To build the images of a tag that was pushed before `images.yml`
   existed, run the workflow by hand (Actions / Images / Run workflow) and type the tag.
6. A new package ID is validated before it is listed, so the first version can take several minutes to appear. If nuget.org
   refuses the first push of a new ID through the policy, push `EzRag.<version>.nupkg` once by hand with an API key that is
   scoped to that ID and delete the key afterwards.

## Each release

1. Update [`CHANGELOG.md`](https://github.com/mahach666/EzRag/blob/main/CHANGELOG.md): rename `[Unreleased]` content into a section `## [X.Y.Z] - date` (the workflow fails without it)
   and keep an empty `[Unreleased]` above it.
2. Set `<Version>` in `Directory.Build.props` to `X.Y.Z`. The tag must be exactly `vX.Y.Z`, otherwise the workflow stops.
3. Merge to `main`, check that the CI run is green.
4. Tag the merge commit and push the tag:

   ```bash
   git tag vX.Y.Z && git push origin vX.Y.Z
   ```

5. Watch the run (Actions / Release). When it finishes, `dotnet tool install -g EzRag --version X.Y.Z` works and the
   GitHub Release has the package and the checksums.

To push the package of an existing release to nuget.org again (for example when the policy was created after the
release), run the workflow by hand (Actions / Release / Run workflow) and type the tag.

Check a package locally before a release:

```bash
dotnet pack src/EzRag.Server -c Release -o artifacts
dotnet tool install --tool-path ./tooltest --add-source artifacts EzRag
./tooltest/ezrag
```

The package is about 90 MB because it carries the native libraries of PDFium, SkiaSharp and SQLite for the common desktop
and server platforms (`ToolRuntimesToKeep` in `src/EzRag.Server/EzRag.Server.csproj`); nuget.org refuses packages over
250 MB, so watch the size when adding dependencies.
