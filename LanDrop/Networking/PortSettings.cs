// Networking/PortSettings.cs
// Chooses the port to send to and applies port changes to the running listeners

using LanDrop.Models;

namespace LanDrop.Networking
{
    internal static class PortSettings
    {
        /// <summary>
        /// The port a discovered device advertises. A manually typed address has no advertised
        /// port, so it falls back to this PC's own transfer port.
        /// </summary>
        public static int TargetPort(DeviceInfo? device, AppSettings settings) =>
            device is { Port: > 0 and <= 65535 } ? device.Port : settings.TransferPort;

        /// <summary>
        /// Move the running listeners to new ports. If either port cannot be opened, the old
        /// ports are kept and the exception is rethrown.
        /// </summary>
        public static void Apply(AppSettings settings, int transferPort, int discoveryPort,
            FileReceiver receiver, DeviceDiscovery discovery)
        {
            int oldTransferPort  = settings.TransferPort;
            int oldDiscoveryPort = settings.DiscoveryPort;
            settings.TransferPort  = transferPort;
            settings.DiscoveryPort = discoveryPort;
            try
            {
                receiver.Restart();
                discovery.Restart();
            }
            catch
            {
                settings.TransferPort  = oldTransferPort;
                settings.DiscoveryPort = oldDiscoveryPort;
                receiver.Restart();
                throw;
            }
        }
    }
}
