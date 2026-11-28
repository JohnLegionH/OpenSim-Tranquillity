/* Copyright (c) 2026 Legion Builds
 *
 * This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/.
 */

using System.Collections;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;

using Nini.Config;
using OpenMetaverse;
using OpenMetaverse.StructuredData;

using OpenSim.Framework.Servers;
using OpenSim.Framework.Servers.HttpServer;
using OpenSim.Region.ClientStack.LindenCaps;
using OpenSim.Region.CoreModules.Framework;
using OpenSim.Region.Framework.Scenes;
using OpenSim.Tests.Common;
using Xunit;

namespace OpenSim.Region.ClientStack.Linden.Tests
{
    /// <summary>
    /// A parked long poll is checked as soon as its event source signals a new event, not only on the periodic
    /// recheck. These run over real HTTP against a started server.
    /// </summary>
    // MainServer is process-wide and the poll service manager is static.
    [Collection("EventQueueMainServer")]
    public class EventQueueWakeTests : OpenSimTestCase
    {
        // Well under the periodic recheck interval (100 ms), whose median wait is about half of it.
        private const double PromptMedianMs = 25;
        private const int Rounds = 15;

        private TestScene m_scene;
        private EventQueueGetModule m_eqgMod;
        private BaseHttpServer m_server;
        private HttpClient m_client;
        private uint m_port;

        public override void SetUp()
        {
            base.SetUp();

            using (TcpListener probe = new(IPAddress.Loopback, 0))
            {
                probe.Start();
                m_port = (uint)((IPEndPoint)probe.LocalEndpoint).Port;
                probe.Stop();
            }

            m_server = new BaseHttpServer(m_port, false, "", "", "");
            MainServer.Instance.AddHttpServer(m_server);

            IConfigSource config = new IniConfigSource();
            config.AddConfig("Startup");
            m_eqgMod = new EventQueueGetModule();
            m_scene = new SceneHelpers().SetupScene();
            SceneHelpers.SetupSceneModules(m_scene, config, new CapabilitiesModule(), m_eqgMod);
            // After the scene: starting the server needs the console the scene helper sets up.
            m_server.Start();

            m_client = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        }

        public override void Dispose()
        {
            m_client?.Dispose();
            m_server?.Stop(true);
            MainServer.Instance.RemoveHttpServer(m_port);
            base.Dispose();
        }

        private Task<HttpResponseMessage> Poll(string path)
        {
            return m_client.PostAsync($"http://127.0.0.1:{m_port}{path}",
                new StringContent("<llsd><map/></llsd>", Encoding.UTF8, "application/llsd+xml"),
                TestContext.Current.CancellationToken);
        }

        private static async Task WaitFor(Func<bool> condition)
        {
            Stopwatch limit = Stopwatch.StartNew();
            while (!condition())
            {
                Assert.True(limit.Elapsed < TimeSpan.FromSeconds(10), "condition not reached");
                await Task.Delay(10, TestContext.Current.CancellationToken);
            }
        }

        private (UUID agent, string path) AddAgent()
        {
            ScenePresence sp = SceneHelpers.AddScenePresence(m_scene, TestHelpers.ParseTail(0x1));
            string path = Assert.Single(m_server.GetPollServiceHandlerKeys());
            // Drop whatever agent setup queued.
            for (int i = 0; i < 20 && m_eqgMod.HasEvents(UUID.Zero, sp.UUID); i++)
                m_eqgMod.GetEvents(UUID.Zero, sp.UUID);
            Assert.False(m_eqgMod.HasEvents(UUID.Zero, sp.UUID));
            return (sp.UUID, path);
        }

        private static async Task<(int id, List<int> seqs)> ReadEvents(HttpResponseMessage response)
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            string data = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
            OSDMap map = (OSDMap)OSDParser.DeserializeLLSDXml(data);
            List<int> seqs = new();
            foreach (OSD osd in (OSDArray)map["events"])
            {
                OSDMap ev = (OSDMap)osd;
                if (ev["message"].AsString() == "WakeTest")
                    seqs.Add(((OSDMap)ev["body"])["seq"].AsInteger());
            }
            return (map["id"].AsInteger(), seqs);
        }

        private void EnqueueSeq(UUID agent, int seq, int overload)
        {
            OSDMap body = new() { ["seq"] = seq };
            byte[] bytes = m_eqgMod.BuildEvent("WakeTest", body);
            if (overload == 0)
                Assert.True(m_eqgMod.Enqueue((OSD)new OSDMap { ["message"] = "WakeTest", ["body"] = body }, agent));
            else if (overload == 1)
                Assert.True(m_eqgMod.Enqueue(bytes, agent));
            else
            {
                osUTF8 text = new(bytes);
                Assert.True(m_eqgMod.Enqueue(text, agent));
            }
        }

        private static double Median(List<double> values)
        {
            List<double> sorted = values.Order().ToList();
            return sorted[sorted.Count / 2];
        }

        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        [InlineData(2)]
        public async Task Enqueue_WhileAPollIsWaiting_AnswersItAtOnce(int overload)
        {
            (UUID agent, string path) = AddAgent();
            List<double> waits = new();

            for (int round = 0; round < Rounds; round++)
            {
                Task<HttpResponseMessage> poll = Poll(path);
                // Let the request park; the varying delay also varies its phase against the periodic recheck.
                await Task.Delay(130 + (round * 37 % 101), TestContext.Current.CancellationToken);
                Assert.False(poll.IsCompleted);

                Stopwatch watch = Stopwatch.StartNew();
                EnqueueSeq(agent, round, overload);
                using HttpResponseMessage response = await poll;
                waits.Add(watch.Elapsed.TotalMilliseconds);

                Assert.Equal(new[] { round }, (await ReadEvents(response)).seqs);
            }

            Assert.True(Median(waits) < PromptMedianMs,
                $"median {Median(waits):0.0} ms; all: {string.Join(", ", waits.Select(w => w.ToString("0")))}");
        }

        [Fact]
        public async Task Enqueue_DuringRepeatedPolls_SendsEachEventOnceInOrder()
        {
            (UUID agent, string path) = AddAgent();
            const int total = 300;

            Task producer = Task.Run(async () =>
            {
                Random random = new(1);
                for (int i = 0; i < total; i++)
                {
                    EnqueueSeq(agent, i, 1);
                    if (random.Next(10) == 0)
                        await Task.Delay(20, TestContext.Current.CancellationToken);
                    else
                        Thread.SpinWait(random.Next(20000));
                }
            }, TestContext.Current.CancellationToken);

            List<int> received = new();
            List<int> ids = new();
            while (received.Count < total)
            {
                using HttpResponseMessage response = await Poll(path);
                (int id, List<int> seqs) = await ReadEvents(response);
                ids.Add(id);
                received.AddRange(seqs);
            }
            await producer;

            Assert.Equal(Enumerable.Range(0, total), received);
            Assert.Equal(Enumerable.Range(ids[0], ids.Count), ids);
            Assert.False(m_eqgMod.HasEvents(UUID.Zero, agent));
        }

        /// <summary>A poll source with no events, to see how often and for how long the manager checks it.</summary>
        private sealed class Source
        {
            public int Checks;
            public volatile bool Ready;
            public Action OnCheck;
            public readonly PollServiceEventArgs Args;

            public Source(string path, int timeoutMs)
            {
                Args = new PollServiceEventArgs(null, path,
                    (_, _) =>
                    {
                        Interlocked.Increment(ref Checks);
                        bool ready = Ready;
                        OnCheck?.Invoke();
                        return ready;
                    },
                    (_, _) => new Hashtable
                    {
                        ["int_response_code"] = 200, ["content_type"] = "text/plain", ["str_response_string"] = "ok",
                    },
                    (_, _) => new Hashtable { ["int_response_code"] = 502 },
                    null, UUID.Random(), timeoutMs);
            }
        }

        [Fact]
        public async Task Signal_ArrivingWhileThePollIsBeingChecked_IsNotLost()
        {
            Source source = new("/wake-race", 15000);
            m_server.AddPollServiceHTTPHandler(source.Args);
            List<double> waits = new();

            for (int round = 0; round < Rounds; round++)
            {
                source.Ready = false;
                Stopwatch watch = new();
                int once = 0;
                // The event arrives after "no events" has been decided and before the request is parked.
                source.OnCheck = () =>
                {
                    if (Interlocked.Exchange(ref once, 1) != 0)
                        return;
                    watch.Start();
                    source.Ready = true;
                    source.Args.Signal();
                };

                using HttpResponseMessage response = await Poll("/wake-race");
                waits.Add(watch.Elapsed.TotalMilliseconds);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            }

            Assert.True(Median(waits) < PromptMedianMs,
                $"median {Median(waits):0.0} ms; all: {string.Join(", ", waits.Select(w => w.ToString("0")))}");
        }

        [Fact]
        public async Task Poll_WithNoEvents_StillTimesOut()
        {
            Source source = new("/wake-timeout", 600);
            m_server.AddPollServiceHTTPHandler(source.Args);

            Stopwatch watch = Stopwatch.StartNew();
            Task<HttpResponseMessage> poll = Poll("/wake-timeout");
            await WaitFor(() => Volatile.Read(ref source.Checks) > 0);
            // A signal with nothing to send must not answer the poll.
            source.Args.Signal();
            using HttpResponseMessage response = await poll;

            Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
            Assert.True(watch.ElapsedMilliseconds >= 580, $"answered after {watch.ElapsedMilliseconds} ms");
            Assert.True(watch.ElapsedMilliseconds < 3000, $"answered after {watch.ElapsedMilliseconds} ms");
        }

        [Fact]
        public async Task WaitingPoll_WithNoEvents_IsCheckedOnlyPeriodically()
        {
            Source source = new("/wake-idle", 15000);
            m_server.AddPollServiceHTTPHandler(source.Args);
            Task<HttpResponseMessage> poll = Poll("/wake-idle");
            await WaitFor(() => Volatile.Read(ref source.Checks) > 0);

            // Fixed windows: these show that extra checks do not happen.
            int start = Volatile.Read(ref source.Checks);
            Stopwatch watch = Stopwatch.StartNew();
            await Task.Delay(1000, TestContext.Current.CancellationToken);
            int idle = Volatile.Read(ref source.Checks) - start;
            double periods = watch.Elapsed.TotalMilliseconds / 100;
            TestContext.Current.TestOutputHelper.WriteLine($"idle checks: {idle} in {periods * 100:0} ms");
            // At most about two per recheck period: a busy loop would be thousands.
            Assert.InRange(idle, 1, (int)(2 * periods) + 2);

            // One signal with nothing to send costs at most one extra check and starts no loop.
            start = Volatile.Read(ref source.Checks);
            watch.Restart();
            source.Args.Signal();
            await Task.Delay(1000, TestContext.Current.CancellationToken);
            int afterSignal = Volatile.Read(ref source.Checks) - start;
            periods = watch.Elapsed.TotalMilliseconds / 100;
            TestContext.Current.TestOutputHelper.WriteLine($"after a signal: {afterSignal} in {periods * 100:0} ms");
            Assert.InRange(afterSignal, 1, (int)(2 * periods) + 3);

            source.Ready = true;
            using HttpResponseMessage response = await poll;
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        [Fact]
        public async Task ServerStop_WithAWaitingPoll_AnswersServiceUnavailable()
        {
            Source source = new("/wake-stop", 15000);
            m_server.AddPollServiceHTTPHandler(source.Args);
            Task<HttpResponseMessage> poll = Poll("/wake-stop");
            await WaitFor(() => Volatile.Read(ref source.Checks) > 1);

            BaseHttpServer.m_pollServiceManager.Stop();
            using HttpResponseMessage response = await poll;

            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            // A late signal after shutdown does nothing.
            int checks = Volatile.Read(ref source.Checks);
            source.Args.Signal();
            Assert.Equal(checks, Volatile.Read(ref source.Checks));
        }
    }
}
