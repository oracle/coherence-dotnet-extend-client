/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */

import com.tangosol.coherence.component.util.SafeService;
import com.tangosol.coherence.component.util.daemon.queueProcessor.service.grid.partitionedService.PartitionedCache;
import com.tangosol.internal.net.ContinuousAggregationSupport;
import com.tangosol.net.CacheFactory;
import com.tangosol.net.DefaultCacheServer;

/**
 * Start a current proxy with an ineligible storage member in an isolated cluster.
 * Withdraw the member capability before exposing the proxy. The real distribution
 * service must reject registration even though the client negotiated protocol 13.
 */
public class LegacyStorage
    {
    public static void main(String[] args)
        {
        SafeService service = (SafeService) CacheFactory.getCache("readiness").getCacheService();
        PartitionedCache cache = (PartitionedCache) service.getRunningService();
        cache.getThisMemberConfigMap().remove(ContinuousAggregationSupport.MEMBER_CONFIG_KEY);
        if (cache.isContinuousAggregationCompatible(cache.getThisMember()))
            {
            throw new IllegalStateException("Storage capability still advertised");
            }
        DefaultCacheServer.main(args);
        }
    }
