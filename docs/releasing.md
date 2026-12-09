# Releasing

Releases are built by [`.github/workflows/release.yml`](../.github/workflows/release.yml) when a `v*` tag
is pushed. The workflow runs the tests, publishes the app, zips it, builds the Inno Setup installer
([`installer/ObsoHwAssistant.iss`](../installer/ObsoHwAssistant.iss)), writes `SHA256SUMS.txt`, and creates
a GitHub release with generated notes. The version comes from the tag (`v0.2.0` becomes `0.2.0`).

## Cut a release

1. Make sure `develop` is green and contains everything for the release.
2. Open a pull request from `develop` into `main` and merge it once CI passes.
3. Tag the merge commit on `main` and push the tag:

   ```powershell
   git checkout main
   git pull
   git tag vX.Y.Z
   git push origin vX.Y.Z
   ```

4. Watch the **Release** workflow in the Actions tab. When it finishes, the release appears under
   Releases with the installer, the zip, and `SHA256SUMS.txt`.
5. Edit the generated notes if needed. A tag with a suffix (for example `v0.2.0-rc1`) is marked as a
   pre-release.

## Who can release

Any pushed `v*` tag publishes a release, so only maintainers should create tags, and only on `main`.
Protect this with a repository tag ruleset that restricts creating and deleting `v*` tags to maintainers.

## Notes

- The installer is unsigned, so Windows SmartScreen may warn on first run. Users can check the download
  against `SHA256SUMS.txt`.
- A silent install (`/VERYSILENT`) aborts if the .NET 10 Desktop Runtime is missing, since there is no
  one to answer the prompt. Install the runtime first.
- Never move or reuse a published tag. If a release is broken, fix forward with the next version.
- Running the workflow by hand (workflow_dispatch) builds everything but does not create a release.
- To try the installer locally, install Inno Setup 6, run
  `dotnet publish src/ObsoHwAssistant -c Release -o publish`, then
  `ISCC.exe /DAppVersion=0.0.0 installer\ObsoHwAssistant.iss`. The result is in `installer\Output`.
