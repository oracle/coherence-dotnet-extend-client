# Verify prebuilt .NET packages

[Issue #71](https://github.com/oracle/coherence-dotnet-extend-client/issues/71) separates signed candidate verification from preview CI. The checks use no signing keys or publishing credentials. A passing rehearsal leaves #71 open.

## Rehearse locally

Run from the repository root with the .NET 11 SDK, both target frameworks and runtimes (including ASP.NET Core), JDK 21, Maven, Python 3.9+ and access to NuGet and Maven Central. Leave loopback ports 18844–18846 free. Start with an empty staging directory.

```sh
for project in Coherence.SessionStore Coherence.Client.Extend Coherence.Client.Grpc; do
    dotnet build "src/$project" -c Release -m:1 || exit 1
done
for project in src/Coherence*; do
    dotnet pack "$project" -c Release -m:1 --no-build -o artifacts/preview || exit 1
done
python3 tests/scripts/test-qualification.py --preview artifacts/preview --report artifacts/qualification.json
```

The workflow repeats the rehearsal on Linux, macOS and Windows. Download the `package-qualification-*` JSON artifacts for a run. They record hashes, assembly identities, portable symbol IDs, dependencies, negative controls, runtime files, session transitions, CE builds and Java readback. CI uploads only the report for this job.

## Upgrade contract

* [Coherence](https://www.nuget.org/packages/Coherence/14.1.2.2) and [Coherence.SessionStore](https://www.nuget.org/packages/Coherence.SessionStore/14.1.2.2) have a published 14.1.2.2 baseline. The check pins each archive digest and the author fingerprint and asks the .NET SDK to verify each package. Both frameworks select the historical net8.0 assets. To supply local copies use `--baseline <directory>` with the two lower-case flat-container filenames.
* An initial restore stages third-party dependencies from NuGet.org with source mapping for local products. Final consumers restore only from a private feed with a new cache per application. The harness checks the DLLs against the exact package bytes.
* Each classic application runs first with the published libraries, then the complete runtime DLL set from the candidate, then the originals again. Each step checks its own expected identities. The original app assembly, dependency manifest, runtime settings and configuration stay unchanged.
* **Upgrade the client and its resolved dependencies together.** Replacing only `Coherence.dll` can leave Microsoft.Extensions.Configuration 8.x alongside a client requiring 10.x or 11.x. A separate diagnostic records this failure or a successful load. Other errors fail the run.
* [SessionHandoff](../ClassicConsumer/SessionHandoff.cs) transfers the monolithic session key and POF attributes between three processes. Each reader checks a changed value and an untouched attribute. It uses local caches. The commercial ASP.NET service and split sessions remain outside the CE checks.
* Coherence.Pof, Coherence.Client and both providers have no known published predecessor for this first release. Revisit this assumption before qualification. API-only, Extend, standalone gRPC and dual-provider apps run from packages against every resolved line with a gRPC proxy, including independent Java POF readback. The original matrix retains its 14.1.1 Extend and unavailable-gRPC controls and separate preview upgrades.

## Use production inputs when available

Run on each target OS in a trusted environment. Supply the six original `.nupkg` files, corresponding `.snupkg` files and a separately authenticated approval from the project's signing process. Use the canonical ID and normalized version in each filename. The harness builds only its tools and consumers. It never rebuilds or repacks the supplied client.

```sh
python3 tests/scripts/test-qualification.py --candidate /path/to/archives \
    --approval /path/to/trusted/approval.json --report artifacts/qualification.json
```

The approval is a trusted input. Obtain it independently of the candidate directory. The verifier checks NuGet author signatures against the approved SHA-256 fingerprint and compares the archive and DLL hashes with the signing process's record. It matches each portable PDB to the DLL's CodeView identifier and stamp. Strong-name verification belongs to the signing process. The inspector reads metadata and checks for a populated signature slot. It cannot establish trust in a self-supplied record.

This fragment shows one package and one target. Include all six package IDs and both `net10.0` and `net11.0` under each. Use lower-case hexadecimal file digests. The record must explicitly allow `unsigned` for the historical null-token SessionStore assembly and specify `verified` for the five strong-named assemblies. NuGet author verification applies to all six.

```json
{
  "build": "<candidate build identifier>",
  "policy": "<signing policy revision>",
  "verificationRecord": "<independent verification record ID>",
  "authorSha256": "<approved NuGet author certificate fingerprint>",
  "packages": {
    "Coherence": {
      "sha256": "<nupkg SHA-256>",
      "symbolsSha256": "<snupkg SHA-256>",
      "targets": {
        "net10.0": {
          "identity": "Coherence, Version=15.1.1.0, Culture=neutral, PublicKeyToken=0ada89708fdf1f9a",
          "dllSha256": "<verified DLL SHA-256>",
          "verification": "verified"
        }
      }
    }
  }
}
```

Compare the six candidate archive pairs across all three reports. Link the evidence and exceptions to #71 and #28 before sign-off. Verification grants no publication or release authority.
