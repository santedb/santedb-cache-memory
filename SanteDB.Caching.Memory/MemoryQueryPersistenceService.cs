/*
 * Copyright (C) 2021 - 2026, SanteSuite Inc. and the SanteSuite Contributors (See NOTICE.md for full copyright notices)
 * Copyright (C) 2019 - 2021, Fyfe Software Inc. and the SanteSuite Contributors
 * Portions Copyright (C) 2015-2018 Mohawk College of Applied Arts and Technology
 * 
 * Licensed under the Apache License, Version 2.0 (the "License"); you 
 * may not use this file except in compliance with the License. You may 
 * obtain a copy of the License at 
 * 
 * http://www.apache.org/licenses/LICENSE-2.0 
 * 
 * Unless required by applicable law or agreed to in writing, software
 * distributed under the License is distributed on an "AS IS" BASIS, WITHOUT
 * WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied. See the 
 * License for the specific language governing permissions and limitations under 
 * the License.
 * 
 * User: fyfej
 * Date: 2023-6-21
 */
using SanteDB.Caching.Memory.Configuration;
using SanteDB.Core;
using SanteDB.Core.Diagnostics;
using SanteDB.Core.Services;
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using System.Runtime.Caching;
using System.Runtime.InteropServices;

namespace SanteDB.Caching.Memory
{
    /// <summary>
    /// An implementation of the <see cref="IQueryPersistenceService"/> which uses in-process memory to store query result sets
    /// </summary>
    /// <remarks>
    /// <para>This implementation of the query persistence service uses the <see cref="System.Runtime.Caching.MemoryCache"/> implementation to store
    /// stateful query results (for consistent pagination) for a period of time in transient place.</para>
    /// </remarks>
    [ServiceProvider("Memory-Based Query Persistence Service", Configuration = typeof(MemoryCacheConfigurationSection))]
    public class MemoryQueryPersistenceService : SanteDB.Core.Services.IQueryPersistenceService, IMemoryCache
    {
        /// <inheritdoc/>
        public string ServiceName => "Memory-Based Query Persistence / Continuation Service";

        /// <inheritdoc/>
        public string CacheName => "Query";

        // True if trimming
        private bool m_isTrimming = false;

        /// <summary>
        /// Memory based query information - metadata about the query stored in the cache
        /// </summary>
        public class MemoryQueryInfo
        {
            /// <summary>
            /// Query info ctor
            /// </summary>
            public MemoryQueryInfo()
            {
                this.CreationTime = DateTime.Now;
            }

            /// <summary>
            /// Total results
            /// </summary>
            public int TotalResults { get; set; }

            /// <summary>
            /// Results in the result set
            /// </summary>
            public List<Guid> Results { get; set; }

            /// <summary>
            /// The query tag
            /// </summary>
            public object QueryTag { get; set; }

            /// <summary>
            /// Get or sets the creation time
            /// </summary>
            public DateTime CreationTime { get; private set; }

            /// <summary>
            /// The time that the result set last had an object fetched
            /// </summary>
            public DateTime LastReadTime { get; private set; }

            /// <summary>
            /// Get or sets the key
            /// </summary>
            public Guid Key { get; set; }

            /// <summary>
            /// Update the last read time
            /// </summary>
            public void Touch() => this.LastReadTime = DateTime.Now;

            /// <inheritdoc/>
            public override string ToString() => $"{this.Key} (TAG={this.QueryTag}";
        }

        //  trace source
        private readonly Tracer m_tracer = new Tracer(MemoryCacheConstants.TraceSourceName);

        // CAche policy
        private readonly CacheItemPolicy m_cachePolicy;

        private MemoryCacheConfigurationSection m_configuration;

        // Cache backing
        private MemoryCache m_cache;

        /// <summary>
        /// Create new persistence
        /// </summary>
        public MemoryQueryPersistenceService(IConfigurationManager configurationManager)
        {
            this.m_configuration = configurationManager.GetSection<MemoryCacheConfigurationSection>() ?? new MemoryCacheConfigurationSection();
            var config = new NameValueCollection();
            var isWindows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
            if (isWindows)
            {
                config.Add("PhysicalMemoryLimitPercentage", "25"); // Windows
            }
            config.Add("CacheMemoryLimitMegabytes", Math.Truncate((this.m_configuration?.MaxCacheSize ?? 1024) * 0.25).ToString());
            config.Add("PollingInterval", "00:05:00");
            this.m_tracer.TraceInfo("Configuring `santedb.query` settings: {0}", config.ToHttpString());

            this.m_cache = new MemoryCache("santedb.query", config);
            this.m_cachePolicy = new CacheItemPolicy()
            {
                SlidingExpiration = new TimeSpan(TimeSpan.TicksPerSecond * this.m_configuration.MaxQueryAge),
                RemovedCallback = (o) =>
                {
                    if (this.m_isTrimming) return;

                    if (o.RemovedReason == CacheEntryRemovedReason.Evicted && o.CacheItem.Value is MemoryQueryInfo mq &&
                            DateTime.Now.Subtract(mq.LastReadTime).TotalSeconds < this.m_configuration.MaxQueryAge)
                    {
                        this.m_tracer.TraceWarning("Re-register query for {0}", o.CacheItem.Value);
                        this.m_cache.Set(o.CacheItem, this.m_cachePolicy);
                    }
                    else
                    {
                        this.m_tracer.TraceInfo("Query {0} was removed from cache due to {1}", o.CacheItem.Value, o.RemovedReason);
                    }
                }
            };
        }

        /// <inheritdoc/>
        public void Clear()
        {
            this.m_cache.Trim(100);
        }

        /// <inheritdoc/>
        public void AddResults(Guid queryId, IEnumerable<Guid> results, int totalResults)
        {
            var cacheResult = this.m_cache.GetCacheItem($"qry.{queryId}");
            if (cacheResult == null)
            {
                return; // no item
            }
            else if (cacheResult.Value is MemoryQueryInfo retVal)
            {
                this.m_tracer.TraceVerbose("Updating query {0} ({1} results)", queryId, results.Count());
                lock (retVal.Results)
                {
                    retVal.Results.AddRange(results.Where(o => !retVal.Results.Contains(o)).Select(o => o));
                }

                retVal.TotalResults = totalResults;
                this.m_cache.Set(cacheResult.Key, cacheResult.Value, DateTimeOffset.Now.AddSeconds(this.m_configuration.MaxQueryAge));
                //retVal.TotalResults = retVal.Results.Count();
            }
        }

        /// <inheritdoc/>
        public IEnumerable<Guid> GetQueryResults(Guid queryId, int startRecord, int nRecords)
        {
            var cacheResult = this.m_cache.GetCacheItem($"qry.{queryId}");
            if (cacheResult.Value is MemoryQueryInfo retVal)
            {
                lock (retVal.Results)
                {
                    retVal.Touch();
                    return retVal.Results.ToArray().Distinct().Skip(startRecord).Take(nRecords).OfType<Guid>().ToArray();
                }
            }

            return null;
        }

        /// <inheritdoc/>
        public object GetQueryTag(Guid queryId)
        {
            var cacheResult = this.m_cache.Get($"qry.{queryId}");
            if (cacheResult is MemoryQueryInfo retVal)
            {
                return retVal.QueryTag;
            }

            return null;
        }

        /// <inheritdoc/>
        public bool IsRegistered(Guid queryId)
        {
            return this.m_cache.Contains($"qry.{queryId}");
        }

        /// <inheritdoc/>
        public long QueryResultTotalQuantity(Guid queryId)
        {
            var cacheResult = this.m_cache.Get($"qry.{queryId}");
            if (cacheResult is MemoryQueryInfo retVal)
            {
                return retVal.TotalResults;
            }

            return 0;
        }

        /// <inheritdoc/>
        public bool RegisterQuerySet(Guid queryId, IEnumerable<Guid> results, object tag, int totalResults)
        {
            this.m_cache.Set($"qry.{queryId}", new MemoryQueryInfo()
            {
                QueryTag = tag,
                Results = results.Select(o => o).ToList(),
                TotalResults = totalResults,
                Key = queryId
            }, this.m_cachePolicy);
            return true;
        }

        /// <inheritdoc/>
        public Guid FindQueryId(object queryTag)
        {
            return this.m_cache.Select(o => o.Value).OfType<MemoryQueryInfo>().FirstOrDefault(o => o.QueryTag.Equals(queryTag))?.Key ?? Guid.Empty;
        }

        /// <inheritdoc/>
        public void SetQueryTag(Guid queryId, object tagValue)
        {
            var cacheResult = this.m_cache.Get($"qry.{queryId}");
            if (cacheResult is MemoryQueryInfo retVal)
            {
                retVal.QueryTag = tagValue;
            }
        }

        /// <summary>
        /// Abort the query result set
        /// </summary>
        public void AbortQuerySet(Guid queryId)
        {
            this.m_cache.Remove($"qry.{queryId}");
        }

        /// <inheritdoc/>
        public void Trim()
        {
            this.m_isTrimming = true;
            this.m_cache.Trim(50);
            this.m_isTrimming = false;
        }

        /// <inheritdoc/>
        public long Size() => this.m_cache.GetLastSize();

        /// <inheritdoc/>
        public long Count() => this.m_cache.GetCount();

    }
}