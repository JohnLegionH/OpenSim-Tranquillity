/* Copyright (c) 2026 Legion Builds
 *
 * This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/.
 */

using System.Collections;
using System.Reflection;
using Nini.Config;
using OpenMetaverse;
using OpenMetaverse.StructuredData;
using Xunit;
using OpenSim.Framework;
using OpenSim.Framework.Servers.HttpServer;
using OpenSim.Region.CoreModules.World.Land;
using OpenSim.Region.CoreModules.World.Permissions;
using OpenSim.Region.Framework.Interfaces;
using OpenSim.Services.Interfaces;
using OpenSim.Tests.Common;
using Caps = OpenSim.Framework.Capabilities.Caps;

namespace OpenSim.Region.CoreModules.World.LightShare.Tests;

/// <summary>
/// Resetting an environment through ExtEnvironment (DELETE) needs the same rights as saving it: an estate owner,
/// estate manager or grid god for the region; the parcel owner, a group member with the environment power on group
/// land, or a grid god for a parcel.
/// </summary>
public class EnvironmentResetRightsTests : OpenSimTestCase
{
    private const int ParcelId = 7;

    private class Unused : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            => targetMethod!.ReturnType.IsValueType && targetMethod.ReturnType != typeof(void)
                ? Activator.CreateInstance(targetMethod.ReturnType) : null;
    }

    private class Land : DispatchProxy
    {
        public ILandObject Parcel = null!;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.Name == nameof(ILandChannel.GetLandObject))
                return args is [int id] && id != ParcelId ? null : Parcel;
            if (targetMethod.Name == nameof(ILandChannel.AllParcels))
                return new List<ILandObject> { Parcel };
            return targetMethod.ReturnType.IsValueType && targetMethod.ReturnType != typeof(void)
                ? Activator.CreateInstance(targetMethod.ReturnType) : null;
        }
    }

    private class Groups : DispatchProxy
    {
        public UUID Group, Member;
        public ulong Powers;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.Name == nameof(IGroupsModule.GetMembershipData) && args is [UUID g, UUID a])
                return g == Group && a == Member ? new GroupMembershipData { GroupID = g, GroupPowers = Powers } : null;
            return targetMethod.ReturnType.IsValueType && targetMethod.ReturnType != typeof(void)
                ? Activator.CreateInstance(targetMethod.ReturnType) : null;
        }
    }

    private class Listener : DispatchProxy
    {
        public readonly Dictionary<string, ISimpleStreamHandler> Handlers = new();

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.Name == nameof(IHttpServer.AddSimpleStreamHandler) && args![0] is ISimpleStreamHandler h)
                Handlers[h.Path] = h;
            return targetMethod.ReturnType.IsValueType && targetMethod.ReturnType != typeof(void)
                ? Activator.CreateInstance(targetMethod.ReturnType) : null;
        }
    }

    private class Request : DispatchProxy
    {
        public Hashtable Query = new();

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => targetMethod!.Name switch
        {
            "get_HttpMethod" => "DELETE",
            "get_Query" => Query,
            _ => targetMethod.ReturnType.IsValueType && targetMethod.ReturnType != typeof(void)
                ? Activator.CreateInstance(targetMethod.ReturnType) : null,
        };
    }

    private sealed class Rig
    {
        public readonly TestScene Scene;
        public readonly EnvironmentModule Module = new();
        public readonly ILandObject Parcel;
        public readonly Groups Groups;
        public readonly UUID EstateOwner = UUID.Random(), EstateManager = UUID.Random(), God = UUID.Random(),
            ParcelOwner = UUID.Random(), GroupMember = UUID.Random(), PlainMember = UUID.Random(),
            Visitor = UUID.Random();

        public Rig()
        {
            Scene = new SceneHelpers().SetupScene("Example Region", UUID.Random(), 1000, 1000);

            Parcel = new LandObject(ParcelOwner, false, Scene);
            Parcel.LandData.LocalID = ParcelId;
            var land = DispatchProxy.Create<ILandChannel, Land>();
            ((Land)(object)land).Parcel = Parcel;
            Scene.LandChannel = land;

            var groups = DispatchProxy.Create<IGroupsModule, Groups>();
            Groups = (Groups)(object)groups;
            Groups.Group = UUID.Random();
            Scene.RegisterModuleInterface<IGroupsModule>(groups);
            Scene.RegisterModuleInterface<IEstateModule>(DispatchProxy.Create<IEstateModule, Unused>());
            Scene.RegisterModuleInterface<IEventQueue>(DispatchProxy.Create<IEventQueue, Unused>());

            var config = new IniConfigSource();
            config.AddConfig("ClientStack.LindenCaps").Set("Cap_EnvironmentSettings", "localhost");
            config.AddConfig("Permissions").Set("allow_grid_gods", "true");
            SceneHelpers.SetupSceneModules(Scene, config, new DefaultPermissionsModule(), Module);

            Scene.RegionInfo.EstateSettings.EstateOwner = EstateOwner;
            Scene.RegionInfo.EstateSettings.AddEstateManager(EstateManager);

            Module.StoreOnRegion(new ViewerEnvironment { DayLength = 20000 });
            Parcel.StoreEnvironment(new ViewerEnvironment { DayLength = 30000 });
        }

        public UUID Id(string who) => who switch
        {
            "estate owner" => EstateOwner,
            "estate manager" => EstateManager,
            "grid god" => God,
            "parcel owner" => ParcelOwner,
            "group member" => GroupMember,
            "plain group member" => PlainMember,
            _ => Visitor,
        };

        public void DeedToGroup()
        {
            Parcel.LandData.GroupID = Groups.Group;
            Parcel.LandData.OwnerID = Groups.Group;
            Parcel.LandData.IsGroupOwned = true;
        }

        /// <summary>The reset as a viewer sends it: DELETE on the capability, with parcelid for a parcel.</summary>
        public OSDMap Reset(UUID agent, string? parcelId, bool present = true)
        {
            if (present)
            {
                var account = new UserAccount(agent) { FirstName = "Test", LastName = "User", UserLevel = agent == God ? 200 : 0,
                    ServiceURLs = new Dictionary<string, object>() };
                Scene.UserAccountService.StoreUserAccount(account);
                SceneHelpers.AddScenePresence(Scene, account);
            }

            var server = DispatchProxy.Create<IHttpServer, Listener>();
            var caps = new Caps(server, "example.org", 9000, "/CAPS/" + UUID.Random(), agent, "Example Region");
            Scene.EventManager.TriggerOnRegisterCaps(agent, caps);
            string path = caps.CapsHandlers.GetCapsLocalPaths()["ExtEnvironment"];
            var handler = ((Listener)(object)server).Handlers[path];

            var request = DispatchProxy.Create<IOSHttpRequest, Request>();
            if (parcelId is not null)
                ((Request)(object)request).Query["parcelid"] = parcelId;
            var response = new TestOSHttpResponse();

            handler.Handle(request, response);

            Assert.Equal(200, response.StatusCode);
            return Assert.IsType<OSDMap>(OSDParser.DeserializeLLSDXml(response.RawBuffer));
        }

        public bool RegionStored => Scene.RegionEnvironment is { DayLength: 20000 };
    }

    [Theory]
    [InlineData("visitor", null)]
    [InlineData("parcel owner", null)]
    [InlineData("visitor", "-1")]
    public void ARegionResetWithoutEstateRightsIsRefused(string who, string? parcelId)
    {
        var r = new Rig();

        OSDMap reply = r.Reset(r.Id(who), parcelId);

        Assert.True(r.RegionStored, "the region environment was removed");
        Assert.Equal(20000, r.Scene.RegionEnvironment.DayLength);
        Assert.False(reply["success"].AsBoolean());
    }

    [Theory]
    [InlineData("estate owner")]
    [InlineData("estate manager")]
    [InlineData("grid god")]
    public void ARegionResetWithEstateRightsIsDone(string who)
    {
        var r = new Rig();

        OSDMap reply = r.Reset(r.Id(who), null);

        Assert.Null(r.Scene.RegionEnvironment);
        Assert.True(reply["success"].AsBoolean());
        Assert.NotNull(r.Parcel.LandData.Environment);
    }

    [Theory]
    [InlineData("visitor", false)]
    [InlineData("estate manager", false)]
    [InlineData("plain group member", true)]
    [InlineData("visitor", true)]
    public void AParcelResetWithoutParcelRightsIsRefused(string who, bool groupLand)
    {
        var r = new Rig();
        if (groupLand)
            r.DeedToGroup();
        r.Groups.Member = r.PlainMember;
        r.Groups.Powers = (ulong)GroupPowers.LandChangeIdentity;

        OSDMap reply = r.Reset(r.Id(who), ParcelId.ToString());

        Assert.NotNull(r.Parcel.LandData.Environment);
        Assert.Equal(30000, r.Parcel.LandData.Environment.DayLength);
        Assert.False(reply["success"].AsBoolean());
    }

    [Theory]
    [InlineData("parcel owner", false)]
    [InlineData("grid god", false)]
    [InlineData("group member", true)]
    public void AParcelResetWithParcelRightsIsDone(string who, bool groupLand)
    {
        var r = new Rig();
        if (groupLand)
            r.DeedToGroup();
        r.Groups.Member = r.GroupMember;
        r.Groups.Powers = (ulong)GroupPowers.AllowEnvironment;

        OSDMap reply = r.Reset(r.Id(who), ParcelId.ToString());

        Assert.Null(r.Parcel.LandData.Environment);
        Assert.True(reply["success"].AsBoolean());
        Assert.True(r.RegionStored);
    }

    [Fact]
    public void AResetFromAnAvatarThatIsNotInTheRegionIsRefused()
    {
        var r = new Rig();

        OSDMap reply = r.Reset(r.EstateOwner, null, present: false);

        Assert.True(r.RegionStored, "the region environment was removed");
        Assert.False(reply["success"].AsBoolean());
    }

    [Theory]
    [InlineData("not-a-number")]
    [InlineData("99")]
    public void AResetOfAParcelThatCannotBeReadOrFoundChangesNothing(string parcelId)
    {
        var r = new Rig();

        OSDMap reply = r.Reset(r.EstateOwner, parcelId);

        Assert.True(r.RegionStored, "the region environment was removed");
        Assert.NotNull(r.Parcel.LandData.Environment);
        Assert.False(reply["success"].AsBoolean());
    }
}
