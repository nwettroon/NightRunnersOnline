using System;

namespace NightRunnersOnline.Net
{
    public enum Op : byte
    {
        // client -> host
        Hello = 1,
        State = 2,
        Voice = 3,
        LeaderAction = 4,
        PingDirect = 5,
        PongTo = 6,
        // host -> client
        Welcome = 20,
        PlayerJoined = 21,
        PlayerLeft = 22,
        LeaderChanged = 23,
        Kick = 24,
        Migrate = 25,
        HostInfo = 26,
        // player-vs-player racing
        RaceInvite = 40,
        RaceAccept = 41,
        RaceDecline = 42,
        RaceStart = 43,
        RaceProgress = 44,
        RaceFinish = 45,
        RaceCancel = 46,
        CarAppearance = 47,
        Donate = 48,
        Weather = 49,
        CarLiveryChunk = 50,
        TrafficSync = 51,
        FeatureMsg = 52
    }

    public enum FeatureOp : byte
    {
        QuickChat = 1,
        CarInteract = 2,
        RoomSettings = 3,
        GroupRaceInvite = 4,
        GroupRaceJoin = 5,
        GroupRaceStart = 6,
        GroupRaceProgress = 7,
        GroupRaceFinish = 8,
        GroupRaceCancel = 9,
        DriftScore = 10,
        TagState = 11,
        LeaderboardRecord = 12,
        CarSaveChunk = 13,
        WheelPose = 14
    }

    public enum LeaderActionType : byte
    {
        Transfer = 0,
        Kick = 1
    }

    [Flags]
    public enum CarFlags : byte
    {
        None = 0,
        Handbrake = 1,
        Reverse = 2,
        Lights = 4,
        Drift = 8,
        BoostFlame = 16
    }

    public static class Const
    {
        public const string ModTag = "nrp_online";
        /// <summary>Raise this whenever two versions of the mod can no longer understand each other.</summary>
        public const ushort ProtocolVersion = 2; // 1 = mod v1-v3, 2 = mod v4
        public const string ModVersion = "4.0.0";
        public const byte KickReasonVersion = 1;
        public const string UpdateMessage = "Different mod version. Everyone needs the latest one (v4 or newer).";
        public const int MaxPlayers = 8;
        public const int DefaultPort = 27015;
        public const int PortRange = 8;
        public const int TickRate = 45;          // 45 Hz state updates for Forza-smooth high-speed racing (<3 KB/s per player)
        public const int VoiceFrameMs = 20;
        public const int VoiceRate = 48000;
        public const ushort LanQueryPort = 27100;
    }
}
