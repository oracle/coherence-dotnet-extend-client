// Copyright (c) 2026, Oracle and/or its affiliates.
// Licensed under the Universal Permissive License v 1.0 as shown at
// https://oss.oracle.com/licenses/upl.

using System;
using System.IO;
using Tangosol.Net;
using Tangosol.Run.Xml;

using var config = new StringReader("""
    <cache-config xmlns="http://schemas.tangosol.com/cache">
      <caching-scheme-mapping>
        <cache-mapping>
          <cache-name>*</cache-name>
          <scheme-name>extend-smoke</scheme-name>
        </cache-mapping>
      </caching-scheme-mapping>
      <caching-schemes>
        <remote-cache-scheme>
          <scheme-name>extend-smoke</scheme-name>
          <service-name>ExtendSmoke</service-name>
          <initiator-config>
            <tcp-initiator>
              <remote-addresses>
                <socket-address>
                  <address>127.0.0.1</address>
                  <port>20000</port>
                </socket-address>
              </remote-addresses>
            </tcp-initiator>
            <outgoing-message-handler>
              <request-timeout>5s</request-timeout>
            </outgoing-message-handler>
            <connect-timeout>5s</connect-timeout>
          </initiator-config>
        </remote-cache-scheme>
      </caching-schemes>
    </cache-config>
    """);

CacheFactory.Configure(XmlHelper.LoadXml(config), null);
try
{
    using var cache = CacheFactory.GetCache("extend-smoke");
    const string key = "probe";
    string value = Guid.NewGuid().ToString();
    cache[key] = value;
    if (!value.Equals(cache[key]))
    {
        throw new InvalidOperationException("The Extend cache did not return the stored value.");
    }
    cache.Remove(key);
    Console.WriteLine("Extend cache write, read, and remove succeeded.");
}
finally
{
    CacheFactory.Shutdown();
}
