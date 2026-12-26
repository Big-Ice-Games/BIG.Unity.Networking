using System;
using System.Collections.Generic;
using UnityEngine;

namespace BIG.Unity.Networking
{
    public sealed class PartyMember
    {
        public PlayerId Id;
        public string DisplayName;
        public bool IsLeader;
        public bool IsLocal;
        /// <summary> What the member's game says about them, see <see cref="IPartyService.SetStatus"/>. </summary>
        public string Status = "";
    }

    public sealed class Friend
    {
        public PlayerId Id;
        public string DisplayName;
        public bool IsOnline;
        /// <summary> Playing this very game right now. </summary>
        public bool IsInGame;
    }

    /// <summary>
    /// Friends who stay together in the menu, across rooms and matches. Apart from the room on purpose: it has no FishNet
    /// connection, so joining, leaving or losing a match changes nothing here. The leader publishes where the party goes
    /// (<see cref="SetData"/>, e.g. a room address) and the members' games follow; what that means is up to the game.
    /// Null on <see cref="NetworkSession.Party"/> where the platform has no parties (LAN).
    /// </summary>
    public interface IPartyService
    {
        /// <summary> The local player alone when there is no party. Leader first. </summary>
        IReadOnlyList<PartyMember> Members { get; }
        /// <summary> There is somebody to play with, or an invite is on its way. </summary>
        bool Exists { get; }
        /// <summary> True without a party. </summary>
        bool IsLeader { get; }
        int MaxMembers { get; }

        /// <summary> Creates the party when there is none. </summary>
        void Invite(PlayerId friend);
        /// <summary> The platform's own invite window (Steam overlay). </summary>
        void ShowInviteDialog();
        void Leave();
        /// <summary> Leader only. </summary>
        void Kick(PlayerId member);
        /// <summary> Leader only. </summary>
        void MakeLeader(PlayerId member);

        /// <summary> Leader only: shared by the whole party. </summary>
        void SetData(string key, string value);
        string GetData(string key);
        /// <summary> What the others see next to the local player's name. </summary>
        void SetStatus(string status);

        /// <summary> In this game first, then online, then by name. </summary>
        IReadOnlyList<Friend> GetFriends();
        /// <summary> Null while the platform is still fetching it; <see cref="Changed"/> comes when it is there. </summary>
        Texture2D GetAvatar(PlayerId player);

        /// <summary> Members, leader, data, statuses or avatars changed. </summary>
        event Action Changed;
        /// <summary> The leader removed the local player. </summary>
        event Action Kicked;
    }
}
