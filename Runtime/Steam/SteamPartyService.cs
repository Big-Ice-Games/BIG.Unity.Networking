using System;
using System.Collections.Generic;
using System.Linq;
using Steamworks;
using UnityEngine;

namespace BIG.Unity.Networking.Steam
{
    /// <summary>
    /// Party = an INVISIBLE Steam lobby. Steam lets a user be in one regular lobby and up to two invisible ones, so the
    /// party lives next to the room's lobby. The leader is the lobby's owner; when they leave, Steam picks another member.
    /// Steam has no way to remove a member: the leader puts their id on a list and that member's game leaves by itself.
    /// </summary>
    internal sealed class SteamPartyService : IPartyService, IDisposable
    {
        internal const string KIND_KEY = "big.kind";
        internal const string PARTY_KIND = "party";
        private const string GAME_KEY = "big.game";
        private const string KICKED_KEY = "big.kicked";
        private const string STATUS_KEY = "status";
        private const int MAX_MEMBERS = 10;

        private readonly string _gameId;
        private readonly CSteamID _self = SteamUser.GetSteamID();
        private readonly CallResult<LobbyCreated_t> _created;
        private readonly CallResult<LobbyEnter_t> _entered;
        private readonly Callback<LobbyChatUpdate_t> _membersChanged;
        private readonly Callback<LobbyDataUpdate_t> _dataChanged;
        private readonly Callback<PersonaStateChange_t> _personaChanged;
        private readonly Callback<AvatarImageLoaded_t> _avatarLoaded;

        private readonly List<CSteamID> _waitingInvites = new List<CSteamID>(); // Until the lobby exists.
        private readonly Dictionary<ulong, Texture2D> _avatars = new Dictionary<ulong, Texture2D>();
        private List<PartyMember> _members = new List<PartyMember>();
        private bool _creating;
        private bool _showDialogWhenCreated;
        private string _status = "";

        internal CSteamID Lobby { get; private set; } = CSteamID.Nil;

        public IReadOnlyList<PartyMember> Members => _members;
        public bool Exists => Lobby.IsValid();
        public bool IsLeader => !Exists || SteamMatchmaking.GetLobbyOwner(Lobby) == _self;
        public int MaxMembers => MAX_MEMBERS;
        public event Action Changed;
        public event Action Kicked;

        public SteamPartyService(string gameId)
        {
            _gameId = gameId;
            _created = CallResult<LobbyCreated_t>.Create(OnCreated);
            _entered = CallResult<LobbyEnter_t>.Create(OnEntered);
            _membersChanged = Callback<LobbyChatUpdate_t>.Create(update => { if (IsOurs(update.m_ulSteamIDLobby)) Refresh(); });
            _dataChanged = Callback<LobbyDataUpdate_t>.Create(OnDataChanged);
            _personaChanged = Callback<PersonaStateChange_t>.Create(OnPersonaChanged);
            _avatarLoaded = Callback<AvatarImageLoaded_t>.Create(loaded => Forget(loaded.m_steamID));
            Refresh();
        }

        #region Create, join, leave

        public void Invite(PlayerId friend)
        {
            if (!ulong.TryParse(friend.Value, out ulong id)) return;
            var steamId = new CSteamID(id);
            if (!Exists)
            {
                _waitingInvites.Add(steamId);
                Create();
                return;
            }
            if (IsLeader) Unkick(steamId);
            SteamMatchmaking.InviteUserToLobby(Lobby, steamId);
        }

        public void ShowInviteDialog()
        {
            if (Exists)
            {
                SteamFriends.ActivateGameOverlayInviteDialog(Lobby);
                return;
            }
            _showDialogWhenCreated = true;
            Create();
        }

        private void Create()
        {
            if (_creating) return;
            _creating = true;
            _created.Set(SteamMatchmaking.CreateLobby(ELobbyType.k_ELobbyTypeInvisible, MAX_MEMBERS));
        }

        private void OnCreated(LobbyCreated_t result, bool ioFailure)
        {
            _creating = false;
            if (ioFailure || result.m_eResult != EResult.k_EResultOK)
            {
                this.Log($"[Steam] Party not created: {(ioFailure ? "IO failure" : result.m_eResult.ToString())}.", LogLevel.Warning);
                _waitingInvites.Clear();
                _showDialogWhenCreated = false;
                return;
            }

            Lobby = new CSteamID(result.m_ulSteamIDLobby);
            SteamMatchmaking.SetLobbyData(Lobby, GAME_KEY, _gameId);
            SteamMatchmaking.SetLobbyData(Lobby, KIND_KEY, PARTY_KIND);
            this.Log($"[Steam] Party {Lobby.m_SteamID} created.");
            Entered();

            foreach (CSteamID friend in _waitingInvites)
                SteamMatchmaking.InviteUserToLobby(Lobby, friend);
            _waitingInvites.Clear();
            if (_showDialogWhenCreated) SteamFriends.ActivateGameOverlayInviteDialog(Lobby);
            _showDialogWhenCreated = false;
        }

        /// <summary> An invite to a party was accepted; a player is in one party at a time. </summary>
        internal void Join(CSteamID lobby)
        {
            if (lobby == Lobby) return;
            Leave();
            _entered.Set(SteamMatchmaking.JoinLobby(lobby));
        }

        private void OnEntered(LobbyEnter_t result, bool ioFailure)
        {
            var lobby = new CSteamID(result.m_ulSteamIDLobby);
            if (ioFailure || (EChatRoomEnterResponse)result.m_EChatRoomEnterResponse != EChatRoomEnterResponse.k_EChatRoomEnterResponseSuccess)
            {
                this.Log($"[Steam] Party not joined: {(EChatRoomEnterResponse)result.m_EChatRoomEnterResponse}.", LogLevel.Warning);
                return;
            }
            if (SteamMatchmaking.GetLobbyData(lobby, GAME_KEY) != _gameId || IsKicked(lobby))
            {
                SteamMatchmaking.LeaveLobby(lobby);
                return;
            }
            Lobby = lobby;
            this.Log($"[Steam] Joined party {lobby.m_SteamID}.");
            Entered();
        }

        private void Entered()
        {
            SteamMatchmaking.SetLobbyMemberData(Lobby, STATUS_KEY, _status);
            Refresh();
        }

        public void Leave()
        {
            if (!Exists) return;
            SteamMatchmaking.LeaveLobby(Lobby);
            Lobby = CSteamID.Nil;
            Refresh();
        }

        #endregion

        #region Leader

        public void Kick(PlayerId member)
        {
            if (!Exists || !IsLeader || !ulong.TryParse(member.Value, out ulong id) || id == _self.m_SteamID) return;
            HashSet<string> kicked = ReadKicked(Lobby);
            kicked.Add(member.Value);
            SteamMatchmaking.SetLobbyData(Lobby, KICKED_KEY, string.Join(",", kicked));
        }

        private void Unkick(CSteamID friend)
        {
            HashSet<string> kicked = ReadKicked(Lobby);
            if (kicked.Remove(friend.m_SteamID.ToString()))
                SteamMatchmaking.SetLobbyData(Lobby, KICKED_KEY, string.Join(",", kicked));
        }

        public void MakeLeader(PlayerId member)
        {
            if (Exists && IsLeader && ulong.TryParse(member.Value, out ulong id))
                SteamMatchmaking.SetLobbyOwner(Lobby, new CSteamID(id));
        }

        public void SetData(string key, string value)
        {
            if (Exists && IsLeader) SteamMatchmaking.SetLobbyData(Lobby, key, value);
        }

        #endregion

        public string GetData(string key) => Exists ? SteamMatchmaking.GetLobbyData(Lobby, key) : "";

        public void SetStatus(string status)
        {
            if (_status == status) return;
            _status = status;
            if (Exists) SteamMatchmaking.SetLobbyMemberData(Lobby, STATUS_KEY, status);
            Refresh();
        }

        #region Friends and avatars

        public IReadOnlyList<Friend> GetFriends()
        {
            AppId_t app = SteamUtils.GetAppID();
            var friends = new List<Friend>();
            int count = SteamFriends.GetFriendCount(EFriendFlags.k_EFriendFlagImmediate);
            for (int i = 0; i < count; i++)
            {
                CSteamID id = SteamFriends.GetFriendByIndex(i, EFriendFlags.k_EFriendFlagImmediate);
                friends.Add(new Friend
                {
                    Id = new PlayerId(id.m_SteamID.ToString()),
                    DisplayName = SteamFriends.GetFriendPersonaName(id),
                    IsOnline = SteamFriends.GetFriendPersonaState(id) != EPersonaState.k_EPersonaStateOffline,
                    IsInGame = SteamFriends.GetFriendGamePlayed(id, out FriendGameInfo_t game) && game.m_gameID.AppID() == app
                });
            }
            return friends.OrderByDescending(f => f.IsInGame).ThenByDescending(f => f.IsOnline)
                .ThenBy(f => f.DisplayName, StringComparer.CurrentCultureIgnoreCase).ToList();
        }

        public Texture2D GetAvatar(PlayerId player)
        {
            if (!ulong.TryParse(player.Value, out ulong id)) return null;
            if (_avatars.TryGetValue(id, out Texture2D known)) return known;

            var steamId = new CSteamID(id);
            int image = SteamFriends.GetMediumFriendAvatar(steamId);
            if (image <= 0 || !SteamUtils.GetImageSize(image, out uint width, out uint height))
            {
                SteamFriends.RequestUserInformation(steamId, false); // PersonaStateChange follows.
                return null;
            }

            int stride = (int)width * 4;
            var pixels = new byte[stride * (int)height];
            if (!SteamUtils.GetImageRGBA(image, pixels, pixels.Length)) return null;
            var flipped = new byte[pixels.Length]; // Steam starts at the top, Unity at the bottom.
            for (int row = 0; row < height; row++)
                Buffer.BlockCopy(pixels, row * stride, flipped, ((int)height - 1 - row) * stride, stride);
            var texture = new Texture2D((int)width, (int)height, TextureFormat.RGBA32, false) { name = $"Avatar {id}", hideFlags = HideFlags.DontSave };
            texture.LoadRawTextureData(flipped);
            texture.Apply(false, true);
            return _avatars[id] = texture;
        }

        /// <summary> Fetched anew the next time somebody asks. </summary>
        private void Forget(CSteamID player)
        {
            if (_avatars.TryGetValue(player.m_SteamID, out Texture2D texture))
            {
                UnityEngine.Object.Destroy(texture);
                _avatars.Remove(player.m_SteamID);
            }
            Changed?.Invoke();
        }

        #endregion

        private void OnDataChanged(LobbyDataUpdate_t update)
        {
            if (!IsOurs(update.m_ulSteamIDLobby)) return;
            if (IsKicked(Lobby))
            {
                Leave();
                Kicked?.Invoke();
                return;
            }
            Refresh();
        }

        private void OnPersonaChanged(PersonaStateChange_t change)
        {
            if ((change.m_nChangeFlags & EPersonaChange.k_EPersonaChangeAvatar) != 0)
                Forget(new CSteamID(change.m_ulSteamID));
            else if ((change.m_nChangeFlags & EPersonaChange.k_EPersonaChangeName) != 0)
                Refresh();
        }

        private void Refresh()
        {
            var members = new List<PartyMember>();
            CSteamID leader = Exists ? SteamMatchmaking.GetLobbyOwner(Lobby) : _self;
            int count = Exists ? SteamMatchmaking.GetNumLobbyMembers(Lobby) : 0;
            for (int i = 0; i < count; i++)
                members.Add(Read(SteamMatchmaking.GetLobbyMemberByIndex(Lobby, i), leader));
            if (count == 0) members.Add(Read(_self, leader));
            _members = members.OrderByDescending(m => m.IsLeader).ToList();
            Changed?.Invoke();
        }

        private PartyMember Read(CSteamID id, CSteamID leader) => new PartyMember
        {
            Id = new PlayerId(id.m_SteamID.ToString()),
            DisplayName = id == _self ? SteamFriends.GetPersonaName() : SteamFriends.GetFriendPersonaName(id),
            IsLeader = id == leader,
            IsLocal = id == _self,
            Status = id == _self ? _status : SteamMatchmaking.GetLobbyMemberData(Lobby, id, STATUS_KEY)
        };

        private bool IsOurs(ulong lobby) => Exists && Lobby.m_SteamID == lobby;

        private bool IsKicked(CSteamID lobby) => ReadKicked(lobby).Contains(_self.m_SteamID.ToString());

        private static HashSet<string> ReadKicked(CSteamID lobby) =>
            new HashSet<string>(SteamMatchmaking.GetLobbyData(lobby, KICKED_KEY).Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries));

        public void Dispose()
        {
            Changed = null;
            Leave();
            foreach (Texture2D avatar in _avatars.Values)
                UnityEngine.Object.Destroy(avatar);
            _created.Dispose();
            _entered.Dispose();
            _membersChanged.Dispose();
            _dataChanged.Dispose();
            _personaChanged.Dispose();
            _avatarLoaded.Dispose();
        }
    }
}
