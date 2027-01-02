# Typed client API reference

## Read the offline preview

Open a [CI Build run](https://github.com/oracle/coherence-dotnet-extend-client/actions/workflows/build.yml) for the revision you want. Download `client-api-<version>-<commit>` from **Artifacts**, extract the entire ZIP and open `index.html`. The artifact is available for the workflow's retention period. Sign in to GitHub to download it.

Choose [.NET 10 or 11](../../doc/client-support.md) in the preview to browse the public API by package and type. It also includes the provider support matrix, typed session, gRPC and POF guides, the [migration walkthrough](../../samples/OrderMigration/README.md) with its C# and Extend XML, and [Topics](../../tests/TopicInterop/README.md). All of these work offline. GitHub source links require a connection.

The documentation job builds the PR head or the triggering commit. `checks.json` records the source SHA, package identities and hashes, API counts, checked links and output hashes. The artifact contains documentation only. It is a temporary development preview. Public hosting and release qualification remain separate.

## Generate Markdown

From the repository root, build the solution with the .NET 11 SDK and the .NET 10 and 11 targeting packs installed. Then run the same command as the [CI build](../../.github/workflows/build.yml).

```sh
dotnet build --configuration Release
dotnet run --project tools/client-api --configuration Release
```

Open `artifacts/client-api/net10.0.md` or `artifacts/client-api/net11.0.md` in a Markdown viewer. These local files are generated from the Release binaries. Rebuild the solution after changing the source.

The generator reads `Coherence.Client`, `Coherence.Client.Extend`, `Coherence.Client.Grpc` and `Coherence.Pof`. It uses Roslyn from the installed SDK to match compiled symbols to the C# compiler's XML documentation IDs. That preserves overloads, generic parameters, nullability, default arguments and extension method signatures. Internal protocol messages and transport implementations stay out of the public reference.

The command fails if a required binary or XML file is missing, the assembly names disagree, a package exposes no public types or a public symbol covered by the check lacks a summary. It checks public types and their declared ordinary methods, properties, events, constants and parameterized constructors. Inherited members, compiler-generated helpers and parameterless constructors are outside this check. The existing [classic reference](../../doc/api/index.md) and its DocFX build remain separate.

## Build and check the offline bundle

Run the Markdown commands above in a Git checkout. With Python 3.8 or later and Pandoc on your path, run both commands below from the repository root.

```sh
python3 tools/client-api/preview.py
python3 tools/client-api/test_preview.py
```

Open `artifacts/client-api/preview/index.html`. Local source links use the current commit, so changes in the working tree may differ from GitHub.

The preview script packs the existing Release outputs into a temporary directory. It extracts the DLLs and XML files for each target, checks their bytes against the build and runs the same Roslyn generator with `--package-lib` on those files. The classic assembly supplies type information for Extend. Both generated Markdown files must match the original references byte for byte.

The renderer checks offline links and anchors and verifies repository source paths against the pinned Git tree. It does not crawl third-party sites. The tests cover the exact files to upload, the migration source, missing package documentation, changed references and broken links. The [gRPC and Extend job](../../tests/scripts/test-grpc-cache.py) separately exercises the migration program on both runtimes against the Java fixtures.
