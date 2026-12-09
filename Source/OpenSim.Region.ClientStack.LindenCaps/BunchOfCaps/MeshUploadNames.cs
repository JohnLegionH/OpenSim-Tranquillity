/*
 * Copyright (c) 2026 Legion Builds
 *
 * This Source Code Form is subject to the terms of the
 * Mozilla Public License, v. 2.0. If a copy of the MPL was not distributed
 * with this file, You can obtain one at http://mozilla.org/MPL/2.0/.
 */

using OpenMetaverse.StructuredData;
using OpenSim.Framework;

namespace OpenSim.Region.ClientStack.LindenCaps;

/// <summary>
/// Names for the pieces of an uploaded mesh model.
/// </summary>
public static class MeshUploadNames
{
    /// <summary>
    /// Longest name taken from a piece, the same 63 that SceneObjectPart.Name keeps for the name it sends to viewers.
    /// </summary>
    public const int MaxPieceNameLength = 63;

    /// <summary>
    /// The name for one piece of an uploaded model. The viewer sends each piece's name as the "mesh_name" of its
    /// entry in the upload's instance_list (the node or object name in the file the resident chose).
    /// The root piece keeps the name of the upload. Any other piece takes its own mesh_name when that is still
    /// something after cleaning; otherwise it is named after the upload, a "#" and its position in the instance
    /// list, as before.
    /// </summary>
    /// <param name="assetName">The name of the upload (already carries "TEST-" for a free test upload).</param>
    /// <param name="isRoot">True for the first piece that is kept, which becomes the root prim.</param>
    /// <param name="instance">The piece's entry of instance_list.</param>
    /// <param name="index">The piece's position in instance_list.</param>
    public static string PieceName(string assetName, bool isRoot, OSDMap instance, int index)
    {
        if (!isRoot && instance is not null && instance.TryGetValue("mesh_name", out OSD value))
        {
            string name = CleanName(value.AsString());
            if (name.Length > 0)
                return name;
        }

        return isRoot ? assetName : assetName + "#" + index.ToString();
    }

    /// <summary>
    /// <paramref name="text"/> without control characters, trimmed, and cut to <see cref="MaxPieceNameLength"/>
    /// UTF-16 units without splitting a surrogate pair. Empty when nothing is left.
    /// </summary>
    public static string CleanName(string text)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;

        text = string.Concat(text.Where(c => !char.IsControl(c)));

        text = Util.TruncateUtf16(text.Trim(), MaxPieceNameLength);
        return text.Trim();
    }
}
