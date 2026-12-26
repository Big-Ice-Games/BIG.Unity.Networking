using System;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using FishNet.Connection;
using FishNet.Managing;
using FishNet.Transporting;
using FishNet.Transporting.Multipass;
using FishNet.Transporting.Tugboat;
using UnityEngine;

namespace BIG.Unity.Networking.Lan
{
    /// <summary>
    /// LAN provider asset: FishNet Tugboat transport + UDP broadcast discovery. No accounts, no internet.
    /// Also the provider for local testing (several instances on one PC).
    /// Requires a Tugboat component on the NetworkManager (directly or inside Multipass).
    /// </summary>
    [CreateAssetMenu(fileName = "LanNetworkProvider", menuName = "BIG/Networking/LAN Provider")]
    public sealed class LanNetworkProvider : NetworkProviderAsset
    {
        [Tooltip("Tugboat game port.")]
        public ushort GamePort = 7770;
        [Tooltip("UDP port for discovery beacons. Must match between players and be free on the machine.")]
        public ushort DiscoveryPort = 47777;
        [Tooltip("Identifies this game in beacons — other games on the same port are ignored. Empty = Application.productName.")]
        public string GameId = "";
        [Tooltip("Seconds between host beacons.")]
        public float BeaconInterval = 1f;
        [Tooltip("How long Search() listens for beacons.")]
        public float SearchDuration = 1.5f;
        [Tooltip("Seconds without data before a connection counts as lost — how fast a crashed host is noticed (host migration) " +
                 "and a crashed client is dropped. 0 = never (Tugboat's own default is 30 min, handy only for breakpoints).")]
        public float ConnectionTimeout = 6f;

        public override INetworkProvider CreateProvider() => new LanProvider(this);
    }

    /// <summary>
    /// LAN identity: a random id kept in a file, so a player whose game crashed comes back as the same player.
    /// Every running instance locks its own file, so two instances on one PC are two different players.
    /// </summary>
    public sealed class LanPlatform : IPlatformService, IDisposable
    {
        private const int MAX_INSTANCES = 16;

        private FileStream _identityFile;

        public string Name => "LAN";
        public PlayerId LocalPlayer { get; }
        public string LocalDisplayName { get; set; }
        public bool SupportsInviteDialog => false;

        public LanPlatform()
        {
            string guid = ClaimIdentity();
            LocalPlayer = new PlayerId("lan-" + guid);
            LocalDisplayName = $"{Environment.UserName}#{guid.Substring(0, 4)}";
        }

        public void ShowInviteDialog() { }

        /// <summary> Lets the next instance on this PC take the identity. A crash does the same. </summary>
        public void Dispose() => _identityFile?.Dispose();

        private string ClaimIdentity()
        {
            for (int i = 0; i < MAX_INSTANCES; i++)
            {
                try
                {
                    _identityFile = new FileStream(Path.Combine(Application.persistentDataPath, $"lan-identity-{i}"),
                        FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
                {
                    continue; // Another instance is this player.
                }

                var bytes = new byte[16];
                if (_identityFile.Read(bytes, 0, bytes.Length) == bytes.Length) return new Guid(bytes).ToString("N");

                Guid created = Guid.NewGuid();
                _identityFile.SetLength(0);
                _identityFile.Write(created.ToByteArray(), 0, bytes.Length);
                _identityFile.Flush(true);
                return created.ToString("N");
            }
            return Guid.NewGuid().ToString("N"); // Nowhere to write: this identity lasts for one run.
        }
    }

    internal sealed class LanProvider : INetworkProvider
    {
        private readonly LanNetworkProvider _settings;
        private readonly LanPlatform _platform = new LanPlatform();
        private readonly LanSessionService _sessions;
        private Tugboat _tugboat;
        private Multipass _multipass;

        public IPlatformService Platform => _platform;
        public IPartyService Party => null;
        public ISessionService Sessions => _sessions;

        public LanProvider(LanNetworkProvider settings)
        {
            _settings = settings;
            _sessions = new LanSessionService(settings, _platform);
        }

        public void Bind(NetworkManager networkManager)
        {
            _tugboat = networkManager.TransportManager.GetTransport<Tugboat>();
            _multipass = networkManager.TransportManager.GetTransport<Multipass>();

            if (_tugboat == null)
                throw new InvalidOperationException("[Network] LAN provider needs a Tugboat transport on the NetworkManager (directly or inside Multipass).");

            _tugboat.SetTimeout(_settings.ConnectionTimeout, asServer: true);
            _tugboat.SetTimeout(_settings.ConnectionTimeout, asServer: false);
        }

        public void PrepareHost(SessionSettings settings)
        {
            _tugboat.SetPort(_settings.GamePort);
            _tugboat.SetMaximumClients(Mathf.Max(1, settings.MaxPlayers)); // The host's own client is a Tugboat connection too.
            _tugboat.SetClientAddress("localhost");
            _multipass?.SetClientTransport<Tugboat>();
        }

        public string GetHostAddress() => $"{GetLocalIPv4()}:{_settings.GamePort}";

        public void PrepareClient(string hostAddress)
        {
            LanAddress.Parse(hostAddress, _settings.GamePort, out string ip, out ushort port);
            _tugboat.SetClientAddress(ip);
            _tugboat.SetPort(port);
            _multipass?.SetClientTransport<Tugboat>();
        }

        public bool TryGetVerifiedPlayerId(NetworkConnection connection, out PlayerId playerId)
        {
            playerId = PlayerId.None;
            return false; // LAN can't vouch for anyone — the hello claim is used.
        }

        public void Tick() => _sessions.Tick();

        public void Dispose()
        {
            _sessions.Dispose();
            _platform.Dispose();
        }

        /// <summary> Best guess for display / typed joins. Discovery uses the beacon's sender address instead. </summary>
        internal static string GetLocalIPv4()
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                if (nic.GetIPProperties().GatewayAddresses.Count == 0) continue; // Skips most virtual adapters.

                foreach (var address in nic.GetIPProperties().UnicastAddresses)
                {
                    if (address.Address.AddressFamily == AddressFamily.InterNetwork)
                        return address.Address.ToString();
                }
            }

            return IPAddress.Loopback.ToString();
        }
    }

    internal static class LanAddress
    {
        /// <summary> "ip" or "ip:port" → parts; missing port → default. </summary>
        public static void Parse(string address, ushort defaultPort, out string ip, out ushort port)
        {
            int colon = address.LastIndexOf(':');
            if (colon > 0 && ushort.TryParse(address.Substring(colon + 1), out port))
            {
                ip = address.Substring(0, colon);
                return;
            }

            ip = address;
            port = defaultPort;
        }
    }
}
