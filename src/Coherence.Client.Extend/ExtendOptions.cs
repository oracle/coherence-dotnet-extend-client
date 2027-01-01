/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */

using System.Reflection;

using Tangosol.IO;
using Tangosol.IO.Pof;
using Tangosol.IO.Pof.Schema.Annotation;
using Tangosol.Net;
using Tangosol.Run.Xml;

namespace Oracle.Coherence.Client.Extend;

/// <summary>Configures the private POF registry used by an Extend session.</summary>
public sealed class ExtendOptions
{
    private readonly Dictionary<int, Type> _types = new();
    private string? _pofConfig;

    internal ExtendOptions() { }

    /// <summary>Use this POF XML file or resource in place of the application's default registry.</summary>
    public ExtendOptions UsePof(string configuration)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(configuration);
        _pofConfig = configuration;
        return this;
    }

    /// <summary>Register a classic portable object in this session only.</summary>
    public ExtendOptions RegisterPof<T>(int typeId) where T : IPortableObject
    {
        if (typeof(T).IsDefined(typeof(PortableType), false))
        {
            throw new ArgumentException("Use RegisterPortableType for a nested portable type.");
        }
        Register(typeId, typeof(T));
        return this;
    }

    /// <summary>Register an annotated portable type and its annotated base types with nested POF serialization.</summary>
    public ExtendOptions RegisterPortableType<T>() where T : IPortableObject, IEvolvableObject
    {
        for (Type? type = typeof(T); type != null && type != typeof(object); type = type.BaseType)
        {
            var metadata = type.GetCustomAttribute<PortableType>(false)
                ?? throw new ArgumentException($"{type} requires a PortableType attribute.");
            Register(metadata.Id, type);
        }
        return this;
    }

    private void Register(int id, Type type)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(id);
        if (_types.TryGetValue(id, out var previous) ? previous != type : _types.ContainsValue(type))
        {
            throw new ArgumentException($"Conflicting POF registration for {type} at type ID {id}.");
        }
        _types[id] = type;
    }

    internal Action<DefaultConfigurableCacheFactory> Snapshot()
    {
        var registrations = _types.ToArray();
        var path = _pofConfig;
        return factory =>
        {
            var config = factory.Config;
            ValidateSchemes(config);
            var context = ConfigurablePofContext.CreateIsolated(path, xml =>
            {
                var list = xml.GetSafeElement("user-type-list");
                foreach (var (id, type) in registrations)
                {
                    var entry = list.AddElement("user-type");
                    entry.AddElement("type-id").SetInt(id);
                    entry.AddElement("class-name").SetString(type.AssemblyQualifiedName);
                    if (type.IsDefined(typeof(PortableType), false))
                    {
                        entry.AddElement("serializer").AddElement("class-name")
                            .SetString(typeof(PortableTypeSerializer).AssemblyQualifiedName);
                    }
                }
            });
            factory.OperationalContext.SerializerMap["pof"] = new SessionSerializer(context);
            factory.Config = config;
        };
    }

    private static void ValidateSchemes(IXmlElement config)
    {
        var serializer = config.EnsureElement("defaults").EnsureElement("serializer");
        if (XmlHelper.IsEmpty(serializer))
        {
            serializer.SetString("pof");
        }
        ValidateSerializer(serializer);
        foreach (IXmlElement scheme in config.GetSafeElement("caching-schemes").ElementList)
        {
            if (scheme.Name != "remote-cache-scheme")
            {
                continue;
            }
            var initiator = scheme.GetSafeElement("initiator-config");
            ValidateSerializer(initiator.GetElement("serializer"));
            var scope = scheme.GetSafeElement("scope-name").GetString();
            var proxy = scheme.GetSafeElement("proxy-service-name").GetString();
            if (!string.IsNullOrEmpty(scope) &&
                (initiator.FindElement("tcp-initiator/remote-addresses") != null ||
                 string.IsNullOrWhiteSpace(proxy) || proxy.Contains(':')))
            {
                throw new ArgumentException($"Scope '{scope}' requires NameService discovery and an unqualified proxy service name.");
            }
        }
    }

    private static void ValidateSerializer(IXmlElement? serializer)
    {
        if (serializer != null && !XmlHelper.IsEmpty(serializer) && serializer.GetString() != "pof")
        {
            throw new ArgumentException("Typed Extend sessions require POF. Configure registrations using ExtendOptions.");
        }
    }

    private sealed class SessionSerializer(IPofContext context) : ISerializerFactory
    {
        public ISerializer CreateSerializer() => context;
    }
}
