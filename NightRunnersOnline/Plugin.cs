using System;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using Il2CppInterop.Runtime.Injection;
using NightRunnersOnline.Core;
using NightRunnersOnline.Game;
using NightRunnersOnline.Net;
using NightRunnersOnline.UI;
using NightRunnersOnline.Voice;
using UnityEngine;

namespace NightRunnersOnline
{
    [BepInPlugin("nrp.online", "NIGHT-RUNNERS Online", Const.ModVersion)]
    public class Plugin : BasePlugin
    {
        internal static Plugin Instance;
        internal static ManualLogSource Logs;

        internal ConfigEntry<string> PlayerName;
        internal ConfigEntry<string> MasterUrl;
        internal ConfigEntry<string> PttKeyName;
        internal ConfigEntry<bool> VoiceEnabled;
        internal ConfigEntry<bool> VoiceOpenMic;

        public override void Load()
        {
            Instance = this;
            Logs = Log;
            Session.Log = Log;

            PlayerName = Config.Bind("Identity", "Name", "Driver-" + UnityEngine.Random.Range(1000, 9999), "Name shown to other players");
            MasterUrl = Config.Bind("Network", "MasterServer", "", "Optional HTTP master server for the public list (see MasterServer folder)");
            PttKeyName = Config.Bind("Voice", "PushToTalkKey", "V", "Key used for push to talk");
            VoiceEnabled = Config.Bind("Voice", "Enabled", true, "Enable voice chat");
            VoiceOpenMic = Config.Bind("Voice", "OpenMic", true, "Transmit without holding the key");

            Session.MyName = PlayerName.Value;
            Discovery.MasterUrl = MasterUrl.Value ?? "";
            VoiceChat.Enabled = VoiceEnabled.Value;
            VoiceChat.OpenMic = VoiceOpenMic.Value;
            if (Enum.TryParse(PttKeyName.Value, true, out KeyCode key)) VoiceChat.PttKey = key;

            Session.MyGuid = Guid.NewGuid().ToString("N");
            PlayerName.SettingChanged += (_, _) => Session.MyName = PlayerName.Value;
            MasterUrl.SettingChanged += (_, _) => Discovery.MasterUrl = MasterUrl.Value ?? "";
            PttKeyName.SettingChanged += (_, _) =>
            {
                if (Enum.TryParse(PttKeyName.Value, true, out KeyCode k)) VoiceChat.PttKey = k;
            };
            VoiceEnabled.SettingChanged += (_, _) => VoiceChat.Enabled = VoiceEnabled.Value;
            VoiceOpenMic.SettingChanged += (_, _) => VoiceChat.OpenMic = VoiceOpenMic.Value;

            NetHub.Create();
            VoiceChat.Register();
            VoiceChat.Init();

            string appIdFile = System.IO.Path.Combine(BepInEx.Paths.GameRootPath, "steam_appid.txt");
            try
            {
                if (!System.IO.File.Exists(appIdFile)) System.IO.File.WriteAllText(appIdFile, "2707900");
            }
            catch { }
            SteamNet.Init();
            ClassInjector.RegisterTypeInIl2Cpp<Bootstrap>();
            ModUI.Register();

            var go = new GameObject("NightRunnersOnline");
            UnityEngine.Object.DontDestroyOnLoad(go);
            go.hideFlags = HideFlags.HideAndDontSave;
            go.AddComponent<Bootstrap>();
            go.AddComponent<ModUI>();

            Log.LogInfo("NIGHT-RUNNERS Online v" + Const.ModVersion + " loaded - press F8 in game. Transport: " + (SteamNet.Ready ? "Steam" : "UDP"));
            try { Log.LogInfo($"أجهزة المايك: Unity={Microphone.devices.Length} winmm={Voice.WaveIn.Count}"); } catch { }
        }

        public override bool Unload()
        {
            NetActions.Leave();
            return true;
        }
    }
}
