# brand-keeper version pin

This directory pins [`@azure-tools/brand-keeper`](https://dev.azure.com/azure-sdk/public/_artifacts/feed/azure-sdk-tools),
which proposes the `DisplayName` and `ServiceName` for new packages during
`eng/common/scripts/Validate-All-Packages.ps1`. The tool's source is in the Azure SDK tools
`js/brand-keeper` project.

- `package.json` pins the exact tool version as its only dependency. There is no lockfile.
- `.npmrc` points at the public azure-sdk-tools feed, which allows anonymous reads.

The tool is published as a single bundled file with no JavaScript dependencies. Its only
dependencies are exact-pinned native packages for the current platform, so the exact version in
`package.json` makes the install reproducible and no lockfile is needed.

## Usage

```bash
npm install --prefix <dir> --no-package-lock
npm exec --prefix <dir> --no -- brand-keeper propose \
  --package-info <PackageInfo.json> --language <Language> --repo-root .
```

`<dir>` must contain copies of `package.json` and `.npmrc`.

`Validate-All-Packages.ps1` checks whether each .NET, C++, Java, JavaScript or Python package
already has a work item. For a brand-new package (no work item yet), it calls
[`Resolve-PackageWorkItemNames.ps1`](Resolve-PackageWorkItemNames.ps1), passing the repo's
`$Language` (`dotnet`, `cpp`, `java`, `javascript` or `python`). The helper copies `package.json` and
`.npmrc` to a temp folder, installs the pinned version there and runs the tool with `npm exec`. It needs Node.js 22.12 or newer and a `COPILOT_GITHUB_TOKEN` (from
`eng/common/pipelines/templates/steps/login-to-copilot.yml`). The names are used only when the
tool exits 0 and they contain only letters, digits, spaces and hyphens. Any failure leaves the
names as `unknown`; it never fails the build.

## Updating the pinned version

Replace the `@azure-tools/brand-keeper` version in `package.json` with an exact version (no range)
published to the azure-sdk-tools feed.
The tool's CI saves the Linux, Windows and macOS x64 native packages to the feed when it
publishes. A platform whose native package is missing from the feed still installs cleanly but
leaves the names as `unknown`.
