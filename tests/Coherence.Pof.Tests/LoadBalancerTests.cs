/*
 * Copyright (c) 2000, 2025, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using System;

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
        public virtual void TestLoadBalancer()
        {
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

                    // The proxies propagate their load asynchronously. Keep the
                    // first connection live and probe with fresh connections.
                    Check.That(() => RoutedToOtherMember(key), Is.True.After(3000, 150),
                        "connected to the same proxy service");
                    Assert.AreEqual("value", cache1[key]);
                }
                finally
                {
                    cache1.Remove(key);
                }
            }
            finally
            {
                CacheFactory.Shutdown();
            }
        }

        private static bool RoutedToOtherMember(string key)
        {
            var factory = new DefaultConfigurableCacheFactory();
            try
            {
                var service = (ICacheService)factory.EnsureService("ExtendTcpCacheService2");
                using INamedCache candidate = service.EnsureCache("local-test");
                return !candidate.Contains(key);
            }
            finally
            {
                factory.Shutdown();
            }
        }
    }
}
