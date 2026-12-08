/* Copyright (c) 2026 Legion Builds
 *
 * This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/.
 */

using System;

namespace SLua.ScriptEngine
{
    /// <summary>
    /// A script passed a function an argument it cannot take. The engine wrote the message for the script (it names the function and the
    /// argument), so the script and its owner read it as it stands. Any other exception from a host function is reported to them in
    /// plain words only; its detail goes to the region log.
    /// </summary>
    internal sealed class ScriptArgumentException : ArgumentException
    {
        public ScriptArgumentException(string message) : base(message)
        {
        }
    }
}
