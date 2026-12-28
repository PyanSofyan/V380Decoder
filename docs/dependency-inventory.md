# Dependency inventory and license evidence

This audit is independent of the project's unresolved source-code licensing
question. It records facts about restored dependencies and built artifacts;
it does not grant permission to redistribute, determine license compatibility,
or imply that V380Decoder has adopted a license.

## CI artifacts

The Build workflow uploads these artifacts:

| Artifact | Scope |
| --- | --- |
| `nuget-dependency-inventory` | Actual application and test restore graphs, separately |
| `docker-sbom-linux-amd64` | Linux amd64 image |
| `docker-sbom-linux-arm64` | Linux arm64 image |
| `docker-sbom-linux-arm-v7` | Linux arm/v7 image |

Each Docker artifact includes a CycloneDX SBOM scanned from the locally built
image by the already-pinned Trivy tool, its image ID and source commit,
the actual .NET runtime list, and FFmpeg/x264 build information, notice and
binary checksum. Static native code can be missed by an automated scanner:
the FFmpeg/x264 evidence is mandatory and separate from the Trivy result.
Image IDs identify the locally scanned images, not a registry manifest digest.
The existing vulnerability audit remains separate from this inventory.

Each portable release for Linux x64/arm64/arm and Windows x64/x86 includes
`V380Decoder-dependencies.json` generated from its post-publish NuGet
restore graph. The archive verification checks the report's scope, target and
source commit. The whole archive remains covered by the release SHA-256
manifest. FFmpeg/x264 pins and their separately distributed corresponding
source remain as documented in the release build information.

The NuGet inventory records direct and transitive packages, resolved versions,
dependency requirements per target, declared framework references and
download dependencies (including runtime packs when reported by NuGet).
The reader supports NuGet assets formats v3 and v4 (.NET SDK analysis level
10.0.300 or newer). v4 target aliases are kept separate even if they resolve
to the same framework. The report records both the assets format version and
the effective framework; unknown formats are rejected.
Hashes from the restore file are recorded as restore metadata, not claims
of independent hash validation. Trimming and single-file packaging mean
the restore graph is not an exact list of files or code in the final binary.

License evidence comes from restored package nuspec metadata, offline:

- `expression`: the package's declared expression, not a reviewed approval.
- `file`: declared license file and SHA-256 for manual inspection.
- `legacy-url`: a deprecated URL; not fetched or converted into a guessed license.
- `review`: absent, invalid or unavailable evidence, or a non-exact download version.

No package is automatically deemed compatible. Framework and SDK licenses,
Windows runtime notices, build-time/toolchain packages, correct corresponding
source, historical releases and source-code provenance require additional
review. A successful CI inventory is not a legal compliance determination.

## Run locally

After restoring the solution with the supported .NET SDK, run the following
from the repository root:

```sh
dotnet restore V380Decoder.sln
python3 scripts/dependency_inventory.py --assets obj/project.assets.json \
  --scope application --source-commit "$(git rev-parse HEAD)" --output application.json
python3 scripts/dependency_inventory.py --assets tests/V380Decoder.Tests/obj/project.assets.json \
  --scope test --source-commit "$(git rev-parse HEAD)" --output test.json
python3 -m unittest discover -s tests/dependency_inventory
```

Generate each portable report only after the actual RID-specific publish.
Do not commit raw `project.assets.json` files: they can contain absolute
package-cache paths and restore sources. The inventory intentionally does not
include those fields. Inspect the CI reports before deciding which license
evidence to collect and which dependencies to gate explicitly.
