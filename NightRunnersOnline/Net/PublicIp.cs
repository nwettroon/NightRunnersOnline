using System;
using System.Net.Http;
using System.Threading.Tasks;
using NightRunnersOnline.Core;

namespace NightRunnersOnline.Net
{
    /// <summary>Detects the public IP so join codes work across the internet.</summary>
    public static class PublicIp
    {
        private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(5) };
        public static string Wan;

        public static async void Refresh(Action<string> done)
        {
            try
            {
                string ip = (await Http.GetStringAsync("https://api.ipify.org")).Trim();
                if (ip.Length < 7) return;
                Wan = ip;
                MainThread.Enqueue(() => done?.Invoke(ip));
            }
            catch (Exception e) { Session.Log.LogDebug("wan ip: " + e.Message); }
        }
    }
}
