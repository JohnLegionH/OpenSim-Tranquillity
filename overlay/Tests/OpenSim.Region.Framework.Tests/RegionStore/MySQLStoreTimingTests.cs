/* Copyright (c) 2026 Legion Builds
 *
 * This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/.
 */

using System;
using System.Diagnostics;
using MySqlConnector;
using OpenMetaverse;
using OpenSim.Data.MySQL;
using OpenSim.Region.Framework.Scenes;
using OpenSim.Region.Framework.Scenes.Tests;
using OpenSim.Tests.Common;
using Xunit;

namespace OpenSim.Region.Framework.RegionStore.Tests;

/// <summary>
/// Indicative timing of storing a 256-prim linkset 20 times. Not a gate: it always ends as skipped, with the mean in
/// the skip reason so that the console log carries it.
/// </summary>
public class MySQLStoreTimingTests
{
    [MySQLServerFact]
    public void StoreObject_Timing()
    {
        string server = Environment.GetEnvironmentVariable(MySQLServerFactAttribute.EnvVar);
        string name = "storetiming_" + Guid.NewGuid().ToString("N");
        string conn = new MySqlConnectionStringBuilder(server) { Database = name }.ConnectionString;
        Run(server, $"CREATE DATABASE `{name}`");
        double mean;
        try
        {
            UUID regionID = UUID.Random();
            MySQLSimulationData store = new MySQLSimulationData(conn);
            SceneObjectGroup sog = SceneHelpers.CreateSceneObject(256, UUID.Random());
            store.StoreObject(sog, regionID);

            Stopwatch watch = Stopwatch.StartNew();
            for (int i = 0; i < 20; i++)
                store.StoreObject(sog, regionID);
            mean = watch.Elapsed.TotalMilliseconds / 20;
        }
        finally
        {
            using (MySqlConnection c = new MySqlConnection(conn))
                MySqlConnection.ClearPool(c);
            Run(server, $"DROP DATABASE IF EXISTS `{name}`");
        }

        Assert.Skip($"TIMING 256 prims x 20: mean {mean:F1} ms per store");
    }

    private static void Run(string server, string sql)
    {
        using MySqlConnection c = new MySqlConnection(server);
        c.Open();
        using MySqlCommand cmd = new MySqlCommand(sql, c);
        cmd.ExecuteNonQuery();
    }
}
