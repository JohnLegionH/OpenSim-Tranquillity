/* Copyright (c) 2026 Legion Builds
 *
 * This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/.
 */

using System.Collections.Concurrent;
using Nini.Config;
using OpenMetaverse;
using OpenSim.Framework;
using OpenSim.Services.Interfaces;
using OpenSim.Tests.Common;
using Xunit;

namespace OpenSim.Region.CoreModules.ServiceConnectorsOut.Asset.Tests;

/// <summary>
/// The region asset connector's queued fetch: every request waiting on an asset is called back, once, whether the
/// fetch answers or throws.
/// </summary>
public class RegionAssetConnectorFetchTests : OpenSimTestCase
{
    private static readonly TimeSpan Cap = TimeSpan.FromSeconds(10);

    private static RegionAssetConnector Connector()
    {
        IConfigSource config = new IniConfigSource();
        config.AddConfig("Modules").Set("AssetServices", "RegionAssetConnector");
        config.AddConfig("AssetService").Set("LocalGridAssetService",
            "OpenSim.Region.CoreModules.Tests.dll:GatedAssetService");
        return new RegionAssetConnector(config);
    }

    private static BlockingCollection<AssetBase> Ask(RegionAssetConnector connector, string id)
    {
        BlockingCollection<AssetBase> answers = new();
        connector.Get(id, null!, false, answers.Add);
        return answers;
    }

    private static AssetBase? Answer(BlockingCollection<AssetBase> answers)
    {
        Assert.True(answers.TryTake(out AssetBase? asset, (int)Cap.TotalMilliseconds,
            TestContext.Current.CancellationToken), "no callback");
        return asset;
    }

    [Fact]
    public void AFetchThatThrowsCallsEveryWaitingCallbackAndIsAskedAgain()
    {
        RegionAssetConnector connector = Connector();
        string id = UUID.Random().ToString();
        GatedAssetService.Fetch fetch = GatedAssetService.Expect(id, () => throw new InvalidOperationException("the fetch failed"));
        try
        {
            using LogCapture log = new();
            var first = Ask(connector, id);
            var second = Ask(connector, id);
            fetch.Release.Set();

            Assert.Null(Answer(first));
            Assert.Null(Answer(second));
            Assert.Single(log.Messages, m => m.Contains(id));

            var third = Ask(connector, id);
            Assert.Null(Answer(third));
            Assert.Equal(2, fetch.Calls);
        }
        finally
        {
            fetch.Release.Set();
            connector.Close();
        }
    }

    [Fact]
    public void TwoRequestsForOneAssetShareOneFetch()
    {
        RegionAssetConnector connector = Connector();
        UUID id = UUID.Random();
        AssetBase stored = new(id, "test", (sbyte)AssetType.Texture, UUID.Zero.ToString()) { Data = new byte[] { 1 } };
        GatedAssetService.Fetch fetch = GatedAssetService.Expect(id.ToString(), () => stored);
        try
        {
            var first = Ask(connector, id.ToString());
            var second = Ask(connector, id.ToString());
            fetch.Release.Set();

            Assert.Same(stored, Answer(first));
            Assert.Same(stored, Answer(second));
            Assert.Equal(1, fetch.Calls);
            Assert.Empty(first);
            Assert.Empty(second);
        }
        finally
        {
            fetch.Release.Set();
            connector.Close();
        }
    }
}

/// <summary>A local asset service whose fetch of an expected asset waits until the test releases it.</summary>
public class GatedAssetService : IAssetService
{
    public sealed class Fetch
    {
        public readonly ManualResetEventSlim Release = new(false);
        public Func<AssetBase> Result = () => null!;
        public int Calls;
    }

    private static readonly ConcurrentDictionary<string, Fetch> s_fetches = new();

    public GatedAssetService(IConfigSource config) { }

    public static Fetch Expect(string id, Func<AssetBase> result) => s_fetches[id] = new Fetch { Result = result };

    public AssetBase Get(string id)
    {
        Fetch fetch = s_fetches[id];
        Interlocked.Increment(ref fetch.Calls);
        fetch.Release.Wait(TimeSpan.FromSeconds(30));
        return fetch.Result();
    }

    public AssetBase Get(string id, string foreignAssetService, bool storeOnLocalGrid) => throw new NotSupportedException();
    public AssetMetadata GetMetadata(string id) => throw new NotSupportedException();
    public byte[] GetData(string id) => throw new NotSupportedException();
    public AssetBase GetCached(string id) => throw new NotSupportedException();
    public bool Get(string id, object sender, AssetRetrieved handler) => throw new NotSupportedException();
    public void Get(string id, string foreignAssetService, bool storeOnLocalGrid, SimpleAssetRetrieved callBack) => throw new NotSupportedException();
    public bool[] AssetsExist(string[] ids) => throw new NotSupportedException();
    public string Store(AssetBase asset) => throw new NotSupportedException();
    public bool UpdateContent(string id, byte[] data) => throw new NotSupportedException();
    public bool Delete(string id) => throw new NotSupportedException();
}
