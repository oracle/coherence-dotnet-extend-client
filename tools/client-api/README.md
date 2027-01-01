# Generate the typed client API reference

From the repository root, build the solution with the .NET 11 SDK and the .NET 10 and 11 targeting packs installed. Then run the same command as the [CI build](../../.github/workflows/build.yml).

```sh
dotnet build --configuration Release
dotnet run --project tools/client-api --configuration Release
```

Open `artifacts/client-api/net10.0.md` or `artifacts/client-api/net11.0.md` in a Markdown viewer. These local files are generated from the Release binaries. Rebuild the solution after changing the source.

The generator reads `Coherence.Client`, `Coherence.Client.Extend`, `Coherence.Client.Grpc` and `Coherence.Pof`. It uses Roslyn from the installed SDK to match compiled symbols to the C# compiler's XML documentation IDs. That preserves overloads, generic parameters, nullability, default arguments and extension method signatures. Internal protocol messages and transport implementations stay out of the public reference.

The command fails if a required binary or XML file is missing, the assembly names disagree, a package exposes no public types or a public symbol covered by the check lacks a summary. It checks public types and their declared ordinary methods, properties, events, constants and parameterized constructors. Inherited members, compiler-generated helpers and parameterless constructors are outside this check. The existing [classic reference](../../doc/api/index.md) and its DocFX build remain separate.
