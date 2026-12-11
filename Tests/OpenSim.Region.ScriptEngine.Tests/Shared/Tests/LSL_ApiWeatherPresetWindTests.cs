/* Copyright (c) 2026 Legion Builds
 *
 * This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/.
 */

using System.Reflection;
using Nini.Config;
using OpenMetaverse;
using OpenSim.Framework;
using OpenSim.Region.CoreModules.World.Wind;
using OpenSim.Region.Framework.Interfaces;
using OpenSim.Region.Framework.Scenes;
using OpenSim.Region.ScriptEngine.Shared.Api;
using OpenSim.Region.ScriptEngine.Shared.Api.Interfaces;
using OpenSim.Tests.Common;
using Xunit;

namespace OpenSim.Region.ScriptEngine.Shared.Tests
{
    /// <summary>
    /// What llWind returns in the shared LSL and OSSL API (the one YEngine runs) on a region with the real wind module on
    /// ZephyrWind: the region's wind plus the preset's while a script has set the weather to a thunderstorm with
    /// osSetWeather, and the region's own wind after "off".
    /// </summary>
    // OSSL_Api keeps its settings (threat level, Allow_ entries) in statics read once; each test resets them, as
    // OSSL_ApiWeatherTests does. The assembly runs its tests one at a time, so the reset cannot race another class.
    public class LSL_ApiWeatherPresetWindTests : OpenSimTestCase
    {
        private readonly Scene m_scene;
        private readonly LSL_Api m_lsl;
        private readonly OSSL_Api m_ossl;

        private static void ResetOsslSharedState()
        {
            Type api = typeof(OSSL_Api);
            void Set(string name, object? value)
                => api.GetField(name, BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!.SetValue(null, value);
            Set("m_doneSharedInit", false);
            Set("m_OSFunctionsEnabled", false);
            Set("m_PermissionErrortoOwner", false);
            Set("m_MaxThreatLevel", ThreatLevel.VeryLow);
            Set("m_osslconfig", null);
            ((System.Collections.IDictionary)api.GetField("m_FunctionPerms", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!).Clear();
        }

        public override void Dispose()
        {
            ResetOsslSharedState();
            base.Dispose();
        }

        public LSL_ApiWeatherPresetWindTests()
        {
            ResetOsslSharedState();
            IConfigSource config = new IniConfigSource();
            config.AddConfig("XEngine").Set("Enabled", "true");
            IConfig ossl = config.AddConfig("OSSL");
            ossl.Set("DebuggerSafe", false);
            ossl.Set("AllowOSFunctions", "true");
            ossl.Set("OSFunctionThreatLevel", "Severe");

            m_scene = new SceneHelpers().SetupScene();
            SceneHelpers.SetupSceneModules(m_scene, config);
            // Flat ground above the water, so that the terrain bends no wind and the region's wind is the configured one.
            m_scene.RegionInfo.RegionSettings.WaterHeight = 0f;
            for (int x = 0; x < m_scene.Heightmap.Width; x++)
                for (int y = 0; y < m_scene.Heightmap.Height; y++)
                    m_scene.Heightmap[x, y] = 0f;

            UUID owner = TestHelpers.ParseTail(0x1);
            SceneObjectGroup group = SceneHelpers.CreateSceneObject(1, owner, 0x10);
            m_scene.AddSceneObject(group);
            group.AbsolutePosition = new Vector3(100f, 100f, 50f);
            m_scene.Permissions.OnIssueEstateCommand += (user, ownerCommand) => user == owner;

            MockScriptEngine engine = new MockScriptEngine();
            engine.Initialise(config);
            engine.AddRegion(m_scene);

            m_lsl = new LSL_Api();
            m_lsl.Initialize(engine, group.RootPart, null!);
            var item = new TaskInventoryItem { ItemID = UUID.Random(), OwnerID = owner, Name = "weather script" };
            m_ossl = new OSSL_Api();
            m_ossl.Initialize(engine, group.RootPart, item);

            var windConfig = new IniConfigSource();
            IConfig wind = windConfig.AddConfig("Wind");
            wind.Set("wind_plugin", "ZephyrWind");
            wind.Set("avg_strength", "7");
            wind.Set("avg_direction", "90");
            wind.Set("var_strength", "0");
            wind.Set("var_direction", "0");
            IConfig weather = windConfig.AddConfig("Weather");
            weather.Set("enabled", "true");
            weather.Set("min_change_interval", "0");
            var module = new WindModule();
            module.Initialise(windConfig);
            module.AddRegion(m_scene);
            // The wind model fills its cells when it updates.
            ((IWindModelPlugin)typeof(WindModule).GetField("m_activeWindPlugin",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(module)!).WindUpdate(0);
        }

        [Fact]
        public void llWind_reads_the_regions_wind_plus_a_thunderstorms_and_the_regions_own_after_off()
        {
            TestHelpers.InMethod();
            LSL_Types.Vector3 region = m_lsl.llWind(new LSL_Types.Vector3(0, 0, 0));
            Assert.Equal(0.0, region.x, 2);
            Assert.Equal(7.0, region.y, 2);

            Assert.Equal(WeatherResult.Changed, (int)m_ossl.osSetWeather("thunderstorm", 1.0, 0.0));
            LSL_Types.Vector3 storm = m_lsl.llWind(new LSL_Types.Vector3(0, 0, 0));

            // 14 m/s along the region's wind direction, gusting between 0.55 and 1.45 times that; llWind has no vertical part.
            Assert.Equal(0.0, storm.x, 2);
            Assert.InRange(storm.y - region.y, 7.5, 20.5);
            Assert.Equal(0.0, storm.z);

            Assert.Equal(WeatherResult.Changed, (int)m_ossl.osSetWeather("off", 0.0, 0.0));
            LSL_Types.Vector3 after = m_lsl.llWind(new LSL_Types.Vector3(0, 0, 0));
            Assert.Equal(region.x, after.x);
            Assert.Equal(region.y, after.y);
            Assert.Equal(0.0, after.z);
        }
    }
}
