using System;
using System.Collections.Generic;

using ExitGames.Client.Photon;
using Photon.Pun;
using Photon.Realtime;
using UnityEngine;

namespace Photon.VR
{
    /// <summary>
    /// Kicks, room bans and player reports.
    /// <para>A kick is a custom event the <b>target's</b> client obeys only when it comes from the legitimate master
    /// (and your Authority agrees). With Kick With Close Connection on, PUN's <c>CloseConnection</c> is sent too, but
    /// clients only accept it while the current master is the trusted one, so a hijacked master can't use it.</para>
    /// </summary>
    public static class PhotonVRModeration
    {
        /// <summary>On the master: kick players whose published name is blocked by the word filter.</summary>
        public static bool KickBlockedNames = false;

        /// <summary>Raised on the kicked client with the reason, right before it leaves the room.</summary>
        public static event Action<string> Kicked;

        /// <summary>Raised when the local player reports someone (player, reason).</summary>
        public static event Action<Photon.Realtime.Player, string> PlayerReported;

        private const int MaxRoomBans = 200;
        private static readonly HashSet<string> bannedUserIds = new HashSet<string>();
        private static readonly List<string> roomBans = new List<string>();
        private static readonly PhotonVRRateLimiterTable reportLimit = new PhotonVRRateLimiterTable();

        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStatics()
        {
            bannedUserIds.Clear();
            roomBans.Clear();
            reportLimit.Clear();
            Kicked = null;
            PlayerReported = null;
            KickBlockedNames = false;
        }

        private static PhotonVRManager M => PhotonVRManager.Manager;

        /// <summary>Asks <paramref name="target"/> to leave. Only works on the legitimate master.</summary>
        public static bool Kick(Photon.Realtime.Player target, string reason)
        {
            if (target == null || target.IsLocal) return false;
            if (!PhotonVRMasterClient.IsLocalLegitimateMaster)
            {
                PhotonVRLog.Warn("Only the master client can kick players.");
                return false;
            }
            reason = Clip(reason, 64, "Kicked");
            PhotonNetwork.RaiseEvent(PhotonVRSecurity.KickEvent, new object[] { target.ActorNumber, reason },
                new RaiseEventOptions { TargetActors = new[] { target.ActorNumber } }, SendOptions.SendReliable);
            if (M == null || M.BanKickedFromRoom) AddRoomBan(target);
            if (M == null || M.KickWithCloseConnection) PhotonNetwork.CloseConnection(target);
            PhotonVRLog.Info($"Kicked #{target.ActorNumber} ({reason})");
            return true;
        }

        /// <summary>Kicks and remembers the UserId for the rest of this session (persistent bans belong in your backend).</summary>
        public static bool Ban(Photon.Realtime.Player target, string reason)
        {
            if (target != null && !string.IsNullOrEmpty(target.UserId)) bannedUserIds.Add(target.UserId);
            return Kick(target, reason);
        }

        public static bool IsBanned(Photon.Realtime.Player player) => player != null && !string.IsNullOrEmpty(player.UserId) && bannedUserIds.Contains(player.UserId);

        /// <summary>True when the master kicked this player's UserId from the current room.</summary>
        public static bool IsBannedFromRoom(Photon.Realtime.Player player) =>
            player != null && !string.IsNullOrEmpty(player.UserId) && roomBans.Contains(player.UserId);

        /// <summary>
        /// Reports a player: raises <see cref="PlayerReported"/> and the manager's On Player Reported event (the PlayFab
        /// integration can forward it). One report per player every 30 seconds.
        /// </summary>
        public static bool Report(Photon.Realtime.Player target, string reason)
        {
            if (target == null || target.IsLocal) return false;
            if (M != null && !M.AllowReports) return false;
            if (!reportLimit.TryConsume(target.ActorNumber, "report", 1f / 30f, 1f))
            {
                PhotonVRLog.Warn("You already reported that player.");
                return false;
            }
            reason = Clip(reason, 128, "No reason given");
            PlayerReported?.Invoke(target, reason);
            if (M != null) M.OnPlayerReported?.Invoke(target, reason);
            return true;
        }

        private static string Clip(string s, int max, string fallback)
        {
            s = string.IsNullOrWhiteSpace(s) ? fallback : s.Trim();
            return s.Length > max ? s.Substring(0, max) : s;
        }

        private static void AddRoomBan(Photon.Realtime.Player target)
        {
            if (string.IsNullOrEmpty(target.UserId) || roomBans.Contains(target.UserId)) return;
            if (roomBans.Count >= MaxRoomBans) roomBans.RemoveAt(0);
            roomBans.Add(target.UserId);
            PublishRoomBans();
        }

        private static void PublishRoomBans()
        {
            if (PhotonNetwork.InRoom)
                PhotonNetwork.CurrentRoom.SetCustomProperties(new Hashtable { { PhotonVRKeys.RoomBans, roomBans.ToArray() } });
        }

        private static void ReadRoomBans(object value)
        {
            roomBans.Clear();
            if (!(value is string[] ids)) return;
            foreach (string id in ids)
                if (!string.IsNullOrEmpty(id) && id.Length <= 128 && roomBans.Count < MaxRoomBans) roomBans.Add(id);
        }

        /// <summary>PUN only obeys CloseConnection from the current master, so only allow it while that master is trusted.</summary>
        internal static void RefreshCloseConnection()
        {
            PhotonNetwork.EnableCloseConnection = M != null && M.KickWithCloseConnection && PhotonNetwork.InRoom && PhotonVRMasterClient.IsMasterTrusted;
        }

        internal static void OnJoinedRoom()
        {
            reportLimit.Clear();
            Room room = PhotonNetwork.CurrentRoom;
            ReadRoomBans(room != null && room.CustomProperties.TryGetValue(PhotonVRKeys.RoomBans, out object v) ? v : null);
            RefreshCloseConnection();
            if (IsBannedFromRoom(PhotonNetwork.LocalPlayer))
            {
                PhotonVRLog.Warn("You were kicked from this room.");
                Kicked?.Invoke("Banned from this room");
                PhotonNetwork.LeaveRoom(false);
            }
        }

        internal static void OnLeftRoom()
        {
            roomBans.Clear();
            PhotonNetwork.EnableCloseConnection = false;
        }

        // Room properties can be written by anyone, so only ban lists written by the trusted master count.
        // The master puts its own list back when someone else edits it.
        internal static void HandlePropertiesChanged(EventData e)
        {
            if (!PhotonNetwork.InRoom || !(e[ParameterCode.TargetActorNr] is int target) || target != 0) return;
            if (!(e[ParameterCode.Properties] is Hashtable changed) || !changed.ContainsKey(PhotonVRKeys.RoomBans)) return;

            Photon.Realtime.Player master = PhotonVRMasterClient.LegitimateMaster;
            if (master != null && e.Sender == master.ActorNumber)
            {
                if (!master.IsLocal) ReadRoomBans(changed[PhotonVRKeys.RoomBans]);
                return;
            }
            if (PhotonVRMasterClient.IsLocalLegitimateMaster)
            {
                PhotonVRSecurity.Report(PhotonNetwork.CurrentRoom.GetPlayer(e.Sender), PhotonVRViolationType.PropertyTamper, "edited the room ban list");
                PublishRoomBans();
            }
        }

        internal static void HandleKickEvent(EventData e)
        {
            Photon.Realtime.Player sender = PhotonNetwork.CurrentRoom?.GetPlayer(e.Sender);
            if (!(e.CustomData is object[] data) || data.Length < 2 || !(data[0] is int target) || target != PhotonNetwork.LocalPlayer.ActorNumber)
                return;

            // Fake kicks get reported below; cap them so a spammer can't flood the log and your Authority.
            if (!PhotonVRSecurity.CheckRate(sender, "kick-event", 1f, 3f)) return;

            Photon.Realtime.Player master = PhotonVRMasterClient.LegitimateMaster;
            bool fromMaster = sender != null && master != null && sender.ActorNumber == master.ActorNumber;
            string reason = Clip(data[1] as string, 64, "Kicked");
            if (!fromMaster)
            {
                PhotonVRSecurity.Report(sender, PhotonVRViolationType.KickAttempt, "tried to kick us without being the master");
                return;
            }
            if (PhotonVRSecurity.Authority != null && !PhotonVRSecurity.Authority.ValidateKick(sender, PhotonNetwork.LocalPlayer, reason))
            {
                PhotonVRLog.Warn("Kick refused by the authority: " + reason);
                return;
            }

            PhotonVRLog.Warn("Kicked by the master: " + reason);
            Kicked?.Invoke(reason);
            PhotonNetwork.LeaveRoom(false);
        }

        internal static void OnPlayerEnteredRoom(Photon.Realtime.Player player)
        {
            if (!PhotonVRMasterClient.IsLocalLegitimateMaster || player == null) return;

            if (IsBanned(player) || IsBannedFromRoom(player))
            {
                Kick(player, "Banned");
                return;
            }
            if (PhotonVRSecurity.Authority != null && !PhotonVRSecurity.Authority.ValidateIdentity(player))
            {
                PhotonVRSecurity.Report(player, PhotonVRViolationType.IdentityRejected, "identity check failed");
                Kick(player, "Identity check failed");
                return;
            }
            // Two connections with the same UserId means someone is impersonating (PUN rejects this by default
            // with CheckUserOnJoin; this catches setups where it was turned off).
            if (!string.IsNullOrEmpty(player.UserId))
                foreach (Photon.Realtime.Player other in PhotonNetwork.PlayerList)
                    if (other != player && other.UserId == player.UserId && !other.IsInactive)
                    {
                        PhotonVRSecurity.Report(player, PhotonVRViolationType.IdentityRejected, "duplicate UserId");
                        Kick(player, "Duplicate user");
                        return;
                    }
        }
    }
}
