/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
#nullable enable
using System;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;
using Oracle.Coherence.Client;
using Oracle.Coherence.Client.Extend;
using Oracle.Coherence.Client.Query;

namespace Tangosol.Client;

[TestFixture]
public class RegexQueryTests
{
    private const string Config = "assembly://Coherence.Tests/Tangosol.Resources/s4hc-cache-config.xml";

    [Test]
    public void RejectsNullPatternBeforeDispatch()
    {
        Assert.Throws<ArgumentNullException>(() => Extractors.Identity<string>().Matches(null!));
    }

    [Test]
    public async Task JavaAppliesItsOwnPatternSyntaxAndNullConversion()
    {
        await using var session = await Coherence.CreateBuilder().UseExtend(Config).ConnectAsync();
        await RegexQueryChecks.VerifyAsync(session);
    }

    [Test]
    public async Task FiltersByExtractedProperty()
    {
        await using var session = await Coherence.CreateBuilder().UseExtend(Config).ConnectAsync();
        await using var cache = await session.GetCacheAsync<int, Address>($"dist-regex-city-{Guid.NewGuid():N}");
        var city = Extractors.Property<Address, string?>("city");
        var filter = city.Matches("(?i)boston|cambridge");
        try
        {
            await cache.PutAsync(1, new Address { City = "BOSTON" });
            await cache.PutAsync(2, new Address { City = "East Boston" });
            Assert.AreEqual(1, (await cache.QueryAsync(filter, 1)).Single().Key);
            await cache.PutAsync(1, new Address { City = "London" });
            await cache.PutAsync(2, new Address { City = "Cambridge" });
            Assert.AreEqual(2, (await cache.QueryAsync(filter, 1)).Single().Key);
        }
        finally
        {
            await cache.ClearAsync();
        }
    }
}
