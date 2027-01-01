/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;

using Tangosol.IO.Pof;

namespace Tangosol.Util.Extractor
{
    /// <summary>
    /// Project selected attributes of a target into a <see cref="Fragment"/>.
    /// Each unnamed extractor receives the next positional key starting with <c>$0</c>.
    /// </summary>
    public sealed class FragmentExtractor : AbstractCompositeExtractor
    {
        /// <summary>Construct an empty extractor for POF deserialization.</summary>
        public FragmentExtractor() : base(Array.Empty<IValueExtractor>())
        {}

        /// <summary>Project the values returned by the supplied extractors.</summary>
        public FragmentExtractor(params IValueExtractor[] extractors)
        {
            ArgumentNullException.ThrowIfNull(extractors);
            if (Array.IndexOf(extractors, null) >= 0)
            {
                throw new ArgumentException("A fragment cannot contain a null extractor.", nameof(extractors));
            }
            m_extractors = (IValueExtractor[]) extractors.Clone();
        }

        /// <summary>Extract all attributes, retaining null values just like Java.</summary>
        public override Fragment Extract(object target)
        {
            int position = 0;
            var values = new Dictionary<string, object>(Extractors.Length);
            foreach (var extractor in Extractors)
            {
                string name = CanonicalName(extractor) ?? "$" + position++;
                values[name] = extractor.Extract(target);
            }
            return new Fragment(values);
        }

        /// <summary>Return the Java canonical name or null for an unnamed projection.</summary>
        internal static string CanonicalName(IValueExtractor extractor)
        {
            switch (extractor)
            {
                case UniversalExtractor { Name: string name, Parameters: not { Length: > 0 } }:
                    string member = name.EndsWith(UniversalExtractor.METHOD_SUFFIX, StringComparison.Ordinal)
                        ? name[..^UniversalExtractor.METHOD_SUFFIX.Length] : name;
                    return UniversalExtractor.BeanProperty(member) ?? name;
                case ReflectionExtractor { MemberName: string method, Parameters: not { Length: > 0 } }:
                    return UniversalExtractor.BeanProperty(method) ?? method + "()";
                case IdentityExtractor:
                    return "{id}";
                case KeyExtractor key:
                    return CanonicalName(key.Extractor);
                case ChainedFragmentExtractor nested:
                    return CanonicalName(nested.Extractor);
                case ChainedExtractor chain:
                    string[] names = chain.Extractors.Select(CanonicalName).ToArray();
                    return names.Length == 0 || names.Contains(null) ? null : string.Join(".", names);
                default:
                    return null;
            }
        }

        /// <summary>Read the sequence of extractors from a POF collection.</summary>
        public override void ReadExternal(IPofReader reader)
        {
            m_extractors = reader.ReadCollection<IValueExtractor>(0, new List<IValueExtractor>()).ToArray();
        }

        /// <summary>Java FragmentExtractor writes a collection, unlike the other composite extractors.</summary>
        public override void WriteExternal(IPofWriter writer)
        {
            writer.WriteCollection(0, (ICollection) Extractors);
        }
    }
}
