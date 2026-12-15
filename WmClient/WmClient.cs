/*
Copyright 2019 ScientiaMobile Inc. http://www.scientiamobile.com

Licensed under the Apache License, Version 2.0 (the "License");
you may not use this file except in compliance with the License.
You may obtain a copy of the License at

http://www.apache.org/licenses/LICENSE-2.0

Unless required by applicable law or agreed to in writing, software
distributed under the License is distributed on an "AS IS" BASIS,
WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
See the License for the specific language governing permissions and
limitations under the License.
*/
using System;
using System.Net.Http;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Net.Http.Headers;
using System.Net.Http.Formatting;
using System.Security.Cryptography;
using System.Text;
using System.Globalization;
using System.Threading;

#if (NETCOREAPP3_1 || NET5_0_OR_GREATER)
using Microsoft.AspNetCore.Http;
#else
using System.Web;
#endif

using System.Runtime.CompilerServices;

// Expose internal members (test seams and internal helpers such as ClearCachesIfNeeded and the
// HttpRequestBase overload of LookupRequest) to the NUnit test assembly, so tests exercise them
// without widening the public API.
[assembly: InternalsVisibleTo("NUnit-Test")]

namespace Wmclient
{
    /// <summary>
    /// Selects how the client caches derive their keys.
    /// </summary>
    public enum CacheType
    {
        /// <summary>The raw key (user-agent, concatenated headers or device id) is used as-is. This is the default.</summary>
        Plain,

        /// <summary>The key is stored as the lowercase hexadecimal MD5 hash of its raw value.</summary>
        MD5Hashed
    }

    public class WmClient
    {
        private static readonly string UserAgentHeaderName = "User-Agent";
        private static readonly int DeviceDefaultCacheSize = 20000;
        private static readonly Object _lock = new Object();

        // Shared across all lookups to avoid a per-request formatter allocation.
        // Never mutated, so thread-safe.
        private static readonly JsonMediaTypeFormatter SharedJsonFormatter = new JsonMediaTypeFormatter();

        private string scheme;
        private string host;
        private string port;
        private string baseURI;
        private string[] importantHeaders;

        // Policy for deriving cache keys: Plain uses the raw key, MD5Hashed its MD5 hash.
        private CacheType cacheType = CacheType.Plain;

        // These are the lists of all static or virtual that can be returned by the running WM server
        public string[] StaticCaps { get; set; }
        public string[] VirtualCaps { get; set; }

        // Requested are used in the lookup requests, accessible via the SetRequested[...] methods
        private string[] requestedStaticCaps;
        private string[] requestedVirtualCaps;

        // Reusable instance of http client: its request methods are thread-safe
        // from .net 4.5.2 as of MSDN documentation.
        private HttpClient c;

        // Internal caches: LRU caches are internally thread safe
        private LRUCache<String, JSONDeviceData> devIdCache; // Maps device ID -> JSONDeviceData
        private LRUCache<String, JSONDeviceData> uaCache; // Maps concat headers (mainly UA) -> JSONDeviceData
        // Time of last WURFL.xml file load on server
        private string ltime;
        // 'ltime' parsed with the ANSIC layout; DateTime.MinValue when it has not been parsed.
        private DateTime ltimeT = DateTime.MinValue;
        // Serializes the read-then-replace of ltime/ltimeT in ClearCachesIfNeeded. Held only for that
        // decision, not across the ensuing ClearCaches (which is serialized by its own write lock).
        private readonly Object _ltimeLock = new Object();
        // ANSIC layout the server uses for ltime, e.g. "Fri Dec 12 10:00:00 2026" (single-digit days are
        // space-padded: "Fri Dec  5 ..."), parsed with DateTimeStyles.AllowWhiteSpaces to absorb that padding.
        // This is an implicit contract with the server: the ltime is parsed with CultureInfo.InvariantCulture,
        // so the English weekday and month abbreviations ("ddd"/"MMM") must match the server's Go time.ANSIC
        // output. If the server ever emitted ltime in another layout or language it would not parse and fall
        // back to the "clear on any change" path below (no monotonic ordering).
        private const string AnsiCLtimeFormat = "ddd MMM d HH:mm:ss yyyy";

        // Monotonic generation counter, bumped by every cache clear (ltime reload, a change to the
        // requested capabilities or cache type, and DestroyConnection). A lookup reads it before it
        // fetches from the server and stores its result only if it has not changed since, so a device
        // computed against a cache state that was cleared mid-request is dropped instead of being
        // written back as a stale entry. See SafePutDevice and ClearCaches.
        private long cacheGen = 0;
        // Guards the generation check in SafePutDevice against a concurrent clear: the store path takes
        // the read lock and every clear takes the write lock, so a clear can never slip between a
        // lookup reading cacheGen and its PutEntry. Never held together with _ltimeLock (the ltime
        // decision releases _ltimeLock before ClearCaches takes this lock).
        private readonly ReaderWriterLockSlim _clearLock = new ReaderWriterLockSlim();
        // Test seam (see WmClientReloadSafetyTest): when set, SafePutDevice invokes it after the caller
        // captured its cache generation (before the server fetch) and before the generation is
        // re-checked for the store, so a test can deterministically land a concurrent clear in that
        // window. Always null in production, where the call is a single null-check.
        internal Action _beforeStoreTestHook;

        // Cache hit/miss counters, reported by GetCacheStats. A hit is counted when a lookup is served
        // from the cache; a miss when the lookup had to go to the server. "Miss" means "not served from
        // the cache", NOT "written to the cache": a miss is still counted when the generation guard
        // drops the write after a concurrent reload (see SafePutDevice), so during a reload
        // hits + misses is not a clean identity with the number of lookups. Both are counted only while
        // caching is enabled. The five values are updated with Interlocked on the hot path; _statsLock
        // only serializes a ResetCacheStats write against a GetCacheStats read. They are zeroed by
        // ResetCacheStats and whenever the caches are cleared (a server data reload, or a
        // SetRequested*/SetCacheType change), mirroring the Go reference client.
        private long cacheHitUser;
        private long cacheMissUser;
        private long cacheHitDevice;
        private long cacheMissDevice;
        // Unix time (seconds) of the last stats reset; set at construction and by every clear/reset.
        private long cacheLastResetTimestamp;
        // Makes a ResetCacheStats write atomic with respect to a GetCacheStats read, so a snapshot never
        // straddles a reset (it may still reflect a concurrent lookup's single increment — that is real
        // activity, not a torn read). Acquired alone by GetCacheStats, or after _clearLock by
        // ResetCacheStats when a clear calls it; never before _clearLock.
        private readonly Object _statsLock = new Object();

        private JSONMakeModel[] makeModels;

        // List of device makes ("Nokia", "Apple", etc.)
        private string[] deviceMakes;
        // Used to lock deviceMakes object in critical code sections
        private Object _deviceMakesLock = new Object();
        // Dictionary that associates maker name to JSONModelMktName objects
        private IDictionary<String, IList<JSONModelMktName>> deviceMakesMap = new Dictionary<String, IList<JSONModelMktName>>();
        // Dictionary that associates os name to JSONDeviceOsVersions objects
        private IDictionary<String, IList<String>> deviceOsVersionsMap = new Dictionary<String, IList<String>>();
        // List of all device OSes
        private String[] deviceOSes = new String[0];
        // Lock object user for deviceOSes safety
        private Object _deviceOSesLock = new Object();

        // Set true by DestroyConnection(); guards every public operation against use of a disposed client.
        private volatile bool _destroyed;
        // Set once, atomically, the first time DestroyConnection() runs, so its teardown — including
        // the one-time dispose of _clearLock — happens exactly once even if DestroyConnection is
        // called again or from two threads.
        private int _destroyCalled;

        // Cache of make model structure
        public JSONMakeModel[] MakeModels
        {
            get
            {
                lock (_lock) { EnsureAlive(); return this.makeModels; };
            }
        }

        public string[] DeviceMakes
        {
            get
            {
                lock (_deviceMakesLock) { EnsureAlive(); return this.deviceMakes; }
            }
        }

        public string[] DeviceOSes
        {
            get
            {
                lock (_deviceOSesLock) { EnsureAlive(); return this.deviceOSes; }
            }
        }


        private WmClient()
        {
            c = new HttpClient();
            c.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            cacheLastResetTimestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        }

        // provides internal access to HttpClient.
        private HttpClient GetClient()
        {
            return c;
        }

        /// <summary>
        /// Creates a WURFL microservice client and tests if server denoted by the given host and port is available for connection.
        /// Throws WmClientException in case server is down or not available for connection
        /// </summary>
        /// <param name="host">WM server host</param>
        /// <param name="port">WM server port</param>
        /// <returns>A instance of the wurfl microservice client</returns>
        public static WmClient Create(string scheme, string host, string port, string baseURI)
        {

            if (String.IsNullOrWhiteSpace(host) || String.IsNullOrWhiteSpace(port))
            {
                throw new WmException("Error creating WM CLIENT: invalid host/port");
            }

            WmClient client = new WmClient();

            client.Host = host;
            client.Port = port;
            if (scheme != null && scheme.Length > 0)
            {
                client.scheme = scheme;
            }
            else
            {
                client.scheme = "http";
            }
            client.baseURI = baseURI;

            // retieves internal http client and performs an HEAD request

            JSONInfoData data = null;

            try
            {
                data = client.GetInfo();

                client.ImportantHeaders = data.Important_headers;
                // the server may omit one of the two lists: treat a missing list as empty
                client.StaticCaps = data.Static_caps ?? new string[0];
                client.VirtualCaps = data.Virtual_caps ?? new string[0];
                Array.Sort(client.StaticCaps);
                Array.Sort(client.VirtualCaps);
            }
            catch (Exception e)
            {
                if (client != null)
                {
                    client.DestroyConnection();
                }
                throw new WmException("Error creating WM CLIENT: " + e.Message, e);
            }
            return client;
        }

        public void SetCacheSize(int uaMaxEntries)
        {
            this.uaCache = new LRUCache<string, JSONDeviceData>(uaMaxEntries);
            this.devIdCache = new LRUCache<string, JSONDeviceData>(DeviceDefaultCacheSize);
        }

        /// <summary>
        /// Sets how the client caches derive their keys. With <see cref="CacheType.Plain"/>
        /// (the default) the raw key is used as-is; with <see cref="CacheType.MD5Hashed"/> the key
        /// is stored as the lowercase hexadecimal MD5 hash of its raw value, which bounds the key
        /// length regardless of user-agent or header size. Changing the type clears the caches,
        /// since existing entries are keyed with the previous scheme.
        /// <para>Tradeoff: <see cref="CacheType.MD5Hashed"/> adds a small per-lookup hashing cost
        /// (paid on cache hits and misses alike) in exchange for bounded, fixed-size keys and lower
        /// memory.</para>
        /// </summary>
        /// <param name="cacheType">The cache key derivation policy to use.</param>
        public void SetCacheType(CacheType cacheType)
        {
            this.cacheType = cacheType;
            ClearCaches();
        }

        /// <summary>
        /// Returns the cache key derivation policy currently in use, as set by
        /// <see cref="SetCacheType(CacheType)"/>. The default is <see cref="CacheType.Plain"/>.
        /// </summary>
        /// <returns>The current cache key derivation policy.</returns>
        public CacheType GetCacheType()
        {
            return this.cacheType;
        }

        // Checks consistency of returned data
        private static bool checkData(JSONInfoData _data)
        {
            return !String.IsNullOrEmpty(_data.Wm_version)
                && !String.IsNullOrEmpty(_data.Wurfl_api_version)
                && !String.IsNullOrEmpty(_data.Wurfl_info)
                && (_data.Static_caps != null || _data.Virtual_caps != null);
        }

        // Returns the complete URL for connection, used by API methods internally.
        private string createURL(string p)
        {
            if (baseURI != null && baseURI.Length > 0)
            {
                return scheme + "://" + host + ":" + port + "/" + baseURI + p;
            }
            else
            {
                return scheme + "://" + host + ":" + port + p;
            }
        }

        /// <summary>
        /// WM server host to connect to
        /// </summary>
        public string Host
        {
            get { return host; }
            set { host = value; }
        }

        /// <summary>
        /// Port of the host to connect to
        /// </summary>
        public string Port
        {
            get { return port; }
            set { port = value; }
        }

        public string[] ImportantHeaders
        {
            get { return importantHeaders; }
            set { importantHeaders = value; }
        }

        // Returns true if the given capability Name exist in this client' static capability set, false otherwise
        public bool HasStaticCapability(string capName)
        {
            return arrayHasValue(StaticCaps, capName);
        }

        // Returns true if the given capName exist in this client' virtual capability set, false otherwise
        public bool HasVirtualCapability(string capName)
        {
            return arrayHasValue(VirtualCaps, capName);
        }

        private bool arrayHasValue(string[] caps, string capName)
        {
            return caps != null && Array.BinarySearch(caps, capName) >= 0;
        }

        public void SetRequestedCapabilities(string[] capsList)
        {
            if (capsList == null)
            {
                this.requestedStaticCaps = null;
                this.requestedVirtualCaps = null;
                this.ClearCaches();
                return;
            }

            var capNames = new List<string>();
            var vcapNames = new List<string>();

            foreach (string name in capsList)
            {
                if (HasStaticCapability(name))
                {
                    capNames.Add(name);
                }
                else if (HasVirtualCapability(name))
                {
                    vcapNames.Add(name);
                }
            }
            this.requestedStaticCaps = capNames.ToArray();
            this.requestedVirtualCaps = vcapNames.ToArray();
            ClearCaches();
        }

        /// <summary>
        /// Sets the list of static capabilities to be requested to WM server
        /// </summary>
        /// <param name="capsList"></param>
        public void SetRequestedStaticCapabilities(string[] capsList)
        {
            if (capsList == null)
            {
                this.requestedStaticCaps = null;
                this.ClearCaches();
                return;
            }

            var capNames = new List<string>();
            foreach (string name in capsList)
            {
                if (HasStaticCapability(name))
                {
                    capNames.Add(name);
                }
                this.requestedStaticCaps = capNames.ToArray();
            }
            ClearCaches();
        }

        /// <summary>
        /// Sets the list of virtual capabilities to be requested to WM server
        /// </summary>
        /// <param name="capsList"></param>
        public void SetRequestedVirtualCapabilities(string[] vcapsList)
        {
            if (vcapsList == null)
            {
                this.requestedVirtualCaps = null;
                this.ClearCaches();
                return;
            }

            var vcapNames = new List<string>();
            foreach (string name in vcapsList)
            {
                if (HasVirtualCapability(name))
                {
                    vcapNames.Add(name);
                }
                this.requestedVirtualCaps = vcapNames.ToArray();
            }
            ClearCaches();
        }


        /// <summary>
        /// Returns information about the running WM server and API.
        /// Throws WmClientException in case any client related problem occurs.
        /// </summary>
        /// <returns></returns>
        public JSONInfoData GetInfo()
        {
            EnsureAlive();
            JSONInfoData info = null;

            HttpResponseMessage response = null;
            try
            {
                response = c.GetAsync(createURL("/v2/getinfo/json")).Result;
                if (response != null && response.IsSuccessStatusCode && response.Content != null)
                {
                    info = response.Content.ReadAsAsync<JSONInfoData>().Result;
                    // check if caches must be cleaned
                    if(!checkData(info)){
                        throw new WmException("Server returned empty data or a wrong json format");
                    }

                    ClearCachesIfNeeded(info.Ltime);
                }
            }
            catch (Exception e)
            {
                throw new WmException("Error getting informations for WM server: " + e.Message, e);
            }
            finally
            {
                if (response != null)
                {
                    response.Dispose();
                }

            }

            return info;
        }

        /// <summary>
        /// Searches WURFL device data using the given user-agent for detection.
        /// Throws WmClientException in case any client related problem occurs.
        /// </summary>
        /// <param name="userAgent">
        /// A user-agent string
        /// </param>
        /// <returns>device data detected using the given user agent</returns>
        public JSONDeviceData LookupUserAgent(string userAgent)
        {
            EnsureAlive();
            JSONDeviceData device = null;

            // First, do a cache lookup
            if (uaCache != null)
            {
                device = uaCache.GetEntry(ToCacheKey(userAgent));
                if (device != null)
                {
                   // Console.WriteLine(device.Capabilities["device_id"]);
                    Interlocked.Increment(ref cacheHitUser);
                    return device;
                }
            }

            // Cache does not contain device, try a server lookup
            Request req = new Request();
            addCapabilitiesToRequest(req);

            req.Lookup_headers.Add(UserAgentHeaderName, userAgent);

            HttpResponseMessage response = null;
            try
            {
                // Capture the cache generation before the fetch; the store below is dropped if a
                // clear bumps it in between (unless this lookup's own ltime caused that clear).
                long gen = Interlocked.Read(ref cacheGen);
                response = c.PostAsync(createURL("/v2/lookupuseragent/json"), new ObjectContent<Request>(req, SharedJsonFormatter)).Result;
                if (response != null && response.IsSuccessStatusCode && response.Content != null)
                {
                    device = response.Content.ReadAsAsync<JSONDeviceData>().Result;
                    // Check if cache must be cleared before adding to it
                    long newGen;
                    if (ClearCachesIfNeeded(device.Ltime, out newGen))
                    {
                        gen = newGen;
                    }
                    SafePutDevice(uaCache, ToCacheKey(userAgent), device, gen, ref cacheMissUser);
                }
                return device;

            }
            catch (Exception e)
            {
                throw new WmException("Error retrieving device data: " + e.Message, e);
            }
            finally
            {
                if (response != null)
                {
                    response.Dispose();
                }
            }
        }

        /// <summary>
        /// Searches WURFL device data using the given WURFL device id for detection.
        /// Throws WmClientException in case any client related problem occurs.
        /// </summary>
        /// <param name="wurflID"></param>
        /// <returns>device data detected using the given WURFL ID</returns>
        public JSONDeviceData LookupDeviceID(string wurflID)
        {
            EnsureAlive();
            JSONDeviceData device = null;

            // First, do a cache lookup
            if (devIdCache != null)
            {
                device = devIdCache.GetEntry(wurflID);
                if (device != null)
                {
                    Interlocked.Increment(ref cacheHitDevice);
                    return device;
                }
            }



            // No device found in cache, let's try a server lookup
            Request req = new Request();
            req.Wurfl_id = wurflID;

            // Capture the cache generation before the fetch; the store below is dropped if a
            // clear bumps it in between (unless this lookup's own ltime caused that clear).
            long gen = Interlocked.Read(ref cacheGen);
            device = internalLookup(req, "/v2/lookupdeviceid/json");
            // check if cache must be cleared before adding device to it
            long newGen;
            if (ClearCachesIfNeeded(device.Ltime, out newGen))
            {
                gen = newGen;
            }
            SafePutDevice(devIdCache, wurflID, device, gen, ref cacheMissDevice);

            return device;
        }

        /// <summary>
        /// Searches WURFL device data using the given HttpRequest headers for detection.
        /// Throws WmClientException in case any client related problem occurs.
        /// </summary>
        /// <param name="request"></param>
        /// <returns>A JSONDeviceData object holding all the device detection information or the requested one in case one of the SetRequired*Capabilities method has been used on the client</returns>
        /// Note that the UNIT_TEST cofiguration must be used for .NET framework only and NOT for .NET Core framework
        public JSONDeviceData LookupRequest(HttpRequest request)
        {
            return LookupRequestHeaders(request?.Headers);
        }

#if !(NETCOREAPP3_1 || NET5_0_OR_GREATER)
        /// <summary>
        /// Internal testability overload for the .NET Framework build. System.Web's concrete
        /// HttpRequest cannot be constructed with arbitrary headers in a unit test, whereas
        /// HttpRequestBase can be mocked; this behaves exactly like LookupRequest(HttpRequest).
        /// </summary>
        internal JSONDeviceData LookupRequest(HttpRequestBase request)
        {
            return LookupRequestHeaders(request?.Headers);
        }
#endif

        /// <summary>
        /// Shared core for the request-based lookups: runs device detection from the request's
        /// header collection. Throws WmException if the header collection is null.
        /// </summary>
#if (NETCOREAPP3_1 || NET5_0_OR_GREATER)
        private JSONDeviceData LookupRequestHeaders(IHeaderDictionary headers)
#else
        private JSONDeviceData LookupRequestHeaders(NameValueCollection headers)
#endif
        {
            EnsureAlive();
            if (headers == null)
            {
                throw new WmException("Headers dictionary cannot be null");
            }
            JSONDeviceData device = null;

            // First, do a cache lookup
            var cacheKey = GetUserAgentCacheKey(headers);
            if (uaCache != null)
            {
                device = uaCache.GetEntry(ToCacheKey(cacheKey));
                if (device != null)
                {
                    Interlocked.Increment(ref cacheHitUser);
                    return device;
                }
            }

            // Device, not found in cache, let's try a server lookup
            Request req = new Request();
            addCapabilitiesToRequest(req);

            for (int i = 0; i < ImportantHeaders.Length; i++)
            {
                String name = ImportantHeaders[i];
                String header = headers[name];

                if (header != null && !"".Equals(header))
                {
                    req.Lookup_headers.Add(name, header);
                }
            }

            HttpResponseMessage response = null;
            try
            {
                // Capture the cache generation before the fetch; the store below is dropped if a
                // clear bumps it in between (unless this lookup's own ltime caused that clear).
                long gen = Interlocked.Read(ref cacheGen);
                response = c.PostAsync(createURL("/v2/lookuprequest/json"), new ObjectContent<Request>(req, SharedJsonFormatter)).Result;
                if (response != null && response.IsSuccessStatusCode && response.Content != null)
                {
                    device = response.Content.ReadAsAsync<JSONDeviceData>().Result;
                    if (device.Error != null && device.Error.Length > 0)
                    {
                        throw new WmException("Received error from WM server: " + device.Error);
                    }
                }

                // Check if cache must be cleaned before adding device to cache
                long newGen;
                if (ClearCachesIfNeeded(device.Ltime, out newGen))
                {
                    gen = newGen;
                }
                SafePutDevice(uaCache, ToCacheKey(cacheKey), device, gen, ref cacheMissUser);

                return device;

            }
            catch (Exception e)
            {
                if (e is WmException)
                {
                    // need to use this helper method to avoid 
                    //  CA2200: Re-throwing caught exception changes stack information
                    ExceptionHelper.ReThrow(e);
                }
                throw new WmException("Error retrieving device data: " + e.Message, e);
            }
            finally
            {
                if (response != null)
                {
                    response.Dispose();
                }
            }
        }

        /// <summary>
        /// Searches WURFL device data using the given header dictionary for detection.
        /// Header names used as dictionary keys are treated as case insensitive so that
        /// "user-Agent" and "User-Agent" are considered equal.
        /// Throws WmClientException in case any client related problem occurs.
        /// </summary>
        /// <param name="headers"></param>
        /// <returns>A JSONDeviceData object holding all the device detection information or the requested one in case one of the SetRequired*Capabilities method has been used on the client</returns>
        /// <exception cref="WmException"></exception>
        public JSONDeviceData LookupHeaders(IDictionary<String,String> headers)
        {
            EnsureAlive();
            JSONDeviceData device = null;

            // Before we begin, let's handle lowercase key headers
            IDictionary<string, string> lowercaseHeaders = ToLowercaseHeaders(headers);
            
            Request req = new Request();
            if (lowercaseHeaders != null)
            {
                for (int i = 0; i < ImportantHeaders.Length; i++)
                {
                    String name = ImportantHeaders[i];
                    String lowerKey = name.ToLower();
                    if (lowercaseHeaders.ContainsKey(lowerKey))
                    {
                        String header = lowercaseHeaders[lowerKey];
                        if (header != null && !"".Equals(header))
                        {
                            req.Lookup_headers.Add(name, header);
                        }
                    }
                }
            }

            // Device, not found in cache, let's try a server lookup
            addCapabilitiesToRequest(req);

            // First, do a cache lookup
            var cacheKey = GetHeadersCacheKey(req.Lookup_headers);
            if (uaCache != null)
            {
                device = uaCache.GetEntry(ToCacheKey(cacheKey));
                if (device != null)
                {
                    Interlocked.Increment(ref cacheHitUser);
                    return device;
                }
            }

            HttpResponseMessage response = null;
            try
            {
                // Capture the cache generation before the fetch; the store below is dropped if a
                // clear bumps it in between (unless this lookup's own ltime caused that clear).
                long gen = Interlocked.Read(ref cacheGen);
                response = c.PostAsync(createURL("/v2/lookuprequest/json"), new ObjectContent<Request>(req, SharedJsonFormatter)).Result;
                if (response != null && response.IsSuccessStatusCode && response.Content != null)
                {
                    device = response.Content.ReadAsAsync<JSONDeviceData>().Result;
                    if (device.Error != null && device.Error.Length > 0)
                    {
                        throw new WmException("Received error from WM server: " + device.Error);
                    }
                }

                // Check if cache must be cleaned before adding device to cache
                long newGen;
                if (ClearCachesIfNeeded(device.Ltime, out newGen))
                {
                    gen = newGen;
                }
                SafePutDevice(uaCache, ToCacheKey(cacheKey), device, gen, ref cacheMissUser);

                return device;

            }
            catch (Exception e)
            {
                if (e is WmException)
                {
                    // need to use this helper method to avoid 
                    //  CA2200: Re-throwing caught exception changes stack information
                    ExceptionHelper.ReThrow(e);
                }
                throw new WmException("Error retrieving device data: " + e.Message, e);
            }
            finally
            {
                if (response != null)
                {
                    response.Dispose();
                }
            }
        }

        private IDictionary<string, string> ToLowercaseHeaders(IDictionary<string, string> headers)
        {
            IDictionary<string, string> lowerKeysMap = new Dictionary<string,string>();
            if (headers == null)
            {
                return lowerKeysMap;
            }

            foreach (String c in headers.Keys)
            {
                lowerKeysMap.Add(c.ToLower(), headers[c]);
            }
            return lowerKeysMap;
        }

        /// <summary>
        /// Retrieves a list of all device manufacturers.
        /// Throws WmClientException in case any client related problem occurs.
        /// </summary>
        /// <returns>A list of all device manufacturers</returns>
        public string[] GetAllDeviceMakes()
        {
            EnsureAlive();
            LoadDeviceMakesData();
            lock (_deviceMakesLock)
            {
                if (deviceMakes == null)
                {
                    throw new WmException("WM client connection has been destroyed");
                }
                // Return a copy: the cached array is shared between threads and must never escape the lock.
                return (string[])deviceMakes.Clone();
            }
        }

        /// <summary>
        /// Retrieves all device names for the given manufacturer.
        /// Throws WmClientException in case any client related problem occurs.
        /// </summary>
        /// <param name="make"></param>
        /// <returns>An array of JSONModelMktName, an object that holds device model and marketing names</returns>
        public JSONModelMktName[] GetAllDevicesForMake(String make)
        {
            EnsureAlive();
            LoadDeviceMakesData();

            lock (_deviceMakesLock)
            {
                if (deviceMakesMap == null)
                {
                    throw new WmException("WM client connection has been destroyed");
                }

                if (deviceMakesMap.ContainsKey(make))
                {
                    IList<JSONModelMktName> modelMktNames = deviceMakesMap[make];
                    JSONModelMktName[] strModelMktNames = new JSONModelMktName[modelMktNames.Count];
                    modelMktNames.CopyTo(strModelMktNames, 0);
                    return strModelMktNames;
                }
                else
                {
                    throw new WmException(String.Format("Error getting data from WM server: {0} does not exist", make));
                }
            }
        }

        // Performs server lookup POSTs. It does not use cache, it must be done by caller methods.
        private JSONDeviceData internalLookup(Request req, string routePath)
        {
            JSONDeviceData device = null;
            addCapabilitiesToRequest(req);

            HttpResponseMessage response = null;
            try
            {
                response = c.PostAsync(createURL(routePath), new ObjectContent<Request>(req, SharedJsonFormatter)).Result;
                if (response != null && response.IsSuccessStatusCode && response.Content != null)
                {
                    device = response.Content.ReadAsAsync<JSONDeviceData>().Result;
                    if (device.Error != null && device.Error.Length > 0)
                    {
                        throw new WmException("Received error from WM server: " + device.Error);
                    }
                }

            }
            catch (Exception e)
            {
                if (e is WmException)
                {
                    // need to use this helper method to avoid 
                    //  CA2200: Re-throwing caught exception changes stack information
                    ExceptionHelper.ReThrow(e);
                }
                throw new WmException("Error retrieving device data: " + e.Message, e);
            }
            finally
            {
                if (response != null)
                {
                    response.Dispose();
                }
            }

            return device;
        }

        // sets both static and virtual capabilities into request object
        private void addCapabilitiesToRequest(Request req)
        {
            if (requestedStaticCaps != null && requestedStaticCaps.Length > 0)
            {
                req.Requested_caps = requestedStaticCaps;
            }

            if (requestedVirtualCaps != null && requestedVirtualCaps.Length > 0)
            {
                req.Requested_vcaps = requestedVirtualCaps;
            }
        }


        /// <summary>
        /// Diposes all internal resources used (ie: the instance of HttpClient, internal caches, etc.).
        /// Calling API methods after this method will cause Exception
        /// </summary>
        // Throws if the client has been destroyed (its connection and caches disposed).
        private void EnsureAlive()
        {
            if (_destroyed)
            {
                throw new WmException("WM client connection has been destroyed");
            }
        }

        public void DestroyConnection()
        {
            // Run the teardown exactly once: a second (or concurrent) DestroyConnection returns here
            // instead of clearing and disposing twice, which would hit the already-disposed
            // _clearLock below.
            if (Interlocked.Exchange(ref _destroyCalled, 1) != 0)
            {
                return;
            }

            // Mark destroyed first, so any reader that reaches EnsureAlive() after this point
            // fails cleanly with a WmException instead of racing the field nulling below.
            _destroyed = true;

            ClearCaches();

            if (c != null)
            {
                c.Dispose();
            }
            lock (_deviceMakesLock)
            {
                this.deviceMakes = null;
                this.deviceMakesMap = null;
            }
            lock (_deviceOSesLock)
            {
                this.deviceOSes = null;
                this.deviceOsVersionsMap = null;
            }
            c = null;

            // Dispose the reader/writer lock last. ClearCaches() above has already released its write
            // lock, so the lock is unheld here. DestroyConnection is terminal and must not run
            // concurrently with lookups (once _destroyed is set EnsureAlive rejects use, just as the
            // client stops working once its HttpClient is disposed above), so no reader is still
            // inside SafePutDevice at this point.
            _clearLock.Dispose();
        }

        /// <summary>
        /// Returns the current client version
        /// </summary>
        /// <returns></returns>
        public string GetApiVersion()
        {
            return "2.5.1";
        }

        /// <summary>
        /// Lists all device OSes in WM API. Throws WmClientException in case any client related problem occurs.
        /// </summary>
        /// <returns>an array of all devices device_os capabilities in WM server</returns>
        public String[] GetAllOSes()
        {
            EnsureAlive();
            LoadDeviceOsesData();
            lock (_deviceOSesLock)
            {
                if (deviceOSes == null)
                {
                    throw new WmException("WM client connection has been destroyed");
                }
                // Return a copy: the cached array is shared between threads and must never escape the lock.
                return (String[])deviceOSes.Clone();
            }
        }

        /// <summary>
        /// returns an array containing device_os_version for the given os_name.
        /// Throws WmClientException in case any client related problem occurs.
        /// </summary>
        /// <param name="osName">A device OS name</param>
        /// <returns>an array of all devices OS versions for the given OS name</returns>
        public String[] GetAllVersionsForOS(String osName)
        {
            EnsureAlive();
            LoadDeviceOsesData();
            lock (_deviceOSesLock)
            {
                IList<String> osVersions;
                if (deviceOsVersionsMap != null && deviceOsVersionsMap.TryGetValue(osName, out osVersions))
                {
                    // Build a new array: the cached list is shared between threads and must never be modified.
                    List<String> filtered = new List<String>(osVersions.Count);
                    foreach (String version in osVersions)
                    {
                        if (!String.IsNullOrEmpty(version))
                        {
                            filtered.Add(version);
                        }
                    }
                    return filtered.ToArray();
                }
            }

            throw new WmException(String.Format("Error getting data from WM server: {0} does not exist", osName));
        }


        /// <summary>
        /// Clears the caches when <paramref name="ltime"/> shows the server has loaded newer WURFL data.
        /// <paramref name="ltime"/> is the time of the last data load on the server, in the ANSIC layout.
        /// When both the incoming and the stored ltime parse, only a strictly later ltime clears: an earlier
        /// or equal one comes from a response that raced a newer load and must not clear the caches or move
        /// the stored ltime backwards. An ltime that does not parse falls back to clearing on any change.
        /// </summary>
        internal void ClearCachesIfNeeded(string ltime)
        {
            long newGen;
            ClearCachesIfNeeded(ltime, out newGen);
        }

        /// <summary>
        /// As <see cref="ClearCachesIfNeeded(string)"/>, but also reports whether a clear happened.
        /// Returns true when the caches were cleared, in which case <paramref name="newGen"/> is the
        /// cache generation current after the clear; a lookup whose own <paramref name="ltime"/>
        /// triggered the clear adopts that generation so its result (which belongs to the new load)
        /// is still stored. When no clear happens, returns false and <paramref name="newGen"/> is the
        /// generation read on entry.
        /// </summary>
        private bool ClearCachesIfNeeded(string ltime, out long newGen)
        {
            newGen = Interlocked.Read(ref cacheGen);

            if (string.IsNullOrEmpty(ltime))
            {
                return false;
            }

            lock (_ltimeLock)
            {
                if (ltime.Equals(this.ltime))
                {
                    return false;
                }

                // DateTime.MinValue doubles as the "did not parse" sentinel. Note it also disables the
                // monotonic-ordering guard below, which only fires when BOTH the incoming and the stored
                // ltime parsed: a malformed ltime stores MinValue in ltimeT, and until the next parseable
                // ltime arrives any different ltime clears — including one that is actually older than a
                // load seen before the malformed value. This is theoretical (the server always sends valid
                // ANSIC; see AnsiCLtimeFormat) and is the deliberate "parse fails -> clear on any change"
                // fallback, not a lost-ordering bug.
                DateTime t;
                if (!DateTime.TryParseExact(ltime, AnsiCLtimeFormat, CultureInfo.InvariantCulture,
                        DateTimeStyles.AllowWhiteSpaces, out t))
                {
                    t = DateTime.MinValue;
                }

                if (t != DateTime.MinValue && this.ltimeT != DateTime.MinValue && t <= this.ltimeT)
                {
                    // The incoming load is not newer than the one already applied; ignore it.
                    return false;
                }

                this.ltime = ltime;
                this.ltimeT = t;
            }

            // Clear outside _ltimeLock: that lock only needs to guard the read-then-replace decision
            // above. The clear is serialized by ClearCaches's own write lock, so holding _ltimeLock across
            // it (and, since the generation guard, across the whole write lock + sub-cache clear) would
            // serialize every reload behind the clearing work for no added safety. A lookup that stores at
            // the pre-clear generation is either wiped by this clear (whose write lock runs after the
            // store's read lock) or dropped by its own generation check (if it runs after the clear), so
            // no stale entry can survive either way.
            newGen = ClearCaches();
            return true;
        }

        /// <summary>
        /// Clears every cache and bumps the cache generation, so any lookup that is between its
        /// server fetch and its store drops its result instead of writing it into the cleared cache.
        /// Returns the generation current after the clear. The generation bump and the clear happen
        /// together under the write lock, so no store (which checks the generation under the read
        /// lock) can observe a cleared cache while still carrying the pre-clear generation.
        /// </summary>
        private long ClearCaches()
        {
            _clearLock.EnterWriteLock();
            try
            {
                long gen = Interlocked.Increment(ref cacheGen);

                if (uaCache != null)
                {
                    uaCache.Clear();
                }

                if (devIdCache != null)
                {
                    devIdCache.Clear();
                }

                lock (_lock)
                {
                    this.makeModels = new JSONMakeModel[0];
                }

                lock (_deviceMakesLock)
                {
                    this.deviceMakes = new string[0];
                    this.deviceMakesMap = new Dictionary<String, IList<JSONModelMktName>>();
                }

                lock (_deviceOSesLock)
                {
                    this.deviceOSes = new string[0];
                    this.deviceOsVersionsMap = new Dictionary<String, IList<string>>();
                }

                // The cached entries the stats described are gone, so reset the counters too, as the
                // Go reference client does on every clear.
                ResetCacheStats();

                return gen;
            }
            finally
            {
                _clearLock.ExitWriteLock();
            }
        }


    #if (NETCOREAPP3_1 || NET5_0_OR_GREATER)
        private string GetUserAgentCacheKey(IHeaderDictionary headers)
#else
        private string GetUserAgentCacheKey(NameValueCollection headers)    
#endif
        {
            string key = "";

            if (headers == null)
            {
                throw new WmException("Headers dictionary cannot be null");
            }

            // Using important headers array preserves header name order
            foreach (string h in importantHeaders)
            {
                key += headers[h];
            }
            return key;
        }

        private string GetHeadersCacheKey(IDictionary<string,string> headers)
        {
            string key = "";

            if (headers == null)
            {
                throw new WmException("Headers dictionary cannot be null");
            }

            // Using important headers array preserves header name order
            foreach (string h in importantHeaders)
            {
                if (headers.ContainsKey(h))
                {
                    key += headers[h];
                }
            }
            return key;
        }

        /// <summary>
        /// Stores a looked-up device in its cache, but only if the cache generation still matches
        /// <paramref name="gen"/> (captured by the caller before its server fetch). If a clear has
        /// happened since, the generation has moved on and the device — computed against the now
        /// cleared state — is dropped rather than stored as a stale entry. The check and the store
        /// run under the read lock, so a clear cannot interleave between them.
        /// </summary>
        private void SafePutDevice(LRUCache<String, JSONDeviceData> cache, String key, JSONDeviceData device, long gen, ref long missCounter)
        {
            if (cache == null)
            {
                return;
            }

            // Test seam: lets a test simulate a concurrent clear landing in the window between the
            // caller capturing its generation and this store checking it. Null (and free) in production.
            _beforeStoreTestHook?.Invoke();

            // The cache did not serve this lookup, so it is a miss. Counted here, once, for all four
            // lookups, and counted whether or not the store below is kept: "miss" means "not served from
            // the cache", not "written to the cache" (the generation guard may drop the write after a
            // concurrent reload).
            Interlocked.Increment(ref missCounter);

            _clearLock.EnterReadLock();
            try
            {
                if (Interlocked.Read(ref cacheGen) == gen)
                {
                    cache.PutEntry(key, device);
                }
            }
            finally
            {
                _clearLock.ExitReadLock();
            }
        }

        // Applies the configured cache key policy to a raw UA/headers cache key. Must wrap
        // every uaCache get and put so that stored and looked-up keys are derived the same way.
        // The device-id cache is not affected: its keys are short WURFL ids, always Plain.
        private string ToCacheKey(string rawKey)
        {
            if (cacheType == CacheType.MD5Hashed && rawKey != null)
            {
                return Md5Hex(rawKey);
            }
            return rawKey;
        }

        // Returns the lowercase hexadecimal MD5 hash of the UTF-8 bytes of the given string.
        private static string Md5Hex(string input)
        {
            using (var md5 = MD5.Create())
            {
                byte[] hash = md5.ComputeHash(Encoding.UTF8.GetBytes(input));
                var sb = new StringBuilder(hash.Length * 2);
                foreach (byte b in hash)
                {
                    sb.Append(b.ToString("x2"));
                }
                return sb.ToString();
            }
        }

        public int[] GetActualCacheSizes()
        {
            int uaS = 0;
            int deS = 0;
            if (uaCache != null)
            {
                uaS = uaCache.Size();
            }

            if (devIdCache != null)
            {
                deS = devIdCache.Size();
            }
            return new int[] { deS, uaS };
        }

        /// <summary>
        /// Returns a snapshot of the cache hit/miss statistics for the user-agent and device-id caches,
        /// plus the Unix time (seconds) of the last stats reset. A hit is counted whenever a lookup is
        /// served from the cache; a miss whenever the lookup had to fetch from the server — both only
        /// while caching is enabled (see <see cref="SetCacheSize(int)"/>). The counters are zeroed by
        /// <see cref="ResetCacheStats"/> and whenever the caches are cleared (a server data reload, or a
        /// SetRequested*/SetCacheType change).
        /// <para>The snapshot never straddles a reset, but may reflect a lookup that increments a
        /// counter concurrently with the read; that is real activity, not a torn read.</para>
        /// </summary>
        /// <returns>A <see cref="JSONStatsData"/> snapshot of the current counters.</returns>
        public JSONStatsData GetCacheStats()
        {
            // Hold _statsLock so the five reads cannot straddle a ResetCacheStats (which would otherwise
            // show, e.g., hits already zeroed but misses not). The increments stay lock-free.
            lock (_statsLock)
            {
                return new JSONStatsData
                {
                    UserAgentCacheHits = Interlocked.Read(ref cacheHitUser),
                    UserAgentCacheMisses = Interlocked.Read(ref cacheMissUser),
                    DeviceIDCacheHits = Interlocked.Read(ref cacheHitDevice),
                    DeviceIDCacheMisses = Interlocked.Read(ref cacheMissDevice),
                    LastResetTimestamp = Interlocked.Read(ref cacheLastResetTimestamp)
                };
            }
        }

        /// <summary>
        /// Resets the cache hit/miss counters to zero and stamps the last-reset time with the current
        /// Unix time (seconds). This only resets the statistics; it does not clear the cached data
        /// itself (use the SetRequested*/SetCacheType methods for that, which reset the stats as well).
        /// </summary>
        public void ResetCacheStats()
        {
            // Hold _statsLock so the five writes land as one unit relative to a GetCacheStats read.
            lock (_statsLock)
            {
                Interlocked.Exchange(ref cacheHitUser, 0);
                Interlocked.Exchange(ref cacheMissUser, 0);
                Interlocked.Exchange(ref cacheHitDevice, 0);
                Interlocked.Exchange(ref cacheMissDevice, 0);
                Interlocked.Exchange(ref cacheLastResetTimestamp, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            }
        }

        private void LoadDeviceMakesData()
        {
            // If deviceMakes cache has values everything has already been loaded, thus we exit
            lock (_deviceMakesLock)
            {
                if (this.deviceMakes != null && this.deviceMakes.Length > 0)
                {
                    return;
                }
            }

            // No values already loaded, gotta load 'em all!
            JSONMakeModel[] modelMktNames;
            Request req = new Request();
            HttpResponseMessage response = null;
            try
            {
                response = c.GetAsync(createURL("/v2/alldevices/json")).Result;
                if (response != null && response.IsSuccessStatusCode && response.Content != null)
                {
                    modelMktNames = response.Content.ReadAsAsync<JSONMakeModel[]>().Result;
                    IDictionary<String, IList<JSONModelMktName>> dmMap = new Dictionary<String, IList<JSONModelMktName>>();
                    ISet<String> devMakes = new HashSet<String>();
                    foreach (JSONMakeModel mkModel in modelMktNames)
                    {
                        if (!dmMap.ContainsKey(mkModel.Brand_Name))
                        {
                            dmMap[mkModel.Brand_Name] = new List<JSONModelMktName>();
                            devMakes.Add(mkModel.Brand_Name);
                        }

                        IList<JSONModelMktName> mdMkNames = dmMap[mkModel.Brand_Name];
                        mdMkNames.Add(new JSONModelMktName(mkModel.Model_Name, mkModel.Marketing_Name));
                    }

                    lock (_deviceMakesLock)
                    {
                        this.deviceMakesMap = dmMap;
                        this.deviceMakes = new String[devMakes.Count];
                        devMakes.CopyTo(this.deviceMakes, 0);
                    }
                }
            }
            catch (Exception e)
            {
                throw new WmException("An error occurred getting makes and model data " + e.Message, e);
            }
        }

        private void LoadDeviceOsesData()
        {
            lock (_deviceOSesLock)
            {
                if (deviceOSes != null && deviceOSes.Length > 0)
                {
                    return;
                }
            }

            try
            {
                // No values already loaded, gotta load 'em all!
                JSONDeviceOsVersions[] devOsesversions;
                Request req = new Request();
                HttpResponseMessage response = null;
                response = c.GetAsync(createURL("/v2/alldeviceosversions/json")).Result;
                if (response != null && response.IsSuccessStatusCode && response.Content != null)
                {
                    devOsesversions = response.Content.ReadAsAsync<JSONDeviceOsVersions[]>().Result;
                    IDictionary<String, IList<String>> dmMap = new Dictionary<String, IList<String>>();
                    ISet<String> devOSes = new HashSet<String>();
                    foreach (JSONDeviceOsVersions osVer in devOsesversions)
                    {
                        if (!devOSes.Contains(osVer.Device_os))
                        {
                            devOSes.Add(osVer.Device_os);
                        }

                        if (!dmMap.ContainsKey(osVer.Device_os))
                        {
                            dmMap[osVer.Device_os] = new List<String>();
                        }
                        dmMap[osVer.Device_os].Add(osVer.Device_os_version);
                    }
                    lock (_deviceOSesLock)
                    {
                        this.deviceOSes = new string[devOSes.Count];
                        devOSes.CopyTo(this.deviceOSes, 0);
                        this.deviceOsVersionsMap = dmMap;
                    }
                }
            }
            catch (Exception e)
            {
                throw new WmException("An error occurred getting device os name and version data " + e.Message, e);
            }
        }
    }
}