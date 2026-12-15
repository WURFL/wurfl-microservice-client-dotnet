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
using NUnit.Framework;
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using Wmclient;

namespace NUnit_Test
{
    /// <summary>
    /// Deterministic tests for the reload-safety guard (the cache-generation "safe-store"): a device
    /// fetched against one WURFL load must never be written into a cache that a newer load has cleared
    /// in the meantime, while a lookup whose own ltime triggered the clear must still store its result.
    ///
    /// They run against a tiny in-process fake WM server (HttpListener) whose getinfo and lookup
    /// answers — including each answer's ltime — are set per test, so no real WURFL Microservice is
    /// needed. The internal <c>WmClient._beforeStoreTestHook</c> seam makes the otherwise-racy store
    /// window reproducible on a single thread: the hook fires between the lookup capturing its cache
    /// generation and the store re-checking it, which is exactly where a concurrent clear would land.
    /// </summary>
    [TestFixture]
    public class WmClientReloadSafetyTest
    {
        // ANSIC timestamps (the layout the server uses for ltime), strictly increasing. The day is
        // space-padded as the real server pads it; the client parses it with AllowWhiteSpaces.
        private const string T0 = "Mon Jan  2 15:04:05 2006";
        private const string T1 = "Tue Jan  3 15:04:05 2006"; // strictly later than T0
        private const string T2 = "Wed Jan  4 15:04:05 2006"; // strictly later than T1

        private HttpListener listener = null!;
        private Thread worker = null!;
        private string port = "";

        // Answer bodies, swapped per test. getInfoJson is fixed; lookupJson is what every lookup route
        // (useragent / deviceid / request) returns, so a test controls the ltime the lookup sees.
        private volatile string lookupJson = "";

        private readonly string getInfoJson =
            "{\"wurfl_api_version\":\"1.0\",\"wm_version\":\"2.0\",\"wurfl_info\":\"fake wurfl\"," +
            "\"important_headers\":[\"User-Agent\"],\"ltime\":\"" + T0 + "\"," +
            "\"static_caps\":[\"brand_name\",\"model_name\"],\"virtual_caps\":[\"is_smartphone\"]}";

        [SetUp]
        public void StartFakeServer()
        {
            // Ask the OS for a free port, release it and let HttpListener use it.
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            port = ((IPEndPoint)probe.LocalEndpoint).Port.ToString();
            probe.Stop();

            listener = new HttpListener();
            listener.Prefixes.Add("http://127.0.0.1:" + port + "/");
            listener.Start();

            worker = new Thread(ServeLoop) { IsBackground = true };
            worker.Start();
        }

        [TearDown]
        public void StopFakeServer()
        {
            listener.Close();
            worker.Join(2000);
        }

        private void ServeLoop()
        {
            while (true)
            {
                HttpListenerContext ctx;
                try
                {
                    ctx = listener.GetContext();
                }
                catch (Exception)
                {
                    return; // listener closed
                }

                // Handle each request off the accept loop so the server can serve the client's
                // concurrent lookups (the concurrency smoke test drives many at once).
                ThreadPool.QueueUserWorkItem(_ => Handle(ctx));
            }
        }

        private void Handle(HttpListenerContext ctx)
        {
            try
            {
                // Drain the request body before answering: closing the response without reading the
                // POST body makes HttpListener reset the connection, which breaks the client's pooled
                // connections under concurrency ("broken pipe"). Disabling keep-alive avoids reusing a
                // connection that a prior request may have reset.
                using (var input = ctx.Request.InputStream)
                {
                    input.CopyTo(System.IO.Stream.Null);
                }

                string answer = ctx.Request.Url!.AbsolutePath == "/v2/getinfo/json" ? getInfoJson : lookupJson;
                byte[] body = Encoding.UTF8.GetBytes(answer);
                ctx.Response.KeepAlive = false;
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentType = "application/json";
                ctx.Response.ContentLength64 = body.Length;
                ctx.Response.OutputStream.Write(body, 0, body.Length);
                ctx.Response.Close();
            }
            catch (Exception)
            {
                // The client went away or the listener is closing; nothing to do.
            }
        }

        // A lookup answer carrying the given ltime and a single capability, enough to be cached.
        private static string DeviceJson(string ltime)
        {
            return "{\"capabilities\":{\"brand_name\":\"Nokia\"},\"ltime\":\"" + ltime + "\"}";
        }

        // Creates a client connected to the fake server, with caches enabled and its ltime primed to a
        // parseable baseline (T0), so each test starts from a known, strictly-orderable load time.
        private WmClient NewPrimedClient()
        {
            WmClient client = WmClient.Create("http", "127.0.0.1", port, "");
            client.SetCacheSize(10000);
            // Create's getinfo already reported ltime T0, so the baseline is set; make it explicit and
            // independent of that detail.
            client.ClearCachesIfNeeded(T0);
            return client;
        }

        // Index 0 is the device-id cache size, index 1 the user-agent cache size (GetActualCacheSizes).
        private const int DevIdCache = 0;
        private const int UaCache = 1;

        /// <summary>
        /// Baseline: with no clear racing it, a lookup stores its result normally. Guards against the
        /// safe-store guard rejecting ordinary stores.
        /// </summary>
        [Test]
        public void TestStoreSucceedsWhenNoClearRaces()
        {
            WmClient client = NewPrimedClient();
            try
            {
                lookupJson = DeviceJson(T0); // same ltime as the baseline: no clear is triggered
                var device = client.LookupUserAgent("some-user-agent");
                Assert.NotNull(device);

                Assert.AreEqual(1, client.GetActualCacheSizes()[UaCache],
                    "an uncontended lookup must store its result");
            }
            finally
            {
                client.DestroyConnection();
            }
        }

        /// <summary>
        /// The core guard: a lookup whose own ltime does NOT trigger a clear, but which is overtaken by
        /// a newer load that clears the caches mid-request, must NOT write its now-stale result back.
        /// The seam fires a clear (via a strictly-newer ltime) in the store window; the store must drop.
        /// </summary>
        [Test]
        public void TestStaleStoreIsDroppedAfterConcurrentReload()
        {
            WmClient client = NewPrimedClient();
            try
            {
                lookupJson = DeviceJson(T0); // lookup's own ltime == baseline: it does not clear

                // Simulate another thread applying a newer load (T1) exactly in the store window. This
                // bumps the cache generation, so the generation this lookup captured is now stale.
                client._beforeStoreTestHook = () => client.ClearCachesIfNeeded(T1);

                var device = client.LookupUserAgent("some-user-agent");
                Assert.NotNull(device); // the caller still gets its device back...

                Assert.AreEqual(0, client.GetActualCacheSizes()[UaCache],
                    "a result computed against a load that was cleared mid-request must not be cached");
            }
            finally
            {
                client._beforeStoreTestHook = null;
                client.DestroyConnection();
            }
        }

        /// <summary>
        /// The companion to the above: when a lookup's OWN ltime is what triggers the clear, its result
        /// belongs to the new load and must still be stored (the "cleared → adopt new generation" path).
        /// </summary>
        [Test]
        public void TestOwnLtimeClearStillStores()
        {
            WmClient client = NewPrimedClient();
            try
            {
                // The lookup reports a newer load (T1): ClearCachesIfNeeded clears and the lookup adopts
                // the post-clear generation, so its store is still valid.
                lookupJson = DeviceJson(T1);

                var device = client.LookupUserAgent("some-user-agent");
                Assert.NotNull(device);

                Assert.AreEqual(1, client.GetActualCacheSizes()[UaCache],
                    "a lookup whose own ltime triggered the clear must still store its result");
            }
            finally
            {
                client.DestroyConnection();
            }
        }

        /// <summary>
        /// The guard also covers the device-id cache, via a different lookup path (LookupDeviceID).
        /// </summary>
        [Test]
        public void TestStaleStoreIsDroppedForDeviceIdCache()
        {
            WmClient client = NewPrimedClient();
            try
            {
                lookupJson = DeviceJson(T0);
                client._beforeStoreTestHook = () => client.ClearCachesIfNeeded(T1);

                var device = client.LookupDeviceID("nokia_generic");
                Assert.NotNull(device);

                Assert.AreEqual(0, client.GetActualCacheSizes()[DevIdCache],
                    "a stale device-id result must not be cached after a concurrent reload");
            }
            finally
            {
                client._beforeStoreTestHook = null;
                client.DestroyConnection();
            }
        }

        /// <summary>
        /// A stale store is dropped only when ANOTHER load cleared in between. A clear whose ltime is
        /// not newer than the one already applied (Fix 1: monotonic ordering) must not bump the
        /// generation, so a lookup racing such a no-op clear still stores normally.
        /// </summary>
        [Test]
        public void TestNonNewerLtimeDoesNotDropStore()
        {
            WmClient client = NewPrimedClient();
            try
            {
                // Advance the baseline to T1 first.
                client.ClearCachesIfNeeded(T1);

                lookupJson = DeviceJson(T1); // lookup's own ltime == current baseline: no clear
                // The seam presents an OLDER load (T0); monotonic ordering ignores it, no generation bump.
                client._beforeStoreTestHook = () => client.ClearCachesIfNeeded(T0);

                var device = client.LookupUserAgent("some-user-agent");
                Assert.NotNull(device);

                Assert.AreEqual(1, client.GetActualCacheSizes()[UaCache],
                    "a no-op (not-newer) clear must not cause the store to be dropped");
            }
            finally
            {
                client._beforeStoreTestHook = null;
                client.DestroyConnection();
            }
        }

        /// <summary>
        /// Concurrency smoke test: many threads look devices up while another thread repeatedly applies
        /// newer loads (clears). It asserts liveness (no deadlock between the store read-lock and the
        /// clear write-lock) and that nothing throws; the deterministic correctness of the drop/keep
        /// decision is covered by the targeted tests above.
        /// </summary>
        [Test]
        public void TestConcurrentLookupsAndReloadsAreSafe()
        {
            WmClient client = NewPrimedClient();
            try
            {
                lookupJson = DeviceJson(T1); // steady load for the lookups

                const int lookupThreads = 12;
                const int iterations = 200;
                var errors = new List<Exception>();
                var errorsLock = new object();
                var stop = new ManualResetEventSlim(false);

                // Reloader: advances the server load time, clearing the caches, until told to stop.
                var reloader = new Thread(() =>
                {
                    string[] loads = { T1, T2 };
                    int i = 0;
                    try
                    {
                        while (!stop.IsSet)
                        {
                            client.ClearCachesIfNeeded(loads[i++ % loads.Length]);
                            Thread.Sleep(1);
                        }
                    }
                    catch (Exception e)
                    {
                        lock (errorsLock) { errors.Add(e); }
                    }
                })
                { IsBackground = true };

                var workers = new Thread[lookupThreads];
                for (int t = 0; t < lookupThreads; t++)
                {
                    int id = t;
                    workers[t] = new Thread(() =>
                    {
                        try
                        {
                            for (int i = 0; i < iterations; i++)
                            {
                                var d = client.LookupUserAgent("ua-" + id + "-" + (i % 7));
                                Assert.NotNull(d);
                            }
                        }
                        catch (Exception e)
                        {
                            lock (errorsLock) { errors.Add(e); }
                        }
                    })
                    { IsBackground = true };
                }

                reloader.Start();
                foreach (var w in workers) { w.Start(); }

                foreach (var w in workers)
                {
                    Assert.True(w.Join(TimeSpan.FromSeconds(30)), "a lookup thread did not finish — possible deadlock");
                }
                stop.Set();
                Assert.True(reloader.Join(TimeSpan.FromSeconds(5)), "the reloader thread did not finish — possible deadlock");

                lock (errorsLock)
                {
                    Assert.IsEmpty(errors, "no lookup or reload may throw under concurrency");
                }

                // Sizes must stay within the configured bounds (a few distinct UAs, never negative).
                var sizes = client.GetActualCacheSizes();
                Assert.GreaterOrEqual(sizes[UaCache], 0);
                Assert.LessOrEqual(sizes[UaCache], 10000);
            }
            finally
            {
                client.DestroyConnection();
            }
        }
    }
}
