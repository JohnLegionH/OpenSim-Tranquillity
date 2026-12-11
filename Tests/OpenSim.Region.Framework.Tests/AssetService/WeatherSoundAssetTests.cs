/*
 * Copyright (c) 2026 Legion Builds
 *
 * This Source Code Form is subject to the terms of the
 * Mozilla Public License, v. 2.0. If a copy of the MPL was not distributed
 * with this file, You can obtain one at http://mozilla.org/MPL/2.0/.
 */

using System;
using System.IO;
using System.Reflection;
using Nini.Config;
using OpenMetaverse;
using OpenSim.Framework;
using OpenSim.Tests.Common;
using Xunit;

namespace OpenSim.Region.Framework.AssetServiceTests;

/// <summary>
/// The asset service a grid runs loads the shipped default asset sets into its own store when it starts, so a
/// region whose cache is empty gets the weather sounds from the grid under the IDs the region asks for.
/// </summary>
public class WeatherSoundAssetTests : OpenSimTestCase
{
    [Theory]
    [InlineData("45feb3f1-a9f6-4e63-ae0f-f82c5baa53e8", "WeatherRainLight.ogg")]
    [InlineData("53f25ff7-2fb0-4a52-98b5-5c860d81e60f", "WeatherRainHeavy.ogg")]
    [InlineData("3a9c8b9c-9c0e-434b-8ec2-3b3bf48da744", "WeatherWind.ogg")]
    [InlineData("208ee12c-0999-4536-afad-21374c420965", "WeatherThunderDistant.ogg")]
    [InlineData("3bdcade0-5871-4fa4-a58c-3c30026b3e4c", "WeatherThunderClose.ogg")]
    public void Get_AfterStartingOnTheShippedAssetSets_ServesTheWeatherSound(string id, string file)
    {
        string assets = Path.Combine(AppContext.BaseDirectory, "assets");
        var config = new IniConfigSource();
        IConfig section = config.AddConfig("AssetService");
        section.Set("StorageProvider", "OpenSim.Tests.Common.dll");
        section.Set("DefaultAssetLoader", "OpenSim.Framework.AssetLoader.Filesystem.dll");
        section.Set("AssetLoaderArgs", Path.Combine(assets, "AssetSets.xml"));

        // Only the first asset service of a process loads the default sets, and other tests make their own.
        // This assembly runs its tests one at a time.
        typeof(OpenSim.Services.AssetService.AssetService)
            .GetField("m_RootInstance", BindingFlags.Static | BindingFlags.NonPublic)
            .SetValue(null, null);
        var service = new OpenSim.Services.AssetService.AssetService(config);

        AssetBase asset = service.Get(id);

        Assert.NotNull(asset);
        Assert.Equal(new UUID(id), asset.FullID);
        Assert.Equal((sbyte)AssetType.Sound, asset.Type);
        Assert.Equal(File.ReadAllBytes(Path.Combine(assets, "SoundsAssetSet", file)), asset.Data);
    }
}
