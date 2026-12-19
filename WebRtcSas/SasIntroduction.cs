// os-webrtc-sas: WebRTC voice for OpenSimulator using SpatialAudioServer.
// This Source Code Form is subject to the terms of the Mozilla Public License, v. 2.0.

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using log4net;
using Mono.Addins;
using Nini.Config;
using OpenSim.Framework;
using OpenSim.Region.Framework.Interfaces;
using OpenSim.Region.Framework.Scenes;

namespace osWebRtcSas
{
    /// <summary>
    /// Tells SpatialAudioServer which simulator this is (its name, grid, regions and versions) when the regions are up and
    /// about once a minute after that, and when it stops: the server's admin page shows its simulators, and warns of one
    /// that goes quiet. Servers before 0.9.0 do not know this; everything else works with them as before.
    /// </summary>
    [Extension(Path = "/OpenSim/RegionModules", NodeName = "RegionModule", Id = "SasIntroductionModule")]
    public class SasIntroductionModule : ISharedRegionModule
    {
        private static readonly ILog Log = LogManager.GetLogger(MethodBase.GetCurrentMethod()!.DeclaringType);
        private const string LogHeader = "[SAS WEBRTC VOICE]";

        /// <summary>The most regions the server takes.</summary>
        private const int MaxRegions = 256;

        private static readonly TimeSpan Settle = TimeSpan.FromSeconds(5), Usual = TimeSpan.FromMinutes(1),
            RequestTimeout = TimeSpan.FromSeconds(5), SignOffTimeout = TimeSpan.FromSeconds(2);

        /// <summary>The server may be updated while this simulator runs.</summary>
        private static readonly TimeSpan OlderServerRetry = TimeSpan.FromMinutes(10);

        private readonly object _sending = new();
        private Timer? _timer;
        private string _configuredName = string.Empty;
        private uint _port;
        private SasSimulatorId? _id;
        private int _regionsBefore = -1;
        private volatile bool _closed;
        private bool _introduced;
        private string? _saidInLog;

        public string Name => "SasIntroductionModule";

        public Type? ReplaceableInterface => null;

        public void Initialise(IConfigSource source)
        {
            _configuredName = source.Configs["SasWebRtcVoice"]?.GetString("SimulatorName", string.Empty).Trim() ?? string.Empty;
            _port = (uint)(source.Configs["Network"]?.GetInt("http_listener_port", (int)ConfigSettings.DefaultRegionHttpPort)
                ?? (int)ConfigSettings.DefaultRegionHttpPort);
        }

        public void PostInitialise()
        {
        }

        public void AddRegion(Scene scene)
        {
        }

        public void RemoveRegion(Scene scene)
        {
        }

        /// <summary>On a timer from here on: the start-up never waits for the server.</summary>
        public void RegionLoaded(Scene scene)
        {
            if (SasVoiceService.Current is not null && _timer is null && !_closed)
            {
                _timer = new Timer(_ => Run(), null, Settle, Timeout.InfiniteTimeSpan);
            }
        }

        /// <summary>The simulator is stopping.</summary>
        public void Close()
        {
            _closed = true;
            _timer?.Dispose();
            // An introduction on its way must arrive before this; but a server that does not answer must not hold up the shutdown.
            if (!Monitor.TryEnter(_sending, SignOffTimeout))
            {
                return;
            }
            try
            {
                if (_introduced && _id is not null && SasVoiceService.Current is { } service)
                {
                    _introduced = false;
                    service.Client.SignOff(_id.Id, SignOffTimeout);
                }
            }
            catch (SasException e)
            {
                Log.Debug($"{LogHeader} Could not tell the server that this simulator stops: {e.Message}");
            }
            finally
            {
                Monitor.Exit(_sending);
            }
        }

        private void Run()
        {
            var next = Usual;
            try
            {
                lock (_sending)
                {
                    if (!_closed)
                    {
                        next = Introduce();
                    }
                }
            }
            catch (Exception e)
            {
                Say(e.Message, $"Could not introduce this simulator to the server: {e}");
            }
            try
            {
                _timer?.Change(next, Timeout.InfiniteTimeSpan);
            }
            catch (ObjectDisposedException)
            {
                // Closed meanwhile.
            }
        }

        /// <summary>Returns when to do it again.</summary>
        private TimeSpan Introduce()
        {
            if (SasVoiceService.Current is not { } service)
            {
                return Usual;
            }
            var scenes = SceneManager.Instance.Scenes;
            if (_id is null)
            {
                // Regions start one after the other: wait until there are no more.
                if (scenes.Count == 0 || scenes.Count != _regionsBefore)
                {
                    _regionsBefore = scenes.Count;
                    return Settle;
                }
                _id = new SasSimulatorId(_port);
            }
            _id.Keep(scenes.Select(s => s.RegionInfo.RegionID.Guid));
            service.Client.ClientId = _id.Id;
            try
            {
                var seconds = service.Client.Introduce(_id.Id, Introduction(scenes), RequestTimeout);
                if (!_introduced || _saidInLog is not null)
                {
                    Log.Info($"{LogHeader} Introduced this simulator to the server");
                }
                _introduced = true;
                _saidInLog = null;
                return TimeSpan.FromSeconds(Math.Clamp(seconds, 10, 3600));
            }
            catch (SasException e) when (e.Status is 404 or 405)
            {
                Say("older server", "This SpatialAudioServer is older than 0.9.0, so its admin page cannot show this simulator by name; voice is not affected");
                return OlderServerRetry;
            }
            catch (SasException e)
            {
                Say($"{e.Status}", $"Could not introduce this simulator to the server: {e.Message}");
                return Usual;
            }
        }

        /// <summary>In the log once, not every minute.</summary>
        private void Say(string what, string message)
        {
            if (_saidInLog != what)
            {
                _saidInLog = what;
                Log.Warn($"{LogHeader} {message}");
            }
        }

        private JsonObject Introduction(List<Scene> scenes)
        {
            var regions = scenes.Select(s => s.RegionInfo).OrderBy(r => r.RegionName, StringComparer.OrdinalIgnoreCase).ToList();
            var list = new JsonArray();
            foreach (var r in regions.Take(MaxRegions))
            {
                list.Add(new JsonObject
                {
                    ["id"] = r.RegionID.ToString(), ["name"] = Named(r),
                    ["x"] = r.WorldLocX, ["y"] = r.WorldLocY, ["sizeX"] = r.RegionSizeX, ["sizeY"] = r.RegionSizeY,
                });
            }
            var introduction = new JsonObject
            {
                ["type"] = "OpenSim",
                ["name"] = Short(_configuredName.Length > 0 ? _configuredName
                    : regions.Count == 0 ? "No regions"
                    : regions.Count == 1 ? Named(regions[0]) : $"{Named(regions[0])} + {regions.Count - 1} more"),
                ["versions"] = new JsonObject
                {
                    [SasVersion.Name] = SasVersion.Version,
                    ["OpenSim"] = Short(global::OpenSim.VersionInfo.Version.Replace("OpenSim", string.Empty).Trim()),
                },
                ["regions"] = list,
            };
            if (scenes.Select(s => s.SceneGridInfo?.GridName).FirstOrDefault(IsGridName) is { } grid)
            {
                introduction["grid"] = Short(grid);
            }
            return introduction;
        }

        /// <summary>Not what OpenSim makes up when the grid's name is not configured.</summary>
        private static bool IsGridName(string? name) => !string.IsNullOrWhiteSpace(name) && name != "Another bad configured grid";

        private static string Named(RegionInfo region) =>
            string.IsNullOrWhiteSpace(region.RegionName) ? region.RegionID.ToString() : Short(region.RegionName);

        private static string Short(string text) => text.Length <= 200 ? text : text[..200];
    }

    /// <summary>
    /// A lasting id for this simulator, kept in a file where OpenSim runs (bin): <c>SasSimulatorId-{port}.json</c>, as
    /// simulators may share a folder but not a port. The file also says which regions it was for, and where. With neither a
    /// region nor the place in common, the folder was copied to make another simulator, and that one gets an id of its own.
    /// </summary>
    internal sealed class SasSimulatorId
    {
        private static readonly ILog Log = LogManager.GetLogger(MethodBase.GetCurrentMethod()!.DeclaringType);
        private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

        private sealed record Stored(string Id, string Place, List<Guid> Regions);

        private readonly string _file;
        private Stored? _stored;
        private bool _cannotWrite;

        public SasSimulatorId(uint port)
        {
            _file = Path.GetFullPath(Path.Combine(Util.dataDir(), $"SasSimulatorId-{port}.json"));
        }

        public string Id => _stored?.Id ?? throw new InvalidOperationException("Keep() first.");

        /// <summary>Finds or makes the id, and notes the regions when they changed.</summary>
        public void Keep(IEnumerable<Guid> regionIds)
        {
            var regions = regionIds.Order().ToList();
            var place = $"{Environment.MachineName} {Path.GetDirectoryName(_file)}";
            var before = _stored ?? Read();
            if (before is not null && _stored is null && before.Place != place && !before.Regions.Intersect(regions).Any())
            {
                before = null; // a copy
            }
            // A simulator that has no regions for a moment is still the one it was.
            var now = new Stored(before?.Id ?? Guid.NewGuid().ToString(), place, regions.Count > 0 ? regions : before?.Regions ?? []);
            if (before is not null && before.Place == now.Place && before.Regions.SequenceEqual(now.Regions))
            {
                _stored = before;
                return;
            }
            _stored = now;
            if (_cannotWrite)
            {
                return;
            }
            try
            {
                File.WriteAllText(_file, JsonSerializer.Serialize(now, Indented));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                _cannotWrite = true;
                if (before is null && regions.Count > 0)
                {
                    _stored = now with { Id = regions[0].ToString() }; // the same again after a restart, as long as it has this region
                }
                Log.Warn($"[SAS WEBRTC VOICE] Cannot write {_file} ({e.Message}): SpatialAudioServer may take this simulator for another one after its regions change");
            }
        }

        private Stored? Read()
        {
            try
            {
                return JsonSerializer.Deserialize<Stored>(File.ReadAllText(_file)) is { Id.Length: > 0 and <= 100, Regions: not null } stored ? stored : null;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
            {
                return null; // the first start, or damaged
            }
        }
    }
}
