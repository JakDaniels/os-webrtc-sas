// os-webrtc-sas: WebRTC voice for OpenSimulator using SpatialAudioServer.
// This Source Code Form is subject to the terms of the Mozilla Public License, v. 2.0.

#nullable enable

using System;
using System.IO;

namespace osWebRtcSas
{
    /// <summary>Which version of this module is running.</summary>
    internal static class SasVersion
    {
        public const string Name = "os-webrtc-sas";

        // git archive, which makes the release zips (and GitHub's own), puts the commit's date and id here (.gitattributes).
        private const string Commit = "$Format:%cs-%h$";

        /// <summary>The commit's date and id in a release; in a git clone, the day it was built.</summary>
        public static string Version { get; } = Commit.StartsWith('$') ? $"built-{Built():yyyy-MM-dd}" : Commit;

        private static DateTime Built()
        {
            try
            {
                return File.GetLastWriteTimeUtc(typeof(SasVersion).Assembly.Location);
            }
            catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
            {
                return default;
            }
        }
    }
}
