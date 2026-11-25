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
using OpenMetaverse.Messages.Linden;
using OpenMetaverse.StructuredData;
using Xunit;

using OpenSim.Framework;
using OpenSim.Framework.Servers.HttpServer;
using OpenSim.Region.CoreModules.World.Permissions;
using OpenSim.Region.Framework.Interfaces;
using OpenSim.Region.Framework.Scenes;
using OpenSim.Tests.Common;

namespace OpenSim.Region.CoreModules.World.Media.Moap.Tests;

/// <summary>
/// Who may set media on a prim, who may navigate it, and which URLs an allowed-site list accepts.
/// </summary>
public class MoapModuleTests : OpenSimTestCase
{
    private class ExposedMoapModule : MoapModule
    {
        public bool Update(UUID primId, MediaEntry?[] faces, UUID agentId)
        {
            return HandleObjectMediaUpdate(new ObjectMediaUpdate { PrimID = primId, FaceMedia = faces }, agentId);
        }

        public int Navigate(UUID primId, int face, string url, UUID agentId)
        {
            ObjectMediaNavigateMessage message = new() { PrimID = primId, Face = face, URL = url };
            byte[] body = Encoding.UTF8.GetBytes(OSDParser.SerializeLLSDXmlString(message.Serialize()));
            TestOSHttpRequest request = new() { InputStream = new MemoryStream(body) };
            TestOSHttpResponse response = new();
            HandleObjectMediaNavigateMessage(request, response, agentId);
            return response.StatusCode;
        }

        public bool Allows(string url, params string[] list)
        {
            return CheckUrlAgainstWhitelist(url, list);
        }
    }

    /// <summary>
    /// A friends module in which every owner has given every friend the right to modify their objects.
    /// </summary>
    public class FriendsWhoMayModify : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method?.Name == nameof(IFriendsModule.GetRightsGrantedByFriend))
                return (int)OpenMetaverse.FriendRights.CanModifyObjects;

            throw new NotImplementedException(method?.Name);
        }
    }

    /// <summary>
    /// A groups module in which each listed agent is a member of one group, with the given role powers.
    /// </summary>
    public class GroupMembers : DispatchProxy
    {
        public UUID Group;
        public Dictionary<UUID, ulong> Powers { get; } = new();

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method?.Name == nameof(IGroupsModule.GetMembershipData) && args?.Length == 2)
            {
                return (UUID)args[0]! == Group && Powers.TryGetValue((UUID)args[1]!, out ulong powers)
                    ? new GroupMembershipData { GroupID = Group, GroupPowers = powers }
                    : null;
            }

            throw new NotImplementedException(method?.Name);
        }
    }

    private const int Sides = 6;
    private const int Ok = (int)HttpStatusCode.OK;
    private const int Refused = (int)HttpStatusCode.BadRequest;

    private readonly UUID m_owner = TestHelpers.ParseTail(0x1);
    private readonly UUID m_other = TestHelpers.ParseTail(0x2);
    private readonly UUID m_group = TestHelpers.ParseTail(0x3);

    private TestScene m_scene = null!;
    private ExposedMoapModule m_module = null!;
    private SceneObjectPart m_part = null!;

    private void SetUpScene(bool serverSidePermissions = true, bool estateOwnerIsAdministrator = false,
        bool estateManagerIsAdministrator = false)
    {
        IniConfigSource config = new();
        config.AddConfig("Startup").Set("serverside_object_permissions", serverSidePermissions);
        IConfig permissions = config.AddConfig("Permissions");
        permissions.Set("region_owner_is_god", estateOwnerIsAdministrator);
        permissions.Set("region_manager_is_god", estateManagerIsAdministrator);

        m_module = new ExposedMoapModule();
        m_scene = new SceneHelpers().SetupScene();
        SceneHelpers.SetupSceneModules(m_scene, config, new DefaultPermissionsModule(), m_module);
        m_part = SceneHelpers.AddSceneObject(m_scene, "media prim", m_owner).RootPart;
        Assert.Equal(Sides, m_part.GetNumberOfSides());
    }

    private void Lock()
    {
        m_part.OwnerMask &= ~(uint)OpenMetaverse.PermissionMask.Move;
        m_part.ParentGroup.InvalidateDeepEffectivePerms();
    }

    private void JoinGroup(UUID agent, GroupPowers powers = GroupPowers.None)
    {
        IGroupsModule groups = DispatchProxy.Create<IGroupsModule, GroupMembers>();
        ((GroupMembers)(object)groups).Group = m_group;
        ((GroupMembers)(object)groups).Powers[agent] = (ulong)powers;
        m_scene.RegisterModuleInterface(groups);
    }

    /// <summary>
    /// Set the prim to the group. The two flags say whether the group and everyone may modify it.
    /// </summary>
    private void ShareWith(bool groupMayModify = false, bool everyoneMayModify = false)
    {
        const uint modify = (uint)OpenMetaverse.PermissionMask.Modify;
        m_part.GroupID = m_group;
        m_part.GroupMask = groupMayModify ? m_part.GroupMask | modify : m_part.GroupMask & ~modify;
        m_part.EveryoneMask = everyoneMayModify ? m_part.EveryoneMask | modify : m_part.EveryoneMask & ~modify;
        m_part.ParentGroup.InvalidateDeepEffectivePerms();
    }

    /// <summary>
    /// Whether m_other may set first media, then change it. Media follows the server's own edit check.
    /// </summary>
    private void AssertMediaFollowsEditRights(bool mayEdit)
    {
        Assert.Equal(mayEdit, m_scene.Permissions.CanEditObject(m_part.ParentGroup.UUID, m_other));

        m_module.Update(m_part.UUID, Faces((0, Entry("https://example.org/first"))), m_other);

        Assert.Equal(mayEdit ? "https://example.org/first" : null, StoredUrl(0));
        Assert.Equal(mayEdit, Flagged(0));

        // Put media on the face directly, then let the same agent try to change it
        PrimitiveBaseShape.MediaList list = new(new MediaEntry[Sides]);
        list[0] = Entry("https://example.org/owner");
        m_part.Shape.Media = list;

        m_module.Update(m_part.UUID, Faces((0, Entry("https://example.org/changed"))), m_other);

        Assert.Equal(mayEdit ? "https://example.org/changed" : "https://example.org/owner", StoredUrl(0));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void HandleObjectMediaUpdate_GroupMemberOnSharedObject_FollowsGroupModifyRight(bool groupMayModify)
    {
        SetUpScene();
        JoinGroup(m_other);
        ShareWith(groupMayModify);

        AssertMediaFollowsEditRights(groupMayModify);
    }

    [Fact]
    public void HandleObjectMediaUpdate_AgentOutsideTheGroup_GetsNothingFromGroupModifyRight()
    {
        SetUpScene();
        JoinGroup(TestHelpers.ParseTail(0x4));
        ShareWith(groupMayModify: true);

        AssertMediaFollowsEditRights(false);
    }

    [Theory]
    [InlineData(GroupPowers.ObjectManipulate, true)]
    [InlineData(GroupPowers.None, false)]
    public void HandleObjectMediaUpdate_GroupOwnedObject_NeedsRoleThatManipulatesObjects(GroupPowers powers, bool mayEdit)
    {
        SetUpScene();
        JoinGroup(m_other, powers);
        ShareWith();
        m_part.OwnerID = m_group;
        m_part.ParentGroup.InvalidateDeepEffectivePerms();

        AssertMediaFollowsEditRights(mayEdit);
    }

    [Fact]
    public void HandleObjectMediaUpdate_GroupMemberOnLockedSharedObject_IsRefused()
    {
        SetUpScene();
        JoinGroup(m_other);
        ShareWith(groupMayModify: true);
        Lock();

        AssertMediaFollowsEditRights(false);
    }

    [Fact]
    public void HandleObjectMediaUpdate_ModifyForEveryone_GivesNeitherEditNorMediaRights()
    {
        // The server drops Modify from an object's effective rights for everyone
        SetUpScene();
        ShareWith(everyoneMayModify: true);

        AssertMediaFollowsEditRights(false);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void HandleObjectMediaUpdate_EstateManager_ControlsMediaOnlyWhereManagersAreAdministrators(bool managersAreAdministrators)
    {
        SetUpScene(estateManagerIsAdministrator: managersAreAdministrators);
        m_scene.RegionInfo.EstateSettings.AddEstateManager(m_other);

        AssertMediaFollowsEditRights(managersAreAdministrators);
    }

    private static MediaEntry Entry(string url, MediaPermission interact = MediaPermission.All)
    {
        return new MediaEntry { HomeURL = url, CurrentURL = url, InteractPermissions = interact };
    }

    private static MediaEntry?[] Faces(params (int face, MediaEntry entry)[] set)
    {
        MediaEntry?[] faces = new MediaEntry?[Sides];
        foreach ((int face, MediaEntry entry) in set)
            faces[face] = entry;
        return faces;
    }

    private static MediaEntry?[] AllFaces(string url)
    {
        MediaEntry?[] faces = new MediaEntry?[Sides];
        for (int i = 0; i < Sides; i++)
            faces[i] = Entry(url);
        return faces;
    }

    private bool Flagged(int face)
    {
        return m_part.Shape.Textures.GetFace((uint)face).MediaFlags;
    }

    private string? StoredUrl(int face)
    {
        return m_part.Shape.Media?[face]?.CurrentURL;
    }

    private void AssertNoMediaAtAll()
    {
        Assert.Null(m_part.Shape.Media);
        Assert.True(string.IsNullOrEmpty(m_part.MediaUrl));
        for (int i = 0; i < Sides; i++)
            Assert.False(Flagged(i));
    }

    [Fact]
    public void HandleObjectMediaUpdate_FirstMediaWithoutEditRights_IsRefused()
    {
        SetUpScene();

        m_module.Update(m_part.UUID, Faces((0, Entry("https://other.example.net/"))), m_other);

        AssertNoMediaAtAll();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CanControlPrimMedia_EmptyFace_NeedsEditRights(bool primHasMedia)
    {
        SetUpScene();
        if (primHasMedia)
            m_module.Update(m_part.UUID, Faces((0, Entry("https://example.org/"))), m_owner);

        bool otherMayControl = m_scene.Permissions.CanControlPrimMedia(m_other, m_part.UUID, 1);
        bool ownerMayControl = m_scene.Permissions.CanControlPrimMedia(m_owner, m_part.UUID, 1);

        Assert.False(otherMayControl);
        Assert.True(ownerMayControl);
    }

    [Fact]
    public void HandleObjectMediaUpdate_RefusedEntriesOnPrimWithMedia_AreNotStored()
    {
        SetUpScene();
        m_module.Update(m_part.UUID, Faces((0, Entry("https://example.org/"))), m_owner);
        string version = m_part.MediaUrl;

        m_module.Update(m_part.UUID, AllFaces("https://other.example.net/"), m_other);

        Assert.Equal("https://example.org/", StoredUrl(0));
        for (int i = 1; i < Sides; i++)
        {
            Assert.Null(m_part.Shape.Media![i]);
            Assert.False(Flagged(i));
            Assert.Equal(Refused, m_module.Navigate(m_part.UUID, i, "https://other.example.net/2", m_other));
        }
        Assert.Equal(version, m_part.MediaUrl);
    }

    [Fact]
    public void HandleObjectMediaUpdate_RefusedUpdate_StillAnswersAsBefore()
    {
        SetUpScene();

        bool answered = m_module.Update(m_part.UUID, Faces((0, Entry("https://other.example.net/"))), m_other);

        Assert.True(answered);
        AssertNoMediaAtAll();
    }

    [Fact]
    public void HandleObjectMediaUpdate_FirstMediaFromOwner_IsStored()
    {
        SetUpScene();

        bool answered = m_module.Update(m_part.UUID, Faces((0, Entry("https://example.org/"))), m_owner);

        Assert.True(answered);
        Assert.Equal("https://example.org/", StoredUrl(0));
        Assert.True(Flagged(0));
        Assert.False(Flagged(1));
        Assert.EndsWith(m_owner.ToString(), m_part.MediaUrl);
        Assert.Equal("https://example.org/", m_module.GetMediaEntry(m_part, 0).CurrentURL);
    }

    [Fact]
    public void HandleObjectMediaUpdate_OwnerAddsSecondFace_BothFacesAreFlagged()
    {
        SetUpScene();
        m_module.Update(m_part.UUID, Faces((0, Entry("https://example.org/"))), m_owner);

        m_module.Update(m_part.UUID,
            Faces((0, Entry("https://example.org/")), (2, Entry("https://example.org/two"))), m_owner);

        Assert.Equal("https://example.org/two", StoredUrl(2));
        Assert.True(Flagged(0));
        Assert.True(Flagged(2));
    }

    [Fact]
    public void HandleObjectMediaUpdate_OwnerChangesAndRemovesEntries_BothTakeEffect()
    {
        SetUpScene();
        m_module.Update(m_part.UUID,
            Faces((0, Entry("https://example.org/")), (1, Entry("https://example.org/one"))), m_owner);

        m_module.Update(m_part.UUID, Faces((0, Entry("https://example.org/new"))), m_owner);

        Assert.Equal("https://example.org/new", StoredUrl(0));
        Assert.Null(m_part.Shape.Media![1]);
    }

    [Fact]
    public void HandleObjectMediaUpdate_ShortFirstList_KeepsOneSlotPerFace()
    {
        SetUpScene();

        m_module.Update(m_part.UUID, new MediaEntry?[] { Entry("https://example.org/") }, m_owner);

        Assert.Equal(Sides, m_part.Shape.Media!.Count);
        Assert.Null(m_module.GetMediaEntry(m_part, Sides - 1));
    }

    [Fact]
    public void HandleObjectMediaUpdate_OwnerOfLockedObject_IsRefusedUntilUnlocked()
    {
        SetUpScene();
        Lock();
        Assert.False(m_scene.Permissions.CanEditObject(m_part.ParentGroup.UUID, m_owner));

        m_module.Update(m_part.UUID, Faces((0, Entry("https://example.org/"))), m_owner);

        AssertNoMediaAtAll();

        m_part.OwnerMask |= (uint)OpenMetaverse.PermissionMask.Move;
        m_part.ParentGroup.InvalidateDeepEffectivePerms();
        m_module.Update(m_part.UUID, Faces((0, Entry("https://example.org/"))), m_owner);

        Assert.Equal("https://example.org/", StoredUrl(0));
    }

    [Fact]
    public void HandleObjectMediaUpdate_AdministratorWhoIsNotOwner_SetsAndChangesMedia()
    {
        SetUpScene(estateOwnerIsAdministrator: true);
        m_scene.RegionInfo.EstateSettings.EstateOwner = m_other;

        m_module.Update(m_part.UUID, Faces((0, Entry("https://example.org/"))), m_other);
        m_module.Update(m_part.UUID, Faces((1, Entry("https://example.org/one"))), m_other);

        Assert.Null(m_part.Shape.Media![0]);
        Assert.Equal("https://example.org/one", StoredUrl(1));
        Assert.True(Flagged(1));
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void HandleObjectMediaUpdate_FriendWithModifyRights_ControlsMediaOnlyWhileUnlocked(bool locked, bool allowed)
    {
        SetUpScene();
        m_scene.RegisterModuleInterface<IFriendsModule>(DispatchProxy.Create<IFriendsModule, FriendsWhoMayModify>());
        if (locked)
        {
            m_part.OwnerMask &= ~(uint)OpenMetaverse.PermissionMask.Move;
            m_part.ParentGroup.InvalidateDeepEffectivePerms();
        }

        m_module.Update(m_part.UUID, Faces((0, Entry("https://example.org/"))), m_other);

        Assert.Equal(allowed ? "https://example.org/" : null, StoredUrl(0));
        Assert.Equal(allowed, Flagged(0));
    }

    [Fact]
    public void HandleObjectMediaUpdate_PermissionChecksOff_AnyoneSetsAndChangesMedia()
    {
        SetUpScene(serverSidePermissions: false);

        m_module.Update(m_part.UUID, Faces((0, Entry("https://example.org/"))), m_other);
        m_module.Update(m_part.UUID, Faces((0, Entry("https://example.org/new"))), m_other);

        Assert.Equal("https://example.org/new", StoredUrl(0));
    }

    [Theory]
    [InlineData(MediaPermission.Anyone, Ok, Ok)]
    [InlineData(MediaPermission.Owner, Ok, Refused)]
    [InlineData(MediaPermission.None, Refused, Refused)]
    public void HandleObjectMediaNavigateMessage_FacePermissions_AreFollowed(MediaPermission interact, int ownerStatus, int otherStatus)
    {
        SetUpScene();
        m_module.Update(m_part.UUID, Faces((0, Entry("https://example.org/", interact))), m_owner);

        int otherAnswer = m_module.Navigate(m_part.UUID, 0, "https://example.org/other", m_other);
        string? urlAfterOther = StoredUrl(0);
        int ownerAnswer = m_module.Navigate(m_part.UUID, 0, "https://example.org/owner", m_owner);

        Assert.Equal(otherStatus, otherAnswer);
        Assert.Equal(otherStatus == Ok ? "https://example.org/other" : "https://example.org/", urlAfterOther);
        Assert.Equal(ownerStatus, ownerAnswer);
    }

    [Fact]
    public void HandleObjectMediaNavigateMessage_ByOthers_StaysInsideAllowedList()
    {
        SetUpScene();
        MediaEntry entry = Entry("https://example.org/", MediaPermission.Anyone);
        entry.EnableWhiteList = true;
        entry.WhiteList = new[] { "example.org" };
        m_module.Update(m_part.UUID, Faces((0, entry)), m_owner);

        int outsideAnswer = m_module.Navigate(m_part.UUID, 0, "https://example.org.example.net/", m_other);
        string? urlAfterOutside = StoredUrl(0);
        int insideAnswer = m_module.Navigate(m_part.UUID, 0, "https://example.org/page", m_other);

        Assert.Equal(Refused, outsideAnswer);
        Assert.Equal("https://example.org/", urlAfterOutside);
        Assert.Equal(Ok, insideAnswer);
        Assert.Equal("https://example.org/page", StoredUrl(0));
    }

    [Theory]
    // Host only, plain form: that host and no other. Any port, as before.
    [InlineData("example.org", "https://example.org/x", true)]
    [InlineData("example.org", "http://example.org", true)]
    [InlineData("example.org", "https://example.org:8080/x", true)]
    [InlineData("Example.ORG", "https://example.org/x", true)]
    [InlineData("example.org", "https://a.example.org/", false)]
    [InlineData("example.org", "https://badexample.org/", false)]
    [InlineData("example.org", "https://example.org.example.net/", false)]
    [InlineData("example.org", "https://example.organisation.example.net/", false)]
    [InlineData("example.org", "https://example.org@example.net/", false)]
    [InlineData("example.or", "https://example.org/", false)]
    // A trailing * does not lengthen the host.
    [InlineData("example.org*", "https://example.org/x", true)]
    [InlineData("example.org*", "https://example.org.example.net/", false)]
    [InlineData("example.org/*", "https://example.org/x", true)]
    // Paths and ports in an entry keep their meaning.
    [InlineData("example.org/media", "https://example.org/media/a", true)]
    [InlineData("example.org/media", "https://example.org/other", false)]
    [InlineData("example.org/media", "https://example.org.example.net/media", false)]
    [InlineData("example.org:8080", "https://example.org:8080/x", true)]
    [InlineData("example.org:8080", "https://example.org:9090/x", false)]
    [InlineData("example.org:8080", "https://example.org/x", false)]
    [InlineData("[2001:db8::1]", "https://[2001:db8::1]/x", true)]
    [InlineData("[2001:db8::1]:8080", "https://[2001:db8::1]:8080/x", true)]
    // Leading *: the named host or one under it, at a dot.
    [InlineData("*example.org", "https://example.org/", true)]
    [InlineData("*example.org", "https://a.example.org/", true)]
    [InlineData("*Example.org", "https://A.EXAMPLE.ORG/", true)]
    [InlineData("*example.org", "https://badexample.org/", false)]
    [InlineData("*example.org", "https://example.org.example.net/", false)]
    [InlineData("*.example.org", "https://a.example.org/", true)]
    [InlineData("*.example.org", "https://a.b.example.org/", true)]
    [InlineData("*.example.org", "https://example.org/", false)]
    [InlineData("*.example.org", "https://badexample.org/", false)]
    [InlineData("*.example.org", "https://a.example.org.example.net/", false)]
    // The shape of the example on Second Life's "Media Settings - Security" help page.
    [InlineData("*example.org*", "http://example.org/my", true)]
    [InlineData("*example.org*", "http://blogs.example.org", true)]
    [InlineData("*example.org*", "http://example.net", false)]
    // Entries that name no host keep allowing everything.
    [InlineData("*", "https://example.net/", true)]
    [InlineData("**", "https://example.net/", true)]
    [InlineData("", "https://example.net/", true)]
    public void CheckUrlAgainstWhitelist_AllowedSiteEntry_MatchesWholeHostNames(string entry, string url, bool allowed)
    {
        ExposedMoapModule module = new();

        bool result = module.Allows(url, entry);

        Assert.Equal(allowed, result);
    }
}
