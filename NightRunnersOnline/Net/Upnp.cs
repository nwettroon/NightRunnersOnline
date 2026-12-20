using System;
using System.Threading.Tasks;
using Mono.Nat;
using NightRunnersOnline.Core;

namespace NightRunnersOnline.Net
{
    /// <summary>Best effort UPnP port forwarding so friends can join without manual router setup.</summary>
    public static class Upnp
    {
        private static INatDevice _device;
        private static int _port;
        private static bool _started;

        public static void Open(int port)
        {
            if (_started) return;
            _started = true;
            _port = port;
            try
            {
                NatUtility.DeviceFound += OnDeviceFound;
                NatUtility.StartDiscovery(NatProtocol.Upnp);
            }
            catch (Exception e) { Session.Log.LogDebug("UPnP: " + e.Message); }
        }

        private static async void OnDeviceFound(object sender, DeviceEventArgs e)
        {
            try
            {
                _device = e.Device;
                var mapping = new Mapping(Protocol.Udp, _port, _port, 0, "NIGHT-RUNNERS Online");
                await _device.CreatePortMapAsync(mapping);
                Session.Log.LogInfo($"UPnP: تم فتح البورت {_port} على الراوتر");
            }
            catch (Exception ex)
            {
                Session.Log.LogWarning("UPnP فشل (قد تحتاج فتح البورت يدويًا): " + ex.Message);
            }
        }

        public static void Close()
        {
            _started = false;
            try { NatUtility.StopDiscovery(); } catch { }
            if (_device == null) return;
            try
            {
                var mapping = new Mapping(Protocol.Udp, _port, _port, 0, "NIGHT-RUNNERS Online");
                _ = _device.DeletePortMapAsync(mapping);
            }
            catch { }
            _device = null;
        }
    }
}
