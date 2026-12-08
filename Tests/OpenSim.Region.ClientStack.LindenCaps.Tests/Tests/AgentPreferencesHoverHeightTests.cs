/* Copyright (c) 2026 Legion Builds
 *
 * This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/.
 */

using System.Net;
using System.Reflection;
using System.Text;
using Nini.Config;
using OpenMetaverse;
using OpenMetaverse.StructuredData;
using OpenSim.Framework;
using OpenSim.Framework.Servers.HttpServer;
using OpenSim.Region.ClientStack.LindenCaps;
using OpenSim.Region.CoreModules.Avatar.AvatarFactory;
using OpenSim.Region.Framework.Scenes;
using OpenSim.Services.Interfaces;
using OpenSim.Tests.Common;
using Xunit;

namespace OpenSim.Region.ClientStack.Linden.Tests;

/// <summary>
/// The AgentPreferences capability carries the avatar's hover height. The viewer posts it again after every region
/// arrival, and the region server hosts several regions in one process, so the handler has to apply it to the avatar in
/// the region the agent is in and not in the first region the process loaded. Each test builds its own scenes and
/// modules and touches no process-wide state, so the class runs in parallel.
/// </summary>
public class AgentPreferencesHoverHeightTests
{
    private sealed class MemoryPrefs : IAgentPreferencesService
    {
        public readonly Dictionary<UUID, AgentPrefs> Stored = new();
        public AgentPrefs GetAgentPreferences(UUID principalID) => Stored.TryGetValue(principalID, out AgentPrefs p) ? p : null;
        public bool StoreAgentPreferences(AgentPrefs data) { Stored[data.PrincipalID] = data; return true; }
        public string GetLang(UUID principalID) => "en-us";
    }

    /// <summary>A POST carrying an LLSD body.</summary>
    public class PostRequest : DispatchProxy
    {
        public Stream Body;

        protected override object Invoke(MethodInfo method, object[] args)
        {
            switch (method.Name)
            {
                case "get_HttpMethod": return "POST";
                case "get_InputStream": return Body;
                case "get_ContentType": return "application/llsd+xml";
            }
            Type type = method.ReturnType;
            return type != typeof(void) && type.IsValueType ? Activator.CreateInstance(type) : null;
        }
    }

    /// <summary>Remembers the status code and body the handler sets.</summary>
    public class Response : DispatchProxy
    {
        public int Status;
        public byte[] Raw;

        protected override object Invoke(MethodInfo method, object[] args)
        {
            switch (method.Name)
            {
                case "set_StatusCode": Status = (int)args[0]; return null;
                case "set_RawBuffer": Raw = (byte[])args[0]; return null;
            }
            Type type = method.ReturnType;
            return type != typeof(void) && type.IsValueType ? Activator.CreateInstance(type) : null;
        }
    }

    private sealed class TwoRegions
    {
        public TestScene First;
        public TestScene Second;
        public MemoryPrefs Prefs = new();
        public AgentPreferencesModule Module = new();

        public TwoRegions()
        {
            SceneHelpers helpers = new();
            First = helpers.SetupScene("First", TestHelpers.ParseTail(0x1), 1000, 1000);
            Second = helpers.SetupScene("Second", TestHelpers.ParseTail(0x2), 1001, 1000);
            foreach (TestScene scene in new[] { First, Second })
            {
                scene.RegisterModuleInterface<IAgentPreferencesService>(Prefs);
                SceneHelpers.SetupSceneModules(scene, new AvatarFactoryModule());
            }
            // One shared module serves every region of the process, as the region server loads it.
            SceneHelpers.SetupSceneModules(new Scene[] { First, Second }, new IniConfigSource(), Module);
        }

        /// <summary>Posts an AgentPreferences body for the agent and returns the LLSD answer.</summary>
        public OSDMap Post(UUID agent, OSDMap body)
        {
            PostRequest request = DispatchProxy.Create<IOSHttpRequest, PostRequest>() as PostRequest;
            request.Body = new MemoryStream(OSDParser.SerializeLLSDXmlBytes(body));
            Response response = DispatchProxy.Create<IOSHttpResponse, Response>() as Response;
            Module.UpdateAgentPreferences((IOSHttpRequest)request, (IOSHttpResponse)response, agent);
            Assert.Equal((int)HttpStatusCode.OK, response.Status);
            return (OSDMap)OSDParser.DeserializeLLSDXml(Encoding.UTF8.GetString(response.Raw));
        }

        public static OSDMap Hover(double height) => new() { ["hover_height"] = height };
    }

    private static float HoverOf(ScenePresence sp) => sp.Appearance.AvatarPreferencesHoverZ;

    [Fact]
    public void HoverHeight_SetByAnAgentInTheSecondRegion_ReachesThatAgentsAppearance()
    {
        TwoRegions grid = new();
        ScenePresence sp = SceneHelpers.AddScenePresence(grid.Second, TestHelpers.ParseTail(0x10));

        OSDMap answer = grid.Post(sp.UUID, TwoRegions.Hover(0.6));

        Assert.Equal(0.6f, HoverOf(sp), 3);
        Assert.Equal(0.6, answer["hover_height"].AsReal(), 3);
        Assert.Equal(0.6f, (float)grid.Prefs.Stored[sp.UUID].HoverHeight, 3);
    }

    [Fact]
    public void HoverHeight_SetByAnAgentInTheFirstRegion_StillReachesThatAgentsAppearance()
    {
        TwoRegions grid = new();
        ScenePresence sp = SceneHelpers.AddScenePresence(grid.First, TestHelpers.ParseTail(0x11));

        grid.Post(sp.UUID, TwoRegions.Hover(-0.4));

        Assert.Equal(-0.4f, HoverOf(sp), 3);
    }

    [Fact]
    public void HoverHeight_AgentCrossesFromFirstToSecondRegion_IsKeptAndCanBeChangedThere()
    {
        TwoRegions grid = new();
        UUID id = TestHelpers.ParseTail(0x12);
        ScenePresence before = SceneHelpers.AddScenePresence(grid.First, id);
        grid.Post(id, TwoRegions.Hover(0.5));

        // A crossing hands the destination a copy of the appearance (ScenePresence.CopyTo builds it this way).
        AgentCircuitData circuit = SceneHelpers.GenerateAgentData(id);
        circuit.Appearance = new AvatarAppearance(before.Appearance, true, true);
        before.IsChildAgent = true; // the region left keeps a child presence until it is closed
        ScenePresence after = SceneHelpers.AddScenePresence(grid.Second, circuit);

        Assert.Equal(0.5f, HoverOf(after), 3);

        // The viewer posts again from the new region; the answer must land on the avatar there.
        grid.Post(id, TwoRegions.Hover(0.7));
        Assert.Equal(0.7f, HoverOf(after), 3);
    }

    [Fact]
    public void HoverHeight_AgentCrossesBackToTheFirstRegion_IsKeptAndCanBeChangedThere()
    {
        TwoRegions grid = new();
        UUID id = TestHelpers.ParseTail(0x13);
        ScenePresence inSecond = SceneHelpers.AddScenePresence(grid.Second, id);
        grid.Post(id, TwoRegions.Hover(0.3));

        AgentCircuitData circuit = SceneHelpers.GenerateAgentData(id);
        circuit.Appearance = new AvatarAppearance(inSecond.Appearance, true, true);
        inSecond.IsChildAgent = true;
        ScenePresence inFirst = SceneHelpers.AddScenePresence(grid.First, circuit);

        Assert.Equal(0.3f, HoverOf(inFirst), 3);
        grid.Post(id, TwoRegions.Hover(0.9));
        Assert.Equal(0.9f, HoverOf(inFirst), 3);
    }

    [Fact]
    public void HoverHeight_AgentTeleportsToTheSecondRegion_IsKeptAndCanBeChangedThere()
    {
        TwoRegions grid = new();
        UUID id = TestHelpers.ParseTail(0x14);
        ScenePresence before = SceneHelpers.AddScenePresence(grid.First, id);
        grid.Post(id, TwoRegions.Hover(0.45));

        // A teleport sends the appearance as LLSD in the circuit data and the destination unpacks it.
        OSDMap packed = before.Appearance.Pack(new EntityTransferContext());
        AgentCircuitData circuit = SceneHelpers.GenerateAgentData(id);
        circuit.Appearance = new AvatarAppearance(packed);
        before.IsChildAgent = true; // the region left keeps a child presence until it is closed
        ScenePresence after = SceneHelpers.AddScenePresence(grid.Second, circuit);

        Assert.Equal(0.45f, HoverOf(after), 3);
        grid.Post(id, TwoRegions.Hover(-0.2));
        Assert.Equal(-0.2f, HoverOf(after), 3);
    }

    [Fact]
    public void HoverHeight_RegionLeftStillHoldsARootPresenceInTransit_TheNewRegionsAvatarGetsIt()
    {
        TwoRegions grid = new();
        UUID id = TestHelpers.ParseTail(0x19);
        ScenePresence old = SceneHelpers.AddScenePresence(grid.First, id);
        old.IsInTransit = true;
        ScenePresence arrived = SceneHelpers.AddScenePresence(grid.Second, SceneHelpers.GenerateAgentData(id));

        grid.Post(id, TwoRegions.Hover(0.35));

        Assert.Equal(0.35f, HoverOf(arrived), 3);
        Assert.Equal(0f, HoverOf(old));
    }

    [Fact]
    public void HoverHeight_NeverSent_StaysZeroInEveryRegionEvenWhenOtherPreferencesArePosted()
    {
        TwoRegions grid = new();
        ScenePresence inFirst = SceneHelpers.AddScenePresence(grid.First, TestHelpers.ParseTail(0x15));
        ScenePresence inSecond = SceneHelpers.AddScenePresence(grid.Second, TestHelpers.ParseTail(0x16));

        OSDMap languageOnly = new() { ["language"] = "en-us", ["language_is_public"] = true };
        OSDMap answerFirst = grid.Post(inFirst.UUID, languageOnly);
        OSDMap answerSecond = grid.Post(inSecond.UUID, languageOnly);

        Assert.Equal(0f, HoverOf(inFirst));
        Assert.Equal(0f, HoverOf(inSecond));
        Assert.Equal(0.0, answerFirst["hover_height"].AsReal());
        Assert.Equal(0.0, answerSecond["hover_height"].AsReal());
    }

    [Fact]
    public void HoverHeight_PostedForAnAgentInNoRegion_AnswersAndChangesNobody()
    {
        TwoRegions grid = new();
        ScenePresence other = SceneHelpers.AddScenePresence(grid.Second, TestHelpers.ParseTail(0x17));

        OSDMap answer = grid.Post(TestHelpers.ParseTail(0x18), TwoRegions.Hover(0.8));

        Assert.Equal(0.8, answer["hover_height"].AsReal(), 3);
        Assert.Equal(0f, HoverOf(other));
    }
}
