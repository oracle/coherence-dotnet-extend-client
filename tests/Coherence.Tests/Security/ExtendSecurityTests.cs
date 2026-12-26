/*
 * Copyright (c) 2000, 2025, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using System;
using System.Security.Principal;
using System.Threading;
using NUnit.Framework;

using Tangosol.Net;
using Tangosol.Net.Impl;
using Tangosol.Net.Messaging;
using Tangosol.Net.Security;
using Tangosol.Net.Security.Impl;

namespace Tangosol.Security
{
    [TestFixture]
    public class ExtendSecurityTest
    {
        private static String CacheName
        {
            get { return "secure-cache"; }
        }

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
        [Category("Security")]
        [Ignore("Ignore Docker Test")]
        public void TestIdentityPassing()
        {
            string       name         = "CN=Manager,OU=MyUnit";
            IIdentity    identity     = new GenericIdentity(name, "POF");
            IPrincipal   principalNew = new GenericPrincipal(identity, null);
            IPrincipal   principalOld = Thread.CurrentPrincipal;

            Thread.CurrentPrincipal = principalNew;
            try
            {
                IService service = CacheFactory.GetService("ExtendTcpCacheService");
                service = (IService) ((SafeService) service).Service;

                IChannel channel = ((RemoteService) service).Channel;
                Assert.AreEqual(principalNew, channel.Principal);

                channel = channel.Connection.GetChannel(0);
                Assert.AreEqual(principalNew, channel.Principal);
            }
            finally
            {
                Thread.CurrentPrincipal = principalOld;
            }

            Thread.CurrentPrincipal = principalNew;
            try
            {
                IService service = CacheFactory.GetService("RemoteInvocationService");
                service = (IService)((SafeService) service).Service;

                IChannel channel = ((RemoteService) service).Channel;
                Assert.AreEqual(principalNew, channel.Principal);

                channel = channel.Connection.GetChannel(0);
                Assert.AreEqual(principalNew, channel.Principal);
            }
            finally
            {
                Thread.CurrentPrincipal = principalOld;
            }

            Thread.CurrentPrincipal = principalNew;
            try
            {
                INamedCache cache = CacheFactory.GetCache(CacheName);
                Assert.IsNotNull(cache);
                cache["user"] = name;
                cache["key"] = "value";
                CacheFactory.ReleaseCache(cache);
            }
            catch (Exception)
            {
                Assert.IsTrue(false, "exception accessing cache");
            }
            finally
            {
                Thread.CurrentPrincipal = principalOld;
            }
            
            // Negative test using unauthorized user
            Exception ex = null;

            name         = "CN=Admin,OU=MyUnit";
            identity     = new GenericIdentity(name, "POF");
            principalNew = new GenericPrincipal(identity, null);
            principalOld = Thread.CurrentPrincipal;

            Thread.CurrentPrincipal = principalNew;
            try
            {
                INamedCache cache = CacheFactory.GetCache(CacheName);
                Assert.IsNotNull(cache);
                cache["user"] = name;
                cache["key"] = "value";
            }
            catch (Exception ee)
            {
                // should get exception for unauthorized user
                ex = ee;
            }
            finally
            {
                Thread.CurrentPrincipal = principalOld;
            }
            Assert.IsNotNull(ex, "expected security exception");
        }

        [Test]
        [Ignore("Ignore Docker Test")]
        [Category("Security")]
        public void TestIdentityCacheScoping()
        {
            string      name         = "CN=Manager,OU=MyUnit";
            IIdentity   identity     = new GenericIdentity(name, "POF");
            IPrincipal  principalNew = new GenericPrincipal(identity, null);
            IPrincipal  principalOld = Thread.CurrentPrincipal;
            INamedCache cache00;

            Thread.CurrentPrincipal = principalNew;
            try
            {
                cache00 = CacheFactory.GetCache(CacheName);
                Assert.IsNotNull(cache00);
            }
            finally
            {
                Thread.CurrentPrincipal = principalOld;
            }
            
            INamedCache cache01;
            
            name         = "CN=CEO,OU=MyUnit";
            identity     = new GenericIdentity(name, "POF");
            principalNew = new GenericPrincipal(identity, null);
            principalOld = Thread.CurrentPrincipal;

            Thread.CurrentPrincipal = principalNew;
            try
            {
                cache01 = CacheFactory.GetCache(CacheName);
                Assert.IsNotNull(cache01);
            }
            finally
            {
                Thread.CurrentPrincipal = principalOld;
            }
            Assert.IsFalse(cache00.Equals(cache01));
        }

        [Test]
        [Category("Security")]
        public void TestIdentityServiceScoping()
        {
            var manager = new GenericPrincipal(new GenericIdentity("CN=Manager,OU=MyUnit", "POF"), null);
            var admin = new GenericPrincipal(new GenericIdentity("CN=Admin,OU=MyUnit", "POF"), null);
            AssertInvocationServiceScope(manager, admin);
        }

        [Test]
        [Category("Security")]
        public void TestSimplePrincipal()
        {
            string     name         = "CN=Manager,OU=MyUnit";
            IIdentity  identity     = new GenericIdentity(name, "POF");
            IPrincipal principalOne = new GenericPrincipal(identity, null);
            IPrincipal principalTwo = new GenericPrincipal(identity, null);

            Assert.IsFalse(principalOne.Equals(principalTwo));
            Assert.IsFalse(Object.Equals(principalOne, principalTwo));

            principalOne = new SimplePrincipal(identity, null);
            principalTwo = new SimplePrincipal(identity, null);

            Assert.IsTrue(principalOne.Equals(principalTwo));
            Assert.IsTrue(Object.Equals(principalOne, principalTwo));
        }

        [Test]
        [Ignore("Ignore Docker Test")]
        [Category("Security")]
        public void TestSimpleIdentityPassing()
        {
            string name             = "CN=Manager,OU=MyUnit";
            IIdentity identity      = new GenericIdentity(name, "POF");
            IPrincipal principalNew = new SimplePrincipal(identity, null);
            IPrincipal principalOld = Thread.CurrentPrincipal;

            INamedCache cache00;

            Thread.CurrentPrincipal = principalNew;
            try
            {
                cache00 = CacheFactory.GetCache(CacheName);
                Assert.IsNotNull(cache00);
            }
            finally
            {
                Thread.CurrentPrincipal = principalOld;
            }
            
            INamedCache cache01;
            
            name         = "CN=CEO,OU=MyUnit";
            identity     = new GenericIdentity(name, "POF");
            principalNew = new SimplePrincipal(identity, null);
            principalOld = Thread.CurrentPrincipal;

            Thread.CurrentPrincipal = principalNew;
            try
            {
                cache01 = CacheFactory.GetCache(CacheName);
                Assert.IsNotNull(cache01);
            }
            finally
            {
                Thread.CurrentPrincipal = principalOld;
            }
            Assert.IsFalse(cache00.Equals(cache01));
        }

        [Test]
        [Ignore("Ignore Docker Test")]
        [Category("Security")]
        public void TestSimpleIdentityCacheScoping()
        {
            // Test two caches are not equal when different principals
            // have different identity
            string      name         = "CN=Manager,OU=MyUnit";
            IIdentity   identity     = new GenericIdentity(name, "POF");
            IPrincipal  principalNew = new SimplePrincipal(identity, null);
            IPrincipal  principalOld = Thread.CurrentPrincipal;
            INamedCache cache00;

            Thread.CurrentPrincipal = principalNew;
            try
            {
                cache00 = CacheFactory.GetCache(CacheName);
                Assert.IsNotNull(cache00);
            }
            finally
            {
                Thread.CurrentPrincipal = principalOld;
            }
            
            INamedCache cache01;
            
            name         = "CN=CEO,OU=MyUnit";
            identity     = new GenericIdentity(name, "POF");
            principalNew = new SimplePrincipal(identity, null);
            principalOld = Thread.CurrentPrincipal;

            Thread.CurrentPrincipal = principalNew;
            try
            {
                cache01 = CacheFactory.GetCache(CacheName);
                Assert.IsNotNull(cache01);
            }
            finally
            {
                Thread.CurrentPrincipal = principalOld;
            }
            Assert.IsFalse(cache00.Equals(cache01));


            // Test two caches are equal when different principals
            // have same identity
            name         = "CN=Manager,OU=MyUnit";
            identity     = new GenericIdentity(name, "POF");
            principalNew = new SimplePrincipal(identity, null);
            principalOld = Thread.CurrentPrincipal;

            Thread.CurrentPrincipal = principalNew;
            try
            {
                cache00 = CacheFactory.GetCache(CacheName);
                Assert.IsNotNull(cache00);
            }
            finally
            {
                Thread.CurrentPrincipal = principalOld;
            }
            
            identity     = new GenericIdentity(name, "POF");
            principalNew = new SimplePrincipal(identity, null);
            principalOld = Thread.CurrentPrincipal;

            Thread.CurrentPrincipal = principalNew;
            try
            {
                cache01 = CacheFactory.GetCache(CacheName);
                Assert.IsNotNull(cache01);
            }
            finally
            {
                Thread.CurrentPrincipal = principalOld;
            }
            Assert.AreEqual(cache00, cache01);
        }

        [Test]
        [Category("Security")]
        public void TestSimpleIdentityServiceScoping()
        {
            var manager = new SimplePrincipal(new GenericIdentity("CN=Manager,OU=MyUnit", "POF"), null);
            var admin = new SimplePrincipal(new GenericIdentity("CN=Admin,OU=MyUnit", "POF"), null);
            AssertInvocationServiceScope(manager, admin);
        }

        private static void AssertInvocationServiceScope(IPrincipal firstPrincipal, IPrincipal secondPrincipal)
        {
            var factory = new DefaultConfigurableCacheFactory(CacheFactory.ConfigurableCacheFactory.Config)
            {
                OperationalContext = new ServiceScopingOperationalContext()
            };
            IPrincipal originalPrincipal = Thread.CurrentPrincipal;

            try
            {
                Thread.CurrentPrincipal = firstPrincipal;
                IService firstService = factory.EnsureService("RemoteInvocationService");
                Assert.IsNotNull(firstService);

                Thread.CurrentPrincipal = secondPrincipal;
                IService secondService = factory.EnsureService("RemoteInvocationService");
                Assert.IsNotNull(secondService);

                Assert.AreNotEqual(firstService, secondService);
            }
            finally
            {
                Thread.CurrentPrincipal = originalPrincipal;
                factory.Shutdown();
            }
        }

        private sealed class ServiceScopingOperationalContext : DefaultOperationalContext
        {
            public override IIdentityTransformer IdentityTransformer { get; } = new AnonymousIdentityTransformer();
        }

        private sealed class AnonymousIdentityTransformer : IIdentityTransformer
        {
            public object TransformIdentity(IPrincipal principal, IService service)
            {
                // Scoping uses the client principal. The test proxy accepts anonymous connections.
                return null;
            }
        }
    }
}
