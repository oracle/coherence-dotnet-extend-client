/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using System.Text;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;

// The compiler emits XML for internal code and generated messages too.
// Match comments to public metadata before rendering them.
internal sealed class PackageReference
{
    private static readonly SymbolDisplayFormat MemberFormat = new SymbolDisplayFormat(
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

    private static readonly SymbolDisplayFormat TitleFormat = new SymbolDisplayFormat(
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
        genericsOptions: MemberFormat.GenericsOptions, kindOptions: SymbolDisplayKindOptions.IncludeTypeKeyword,
        miscellaneousOptions: MemberFormat.MiscellaneousOptions);

    private readonly string _label;
    private readonly string _name;
    private readonly Dictionary<string, XElement> _members = new(StringComparer.Ordinal);

    internal PackageReference(string framework, string name, string xmlPath)
    {
        _label = $"{framework} {name}";
        _name = name;
        var document = XDocument.Load(xmlPath);
        if (document.Root?.Element("assembly")?.Element("name")?.Value != name)
        {
            throw new InvalidDataException($"Expected documentation for {_label} in {xmlPath}.");
        }
        foreach (var member in document.Descendants("member"))
        {
            string id = RequiredAttribute(member, "name");
            if (!_members.TryAdd(id, member))
            {
                throw new InvalidDataException($"{_label} contains duplicate documentation for {id}.");
            }
        }
    }

    internal void AppendTo(StringBuilder page, IAssemblySymbol assembly)
    {
        var types = PublicTypes(assembly.GlobalNamespace).OrderBy(type => type.ToDisplayString(), StringComparer.Ordinal)
            .ToArray();
        if (assembly.Name != _name || types.Length == 0)
        {
            throw new InvalidDataException($"Expected public API for {_label}.");
        }
        page.AppendLine($"## {_name}\n");
        foreach (var type in types)
        {
            AppendType(page, type);
        }
        Console.WriteLine($"{_label} · {types.Length} public types");
    }

    private void AppendType(StringBuilder page, INamedTypeSymbol type)
    {
        var title = (type.IsStatic ? "static " : "") + type.ToDisplayString(TitleFormat);
        page.AppendLine($"### `{title}`\n");
        Describe(page, type);
        foreach (var contract in type.Interfaces)
        {
            page.AppendLine($"Implements `{contract.ToDisplayString()}`.\n");
        }
        foreach (var member in type.GetMembers().Where(IsPublicMember)
                     .OrderBy(m => m.GetDocumentationCommentId(), StringComparer.Ordinal))
        {
            page.AppendLine($"```csharp\n{member.ToDisplayString(MemberFormat)}\n```\n");
            Describe(page, member);
        }
    }

    private void Describe(StringBuilder page, ISymbol symbol)
    {
        var id = symbol.GetDocumentationCommentId();
        if (id == null || !_members.TryGetValue(id, out var member) ||
            member.Element("summary") is not { } summary || string.IsNullOrWhiteSpace(Text(summary)))
        {
            throw new InvalidDataException($"{_label} is missing a public summary for {id ?? symbol.ToDisplayString()}.");
        }
        if (RepeatsTypeDocumentation(symbol, member))
        {
            return;
        }
        page.AppendLine(Text(summary) + "\n");
        foreach (var part in member.Elements())
        {
            var prefix = part.Name.LocalName switch
            {
                "remarks" => "",
                "exception" => $"- Throws `{RequiredAttribute(part, "cref")[2..]}` — ",
                "param" or "typeparam" => $"- `{RequiredAttribute(part, "name")}` — ",
                "returns" => "Returns ",
                _ => null
            };
            if (prefix != null)
            {
                page.AppendLine(prefix + Text(part) + "\n");
            }
        }
    }

    // The compiler copies a positional record's documentation onto its constructor.
    private bool RepeatsTypeDocumentation(ISymbol symbol, XElement member) =>
        symbol is IMethodSymbol { MethodKind: MethodKind.Constructor } constructor &&
        constructor.ContainingType.GetDocumentationCommentId() is { } id &&
        _members.TryGetValue(id, out var parent) &&
        XNode.DeepEquals(member.Element("summary"), parent.Element("summary")) &&
        member.Elements("param").SequenceEqual(parent.Elements("param"), XNode.EqualityComparer);

    private string RequiredAttribute(XElement node, string attribute) =>
        node.Attribute(attribute)?.Value ??
        throw new InvalidDataException($"{_label} is missing {attribute} on <{node.Name}>.");

    private static IEnumerable<INamedTypeSymbol> PublicTypes(INamespaceOrTypeSymbol scope)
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

    private static bool IsPublicMember(ISymbol symbol)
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

    private static string Text(XElement element)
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
        return string.Join(' ', copy.Value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }
}
