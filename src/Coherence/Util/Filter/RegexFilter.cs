/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using System;
using System.Globalization;
using System.Text.RegularExpressions;

using Tangosol.IO.Pof;

namespace Tangosol.Util.Filter
{
    /// <summary>
    /// Matches the entire string representation of an extracted value against
    /// a regular expression. A null value matches the literal text "null".
    /// </summary>
    /// <remarks>
    /// Use patterns common to Java and .NET for queries evaluated on both
    /// platforms. Local matching uses a one-second timeout per value. The
    /// original pattern is sent unchanged to the server.
    /// </remarks>
    public sealed class RegexFilter : ComparisonFilter
    {
        /// <summary>Construct a filter for POF deserialization.</summary>
        public RegexFilter()
        {}

        /// <summary>Match values returned by the given extractor.</summary>
        public RegexFilter(IValueExtractor extractor, string pattern)
            : base(extractor ?? throw new ArgumentNullException(nameof(extractor)),
                   pattern ?? throw new ArgumentNullException(nameof(pattern)))
        {}

        /// <summary>Match a member or dot-delimited chain of members.</summary>
        public RegexFilter(string member, string pattern)
            : base(member ?? throw new ArgumentNullException(nameof(member)),
                   pattern ?? throw new ArgumentNullException(nameof(pattern)))
        {}

        /// <summary>Match the entire extracted value, as in Java's Matcher.matches().</summary>
        protected internal override bool EvaluateExtracted(object extracted)
        {
            Regex regex = m_regex;
            if (regex == null)
            {
                // Anchor all alternatives so that e.g. "a|abc" can backtrack
                // to the second alternative on "abc". Parse the original first
                // so an unmatched parenthesis cannot escape the outer group.
                string pattern = (string) Value;
                var timeout = TimeSpan.FromSeconds(1);
                _ = new Regex(pattern, RegexOptions.CultureInvariant, timeout);
                regex = new Regex(@"\A(?:" + pattern + @")\z", RegexOptions.CultureInvariant, timeout);
                m_regex = regex;
            }

            string text = extracted switch
            {
                null => "null",
                bool flag => flag ? "true" : "false",
                _ => Convert.ToString(extracted, CultureInfo.InvariantCulture)
            };
            return regex.IsMatch(text);
        }

        /// <summary>Read the extractor and original pattern from POF.</summary>
        public override void ReadExternal(IPofReader reader)
        {
            base.ReadExternal(reader);
            m_regex = null;
        }

        /// <summary>The local matcher is shared by concurrent queries and never sent to Java.</summary>
        private volatile Regex m_regex;
    }
}
