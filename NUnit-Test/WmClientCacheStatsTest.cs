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
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using Wmclient;

namespace NUnit_Test
{
    /// <summary>
    /// Tests for the cache hit/miss statistics (GetCacheStats / ResetCacheStats), run against a tiny
    /// in-process fake WM server so no real WURFL Microservice is needed. Each lookup route returns a
    /// fixed device whose ltime matches the client's baseline, so ordinary lookups do not clear the
    /// caches; a test that wants a clear triggers one explicitly.
    /// </summary>
    [TestFixture]
    public class WmClientCacheStatsTest
    {
        // ANSIC timestamps the server uses for ltime; T1 is strictly later than the baseline T0.
        private const string T0 = "Mon Jan  2 15:04:05 2006";
        private const string T1 = "Tue Jan  3 15:04:05 2006";

        private HttpListener listener = null!;
        private Thread worker = null!;
        private string port = "";

        private readonly string getInfoJson =
            "{\"wurfl_api_version\":\"1.0\",\"wm_version\":\"2.0\",\"wurfl_info\":\"fake wurfl\"," +
            "\"important_headers\":[\"User-Agent\"],\"ltime\":\"" + T0 + "\"," +
            "\"static_caps\":[\"brand_name\"],\"virtual_caps\":[\"is_smartphone\"]}";

        // Every lookup route answers with a device carrying the baseline ltime, so lookups never clear.
        private readonly string lookupJson = "{\"capabilities\":{\"brand_name\":\"Nokia\"},\"ltime\":\"" + T0 + "\"}";

        [SetUp]
        public void StartFakeServer()
        {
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

                // Drain the request body before answering and don't keep the connection alive: closing
                // the response without reading the POST body makes HttpListener reset the connection,
                // which breaks a reused keep-alive connection ("broken pipe") during a burst of lookups.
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
        }

        private WmClient NewCachedClient()
        {
            WmClient client = WmClient.Create("http", "127.0.0.1", port, "");
            client.SetCacheSize(10000);
            client.ClearCachesIfNeeded(T0); // pin the baseline load time
            return client;
        }

        private static long NowUnix()
        {
            return DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        }

        /// <summary>
        /// A first lookup of a key is a miss (fetched from the server); a repeat is a hit. The
        /// user-agent and device-id caches are counted independently.
        /// </summary>
        [Test]
        public void TestHitsAndMissesAreCounted()
        {
            WmClient client = NewCachedClient();
            try
            {
                client.ResetCacheStats();

                // Three distinct user agents: three misses.
                client.LookupUserAgent("ua-a");
                client.LookupUserAgent("ua-b");
                client.LookupUserAgent("ua-c");
                // Repeat them: three hits.
                client.LookupUserAgent("ua-a");
                client.LookupUserAgent("ua-b");
                client.LookupUserAgent("ua-c");

                // One device id, looked up twice: one miss, one hit on the device-id cache.
                client.LookupDeviceID("nokia_generic");
                client.LookupDeviceID("nokia_generic");

                JSONStatsData stats = client.GetCacheStats();
                Assert.AreEqual(3, stats.UserAgentCacheMisses, "user-agent misses");
                Assert.AreEqual(3, stats.UserAgentCacheHits, "user-agent hits");
                Assert.AreEqual(1, stats.DeviceIDCacheMisses, "device-id misses");
                Assert.AreEqual(1, stats.DeviceIDCacheHits, "device-id hits");
            }
            finally
            {
                client.DestroyConnection();
            }
        }

        /// <summary>
        /// ResetCacheStats zeroes the counters and advances the last-reset timestamp, without clearing
        /// the cached data itself.
        /// </summary>
        [Test]
        public void TestResetCacheStatsZeroesCounters()
        {
            WmClient client = NewCachedClient();
            try
            {
                client.LookupUserAgent("ua-a");
                client.LookupUserAgent("ua-a"); // a miss then a hit
                Assert.AreEqual(1, client.GetCacheStats().UserAgentCacheMisses);

                long before = NowUnix();
                client.ResetCacheStats();

                JSONStatsData stats = client.GetCacheStats();
                Assert.AreEqual(0, stats.UserAgentCacheHits);
                Assert.AreEqual(0, stats.UserAgentCacheMisses);
                Assert.AreEqual(0, stats.DeviceIDCacheHits);
                Assert.AreEqual(0, stats.DeviceIDCacheMisses);
                Assert.GreaterOrEqual(stats.LastResetTimestamp, before, "last-reset time must advance to now");

                // The cached entry survived the stats reset: looking it up again is a hit.
                client.LookupUserAgent("ua-a");
                Assert.AreEqual(1, client.GetCacheStats().UserAgentCacheHits);
                Assert.AreEqual(0, client.GetCacheStats().UserAgentCacheMisses);
            }
            finally
            {
                client.DestroyConnection();
            }
        }

        /// <summary>
        /// Clearing the caches (here via a newer ltime) also resets the statistics, mirroring the Go
        /// reference client.
        /// </summary>
        [Test]
        public void TestClearingCachesResetsStats()
        {
            WmClient client = NewCachedClient();
            try
            {
                client.ResetCacheStats();
                client.LookupUserAgent("ua-a");
                client.LookupUserAgent("ua-a");
                Assert.AreEqual(1, client.GetCacheStats().UserAgentCacheHits);

                // A newer load clears the caches, which must also reset the counters.
                client.ClearCachesIfNeeded(T1);

                JSONStatsData stats = client.GetCacheStats();
                Assert.AreEqual(0, stats.UserAgentCacheHits);
                Assert.AreEqual(0, stats.UserAgentCacheMisses);
                Assert.AreEqual(0, stats.DeviceIDCacheHits);
                Assert.AreEqual(0, stats.DeviceIDCacheMisses);
            }
            finally
            {
                client.DestroyConnection();
            }
        }

        /// <summary>
        /// A freshly created client reports zeroed counters and a last-reset timestamp set to around
        /// construction time.
        /// </summary>
        [Test]
        public void TestFreshClientHasZeroedStatsWithTimestamp()
        {
            long before = NowUnix();
            WmClient client = NewCachedClient();
            try
            {
                JSONStatsData stats = client.GetCacheStats();
                Assert.AreEqual(0, stats.UserAgentCacheHits);
                Assert.AreEqual(0, stats.UserAgentCacheMisses);
                Assert.AreEqual(0, stats.DeviceIDCacheHits);
                Assert.AreEqual(0, stats.DeviceIDCacheMisses);
                Assert.GreaterOrEqual(stats.LastResetTimestamp, before, "last-reset time must be set at construction");
                Assert.LessOrEqual(stats.LastResetTimestamp, NowUnix() + 1);
            }
            finally
            {
                client.DestroyConnection();
            }
        }

        /// <summary>
        /// With caching disabled (SetCacheSize never called), lookups are neither hits nor misses.
        /// </summary>
        [Test]
        public void TestNoStatsCountedWhenCachingDisabled()
        {
            WmClient client = WmClient.Create("http", "127.0.0.1", port, "");
            try
            {
                client.LookupUserAgent("ua-a");
                client.LookupUserAgent("ua-a");
                client.LookupDeviceID("nokia_generic");

                JSONStatsData stats = client.GetCacheStats();
                Assert.AreEqual(0, stats.UserAgentCacheHits);
                Assert.AreEqual(0, stats.UserAgentCacheMisses);
                Assert.AreEqual(0, stats.DeviceIDCacheHits);
                Assert.AreEqual(0, stats.DeviceIDCacheMisses);
            }
            finally
            {
                client.DestroyConnection();
            }
        }
    }
}
