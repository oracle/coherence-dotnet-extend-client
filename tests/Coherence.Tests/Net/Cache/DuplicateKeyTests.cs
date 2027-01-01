/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using System;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using Tangosol.Net.Impl;

namespace Tangosol.Net.Cache
{
    /// <summary>
    /// Characterize the classic IDictionary.Add behavior for issue #4.
    /// A change to duplicate handling requires an explicit compatibility decision.
    /// </summary>
    [TestFixture]
    public class DuplicateKeyTests
    {
        /// <summary>Check that a present null has the same duplicate behavior as a value.</summary>
        [TestCase("local")]
        [TestCase("remote")]
        [TestCase("near")]
        [TestCase("view")]
        public void ExistingMappingsIncludingNull(string kind)
        {
            using INamedCache backing = OpenCache(kind);
            using INamedCache wrapper = Wrap(kind, backing);
            INamedCache cache = wrapper ?? backing;

            foreach (string initial in new[] { "first", null })
            {
                string key = Guid.NewGuid().ToString();
                try
                {
                    cache.Add(key, initial);
                    Assert.IsTrue(backing.Contains(key));
                    if (kind == "local")
                    {
                        Assert.Throws<ArgumentException>(() => cache.Add(key, "second"));
                        Assert.AreEqual(initial, backing[key]);
                    }
                    else
                    {
                        cache.Add(key, "second");
                        Assert.AreEqual("second", backing[key]);
                    }
                }
                finally
                {
                    backing.Remove(key);
                }
            }
        }

        /// <summary>Check the number of successful adds without assuming a particular winner.</summary>
        [TestCase("local")]
        [TestCase("remote")]
        [TestCase("near")]
        [TestCase("view")]
        public async Task TwoWritersAddingTheSameKey(string kind)
        {
            using INamedCache backing = OpenCache(kind);
            using INamedCache wrapper = Wrap(kind, backing);
            INamedCache cache = wrapper ?? backing;
            string key = Guid.NewGuid().ToString();
            using var start = new Barrier(2);

            Task<string> Write(string value) => Task.Run(() =>
            {
                if (!start.SignalAndWait(TimeSpan.FromSeconds(10)))
                {
                    throw new TimeoutException("The second writer did not start.");
                }
                try
                {
                    cache.Add(key, value);
                    return value;
                }
                catch (ArgumentException) when (kind == "local")
                {
                    return null;
                }
            });

            try
            {
                string[] results = await Task.WhenAll(Write("one"), Write("two"));
                Assert.AreEqual(kind == "local" ? 1 : 2, Array.FindAll(results, value => value != null).Length);
                Assert.IsNotNull(backing[key]);
                Assert.Contains(backing[key], results);
            }
            finally
            {
                backing.Remove(key);
            }
        }

        /// <summary>Use a separate local map or a shared remote backing cache.</summary>
        private static INamedCache OpenCache(string kind)
        {
            return kind == "local" ? new LocalNamedCache() : CacheFactory.GetCache("dist-duplicate-key");
        }

        /// <summary>Build a near cache or continuous query view only for the wrapper cases.</summary>
        private static INamedCache Wrap(string kind, INamedCache backing)
        {
            return kind switch
            {
                "near" => new NearCache(new LocalNamedCache(), backing),
                "view" => new ContinuousQueryCache(backing),
                _ => null
            };
        }
    }
}
