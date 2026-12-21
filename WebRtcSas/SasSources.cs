// os-webrtc-sas: WebRTC voice for OpenSimulator using SpatialAudioServer.
// This Source Code Form is subject to the terms of the Mozilla Public License, v. 2.0.

#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using log4net;
using Mono.Addins;
using Nini.Config;
using OpenMetaverse;
using OpenSim.Framework;
using OpenSim.Region.Framework.Interfaces;
using OpenSim.Region.Framework.Scenes;

namespace osWebRtcSas
{
    /// <summary>
    /// Script functions for audio sources (sound files the server plays into a voice room from a place, servers from
    /// 0.10.0): <c>sasSetSource(name, settings)</c>, <c>sasPlaySource</c>, <c>sasPauseSource</c>, <c>sasRemoveSource</c>,
    /// <c>sasGetSource</c>, <c>sasGetSources</c>. A source belongs to the prim whose script made it: it follows that prim
    /// (unless given a fixed place) and goes when the object is deleted or taken. Same switches as
    /// <see cref="SasRoomScriptsModule"/>.
    /// </summary>
    [Extension(Path = "/OpenSim/RegionModules", NodeName = "RegionModule", Id = "SasSourcesModule")]
    public class SasSourcesModule : ISharedRegionModule
    {
        private static readonly ILog Log = LogManager.GetLogger(MethodBase.GetCurrentMethod()!.DeclaringType);
        private const string LogHeader = "[SAS WEBRTC SOURCES]";
        private bool _enabled;
        private Timer? _timer;

        public string Name => "SasSourcesModule";

        public Type? ReplaceableInterface => null;

        public void Initialise(IConfigSource source)
        {
            var voice = source.Configs["WebRtcVoice"];
            var sas = source.Configs["SasWebRtcVoice"];
            _enabled = voice is not null && voice.GetBoolean("Enabled", false) && sas is not null
                && voice.GetString("SpatialVoiceService", string.Empty).Contains("WebRtcSas", StringComparison.OrdinalIgnoreCase)
                && sas.GetBoolean("ScriptFunctions", true);
        }

        public void PostInitialise()
        {
            if (_enabled)
            {
                _timer = new Timer(_ => SasSources.Follow(), null, SasSources.FollowInterval, SasSources.FollowInterval);
            }
        }

        public void AddRegion(Scene scene)
        {
        }

        public void RemoveRegion(Scene scene)
        {
            if (_enabled)
            {
                scene.EventManager.OnObjectBeingRemovedFromScene -= ObjectRemoved;
                SasSources.Forget(scene.RegionInfo.RegionID);
            }
        }

        public void RegionLoaded(Scene scene)
        {
            if (!_enabled)
            {
                return;
            }
            if (scene.RequestModuleInterface<IScriptModuleComms>() is not { } comms)
            {
                Log.Warn($"{LogHeader} No script module comms in {scene.RegionInfo.RegionName}: the sas…Source script functions are not available");
                return;
            }
            comms.RegisterScriptInvocations(this);
            Log.Info($"{LogHeader} Script functions sasSetSource, sasPlaySource, sasPauseSource, sasRemoveSource, sasGetSource(s) " +
                $"registered in {scene.RegionInfo.RegionName}");
            scene.EventManager.OnObjectBeingRemovedFromScene += ObjectRemoved;
            // Objects are loaded after the modules: then the server's sources are matched with them.
            scene.EventManager.OnPrimsLoaded += s => Task.Run(() => SasSources.Sweep(s));
        }

        public void Close()
        {
            _timer?.Dispose();
        }

        private static void ObjectRemoved(SceneObjectGroup group)
        {
            if (group.Scene is { ShuttingDown: false } && !group.IsAttachment)
            {
                var parts = group.Parts.Select(p => p.UUID).ToHashSet();
                Task.Run(() => SasSources.RemoveOf(parts, "its object was deleted or taken"));
            }
        }

        // ------------------------------------------------------------------------------------------ script functions

        /// <summary>
        /// Adds or changes this prim's source of that name. Settings are pairs: "url", "file:NAME"; "volume", 0–4;
        /// "loop", TRUE/FALSE; "playing", TRUE/FALSE; "restart", TRUE; "position", a fixed place (region coordinates);
        /// "follow", TRUE (back to following the prim); "stereo", width in metres (0: mono); "right", the right side's
        /// fixed place; "shape", everywhere/speaker/tight-speaker/horn/custom; "cone", a custom shape's "INNER OUTER LEVEL CUTOFF";
        /// "direction", the way it faces (region axes; ZERO_VECTOR: the prim's forward axis again, the default);
        /// "range", metres it carries (0: the room's); "toein", degrees each stereo side turns towards the middle
        /// (-90 to 90; negative: outwards). "" on success, else the reason.
        /// </summary>
        [ScriptInvocation]
        public string sasSetSource(UUID hostID, UUID scriptID, string name, object[] settings)
        {
            if (SasRoomScriptsModule.Find(hostID) is not var (scene, part))
            {
                return "the object was not found";
            }
            var (parsed, error) = SourceSettings.FromList(settings);
            return error ?? SasSources.Set(scene, part, name, parsed!, fromNotecard: false);
        }

        [ScriptInvocation]
        public string sasPlaySource(UUID hostID, UUID scriptID, string name) =>
            SasRoomScriptsModule.Find(hostID) is var (scene, part)
                ? SasSources.Set(scene, part, name, new SourceSettings { Playing = true }, fromNotecard: false, mustExist: true)
                : "the object was not found";

        [ScriptInvocation]
        public string sasPauseSource(UUID hostID, UUID scriptID, string name) =>
            SasRoomScriptsModule.Find(hostID) is var (scene, part)
                ? SasSources.Set(scene, part, name, new SourceSettings { Playing = false }, fromNotecard: false, mustExist: true)
                : "the object was not found";

        [ScriptInvocation]
        public string sasRemoveSource(UUID hostID, UUID scriptID, string name) =>
            SasRoomScriptsModule.Find(hostID) is var (scene, part) ? SasSources.Remove(scene, part, name) : "the object was not found";

        /// <summary>
        /// This prim's source of that name as pairs ("name", "url", "status", "volume", "loop", "playing", "follow",
        /// "stereo", "position", "right" if stereo, "shape", "direction", "range" (0: the room's), "toein", "cone" if custom,
        /// "seconds", "duration" once known); [] if there is none. Status is the
        /// server's: waiting, starting, playing, paused, ended, fileNotFound, failed or notHeard.
        /// </summary>
        [ScriptInvocation]
        public object[] sasGetSource(UUID hostID, UUID scriptID, string name)
        {
            if (SasRoomScriptsModule.Find(hostID) is not var (scene, part))
            {
                return [];
            }
            var (source, error) = SasSources.Get(scene, part, name);
            if (error is not null)
            {
                SasSources.Debug(scene, part, $"sasGetSource: {error}");
            }
            return source ?? [];
        }

        /// <summary>The names of this prim's sources.</summary>
        [ScriptInvocation]
        public object[] sasGetSources(UUID hostID, UUID scriptID) =>
            SasRoomScriptsModule.Find(hostID) is var (_, part) ? SasSources.NamesOf(part.UUID).Cast<object>().ToArray() : [];
    }

    /// <summary>What a script or notecard asks of a source; null fields are left as they are (or the defaults when new).</summary>
    internal sealed class SourceSettings
    {
        public string? Url;
        public double? Volume;
        public bool? Loop;
        public bool? Playing;
        public bool Restart;
        /// <summary>True: back to following the prim. A <see cref="Position"/> makes it fixed.</summary>
        public bool Follow;
        public Vector3? Position;
        public Vector3? Right;
        /// <summary>Stereo: metres between the sides (0: mono).</summary>
        public double? Width;
        /// <summary>everywhere, speaker, tight-speaker, horn or custom (the server checks the name).</summary>
        public string? Shape;
        /// <summary>A custom shape: inner and outer angles, the level and the low-pass (Hz) outside.</summary>
        public double[]? Cone;
        /// <summary>The way it faces; zero: the prim's forward axis (the default).</summary>
        public Vector3? Direction;
        /// <summary>Metres it carries; 0: the room's.</summary>
        public double? Range;
        /// <summary>Stereo: degrees each side turns towards the middle.</summary>
        public double? ToeIn;

        public bool IsEmpty => Url is null && Volume is null && Loop is null && Playing is null && !Restart && !Follow
            && Position is null && Right is null && Width is null && Shape is null && Cone is null && Direction is null && Range is null && ToeIn is null;

        /// <summary>The keys, in a notecard as source.NAME.KEY and in sasSetSource's list.</summary>
        public static readonly string[] Keys =
            ["url", "volume", "loop", "playing", "restart", "position", "follow", "stereo", "right", "shape", "cone", "direction", "range", "toein"];

        public static (SourceSettings?, string?) FromList(object[] list)
        {
            if (list.Length % 2 != 0)
            {
                return (null, "the settings must be pairs: name, value");
            }
            var settings = new SourceSettings();
            for (var i = 0; i < list.Length; i += 2)
            {
                if (list[i] is not string key)
                {
                    return (null, $"setting {i / 2 + 1}: the name must be a string");
                }
                if (settings.Take(key.Trim().ToLowerInvariant(), list[i + 1]) is { } error)
                {
                    return (null, error);
                }
            }
            return (settings, null);
        }

        /// <param name="values">Key (url, volume …) to the notecard's text.</param>
        public static (SourceSettings?, string?) FromNotecard(string name, IReadOnlyDictionary<string, string> values)
        {
            var settings = new SourceSettings();
            foreach (var (key, text) in values)
            {
                object value = text;
                if (key is "position" or "right" or "direction")
                {
                    if (!Vector3.TryParse(text.StartsWith('<') ? text : $"<{text}>", out var v))
                    {
                        return (null, $"source.{name}.{key} = {text}: not a place (x, y, z)");
                    }
                    value = v;
                }
                else if (key is "volume" or "stereo" or "range" or "toein")
                {
                    if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
                    {
                        return (null, $"source.{name}.{key} = {text}: not a number");
                    }
                    value = d;
                }
                else if (key is "loop" or "playing" or "follow" or "restart")
                {
                    value = text.ToLowerInvariant() switch
                    {
                        "true" or "yes" or "on" or "1" => 1,
                        "false" or "no" or "off" or "0" => 0,
                        _ => text,
                    };
                }
                if (settings.Take(key, value) is { } error)
                {
                    return (null, $"source.{name}: {error}");
                }
            }
            return (settings, null);
        }

        private string? Take(string key, object value)
        {
            static bool? Flag(object v) => v switch { int i => i != 0, _ => null };
            static double? Number(object v) => v switch { int i => i, float f => f, double d => d, _ => null };
            switch (key)
            {
                case "url":
                    if (value is not string url || url.Trim().Length == 0)
                    {
                        return "url must be a string (file:NAME)";
                    }
                    Url = url.Trim();
                    return null;
                case "volume":
                    Volume = Number(value) is { } volume and >= 0 and <= 4 ? volume : null;
                    return Volume is null ? "volume must be a number from 0 to 4" : null;
                case "loop":
                    Loop = Flag(value);
                    return Loop is null ? "loop must be TRUE or FALSE" : null;
                case "playing":
                    Playing = Flag(value);
                    return Playing is null ? "playing must be TRUE or FALSE" : null;
                case "restart":
                    Restart = Flag(value) ?? false;
                    return Flag(value) is null ? "restart must be TRUE or FALSE" : null;
                case "follow":
                    Follow = Flag(value) ?? false;
                    return Flag(value) is null ? "follow must be TRUE or FALSE"
                        : Follow ? null : "follow can only be TRUE: give a position to fix the source's place";
                case "position":
                    Position = value as Vector3?;
                    return Position is null ? "position must be a vector (region coordinates)" : null;
                case "right":
                    Right = value as Vector3?;
                    return Right is null ? "right must be a vector (region coordinates)" : null;
                case "stereo":
                    Width = Number(value) is { } width and >= 0 and <= 100 ? width : null;
                    return Width is null ? "stereo must be the width in metres, 0 to 100 (0: mono)" : null;
                case "shape":
                    Shape = value is string shape && shape.Trim().Length > 0 ? shape.Trim().ToLowerInvariant() : null;
                    return Shape is null ? "shape must be everywhere, speaker, tight-speaker, horn or custom" : null;
                case "cone":
                    var numbers = (value as string ?? "").Split([' ', ',', '<', '>'], StringSplitOptions.RemoveEmptyEntries)
                        .Select(w => double.TryParse(w, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : double.NaN).ToArray();
                    Cone = numbers.Length == 4 && numbers.All(double.IsFinite) ? numbers : null;
                    return Cone is null ? "cone must be four numbers in a string: \"INNER OUTER LEVEL CUTOFF\" (degrees, degrees, 0-1, Hz)" : null;
                case "direction":
                    Direction = value as Vector3?;
                    return Direction is null ? "direction must be a vector (region axes; ZERO_VECTOR: the object's forward axis)" : null;
                case "range":
                    Range = Number(value) is { } range and >= 0 and <= 100000 ? range : null;
                    return Range is null ? "range must be metres, 0 to 100000 (0: the room's)" : null;
                case "toein":
                    ToeIn = Number(value) is { } toeIn and >= -90 and <= 90 ? toeIn : null;
                    return ToeIn is null ? "toein must be degrees, -90 to 90 (each stereo side turned towards the middle; negative: outwards)" : null;
                default:
                    return $"'{key}' is not a source setting ({string.Join(", ", Keys)})";
            }
        }
    }

    /// <summary>
    /// The sources made in-world. The server keeps them, each with an owner text telling whose it is
    /// (<see cref="Owner"/>); this keeps a list of them to move them with their prims.
    /// </summary>
    internal static class SasSources
    {
        private static readonly ILog Log = LogManager.GetLogger(MethodBase.GetCurrentMethod()!.DeclaringType);
        private const string LogHeader = "[SAS WEBRTC SOURCES]";
        public static readonly TimeSpan FollowInterval = TimeSpan.FromMilliseconds(500);
        private const float MoveThreshold = 0.05f;
        /// <summary>A turn of more than about 3° is sent (the cosine).</summary>
        private const float TurnThreshold = 0.9986f;

        private sealed class Tracked
        {
            public Guid Id;
            public string Room = "";
            public UUID Region;
            public string Name = "";
            public Owner Owner;
            public JsonObject Settings = new();
            public (Vector3 Left, Vector3? Right)? Sent;
            /// <summary>The facing last sent, when it turns with the prim.</summary>
            public Vector3? SentFacing;
            /// <summary>Its shape is not everywhere, so the way it faces matters (servers before 0.10.0 have no shapes).</summary>
            public bool Shaped;
        }

        /// <summary>
        /// Whose a source is, kept in the server's owner field: "PRIM-UUID", then " fixed" (does not follow the prim),
        /// " width=N" (stereo, following), " notecard" (made by the room's notecard) and " aimed" (its direction was
        /// given, so it does not turn with the prim) as they apply.
        /// </summary>
        internal readonly record struct Owner(UUID Part, bool Fixed, double Width, bool Notecard, bool Aimed = false)
        {
            public override string ToString() =>
                $"{Part}{(Fixed ? " fixed" : "")}{(Width > 0 ? $" width={Width.ToString("0.###", CultureInfo.InvariantCulture)}" : "")}" +
                $"{(Notecard ? " notecard" : "")}{(Aimed ? " aimed" : "")}";

            public static Owner? Parse(string? text)
            {
                var words = (text ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (words.Length == 0 || !UUID.TryParse(words[0], out var part))
                {
                    return null;
                }
                var width = words.Skip(1).Where(w => w.StartsWith("width=", StringComparison.Ordinal))
                    .Select(w => double.TryParse(w[6..], NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : 0).FirstOrDefault();
                return new Owner(part, words.Contains("fixed"), width, words.Contains("notecard"), words.Contains("aimed"));
            }
        }

        private static readonly object Lock = new();
        private static readonly Dictionary<Guid, Tracked> Sources = [];
        private static int _following;

        public static IReadOnlyList<string> NamesOf(UUID part)
        {
            lock (Lock)
            {
                return Sources.Values.Where(t => t.Owner.Part == part).Select(t => t.Name).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
            }
        }

        private static Tracked? Of(UUID part, string name)
        {
            lock (Lock)
            {
                return Sources.Values.FirstOrDefault(t => t.Owner.Part == part && t.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            }
        }

        public static void Forget(UUID region)
        {
            lock (Lock)
            {
                foreach (var id in Sources.Values.Where(t => t.Region == region).Select(t => t.Id).ToList())
                {
                    Sources.Remove(id);
                }
            }
        }

        private static void Track(Scene scene, string room, JsonObject source, Owner owner)
        {
            if (!Guid.TryParse((string?)source["id"], out var id))
            {
                return;
            }
            var tracked = new Tracked
            {
                Id = id, Room = room, Region = scene.RegionInfo.RegionID, Name = (string?)source["name"] ?? "", Owner = owner,
                Settings = new JsonObject
                {
                    ["url"] = (string?)source["url"], ["volume"] = (double?)source["volume"] ?? 1,
                    ["loop"] = (bool?)source["loop"] ?? false, ["playing"] = (bool?)source["playing"] ?? true,
                    ["shape"] = (string?)source["shape"], ["cone"] = source["cone"]?.DeepClone(), ["range"] = (double?)source["range"],
                    ["toeIn"] = (double?)source["toeIn"] ?? 0,
                    ["direction"] = source["direction"]?.DeepClone(),
                },
                Shaped = (string?)source["shape"] is { } shape && shape != "everywhere",
                SentFacing = Facing(source["direction"]),
            };
            if (Place(scene, source["position"]) is { } left)
            {
                tracked.Sent = (left, Place(scene, source["rightPosition"]));
            }
            lock (Lock)
            {
                Sources[id] = tracked;
            }
        }

        // ---------------------------------------------------------------------------------------------- set / remove

        /// <summary>Adds or changes the prim's source; "" or why not.</summary>
        /// <param name="mustExist">Only change one there is (play, pause).</param>
        public static string Set(Scene scene, SceneObjectPart part, string name, SourceSettings settings, bool fromNotecard, bool mustExist = false)
        {
            name = name.Trim();
            var result = TrySet(scene, part, name, settings, fromNotecard, mustExist);
            if (result.Length > 0)
            {
                Log.Info($"{LogHeader} Refused source '{name}' from {part.Name} ({part.UUID}, owner {SasRoomScripts.OwnerName(scene, part.OwnerID)}) " +
                    $"in {scene.RegionInfo.RegionName}: {result}");
            }
            return result;
        }

        private static string TrySet(Scene scene, SceneObjectPart part, string name, SourceSettings settings, bool fromNotecard, bool mustExist)
        {
            if (SasVoiceService.Current is not { } service)
            {
                return "SpatialAudioServer voice is not configured on this simulator";
            }
            if (name.Length == 0)
            {
                return "a source needs a name";
            }
            if (part.ParentGroup.IsAttachment)
            {
                return "the object must be rezzed in-world, not worn";
            }
            if (settings.Right is not null && settings.Position is null)
            {
                return "right needs a position too (position is then the left side's place)";
            }
            var (roomId, roomName, parcelRoom) = SasRoomScripts.RoomOf(scene, part);
            if (SasRoomScripts.MayChange(scene, part, parcelRoom) is { } refused)
            {
                return refused;
            }
            try
            {
                service.EnsureSpatialRoom(roomId, roomName, scene);
                var tracked = Of(part.UUID, name);
                JsonObject? existing = null;
                if (tracked is null || tracked.Room != roomId)
                {
                    existing = service.Client.Sources(roomId).OfType<JsonObject>()
                        .FirstOrDefault(s => string.Equals((string?)s["name"], name, StringComparison.OrdinalIgnoreCase));
                    if (existing is not null && Owner.Parse((string?)existing["owner"])?.Part != part.UUID)
                    {
                        return $"the voice room already has an audio source named '{(string?)existing["name"]}' " +
                            $"({Whose(existing)}): choose another name";
                    }
                }
                if (tracked is not null && tracked.Room != roomId)
                {
                    // Made in the room the prim was in before: the follow timer moves it; change it there.
                    roomId = tracked.Room;
                    existing = null;
                }

                var was = tracked?.Owner ?? (existing is not null ? Owner.Parse((string?)existing["owner"]) : null);
                if (was is null && mustExist)
                {
                    return $"this object has no audio source named '{name}'";
                }
                var owner = new Owner(part.UUID,
                    settings.Position is not null || (!settings.Follow && was?.Fixed == true),
                    settings.Width ?? (settings.Right is not null ? 0 : was?.Width ?? 0),
                    fromNotecard || was?.Notecard == true,
                    settings.Direction is { } aim ? aim != Vector3.Zero : was?.Aimed == true);
                var body = new JsonObject { ["owner"] = owner.ToString() };
                if (settings.Url is not null)
                {
                    body["url"] = settings.Url;
                }
                if (settings.Volume is { } volume)
                {
                    body["volume"] = volume;
                }
                if (settings.Loop is { } loop)
                {
                    body["loop"] = loop;
                }
                if (settings.Playing is { } playing)
                {
                    body["playing"] = playing;
                }
                if (settings.Restart)
                {
                    body["restart"] = true;
                }
                if (settings.Shape is { } shape)
                {
                    body["shape"] = shape;
                }
                if (settings.Cone is { } cone)
                {
                    body["cone"] = new JsonObject { ["inner"] = cone[0], ["outer"] = cone[1], ["outerGain"] = cone[2], ["outerCutoff"] = cone[3] };
                }
                if (settings.Range is { } range)
                {
                    body["range"] = range;
                }
                if (settings.ToeIn is { } toeIn)
                {
                    body["toeIn"] = toeIn;
                }
                // The way it faces: as given, or the prim's forward axis (sent always: harmless while it sounds the same all round).
                body["direction"] = Vector(owner.Aimed ? settings.Direction ?? Facing(tracked?.Settings["direction"]) ?? ForwardOf(part) : ForwardOf(part));
                (Vector3 Left, Vector3? Right)? place = null;
                if (!owner.Fixed && (was is null || settings.Follow || settings.Width is not null || was.Value.Fixed))
                {
                    place = Following(part, owner.Width);
                }
                else if (settings.Position is { } position)
                {
                    place = settings.Right is { } right ? (position, right)
                        : owner.Width > 0 ? Sides(position, part.GetWorldRotation(), owner.Width)
                        : (position, null);
                }
                else if (settings.Width is not null && tracked?.Sent is { } sent)
                {
                    // A fixed source made stereo (or mono) where it is.
                    var middle = sent.Right is { } r ? (sent.Left + r) / 2 : sent.Left;
                    place = owner.Width > 0 ? Sides(middle, part.GetWorldRotation(), owner.Width) : (middle, null);
                }
                if (place is { } p)
                {
                    body["position"] = Point(scene, p.Left);
                    if (p.Right is { } r)
                    {
                        body["rightPosition"] = Point(scene, r);
                    }
                    else if (was is not null)
                    {
                        body["stereo"] = false;
                    }
                }

                JsonObject source;
                var id = tracked?.Id ?? (Guid.TryParse((string?)existing?["id"], out var g) ? g : (Guid?)null);
                if (id is { } sourceId)
                {
                    source = service.Client.UpdateSource(roomId, sourceId, body);
                }
                else
                {
                    if (settings.Url is null)
                    {
                        return "a new source needs a url (\"url\", \"file:NAME\")";
                    }
                    body["name"] = name;
                    body["playing"] ??= true;
                    source = service.Client.AddSource(roomId, body);
                    Log.Info($"{LogHeader} Source '{name}' ({settings.Url}) added to {roomName} by {part.Name} ({part.UUID}, " +
                        $"owner {SasRoomScripts.OwnerName(scene, part.OwnerID)}){(owner.Fixed ? "" : ", following it")}");
                }
                Track(scene, roomId, source, owner);
                return string.Empty;
            }
            catch (SasException e)
            {
                return Message(e);
            }
        }

        public static string Remove(Scene scene, SceneObjectPart part, string name)
        {
            if (SasVoiceService.Current is not { } service)
            {
                return "SpatialAudioServer voice is not configured on this simulator";
            }
            var tracked = Of(part.UUID, name.Trim());
            if (tracked is null)
            {
                return $"this object has no audio source named '{name.Trim()}'";
            }
            try
            {
                service.Client.RemoveSource(tracked.Room, tracked.Id);
            }
            catch (SasException e)
            {
                return Message(e);
            }
            lock (Lock)
            {
                Sources.Remove(tracked.Id);
            }
            return string.Empty;
        }

        /// <summary>Removes the sources of these prims (their object has gone).</summary>
        public static void RemoveOf(IReadOnlySet<UUID> parts, string why)
        {
            List<Tracked> gone;
            lock (Lock)
            {
                gone = Sources.Values.Where(t => parts.Contains(t.Owner.Part)).ToList();
                foreach (var t in gone)
                {
                    Sources.Remove(t.Id);
                }
            }
            foreach (var t in gone)
            {
                Drop(t.Room, t.Id, t.Name, why);
            }
        }

        private static void Drop(string room, Guid id, string name, string why)
        {
            try
            {
                SasVoiceService.Current?.Client.RemoveSource(room, id);
                Log.Info($"{LogHeader} Removed source '{name}' from {room}: {why}");
            }
            catch (SasException e)
            {
                Log.Warn($"{LogHeader} Could not remove source '{name}' from {room} ({why}): {e.Message}");
            }
        }

        // ------------------------------------------------------------------------------------------------------- get

        public static (object[]? Source, string? Error) Get(Scene scene, SceneObjectPart part, string name)
        {
            if (SasVoiceService.Current is not { } service)
            {
                return (null, "SpatialAudioServer voice is not configured on this simulator");
            }
            if (Of(part.UUID, name.Trim()) is not { } tracked)
            {
                return (null, null);
            }
            JsonObject source;
            try
            {
                source = service.Client.Sources(tracked.Room).OfType<JsonObject>().FirstOrDefault(s => (string?)s["id"] == tracked.Id.ToString())!;
            }
            catch (SasException e)
            {
                return (null, Message(e));
            }
            if (source is null)
            {
                // Removed on the server (the admin pages, say).
                lock (Lock)
                {
                    Sources.Remove(tracked.Id);
                }
                return (null, null);
            }
            var list = new List<object>
            {
                "name", (string?)source["name"] ?? "", "url", (string?)source["url"] ?? "", "status", (string?)source["status"] ?? "",
                "volume", (float)((double?)source["volume"] ?? 1), "loop", (bool?)source["loop"] == true ? 1 : 0,
                "playing", (bool?)source["playing"] == true ? 1 : 0, "follow", tracked.Owner.Fixed ? 0 : 1,
                "stereo", (float)(source["rightPosition"] is null ? 0 : tracked.Owner.Width > 0 ? tracked.Owner.Width
                    : Place(scene, source["position"]) is { } l && Place(scene, source["rightPosition"]) is { } r ? Vector3.Distance(l, r) : 0),
                "position", Place(scene, source["position"]) ?? Vector3.Zero,
            };
            if (Place(scene, source["rightPosition"]) is { } right)
            {
                list.AddRange(["right", right]);
            }
            list.AddRange(["shape", (string?)source["shape"] ?? "everywhere", "direction", Facing(source["direction"]) ?? Vector3.UnitX,
                "range", (float)((double?)source["range"] ?? 0), "toein", (float)((double?)source["toeIn"] ?? 0)]);
            if ((string?)source["shape"] == "custom" && source["cone"] is JsonObject c)
            {
                list.AddRange(["cone", string.Create(CultureInfo.InvariantCulture,
                    $"{(double?)c["inner"]} {(double?)c["outer"]} {(double?)c["outerGain"]} {(double?)c["outerCutoff"]}")]);
            }
            list.AddRange(["aimed", tracked.Owner.Aimed ? 1 : 0]);
            if ((double?)source["positionSeconds"] is { } seconds)
            {
                list.AddRange(["seconds", (float)seconds]);
            }
            if ((double?)source["durationSeconds"] is { } duration)
            {
                list.AddRange(["duration", (float)duration]);
            }
            return ([.. list], null);
        }

        // -------------------------------------------------------------------------------------------------- notecard

        /// <summary>
        /// Applies a notecard's source lines (name to its key/value lines). <paramref name="whole"/>: the notecard
        /// describes all of the object's notecard sources, so those it does not name are removed. "" or why not.
        /// </summary>
        public static string FromNotecard(Scene scene, SceneObjectPart part, IReadOnlyDictionary<string, SourceSettings> sources, bool whole)
        {
            var problems = new List<string>();
            foreach (var (name, settings) in sources)
            {
                if (Set(scene, part, name, settings, fromNotecard: true) is { Length: > 0 } error)
                {
                    problems.Add($"source {name}: {error}");
                }
            }
            if (whole)
            {
                List<Tracked> unnamed;
                lock (Lock)
                {
                    unnamed = Sources.Values.Where(t => t.Owner.Part == part.UUID && t.Owner.Notecard
                        && !sources.Keys.Any(n => n.Equals(t.Name, StringComparison.OrdinalIgnoreCase))).ToList();
                }
                foreach (var t in unnamed)
                {
                    Remove(scene, part, t.Name);
                }
            }
            return string.Join("; ", problems);
        }

        /// <summary>The prim's sources as notecard lines.</summary>
        public static void AppendLines(StringBuilder text, Scene scene, SceneObjectPart part)
        {
            var names = NamesOf(part.UUID);
            text.Append("# Audio sources this object plays into the room: source.NAME.KEY = value, keys ")
                .Append(string.Join(", ", SourceSettings.Keys.Where(k => k != "restart"))).Append(".\n")
                .Append("# Without a position a source follows the object; stereo = width in metres. Without a direction it faces the\n")
                .Append("# object's forward axis; shape = everywhere, speaker, tight-speaker, horn or custom (with cone = INNER OUTER LEVEL CUTOFF).\n");
            foreach (var name in names)
            {
                if (Get(scene, part, name) is not ({ } list, null))
                {
                    continue;
                }
                var values = new Dictionary<string, object>();
                for (var i = 0; i + 1 < list.Length; i += 2)
                {
                    values[(string)list[i]] = list[i + 1];
                }
                var prefix = $"source.{name}.";
                text.Append(prefix).Append("url = ").Append(values["url"]).Append('\n')
                    .Append(prefix).Append("volume = ").Append(((float)values["volume"]).ToString("0.###", CultureInfo.InvariantCulture)).Append('\n')
                    .Append(prefix).Append("loop = ").Append((int)values["loop"] != 0 ? "true" : "false").Append('\n')
                    .Append(prefix).Append("playing = ").Append((int)values["playing"] != 0 ? "true" : "false").Append('\n');
                if ((int)values["follow"] == 0)
                {
                    text.Append(prefix).Append("position = ").Append(Format((Vector3)values["position"])).Append('\n');
                    if (values.TryGetValue("right", out var right))
                    {
                        text.Append(prefix).Append("right = ").Append(Format((Vector3)right)).Append('\n');
                    }
                }
                else if ((float)values["stereo"] > 0)
                {
                    text.Append(prefix).Append("stereo = ").Append(((float)values["stereo"]).ToString("0.###", CultureInfo.InvariantCulture)).Append('\n');
                }
                if ((string)values["shape"] != "everywhere")
                {
                    text.Append(prefix).Append("shape = ").Append(values["shape"]).Append('\n');
                }
                if (values.TryGetValue("cone", out var cone))
                {
                    text.Append(prefix).Append("cone = ").Append(cone).Append('\n');
                }
                if ((int)values["aimed"] != 0)
                {
                    text.Append(prefix).Append("direction = ").Append(Format((Vector3)values["direction"])).Append('\n');
                }
                if ((float)values["toein"] != 0)
                {
                    text.Append(prefix).Append("toein = ").Append(((float)values["toein"]).ToString("0.###", CultureInfo.InvariantCulture)).Append('\n');
                }
                if ((float)values["range"] > 0)
                {
                    text.Append(prefix).Append("range = ").Append(((float)values["range"]).ToString("0.###", CultureInfo.InvariantCulture)).Append('\n');
                }
            }
        }

        private static string Format(Vector3 v) =>
            string.Create(CultureInfo.InvariantCulture, $"{v.X:0.##}, {v.Y:0.##}, {v.Z:0.##}");

        // ----------------------------------------------------------------------------------------- follow and sweep

        /// <summary>Timer: sends the places of sources whose prims have moved, and moves sources to the room their prim is now in.</summary>
        public static void Follow()
        {
            if (SasVoiceService.Current is not { } service || Interlocked.Exchange(ref _following, 1) != 0)
            {
                return;
            }
            try
            {
                List<Tracked> all;
                lock (Lock)
                {
                    all = [.. Sources.Values];
                }
                var byRoom = new Dictionary<string, List<(Tracked T, Vector3 Left, Vector3? Right, Vector3? Facing, SasPose L, SasPose? R)>>();
                foreach (var t in all)
                {
                    if (!SceneManager.Instance.TryGetScene(t.Region, out var scene))
                    {
                        continue;
                    }
                    if (scene.GetSceneObjectPart(t.Owner.Part) is not { } part || part.ParentGroup.IsDeleted || part.ParentGroup.IsAttachment)
                    {
                        lock (Lock)
                        {
                            Sources.Remove(t.Id);
                        }
                        Drop(t.Room, t.Id, t.Name, "its object is no longer in the region");
                        continue;
                    }
                    var (room, _, _) = SasRoomScripts.RoomOf(scene, part);
                    if (!string.Equals(room, t.Room, StringComparison.OrdinalIgnoreCase))
                    {
                        if (!t.Owner.Fixed)
                        {
                            Rehome(scene, part, t);
                        }
                        continue;
                    }
                    // The way it faces, if it turns with the prim and its shape makes that matter.
                    Vector3? facing = null;
                    if (t.Shaped && !t.Owner.Aimed)
                    {
                        var forward = ForwardOf(part);
                        if (t.SentFacing is not { } was || Vector3.Dot(was, forward) < TurnThreshold)
                        {
                            facing = forward;
                        }
                    }
                    (Vector3 Left, Vector3? Right) place;
                    if (t.Owner.Fixed)
                    {
                        if (facing is null || t.Sent is not { } at)
                        {
                            continue;
                        }
                        place = at; // turned where it is: its place goes too, as servers before 0.10.0 need one
                    }
                    else
                    {
                        place = Following(part, t.Owner.Width);
                        if (facing is null && t.Sent is { } sent && Vector3.Distance(sent.Left, place.Left) < MoveThreshold
                            && (place.Right is null || sent.Right is { } r && Vector3.Distance(r, place.Right.Value) < MoveThreshold))
                        {
                            continue;
                        }
                    }
                    var (left, right) = place;
                    if (!byRoom.TryGetValue(t.Room, out var list))
                    {
                        byRoom[t.Room] = list = [];
                    }
                    list.Add((t, left, right, facing, Pose(scene, left), right is { } rr ? Pose(scene, rr) : null));
                }
                foreach (var (room, list) in byRoom)
                {
                    try
                    {
                        var unknown = service.Client.MoveSources(room, list.Select(e => (e.T.Id, e.L, e.R, e.Facing)).ToList());
                        foreach (var e in list)
                        {
                            e.T.Sent = (e.Left, e.Right);
                            e.T.SentFacing = e.Facing ?? e.T.SentFacing;
                        }
                        if (unknown.Count > 0)
                        {
                            // Removed on the server (the admin pages, say): no longer this module's to move.
                            lock (Lock)
                            {
                                foreach (var id in unknown)
                                {
                                    Sources.Remove(id);
                                }
                            }
                        }
                    }
                    catch (SasException e)
                    {
                        Log.Debug($"{LogHeader} Could not move sources in {room}: {e.Message}");
                    }
                }
            }
            catch (Exception e)
            {
                Log.Error($"{LogHeader} Following prims failed: {e}");
            }
            finally
            {
                Volatile.Write(ref _following, 0);
            }
        }

        /// <summary>The prim went to a parcel with another voice room: the source goes along if its owner may set that room.</summary>
        private static void Rehome(Scene scene, SceneObjectPart part, Tracked t)
        {
            lock (Lock)
            {
                Sources.Remove(t.Id);
            }
            Drop(t.Room, t.Id, t.Name, "its object moved to another voice room");
            var settings = new SourceSettings
            {
                Url = (string?)t.Settings["url"], Volume = (double?)t.Settings["volume"], Loop = (bool?)t.Settings["loop"],
                Playing = (bool?)t.Settings["playing"], Width = t.Owner.Width,
                Shape = (string?)t.Settings["shape"], Range = (double?)t.Settings["range"], ToeIn = (double?)t.Settings["toeIn"],
                Direction = t.Owner.Aimed ? Facing(t.Settings["direction"]) : null,
                Cone = t.Settings["cone"] is JsonObject c && (string?)t.Settings["shape"] == "custom"
                    ? [(double?)c["inner"] ?? 360, (double?)c["outer"] ?? 360, (double?)c["outerGain"] ?? 0, (double?)c["outerCutoff"] ?? 20000]
                    : null,
            };
            if (Set(scene, part, t.Name, settings, t.Owner.Notecard) is { Length: > 0 } error)
            {
                Debug(scene, part, $"Audio source '{t.Name}' stopped: {error}");
            }
        }

        /// <summary>
        /// After a region's objects are loaded: the server's sources made by prims that are no longer there are removed,
        /// the rest are followed again.
        /// </summary>
        public static void Sweep(Scene scene)
        {
            for (var attempt = 0; attempt < 10; attempt++)
            {
                if (SasVoiceService.Current is { } service)
                {
                    try
                    {
                        SweepOnce(scene, service);
                        return;
                    }
                    catch (SasException e) when (e.Status == 404)
                    {
                        return; // A server from before audio sources.
                    }
                    catch (SasException e)
                    {
                        Log.Debug($"{LogHeader} Could not check the audio sources of {scene.RegionInfo.RegionName} yet: {e.Message}");
                    }
                }
                Thread.Sleep(TimeSpan.FromSeconds(30));
            }
        }

        private static void SweepOnce(Scene scene, SasVoiceService service)
        {
            var region = scene.RegionInfo.RegionID.ToString();
            foreach (var room in service.Client.Rooms().OfType<JsonObject>())
            {
                if ((string?)room["externalId"] is not { } externalId
                    || !(externalId.Equals($"region:{region}", StringComparison.OrdinalIgnoreCase)
                        || externalId.StartsWith($"parcel:{region}:", StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }
                foreach (var source in service.Client.Sources(externalId).OfType<JsonObject>())
                {
                    if (Owner.Parse((string?)source["owner"]) is not { } owner)
                    {
                        continue; // Not made in-world (the admin pages, another program).
                    }
                    if (scene.GetSceneObjectPart(owner.Part) is not { } part || part.ParentGroup.IsAttachment)
                    {
                        if (Guid.TryParse((string?)source["id"], out var id))
                        {
                            Drop(externalId, id, (string?)source["name"] ?? "", "its object is no longer in the region");
                        }
                        continue;
                    }
                    Track(scene, externalId, source, owner);
                }
            }
        }

        // ------------------------------------------------------------------------------------------------ geometry

        /// <summary>Where a source following the prim is: at the prim, or its two sides along the prim's left (+Y).</summary>
        private static (Vector3 Left, Vector3? Right) Following(SceneObjectPart part, double width) =>
            width > 0 ? Sides(part.AbsolutePosition, part.GetWorldRotation(), width) : (part.AbsolutePosition, null);

        private static (Vector3 Left, Vector3? Right) Sides(Vector3 middle, Quaternion rotation, double width)
        {
            var half = new Vector3(0, (float)(width / 2), 0) * rotation;
            return (middle + half, middle - half);
        }

        /// <summary>The prim's forward axis (+X), the way a source faces unless given.</summary>
        private static Vector3 ForwardOf(SceneObjectPart part)
        {
            var forward = Vector3.UnitX * part.GetWorldRotation();
            return forward / forward.Length();
        }

        /// <summary>A direction from the server, normalised; null if none.</summary>
        private static Vector3? Facing(JsonNode? node) =>
            node is JsonObject d && (double?)d["x"] is { } x && (double?)d["y"] is { } y && (double?)d["z"] is { } z
                && new Vector3((float)x, (float)y, (float)z) is var v && v.LengthSquared() > 1e-12f
                ? v / v.Length()
                : null;

        private static JsonObject Vector(Vector3 v) => new() { ["x"] = v.X, ["y"] = v.Y, ["z"] = v.Z };

        private static SasPose Pose(Scene scene, Vector3 p) =>
            new(scene.RegionInfo.WorldLocX + p.X, scene.RegionInfo.WorldLocY + p.Y, p.Z, 0, 0, 0, 1);

        private static JsonObject Point(Scene scene, Vector3 p) => SasClient.Point(Pose(scene, p));

        /// <summary>A place from the server (grid-wide) in region coordinates.</summary>
        private static Vector3? Place(Scene scene, JsonNode? node) =>
            node is JsonObject p && (double?)p["x"] is { } x && (double?)p["y"] is { } y && (double?)p["z"] is { } z
                ? new Vector3((float)(x - scene.RegionInfo.WorldLocX), (float)(y - scene.RegionInfo.WorldLocY), (float)z)
                : null;

        // ---------------------------------------------------------------------------------------------------- words

        private static string Whose(JsonObject source)
        {
            if (Owner.Parse((string?)source["owner"]) is { } owner)
            {
                foreach (var scene in SceneManager.Instance.Scenes)
                {
                    if (scene.GetSceneObjectPart(owner.Part) is { } part)
                    {
                        return $"from object '{part.Name}'";
                    }
                }
            }
            return "added on the server";
        }

        private static string Message(SasException e) =>
            e.Status == 404 && e.Message.EndsWith(": 404 ", StringComparison.Ordinal)
                ? "the SpatialAudioServer is too old for audio sources (needs 0.10.0 or later)"
                : $"SpatialAudioServer: {e.Message}";

        public static void Debug(Scene scene, SceneObjectPart part, string message) =>
            scene.SimChat(Util.UTF8.GetBytes(message), ChatTypeEnum.DebugChannel, 0x7FFFFFFF, part.AbsolutePosition, part.Name, part.UUID, false);
    }
}
