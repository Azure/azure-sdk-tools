# perf-automation

## Overview
`perf-automation` is a tool to run multiple perf tests in any languages and collect the results in a single JSON file.

## Walkthrough
1. [Install the .NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) (use the SDK version specified by the repository's `global.json`).

2. `git clone https://github.com/Azure/azure-sdk-tools`

3. `cd azure-sdk-tools/tools/perf-automation/Azure.Sdk.Tools.PerfAutomation`

4. Copy `config.sample.yml` to `config.yml` and update paths to language repos.  Unused languages can be deleted.

5. Run `dotnet run -- --help` to view available command-line arguments

6. Example (.NET): `dotnet run -- run --language Net --language-version 10 --repo-root <path-to-azure-sdk-for-net> --tests-file <path-to-azure-sdk-for-net>/sdk/storage/Azure.Storage.Blobs/perf-tests.yml --tests download --arguments 10240 --dry-run`

7. Example (Go): `dotnet run -- run --language Go --language-version 1.27 --repo-root <path-to-azure-sdk-for-go> --tests-file <path-to-azure-sdk-for-go>/sdk/storage/azblob/testdata/perf/perfautomation-tests.yml --tests download --arguments 10240 --dry-run`

8. View results in file `results/results.json`

## Supported Languages

| Language | `--language` value | Supported release lines | Pipeline default `--language-version` |
| -------- | ------------------ | ----------------------- | ------------------------------------- |
| .NET     | `Net`              | 10, 11                  | `10`                                  |
| Java     | `Java`             | 8, 11, 17, 21, 25 (LTS) | `25`                                  |
| JS       | `JS`               | 22, 24, 26              | `26`                                  |
| Python   | `Python`           | 3.11, 3.12, 3.13, 3.14, 3.15 | `3.15`                            |
| Cpp      | `Cpp`              | SDK repository toolchain | `N/A`                                |
| Rust     | `Rust`             | SDK repository toolchain | `N/A`                                |
| Go       | `Go`               | 1.26, 1.27              | `1.27`                                |

Keep release lines aligned with the upstream [.NET](https://dotnet.microsoft.com/platform/support/policy/dotnet-core), [Temurin](https://adoptium.net/support/), [Node.js](https://nodejs.org/about/previous-releases), [Python](https://devguide.python.org/versions/), and [Go](https://go.dev/doc/devel/release) support policies. Defaults use the newest LTS release, or the newest stable release for Python and Go, which do not designate LTS releases. Java 8 and 11 remain supported LTS releases.

`tests.yml` selects one version per language per run, and Azure DevOps restricts each `*LanguageVersion` parameter to the versions above; the CLI requires an explicit `--language-version`. The selected SDK repository revision, its dependencies, and the agent image must support that version. In particular, .NET perf projects must target `net<version>.0`, and the SDK repository's `global.json` must select an SDK capable of building that target. Installing .NET 11 alone does not override a repository pinned to the .NET 10 SDK. C++ and Rust use the SDK repository's toolchain configuration rather than `--language-version`.

### NuGet authentication

The shared perf pipeline runs `NuGetAuthenticate@1` before language setup and restores, using the pipeline's build identity for same-organization Azure Artifacts feeds. To save packages from upstream sources into the `azure-sdk-for-net` feed, that identity needs the **Feed and Upstream Reader (Collaborator)** role; authentication does not grant feed permissions. See [Azure Artifacts pipeline permissions](https://learn.microsoft.com/azure/devops/artifacts/feeds/feed-permissions#pipelines-permissions). Local runs need their own Azure Artifacts credentials.

### Go-specific notes

- Go perf runs are sync-only; the `--no-async` flag is applied automatically.
- The `--repo-root` must point to a local clone of [`Azure/azure-sdk-for-go`](https://github.com/Azure/azure-sdk-for-go).
- The `--tests-file` should point at a service's `perf-tests.yml` inside the Go SDK repo (for example `sdk/storage/azblob/perf-tests.yml`).
- Go perf projects in `azure-sdk-for-go` are committed with a `replace` directive in their `go.mod` that points the SDK package at the in-repo source (for example, `sdk/storage/azblob/testdata/perf/go.mod`), so the perf harness runs against the checked-out source by default.
- Throughput is parsed from lines matching the standard perf format, e.g. `Completed 721 operations in a weighted-average of 30.00s (24.033 ops/s, 0.042 s/op)`.
