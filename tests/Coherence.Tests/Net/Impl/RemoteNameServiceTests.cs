/*
 * Copyright (c) 2000, 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using System;
using System.IO;

using NUnit.Framework;

using Tangosol.Run.Xml;

namespace Tangosol.Net.Impl
{
    /// <summary>
    /// Verify proxy naming and discovery against the two local proxy members.
    /// </summary>
    [TestFixture]
    public class RemoteNameServiceTests
    {
        /// <summary>
        /// Only explicit names take a scope. The discovery fallback is already scoped.
        /// </summary>
        [TestCase("Orders", "Proxy", true, "Orders:Proxy")]
        [TestCase("Orders", "Proxy", false, "Orders:Proxy")]
        [TestCase(null, "Proxy", true, "Proxy")]
        [TestCase("", "Proxy", true, "Proxy")]
        [TestCase("Orders", null, true, "Orders:Fallback")]
        [TestCase("Orders", "", false, null)]
        public void ResolvesProxyName(string scope, string proxy, bool discovery, string expected)
        {
            var service = new TestRemoteCacheService(discovery)
            {
                ScopeName = scope,
                ServiceName = "Orders:Fallback",
                RemoteServiceName = proxy
            };

            Assert.AreEqual(expected, service.RemoteServiceName);
            service.ScopeName = "Other";
            if (proxy == "Proxy")
            {
                Assert.AreEqual("Other:Proxy", service.RemoteServiceName);
            }
        }

        /// <summary>
        /// Reach a dynamically assigned port and check that the direct client survives shutdown.
        /// </summary>
        [TestCase("Orders", "ScopedProxy")]
        [TestCase(null, "ExtendTcpProxyServiceEphermeral")]
        public void DiscoversProxyAndLeavesIndependentClientActive(string scope, string proxy)
        {
            string scopeElement = scope == null ? "" : $"<scope-name>{scope}</scope-name>";
            using var xml = new StringReader($"""
                <cache-config xmlns="http://schemas.tangosol.com/cache">
                  <caching-scheme-mapping>
                    <cache-mapping>
                      <cache-name>*</cache-name>
                      <scheme-name>lookup</scheme-name>
                    </cache-mapping>
                  </caching-scheme-mapping>
                  <caching-schemes>
                    <remote-cache-scheme>
                      <scheme-name>lookup</scheme-name>
                      <service-name>DiscoveryClient</service-name>
                      <cluster-name>DotNetTest</cluster-name>
                      {scopeElement}
                      <proxy-service-name>{proxy}</proxy-service-name>
                      <initiator-config>
                        <tcp-initiator>
                          <name-service-addresses>
                            <socket-address>
                              <address>127.0.0.1</address>
                              <port>7574</port>
                            </socket-address>
                          </name-service-addresses>
                        </tcp-initiator>
                        <outgoing-message-handler>
                          <request-timeout>10s</request-timeout>
                        </outgoing-message-handler>
                        <connect-timeout>10s</connect-timeout>
                      </initiator-config>
                    </remote-cache-scheme>
                  </caching-schemes>
                </cache-config>
                """);

            const string name = "dist-discovery-test";
            string key = Guid.NewGuid().ToString();
            using INamedCache direct = CacheFactory.GetCache(name);
            var factory = new DefaultConfigurableCacheFactory(XmlHelper.LoadXml(xml));
            try
            {
                try
                {
                    INamedCache discovered = factory.EnsureCache(name);
                    direct[key] = "created";
                    Assert.AreEqual("created", discovered[key]);
                    discovered[key] = "updated";
                }
                finally
                {
                    factory.Shutdown();
                }

                Assert.IsTrue(direct.IsActive);
                Assert.AreEqual("updated", direct[key]);
            }
            finally
            {
                direct.Remove(key);
            }
        }

        /// <summary>Expose the two address modes without opening a connection.</summary>
        private sealed class TestRemoteCacheService : RemoteCacheService
        {
            public TestRemoteCacheService(bool discovery)
            {
                IsNameServiceAddressProvider = discovery;
            }
        }
    }
}
