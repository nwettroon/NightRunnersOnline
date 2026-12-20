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
        Weather = 49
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
        Drift = 8
    }

    public static class Const
    {
        public const string ModTag = "nrp_online";
        public const ushort ProtocolVersion = 1;
        public const int MaxPlayers = 8;
        public const int DefaultPort = 27015;
        public const int PortRange = 8;
        public const int TickRate = 30;          // state packets per second (smoother racing)
        public const int VoiceFrameMs = 20;
        public const int VoiceRate = 48000;
        public const ushort LanQueryPort = 27100;
    }
}
