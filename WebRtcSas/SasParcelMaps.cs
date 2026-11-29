// os-webrtc-sas: WebRTC voice for OpenSimulator using SpatialAudioServer.
// This Source Code Form is subject to the terms of the Mozilla Public License, v. 2.0.

#nullable enable

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json.Nodes;
using log4net;
using OpenMetaverse;
using OpenSim.Framework;
using OpenSim.Region.Framework.Scenes;

namespace osWebRtcSas
{
    /// <summary>
    /// Publishes each region's parcel layout to SpatialAudioServer, so a client placing participants by position (the
    /// load tool's bots) can pick the room a viewer standing there would be in. Every parcel with voice and its own
    /// channel gets its room (made if missing; an idle room costs nothing) with its shape in the metadata
    /// (<c>"parcel": {"bitmap", "width", "height", "cell"}</c>); the region room gets the ground where voice is off
    /// (<c>"voiceOff"</c>, the same form, or null). Checked every few seconds; published only when something changed.
    /// </summary>
    /// <remarks>
    /// The bitmap is OpenSim's parcel resolution (cells of <c>cell</c> metres, 4), as a base64 string of bits: cell
    /// (x, y) is bit <c>k % 8</c> (least significant first) of byte <c>k / 8</c>, where <c>k = y * width + x</c>, x east and
    /// y north from the region's south-west corner (the layout of OpenSim's own parcel bitmaps).
    /// </remarks>
    internal sealed class SasParcelMaps
    {
        private static readonly ILog Log = LogManager.GetLogger(MethodBase.GetCurrentMethod()!.DeclaringType);
        private const string LogHeader = "[SAS WEBRTC VOICE]";

        private readonly SasVoiceService _service;
        private readonly SasClient _client;

        /// <summary>Per region: what was last published (a signature of its parcels), and the parcel rooms given a map.</summary>
        private readonly ConcurrentDictionary<UUID, (string Signature, HashSet<string> Rooms)> _published = new();

        public SasParcelMaps(SasVoiceService service, SasClient client)
        {
            _service = service;
            _client = client;
        }

        /// <summary>The parcel rooms that have a map (polled for their web and bot participants, like region rooms).</summary>
        public IEnumerable<string> Rooms => _published.Values.SelectMany(p => p.Rooms).ToList();

        /// <summary>Publishes every region whose parcels changed since last time. Never throws.</summary>
        public void Refresh()
        {
            foreach (var scene in SceneManager.Instance.Scenes)
            {
                try
                {
                    Refresh(scene);
                }
                catch (Exception e)
                {
                    Log.Warn($"{LogHeader} Could not publish the parcels of {scene.RegionInfo.RegionName}: {e.Message}");
                }
            }
        }

        private void Refresh(Scene scene)
        {
            if (scene.LandChannel?.AllParcels() is not { Count: > 0 } parcels)
            {
                return;
            }
            var regionVoice = scene.RegionInfo.EstateSettings?.AllowVoice ?? true;
            var own = new List<(ILandObject Land, string Room, string Name)>();
            bool[,]? voiceOff = null;
            var signature = new System.Text.StringBuilder(regionVoice ? "v" : "-");
            foreach (var land in parcels.OrderBy(l => l.LandData.GlobalID.ToString()))
            {
                var data = land.LandData;
                var voice = regionVoice && (data.Flags & (uint)ParcelFlags.AllowVoiceChat) != 0;
                var bitmap = land.LandBitmap;
                signature.Append('|').Append(data.GlobalID).Append(voice ? 'v' : '-')
                    .Append((data.Flags & (uint)ParcelFlags.UseEstateVoiceChan) != 0 ? 'e' : 'o').Append(data.Name)
                    .Append(':').Append(Convert.ToBase64String(Bits(bitmap)));
                if (!voice)
                {
                    voiceOff ??= new bool[bitmap.GetLength(0), bitmap.GetLength(1)];
                    Or(voiceOff, bitmap);
                }
                else if (SasVoiceService.RoomForParcel(scene, land) is (var room, var name, true))
                {
                    own.Add((land, room, name));
                }
            }
            var regionId = scene.RegionInfo.RegionID;
            var sig = signature.ToString();
            if (_published.TryGetValue(regionId, out var last) && last.Signature == sig)
            {
                return;
            }

            var regionRoom = $"region:{regionId}";
            _service.EnsureSpatialRoom(regionRoom, scene.RegionInfo.RegionName, scene);
            _client.UpdateRoom(regionRoom, Metadata("voiceOff", voiceOff is null ? null : Map(voiceOff, scene)));
            var rooms = new HashSet<string>();
            foreach (var (land, room, name) in own)
            {
                _service.EnsureSpatialRoom(room, name, scene);
                _client.UpdateRoom(room, Metadata("parcel", Map(land.LandBitmap, scene)));
                rooms.Add(room);
            }
            // Parcels joined into others, or now on the region's channel: their rooms no longer cover any ground.
            foreach (var gone in last.Rooms?.Except(rooms) ?? Enumerable.Empty<string>())
            {
                try
                {
                    _client.UpdateRoom(gone, Metadata("parcel", null));
                }
                catch (SasException e)
                {
                    Log.Debug($"{LogHeader} Could not clear the parcel map of {gone}: {e.Message}");
                }
            }
            _published[regionId] = (sig, rooms);
            Log.Info($"{LogHeader} Parcels of {scene.RegionInfo.RegionName} published: {rooms.Count} with their own voice room" +
                (voiceOff is null ? "" : ", some ground without voice"));
        }

        private static JsonObject Metadata(string key, JsonObject? value) =>
            new() { ["metadata"] = new JsonObject { [key] = value } };

        private static JsonObject Map(bool[,] bitmap, Scene scene) => new()
        {
            ["bitmap"] = Convert.ToBase64String(Bits(bitmap)),
            ["width"] = bitmap.GetLength(0),
            ["height"] = bitmap.GetLength(1),
            ["cell"] = scene.RegionInfo.RegionSizeX / (double)bitmap.GetLength(0),
        };

        /// <summary>The bitmap as bits, cell (x, y) at k = y * width + x, least significant bit first.</summary>
        private static byte[] Bits(bool[,] bitmap)
        {
            int width = bitmap.GetLength(0), height = bitmap.GetLength(1);
            var bytes = new byte[(width * height + 7) / 8];
            for (var y = 0; y < height; y++)
            {
                for (var x = 0; x < width; x++)
                {
                    if (bitmap[x, y])
                    {
                        var k = y * width + x;
                        bytes[k / 8] |= (byte)(1 << (k % 8));
                    }
                }
            }
            return bytes;
        }

        private static void Or(bool[,] into, bool[,] add)
        {
            for (var x = 0; x < Math.Min(into.GetLength(0), add.GetLength(0)); x++)
            {
                for (var y = 0; y < Math.Min(into.GetLength(1), add.GetLength(1)); y++)
                {
                    into[x, y] |= add[x, y];
                }
            }
        }
    }
}
