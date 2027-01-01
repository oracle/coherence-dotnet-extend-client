/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using System;
using System.Collections;
using System.Collections.Generic;

using Tangosol.IO.Pof;
using Tangosol.Util.Extractor;

namespace Tangosol.Util
{
    /// <summary>
    /// An object projection keyed by Java canonical names or the position
    /// of each unnamed extractor, starting with <c>$0</c>.
    /// </summary>
    public sealed class Fragment : IPortableObject
    {
        /// <summary>Construct a fragment for POF deserialization.</summary>
        public Fragment() : this(new Dictionary<string, object>())
        {}

        /// <summary>Build a fragment from the freshly projected values.</summary>
        internal Fragment(Dictionary<string, object> attributes)
        {
            m_attributes = attributes;
        }

        /// <summary>Return the attribute value or null if it was omitted.</summary>
        public object Get(string name) => TryGetValue(name, out object value) ? value : null;

        /// <summary>Look up a named extractor. Use its positional key for an unnamed extractor.</summary>
        public object Get(IValueExtractor extractor)
        {
            ArgumentNullException.ThrowIfNull(extractor);
            string name = FragmentExtractor.CanonicalName(extractor);
            return name == null ? null : Get(name);
        }

        /// <summary>Distinguish a projected null from an omitted attribute.</summary>
        public bool TryGetValue(string name, out object value) => m_attributes.TryGetValue(name, out value);

        /// <summary>Return a nested fragment or null for a missing or null attribute.</summary>
        public Fragment GetFragment(string name) => (Fragment) Get(name);

        /// <summary>Look up a nested fragment by its named source extractor.</summary>
        public Fragment GetFragment(IValueExtractor extractor) => (Fragment) Get(extractor);

        /// <summary>Copy the attributes and recursively convert nested fragments to dictionaries.</summary>
        public IDictionary<string, object> ToDictionary()
        {
            var copy = new Dictionary<string, object>(m_attributes.Count);
            foreach (var entry in m_attributes)
            {
                copy.Add(entry.Key, entry.Value is Fragment nested ? nested.ToDictionary() : entry.Value);
            }
            return copy;
        }

        /// <summary>Read the projected attributes from the Java POF map.</summary>
        public void ReadExternal(IPofReader reader)
        {
            m_attributes.Clear();
            m_attributes = reader.ReadDictionary(0, m_attributes);
        }

        /// <summary>Write a map with uniform string keys and heterogeneous values.</summary>
        public void WriteExternal(IPofWriter writer)
        {
            writer.WriteDictionary(0, (IDictionary) m_attributes, typeof(string));
        }

        /// <summary>Attribute values indexed by name or unnamed position.</summary>
        private IDictionary<string, object> m_attributes;
    }
}
