/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using System.Text;
using System.Xml;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Oracle.Coherence.Tools.ClientApi;

string[] packages = ["Coherence.Client", "Coherence.Client.Extend", "Coherence.Client.Grpc", "Coherence.Pof"];
if (args.Length != 0 && args is not ["--package-lib", _, _])
{
    await Console.Error.WriteLineAsync("Usage: ClientApi [--package-lib <extracted lib directory> <output directory>]");
    return 1;
}

try
{
    var output = Directory.CreateDirectory(args.Length == 0 ? "artifacts/client-api" : args[2]);
    var paths = AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string
        ?? throw new InvalidDataException("The runtime did not supply the platform assemblies.");
    var platform = paths.Split(Path.PathSeparator).Select(path => MetadataReference.CreateFromFile(path)).ToList();

    foreach (var framework in new[] { "net10.0", "net11.0" })
    {
        string Binary(string name) => Path.GetFullPath(args.Length == 0
            ? $"src/{name}/bin/Release/{framework}/{name}.dll"
            : Path.Combine(args[1], framework, name + ".dll"));
        var references = packages.ToDictionary(name => name, name => MetadataReference.CreateFromFile(Binary(name)));
        var compilation = CSharpCompilation.Create("ApiReference", references: platform.Concat(references.Values)
            .Append(MetadataReference.CreateFromFile(Binary("Coherence"))));
        var page = new StringBuilder($"# Coherence for .NET · {framework}\n\n");
        page.AppendLine("Development API reference generated from the Release assemblies and their XML documentation.\n");
        foreach (var name in packages)
        {
            if (compilation.GetAssemblyOrModuleSymbol(references[name]) is not IAssemblySymbol assembly)
            {
                throw new InvalidDataException($"Cannot read assembly metadata for {framework} {name}.");
            }
            var reference = new PackageReference(framework, name, Path.ChangeExtension(Binary(name), ".xml"));
            reference.AppendTo(page, assembly);
        }
        await File.WriteAllTextAsync(Path.Combine(output.FullName, framework + ".md"), page.ToString());
    }
    Console.WriteLine($"Generated {output.FullName}");
    return 0;
}
catch (Exception error) when (error is IOException or InvalidDataException or XmlException
                              or UnauthorizedAccessException or BadImageFormatException)
{
    await Console.Error.WriteLineAsync($"API reference generation failed. {error.Message}");
    return 1;
}
