/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using System;

using Tangosol.IO.Pof;

namespace Tangosol.Util.Extractor
{
    /// <summary>Project attributes of a nested value under the name of its source extractor.</summary>
    public sealed class ChainedFragmentExtractor : AbstractExtractor, IPortableObject
    {
        /// <summary>Construct an extractor for POF deserialization.</summary>
        public ChainedFragmentExtractor()
        {}

        /// <summary>Project the supplied attributes of the value returned by <paramref name="from"/>.</summary>
        public ChainedFragmentExtractor(IValueExtractor from, params IValueExtractor[] extractors)
        {
            Extractor = from ?? throw new ArgumentNullException(nameof(from));
            FragmentExtractor = new FragmentExtractor(extractors);
        }

        /// <summary>The extractor for the nested property.</summary>
        public IValueExtractor Extractor { get; private set; }

        /// <summary>The projection applied to the nested value.</summary>
        public FragmentExtractor FragmentExtractor { get; private set; }

        /// <summary>Produce a nested fragment even if the source value is null.</summary>
        public override Fragment Extract(object target) => FragmentExtractor.Extract(Extractor.Extract(target));

        /// <summary>Read the source and nested projection from POF.</summary>
        public void ReadExternal(IPofReader reader)
        {
            Extractor = (IValueExtractor) reader.ReadObject(0);
            FragmentExtractor = (FragmentExtractor) reader.ReadObject(1);
        }

        /// <summary>Write the source and nested projection to POF.</summary>
        public void WriteExternal(IPofWriter writer)
        {
            writer.WriteObject(0, Extractor);
            writer.WriteObject(1, FragmentExtractor);
        }
    }
}
