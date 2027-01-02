/*
 * Copyright (c) 2000, 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using System;
using System.Collections.Generic;

using NUnit.Framework;
using Tangosol.Net;
using Check = NUnit.Framework.Assert;

namespace Tangosol.Data
{
    [TestFixture]
    public class LoadBalancerTests
    {
        [SetUp]
        public void SetUp()
        {
            TestContext.Error.WriteLine($"[START] {DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}: {TestContext.CurrentContext.Test.FullName}");
        }

        [TearDown]
        public void TearDown()
        {
            TestContext.Error.WriteLine($"[END]   {DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}: {TestContext.CurrentContext.Test.FullName}");
        }

        [Test]
        public virtual void TestLoadBalancer() => AssertRouting(busyPeer: false);

        [Test]
        public void TestLoadBalancerWithBusyPeer() => AssertRouting(busyPeer: true);

        private static void AssertRouting(bool busyPeer)
        {
            var probes = new List<DefaultConfigurableCacheFactory>();
            try
            {
                // Establish a live client with a verified member-local mapping
                // before asking the load balancer to place the next connection.
                var service1 = (ICacheService)CacheFactory.GetService("ExtendTcpCacheService");
                using INamedCache cache1 = service1.EnsureCache("local-test");
                string key = Guid.NewGuid().ToString();
                try
                {
                    cache1[key] = "value";
                    Assert.AreEqual("value", cache1[key]);

                    // A second client can already be using the other member.
                    // Establish that load through the same single seed address.
                    if (busyPeer)
                    {
                        AssertRedirect(key, probes);
                    }
                    AssertRedirect(key, probes);
                    Assert.AreEqual("value", cache1[key]);
                }
                finally
                {
                    cache1.Remove(key);
                }
            }
            finally
            {
                foreach (var probe in probes)
                {
                    probe.Shutdown();
                }
                CacheFactory.Shutdown();
            }
        }

        private static void AssertRedirect(string key, List<DefaultConfigurableCacheFactory> probes)
        {
            // Java prefers the accepting member on equal load. Closing each
            // probe immediately can restore the tie before every new attempt.
            // Keep the services connected while load updates propagate.
            bool RoutedToOtherMember()
            {
                var factory = new DefaultConfigurableCacheFactory();
                probes.Add(factory);
                var service = (ICacheService)factory.EnsureService("ExtendTcpCacheService2");
                using INamedCache candidate = service.EnsureCache("local-test");
                return !candidate.Contains(key);
            }

            Check.That(() => RoutedToOtherMember(), Is.True.After(3000, 150),
                "no client reached the other proxy service");
        }
    }
}
