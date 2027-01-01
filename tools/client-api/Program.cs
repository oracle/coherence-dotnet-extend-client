/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

// The solution build produces XML for internal code and generated messages too.
// Walk the public metadata first to keep internal symbols out of the reference.
string[] packages = ["Coherence.Client", "Coherence.Client.Extend", "Coherence.Client.Grpc", "Coherence.Pof"];
var output = Directory.CreateDirectory("artifacts/client-api");
var platform = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
    .Select(path => MetadataReference.CreateFromFile(path)).ToList();

var format = new SymbolDisplayFormat(
    typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypes,
    genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters | SymbolDisplayGenericsOptions.IncludeTypeConstraints,
    memberOptions: SymbolDisplayMemberOptions.IncludeType | SymbolDisplayMemberOptions.IncludeParameters |
        SymbolDisplayMemberOptions.IncludeModifiers,
    parameterOptions: SymbolDisplayParameterOptions.IncludeName | SymbolDisplayParameterOptions.IncludeType |
        SymbolDisplayParameterOptions.IncludeExtensionThis | SymbolDisplayParameterOptions.IncludeDefaultValue |
        SymbolDisplayParameterOptions.IncludeParamsRefOut,
    propertyStyle: SymbolDisplayPropertyStyle.ShowReadWriteDescriptor,
    miscellaneousOptions: SymbolDisplayMiscellaneousOptions.UseSpecialTypes |
        SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

var titleFormat = new SymbolDisplayFormat(
    typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
    genericsOptions: format.GenericsOptions, kindOptions: SymbolDisplayKindOptions.IncludeTypeKeyword,
    miscellaneousOptions: format.MiscellaneousOptions);

foreach (var framework in new[] { "net10.0", "net11.0" })
{
    string Binary(string name) => Path.GetFullPath($"src/{name}/bin/Release/{framework}/{name}.dll");
    var references = packages.ToDictionary(name => name, name => MetadataReference.CreateFromFile(Binary(name)));
    var compilation = CSharpCompilation.Create("ApiReference", references: platform.Concat(references.Values)
        .Append(MetadataReference.CreateFromFile(Binary("Coherence"))));
    var page = new StringBuilder($"# Coherence for .NET · {framework}\n\n");
    page.AppendLine("Development API reference generated from the Release assemblies and their XML documentation.\n");
    foreach (var name in packages)
    {
        var assembly = (IAssemblySymbol)compilation.GetAssemblyOrModuleSymbol(references[name])!;
        var document = XDocument.Load(Path.ChangeExtension(Binary(name), ".xml"));
        var docs = document.Descendants("member").ToDictionary(node => node.Attribute("name")!.Value);
        var types = PublicTypes(assembly.GlobalNamespace).OrderBy(type => type.ToDisplayString(), StringComparer.Ordinal)
            .ToArray();
        if (assembly.Name != name || document.Root?.Element("assembly")?.Element("name")?.Value != name || types.Length == 0)
        {
            throw new InvalidDataException($"Expected public API and matching XML documentation for {name}.");
        }

        page.AppendLine($"## {name}\n");
        foreach (var type in types)
        {
            var title = (type.IsStatic ? "static " : "") + type.ToDisplayString(titleFormat);
            page.AppendLine($"### `{title}`\n");
            Describe(type);
            foreach (var contract in type.Interfaces)
            {
                page.AppendLine($"Implements `{contract.ToDisplayString()}`.\n");
            }
            foreach (var member in type.GetMembers().Where(IsPublicMember)
                         .OrderBy(m => m.GetDocumentationCommentId(), StringComparer.Ordinal))
            {
                page.AppendLine($"```csharp\n{member.ToDisplayString(format)}\n```\n");
                Describe(member);
            }
        }
        Console.WriteLine($"{framework} {name} · {types.Length} public types");

        void Describe(ISymbol symbol)
        {
            var id = symbol.GetDocumentationCommentId()!;
            if (!docs.TryGetValue(id, out var member) || member.Element("summary") is not { } summary ||
                string.IsNullOrWhiteSpace(Text(summary)))
            {
                throw new InvalidDataException($"{framework} {name} is missing a public summary for {id}.");
            }
            // The compiler copies a positional record's documentation onto its constructor.
            if (symbol is IMethodSymbol { MethodKind: MethodKind.Constructor } constructor &&
                docs.TryGetValue(constructor.ContainingType.GetDocumentationCommentId()!, out var parent) &&
                XNode.DeepEquals(member.Element("summary"), parent.Element("summary")) &&
                member.Elements("param").SequenceEqual(parent.Elements("param"), XNode.EqualityComparer))
            {
                return;
            }
            page.AppendLine(Text(summary) + "\n");
            foreach (var part in member.Elements())
            {
                var prefix = part.Name.LocalName switch
                {
                    "remarks" => "",
                    "exception" => $"- Throws `{part.Attribute("cref")!.Value[2..]}` — ",
                    "param" or "typeparam" => $"- `{part.Attribute("name")!.Value}` — ",
                    "returns" => "Returns ",
                    _ => null
                };
                if (prefix != null)
                {
                    page.AppendLine(prefix + Text(part) + "\n");
                }
            }
        }
    }
    File.WriteAllText(Path.Combine(output.FullName, framework + ".md"), page.ToString());
}
Console.WriteLine($"Generated {output.FullName}");

static IEnumerable<INamedTypeSymbol> PublicTypes(INamespaceOrTypeSymbol scope)
{
    foreach (var item in scope.GetMembers())
    {
        if (item is INamespaceSymbol ns)
        {
            foreach (var nested in PublicTypes(ns))
            {
                yield return nested;
            }
        }
        else if (item is INamedTypeSymbol { DeclaredAccessibility: Accessibility.Public } type)
        {
            yield return type;
            foreach (var nested in PublicTypes(type))
            {
                yield return nested;
            }
        }
    }
}

static bool IsPublicMember(ISymbol symbol)
{
    if (symbol.DeclaredAccessibility != Accessibility.Public ||
        symbol.GetAttributes().Any(a => a.AttributeClass?.Name == "CompilerGeneratedAttribute"))
    {
        return false;
    }
    return symbol is IPropertySymbol or IEventSymbol or IFieldSymbol { IsConst: true } or
        IMethodSymbol { MethodKind: MethodKind.Ordinary } or
        IMethodSymbol { MethodKind: MethodKind.Constructor, Parameters.Length: > 0 };
}

static string Text(XElement element)
{
    var copy = new XElement(element);
    foreach (var node in copy.Descendants().ToArray())
    {
        if (node.Attribute("name") is { } name)
        {
            node.ReplaceWith($"`{name.Value}`");
        }
        else if (node.Attribute("cref") is { } cref)
        {
            node.ReplaceWith($"`{cref.Value[2..]}`");
        }
    }
    return Regex.Replace(copy.Value, @"\s+", " ").Trim();
}
