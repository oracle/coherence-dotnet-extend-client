/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.Json;

// Read metadata only. No client assembly is loaded into the verifier.
var assemblies = new Dictionary<string, object>();
foreach (var path in args.Skip(1))
{
    using var pe = new PEReader(File.OpenRead(path));
    var metadata = pe.GetMetadataReader();
    var name = metadata.GetAssemblyDefinition().GetAssemblyName();
    var entry = pe.ReadDebugDirectory().Single(d => d.Type == DebugDirectoryEntryType.CodeView);
    var code = pe.ReadCodeViewDebugDirectoryData(entry);
    using var symbols = MetadataReaderProvider.FromPortablePdbStream(
        File.OpenRead(Path.ChangeExtension(path, ".pdb")));
    var id = new BlobContentId(symbols.GetMetadataReader().DebugMetadataHeader!.Id);
    if (id.Guid != code.Guid || id.Stamp != entry.Stamp || code.Age != 1)
    {
        Console.Error.WriteLine($"Mismatched portable PDB for {path}.");
        return 1;
    }

    // Public signing reserves the signature space. Nonzero bytes are only a
    // prerequisite. The independent release policy supplies verification evidence.
    var signature = pe.PEHeaders.CorHeader!.StrongNameSignatureDirectory;
    bool populated = signature.Size > 0 &&
        pe.GetSectionData(signature.RelativeVirtualAddress).GetContent(0, signature.Size).Any(b => b != 0);
    assemblies.Add(Path.GetRelativePath(args[0], path).Replace('\\', '/'),
        new { identity = name.FullName, pdbId = id.Guid, stamp = id.Stamp, signaturePopulated = populated });
}
File.WriteAllText(Path.Combine(args[0], "metadata.json"), JsonSerializer.Serialize(assemblies));
return 0;
