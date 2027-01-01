// Copyright (c) 2026, Oracle and/or its affiliates.
// Licensed under the Universal Permissive License v 1.0 as shown at
// https://oss.oracle.com/licenses/upl.

using System;
using System.IO;
using Oracle.Coherence.Client;
using Oracle.Coherence.Client.Extend;
using Tangosol.Net;
using Tangosol.Run.Xml;

const string name = "extend-smoke";
string path = args.Length > 0 ? args[0] : Path.Combine(AppContext.BaseDirectory, "coherence-cache-config.xml");
using var config = File.OpenText(path);
CacheFactory.Configure(XmlHelper.LoadXml(config), null);
try
{
    using var cache = CacheFactory.GetCache(name);
    string key = Guid.NewGuid().ToString();
    string value = Guid.NewGuid().ToString();
    try
    {
        cache[key] = value;
        if (!value.Equals(cache[key]))
        {
            throw new InvalidOperationException("The classic client did not read its write.");
        }

        await using (var session = await Coherence.CreateBuilder().UseExtend(path).ConnectAsync())
        {
            var typed = await session.GetCacheAsync<string, string>(name);
            if ((await typed.GetAsync(key)) != new CacheValue<string>(true, value))
            {
                throw new InvalidOperationException("The typed client did not read the classic write.");
            }
            await typed.PutAsync(key, "updated");
            await typed.ReleaseAsync();
            var reopened = await session.GetCacheAsync<string, string>(name);
            if ((await reopened.GetAsync(key)).Value != "updated")
            {
                throw new InvalidOperationException("Releasing the handle lost the update.");
            }
        }

        if (!"updated".Equals(cache[key]))
        {
            throw new InvalidOperationException("The classic client did not read the typed write after disposal.");
        }
    }
    finally
    {
        cache.Remove(key);
    }
    Console.WriteLine("Classic and typed Extend clients shared data and closed independently.");
}
finally
{
    CacheFactory.Shutdown();
}
