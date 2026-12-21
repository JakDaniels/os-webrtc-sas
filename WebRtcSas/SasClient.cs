// os-webrtc-sas: WebRTC voice for OpenSimulator using SpatialAudioServer.
// This Source Code Form is subject to the terms of the Mozilla Public License, v. 2.0.

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using OpenMetaverse;
using System.Threading.Tasks;

namespace osWebRtcSas
{
    /// <summary>A position and rotation in SpatialAudioServer's form (global coordinates, metres; quaternion).</summary>
    public readonly record struct SasPose(double X, double Y, double Z, double Qx, double Qy, double Qz, double Qw);

    /// <summary>
    /// How a new room sounds: the distance curve, the mix engine and the acoustics; null = the server's default.
    /// </summary>
    public sealed record RoomSettings(string? SpatialProfile, string? Engine, string? Acoustics)
    {
        public static readonly RoomSettings ServerDefaults = new(null, null, null);
    }

    /// <summary>A failed request to SpatialAudioServer, with its HTTP status (0 when the server could not be reached).</summary>
    public sealed class SasException(int status, string message) : Exception(message)
    {
        public int Status { get; } = status;
    }

    /// <summary>
    /// Blocking client for SpatialAudioServer's control API (API key) and signalling endpoints (join and session
    /// tokens). OpenSim's capability handlers are synchronous, so this uses HttpClient.Send rather than blocking on
    /// async calls (which can deadlock or starve a busy thread pool).
    /// </summary>
    public sealed class SasClient : IDisposable
    {
        private readonly HttpClient _http;
        private string? _clientId;

        public SasClient(Uri server, string apiKey, TimeSpan timeout, bool acceptSelfSigned)
        {
            var handler = new HttpClientHandler();
            if (acceptSelfSigned)
            {
                handler.ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator;
            }
            _http = new HttpClient(handler) { BaseAddress = server, Timeout = timeout };
            _http.DefaultRequestHeaders.Add("X-Api-Key", apiKey);
            _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue(SasVersion.Name, SasVersion.Version));
            Server = server;
        }

        public Uri Server { get; }

        /// <summary>This simulator's lasting id, once known: with it the server knows whose requests these are.</summary>
        public string? ClientId
        {
            get => Volatile.Read(ref _clientId);
            set => Volatile.Write(ref _clientId, value);
        }

        /// <summary>Says which simulator this is (PUT /api/connections/{id}, servers from 0.9.0). Returns in how many seconds to do so again.</summary>
        public double Introduce(string id, JsonObject introduction, TimeSpan timeout) =>
            (double?)Send(HttpMethod.Put, $"api/connections/{Escape(id)}", introduction, null, timeout)?["secondsToNext"] ?? 60;

        /// <summary>Says that this simulator stops.</summary>
        public void SignOff(string id, TimeSpan timeout) => Send(HttpMethod.Post, $"api/connections/{Escape(id)}/stopped", null, null, timeout);

        /// <summary>GET /api/status, giving up after <paramref name="timeout"/> if that is shorter than the usual timeout.</summary>
        public JsonObject Status(TimeSpan? timeout = null) => Send(HttpMethod.Get, "api/status", null, null, timeout)!;

        /// <summary>GET /api/rooms: every room on the server.</summary>
        public JsonArray Rooms() => SendArray(HttpMethod.Get, "api/rooms");

        /// <summary>GET /api/rooms/by-external/{room}/participants: everyone in the room.</summary>
        public JsonArray Participants(string roomExternalId) =>
            SendArray(HttpMethod.Get, $"api/rooms/by-external/{Escape(roomExternalId)}/participants");

        /// <summary>
        /// Gets or creates the room with this external id (PUT /api/rooms/by-external/{id}). The settings only apply
        /// when it is created; the reply shows the room as it is.
        /// </summary>
        public JsonObject EnsureRoom(string externalId, string name, bool spatial, string clientPose, int maxParticipants, string inWorldAvatars,
            RoomSettings settings)
        {
            var body = new JsonObject
            {
                ["name"] = name, ["spatial"] = spatial, ["clientPose"] = clientPose, ["inWorldAvatars"] = inWorldAvatars,
            };
            if (settings.SpatialProfile is not null)
            {
                body["spatialProfile"] = settings.SpatialProfile;
            }
            if (settings.Engine is not null)
            {
                body["engine"] = settings.Engine;
            }
            if (settings.Acoustics is not null)
            {
                body["acoustics"] = settings.Acoustics;
            }
            if (maxParticipants > 0)
            {
                body["maxParticipants"] = maxParticipants;
            }
            return Send(HttpMethod.Put, $"api/rooms/by-external/{Escape(externalId)}", body, null)!;
        }

        /// <summary>Tells the server these viewer keys (NPCs, guests) have gone, so viewers that missed it drop them.</summary>
        public void ViewersGone(string roomExternalId, IReadOnlyList<Guid> keys)
        {
            var list = new JsonArray();
            foreach (var key in keys)
            {
                list.Add(key.ToString());
            }
            Send(HttpMethod.Post, $"api/rooms/by-external/{Escape(roomExternalId)}/viewers-gone", new JsonObject { ["keys"] = list }, null);
        }

        /// <summary>Changes a room (PATCH /api/rooms/by-external/{id}): acoustics, metadata (merged by key), in-world avatars.</summary>
        public JsonObject UpdateRoom(string externalId, JsonObject changes) =>
            Send(HttpMethod.Patch, $"api/rooms/by-external/{Escape(externalId)}", changes, null)!;

        /// <summary>
        /// The room's acoustics (GET /api/rooms/by-external/{id}/acoustics): its preset, the acoustic parameters it sets,
        /// every value in effect, and what each parameter is (its notecard key is the element property).
        /// </summary>
        public JsonObject Acoustics(string externalId) =>
            Send(HttpMethod.Get, $"api/rooms/by-external/{Escape(externalId)}/acoustics", null, null)!;

        /// <summary>Sets whether this simulator shows the room's web users in-world (PATCH /api/rooms/by-external/{id}).</summary>
        public JsonObject UpdateRoom(string externalId, string inWorldAvatars) =>
            Send(HttpMethod.Patch, $"api/rooms/by-external/{Escape(externalId)}", new JsonObject { ["inWorldAvatars"] = inWorldAvatars }, null)!;

        /// <summary>Ties a participant to the NPC made for it (PATCH …/participants/{id} avatarId); viewers then know it by the NPC.</summary>
        public void SetAvatarId(string roomExternalId, Guid participantId, Guid avatarId) =>
            Send(HttpMethod.Patch, $"api/rooms/by-external/{Escape(roomExternalId)}/participants/{participantId}",
                new JsonObject { ["avatarId"] = avatarId.ToString() }, null);

        /// <summary>Adds (or, for the same avatar, replaces) a participant. Returns its id and one-time join token.</summary>
        public (Guid ParticipantId, string JoinToken) AddParticipant(string roomExternalId, string displayName, string agentId, SasPose? pose)
        {
            var body = new JsonObject { ["displayName"] = displayName, ["externalId"] = agentId };
            if (pose is { } p)
            {
                body["position"] = new JsonObject { ["x"] = p.X, ["y"] = p.Y, ["z"] = p.Z };
                body["orientation"] = new JsonObject { ["x"] = p.Qx, ["y"] = p.Qy, ["z"] = p.Qz, ["w"] = p.Qw };
            }
            var result = Send(HttpMethod.Post, $"api/rooms/by-external/{Escape(roomExternalId)}/participants", body, null)!;
            return (Guid.Parse((string)result["participantId"]!), (string)result["joinToken"]!);
        }

        /// <summary>
        /// Sets many avatars' poses in one room at once (POST /api/rooms/by-external/{room}/poses, by avatar UUID).
        /// Returns the avatar ids the server does not have in that room.
        /// </summary>
        public IReadOnlyList<string> UpdatePoses(string roomExternalId, IReadOnlyList<(string AgentId, SasPose Pose)> poses)
        {
            var list = new JsonArray();
            foreach (var (agentId, p) in poses)
            {
                list.Add(new JsonObject
                {
                    ["externalId"] = agentId,
                    ["position"] = new JsonObject { ["x"] = p.X, ["y"] = p.Y, ["z"] = p.Z },
                    ["orientation"] = new JsonObject { ["x"] = p.Qx, ["y"] = p.Qy, ["z"] = p.Qz, ["w"] = p.Qw },
                });
            }
            var result = Send(HttpMethod.Post, $"api/rooms/by-external/{Escape(roomExternalId)}/poses", new JsonObject { ["poses"] = list }, null);
            var unknown = new List<string>();
            if (result?["unknown"] is JsonArray ids)
            {
                foreach (var id in ids)
                {
                    if ((string?)id is { } s)
                    {
                        unknown.Add(s);
                    }
                }
            }
            return unknown;
        }

        /// <summary>
        /// Sets web or bot participants' positions in one room, keeping their orientations (the poses endpoint, by
        /// participant id): where their NPCs were moved in-world. Participants the server no longer has are ignored.
        /// </summary>
        public void UpdatePositions(string roomExternalId, IReadOnlyList<(Guid ParticipantId, SasPose Pose)> positions)
        {
            var list = new JsonArray();
            foreach (var (participantId, p) in positions)
            {
                list.Add(new JsonObject
                {
                    ["participantId"] = participantId.ToString(),
                    ["position"] = new JsonObject { ["x"] = p.X, ["y"] = p.Y, ["z"] = p.Z },
                });
            }
            Send(HttpMethod.Post, $"api/rooms/by-external/{Escape(roomExternalId)}/poses", new JsonObject { ["poses"] = list }, null);
        }

        /// <summary>Deletes a room (404 is not an error).</summary>
        public void DeleteRoom(string externalId)
        {
            try
            {
                Send(HttpMethod.Delete, $"api/rooms/by-external/{Escape(externalId)}", null, null);
            }
            catch (SasException e) when (e.Status == (int)HttpStatusCode.NotFound)
            {
            }
        }

        /// <summary>Removes a participant; true if it was there (404 is not an error: it may have gone already).</summary>
        public bool RemoveParticipant(string roomExternalId, Guid participantId)
        {
            try
            {
                Send(HttpMethod.Delete, $"api/rooms/by-external/{Escape(roomExternalId)}/participants/{participantId}", null, null);
                return true;
            }
            catch (SasException e) when (e.Status == (int)HttpStatusCode.NotFound)
            {
                return false;
            }
        }

        /// <summary>
        /// Sends the viewer's SDP offer with the join token and returns the answer, which carries all of the server's
        /// ICE candidates (trickle:false: a viewer has no way to receive more), and the session token for later calls.
        /// </summary>
        public (string AnswerSdp, string SessionToken) Offer(Guid participantId, string joinToken, string offerSdp)
        {
            var result = Send(HttpMethod.Post, $"signal/{participantId}/offer",
                new JsonObject { ["sdp"] = offerSdp, ["trickle"] = false }, joinToken)!;
            return ((string)result["sdp"]!, (string)result["sessionToken"]!);
        }

        /// <summary>Forwards the viewer's ICE candidates (and/or the end of them).</summary>
        public void SendCandidates(Guid participantId, string sessionToken, IReadOnlyList<(string Candidate, uint MLineIndex)> candidates, bool completed)
        {
            var list = new JsonArray();
            foreach (var (candidate, index) in candidates)
            {
                list.Add(new JsonObject { ["candidate"] = candidate, ["sdpMLineIndex"] = index });
            }
            var body = new JsonObject { ["candidates"] = list };
            if (completed)
            {
                body["completed"] = true;
            }
            Send(HttpMethod.Post, $"signal/{participantId}/ice", body, sessionToken);
        }

        /// <summary>GET /api/rooms/by-external/{room}/sources: the room's audio sources (servers from 0.10.0).</summary>
        public JsonArray Sources(string roomExternalId) =>
            SendArray(HttpMethod.Get, $"api/rooms/by-external/{Escape(roomExternalId)}/sources");

        /// <summary>POST /api/rooms/by-external/{room}/sources: adds an audio source; returns it as the server shows it.</summary>
        public JsonObject AddSource(string roomExternalId, JsonObject source) =>
            Send(HttpMethod.Post, $"api/rooms/by-external/{Escape(roomExternalId)}/sources", source, null)!;

        /// <summary>PATCH …/sources/{id}: changes only what <paramref name="changes"/> names.</summary>
        public JsonObject UpdateSource(string roomExternalId, Guid sourceId, JsonObject changes) =>
            Send(HttpMethod.Patch, $"api/rooms/by-external/{Escape(roomExternalId)}/sources/{sourceId}", changes, null)!;

        /// <summary>DELETE …/sources/{id}. False if the server no longer had it.</summary>
        public bool RemoveSource(string roomExternalId, Guid sourceId)
        {
            try
            {
                Send(HttpMethod.Delete, $"api/rooms/by-external/{Escape(roomExternalId)}/sources/{sourceId}", null, null);
                return true;
            }
            catch (SasException e) when (e.Status == 404)
            {
                return false;
            }
        }

        /// <summary>
        /// POST …/sources/positions: moves (and turns) several sources at once (right or direction null: leave it).
        /// Returns the ids the room does not have.
        /// </summary>
        public IReadOnlyList<Guid> MoveSources(string roomExternalId, IReadOnlyList<(Guid Id, SasPose Left, SasPose? Right, Vector3? Direction)> moves)
        {
            var list = new JsonArray();
            foreach (var (id, left, right, direction) in moves)
            {
                var move = new JsonObject { ["id"] = id.ToString(), ["position"] = Point(left) };
                if (right is { } r)
                {
                    move["rightPosition"] = Point(r);
                }
                if (direction is { } d)
                {
                    move["direction"] = new JsonObject { ["x"] = d.X, ["y"] = d.Y, ["z"] = d.Z };
                }
                list.Add(move);
            }
            var reply = Send(HttpMethod.Post, $"api/rooms/by-external/{Escape(roomExternalId)}/sources/positions",
                new JsonObject { ["sources"] = list }, null);
            return (reply?["unknown"] as JsonArray ?? []).Select(n => Guid.TryParse((string?)n, out var g) ? g : Guid.Empty)
                .Where(g => g != Guid.Empty).ToList();
        }

        /// <summary>A place in the API's form (x, y, z; the pose's rotation is not sent).</summary>
        public static JsonObject Point(SasPose p) => new() { ["x"] = p.X, ["y"] = p.Y, ["z"] = p.Z };

        public void Dispose() => _http.Dispose();

        private static string Escape(string segment) => Uri.EscapeDataString(segment);

        private JsonArray SendArray(HttpMethod method, string path) =>
            JsonNode.Parse(SendText(method, path, null, null)) as JsonArray ?? new JsonArray();

        /// <summary>Sends a request and returns the JSON object reply (null for an empty one). Throws <see cref="SasException"/>.</summary>
        private JsonObject? Send(HttpMethod method, string path, JsonObject? body, string? bearer, TimeSpan? timeout = null)
        {
            var text = SendText(method, path, body, bearer, timeout);
            return text.Length == 0 ? null : JsonNode.Parse(text) as JsonObject;
        }

        private string SendText(HttpMethod method, string path, JsonObject? body, string? bearer, TimeSpan? timeout = null)
        {
            using var cancel = timeout is { } limit ? new CancellationTokenSource(limit) : null;
            using var request = new HttpRequestMessage(method, path);
            if (body is not null)
            {
                request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
            }
            if (ClientId is { } id)
            {
                request.Headers.Add("X-Sas-Client", id);
            }
            if (bearer is not null)
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            }

            HttpResponseMessage response;
            try
            {
                response = _http.Send(request, cancel?.Token ?? CancellationToken.None);
            }
            catch (OperationCanceledException) when (cancel?.IsCancellationRequested == true)
            {
                throw new SasException(0, $"{method} {path}: no answer within {timeout!.Value.TotalSeconds:0.#} s");
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException or OperationCanceledException)
            {
                throw new SasException(0, $"{method} {path}: server not reachable ({e.Message})");
            }

            using (response)
            {
                using var reader = new System.IO.StreamReader(response.Content.ReadAsStream());
                var text = reader.ReadToEnd();
                if (!response.IsSuccessStatusCode)
                {
                    throw new SasException((int)response.StatusCode, $"{method} {path}: {(int)response.StatusCode} {ProblemText(text)}");
                }
                return text;
            }
        }

        /// <summary>
        /// The detail (or title) of an RFC 9457 problem reply, with its field errors ("acousticParameters.reverb-decay:
        /// must be a number") when it has them, or the text itself.
        /// </summary>
        internal static string ProblemText(string text)
        {
            try
            {
                if (JsonNode.Parse(text) is JsonObject problem)
                {
                    if (problem["errors"] is JsonObject { Count: > 0 } errors)
                    {
                        return string.Join("; ", errors.Select(e =>
                            $"{e.Key}: {string.Join(", ", (e.Value as JsonArray)?.Select(m => (string?)m) ?? [e.Value?.ToString()])}"));
                    }
                    return (string?)problem["detail"] ?? (string?)problem["title"] ?? text;
                }
            }
            catch (JsonException)
            {
            }
            return text;
        }
    }
}
