/*
 * Copyright (c) 2026 Legion Builds
 *
 * This Source Code Form is subject to the terms of the
 * Mozilla Public License, v. 2.0. If a copy of the MPL was not distributed
 * with this file, You can obtain one at http://mozilla.org/MPL/2.0/.
 */

using OpenMetaverse.StructuredData;
using Xunit;

namespace OpenSim.Region.ClientStack.LindenCaps.Tests;

/// <summary>
/// Mesh model upload: the viewer sends each piece's name as instance_list[n]["mesh_name"]. The root piece keeps
/// the name of the upload; every other piece takes its own mesh_name when it has a usable one, and otherwise the
/// upload name followed by "#" and the piece's position in the instance list.
/// </summary>
public class MeshUploadNamesTests
{
    private static OSDMap Instance(string meshName = null)
    {
        var map = new OSDMap();
        if (meshName != null)
            map["mesh_name"] = OSD.FromString(meshName);
        return map;
    }

    [Fact]
    public void Root_WithMeshName_KeepsUploadName()
    {
        Assert.Equal("Chair", MeshUploadNames.PieceName("Chair", true, Instance("Seat"), 0));
    }

    [Fact]
    public void Child_WithMeshName_UsesMeshName()
    {
        Assert.Equal("Leg_Front", MeshUploadNames.PieceName("Chair", false, Instance("Leg_Front"), 2));
    }

    [Fact]
    public void Child_WithoutMeshName_UsesUploadNameAndIndex()
    {
        Assert.Equal("Chair#3", MeshUploadNames.PieceName("Chair", false, Instance(), 3));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\t\r\n")]
    [InlineData("\u0001\u0002")]
    public void Child_WithEmptyOrBlankMeshName_UsesUploadNameAndIndex(string meshName)
    {
        Assert.Equal("Chair#4", MeshUploadNames.PieceName("Chair", false, Instance(meshName), 4));
    }

    [Fact]
    public void Child_WithUndefinedMeshName_UsesUploadNameAndIndex()
    {
        var map = new OSDMap();
        map["mesh_name"] = new OSD();
        Assert.Equal("Chair#1", MeshUploadNames.PieceName("Chair", false, map, 1));
    }

    [Fact]
    public void Child_MeshNameIsTrimmed()
    {
        Assert.Equal("Leg", MeshUploadNames.PieceName("Chair", false, Instance("  Leg \t"), 1));
    }

    [Fact]
    public void Child_MeshNameControlCharactersAreDropped()
    {
        Assert.Equal("LegFront", MeshUploadNames.PieceName("Chair", false, Instance("Leg\u0000\r\n\u0007Front"), 1));
    }

    [Fact]
    public void Child_OverLongMeshName_IsCutToPrimNameLength()
    {
        string name = MeshUploadNames.PieceName("Chair", false, Instance(new string('a', 200)), 1);
        Assert.Equal(new string('a', 63), name);
    }

    [Fact]
    public void Child_OverLongMeshName_IsNotCutInsideASurrogatePair()
    {
        string emoji = "\U0001F600";
        string name = MeshUploadNames.PieceName("Chair", false, Instance(new string('a', 62) + emoji), 1);
        Assert.Equal(new string('a', 62), name);
    }

    [Fact]
    public void Child_MeshNameEndingInSpaceAfterCut_IsTrimmedAgain()
    {
        string name = MeshUploadNames.PieceName("Chair", false, Instance(new string('a', 62) + "  tail"), 1);
        Assert.Equal(new string('a', 62), name);
    }

    [Fact]
    public void TestUpload_RootAndUnnamedPiecesKeepTestPrefix_NamedPieceUsesMeshName()
    {
        Assert.Equal("TEST-Chair", MeshUploadNames.PieceName("TEST-Chair", true, Instance("Seat"), 0));
        Assert.Equal("TEST-Chair#1", MeshUploadNames.PieceName("TEST-Chair", false, Instance(), 1));
        Assert.Equal("Leg", MeshUploadNames.PieceName("TEST-Chair", false, Instance("Leg"), 2));
    }

    [Fact]
    public void SinglePiece_Upload_RootKeepsUploadName_WithOrWithoutMeshName()
    {
        Assert.Equal("Chair", MeshUploadNames.PieceName("Chair", true, Instance("Cube.001"), 0));
        Assert.Equal("Chair", MeshUploadNames.PieceName("Chair", true, Instance(), 0));
    }
}
