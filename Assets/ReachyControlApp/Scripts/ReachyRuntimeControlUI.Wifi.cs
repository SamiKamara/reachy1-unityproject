using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace Reachy.ControlApp
{
    public partial class ReachyRuntimeControlUI
    {
        private const string LastConnectionModeKey = "ReachyControl.LastConnectionMode";
        private const string WifiHostKey = "ReachyControl.LastWifiHost";
        private const string WifiPortKey = "ReachyControl.LastWifiPort";
        private CancellationTokenSource _robotDiscoveryCancellation;
        private Task<ReachyEthernetDiscovery.Result> _robotDiscoveryOperation;
        private string _robotDiscoveryStatus;
        private string _connectedNetworkLabel;

        private void RestoreConnectionPreference()
        {
            if (PlayerPrefs.HasKey(LastConnectionModeKey))
            {
                mode = PlayerPrefs.GetInt(LastConnectionModeKey) == (int)ReachyControlMode.RealRobot
                    ? ReachyControlMode.RealRobot : ReachyControlMode.Simulation;
            }
            else if (File.Exists(Path.Combine(Application.persistentDataPath, "ReachyControlApp", "ethernet_known_hosts.hint.json")))
            {
                // Existing installs that already used the real robot can also find it after unplugging Ethernet.
                mode = ReachyControlMode.RealRobot;
            }
        }

        private static async Task<ReachyEthernetDiscovery.Result> FindRealRobotAsync(
            string[] hosts, int[] ports, bool preferEthernet, CancellationToken cancellation)
        {
            ReachyEthernetDiscovery.Result result;
            if (preferEthernet && ReachyEthernetDiscovery.GetActiveWiredAdapters().Any())
                result = await FindEthernetOrWifiAsync(hosts, ports, cancellation);
            else
                result = await ReachyEthernetDiscovery.DiscoverWifiAsync(hosts, ports, cancellation);

            if (result.Found || result.Ambiguous) return result;
            return await ReachyEthernetDiscovery.VerifyRoutedEndpointsAsync(hosts, ports, cancellation) ?? result;
        }

        private static async Task<ReachyEthernetDiscovery.Result> FindEthernetOrWifiAsync(
            string[] hosts, int[] ports, CancellationToken cancellation)
        {
            using (var wifiCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellation))
            {
                var wifi = ReachyEthernetDiscovery.DiscoverWifiAsync(hosts, ports, wifiCancellation.Token);
                try
                {
                    var wired = await ReachyEthernetDiscovery.DiscoverAsync(hosts, ports, cancellation);
                    if (wired.Found || wired.Ambiguous)
                        return wired;
                    var wireless = await wifi;
                    if (!wireless.Found && !wireless.Ambiguous)
                        wireless.Message += "\n" + wired.Message;
                    return wireless;
                }
                finally
                {
                    wifiCancellation.Cancel();
                    try { await wifi; }
                    catch (Exception) { /* A completed wired result must not inherit Wi-Fi failure. */ }
                }
            }
        }

        private void CancelRobotDiscovery(bool shuttingDown = false)
        {
            var cancellation = _robotDiscoveryCancellation;
            if (cancellation == null) return;
            _manualDisconnect = true;
            _autoReconnectScheduled = false;
            cancellation.Cancel();
            if (!shuttingDown)
            {
                SetStatus("Connection cancelled", "Reachy discovery stopped.");
                return;
            }
            _robotDiscoveryCancellation = null;
            var operation = _robotDiscoveryOperation;
            _robotDiscoveryOperation = null;
            _ = operation.ContinueWith(completed =>
            {
                _ = completed.Exception;
                cancellation.Dispose();
            }, TaskScheduler.Default);
        }

        private bool ConnectDiscoveredRobot(string statusHeader, ReachyEthernetDiscovery.Result result)
        {
            var source = result.Wireless ? ReachyEthernetDiscovery.FindWifiSource(result.Host)
                : ReachyEthernetDiscovery.FindWiredSource(result.Host);
            if (source == null && !result.Routed)
            {
                SetStatus("Network changed", "Reachy's verified route disappeared. Checking again.");
                return false;
            }

            var endpoint = new Endpoint { Host = result.Host, Port = result.Port };
            if (!TryConnectWithAutomation(ReachyControlMode.RealRobot, statusHeader, endpoint, result.Message))
                return false;

            _connectedNetworkLabel = result.Wireless ? "Wi-Fi" : result.Routed ? "configured route" : "Ethernet";
            bool ethernet = !result.Wireless && !result.Routed;
            _ethernetSelectedHost = ethernet ? result.Host : string.Empty;
            _ethernetSelectedPort = ethernet ? result.Port : 0;
            if (result.Wireless)
            {
                PlayerPrefs.SetString(WifiHostKey, result.Host);
                PlayerPrefs.SetInt(WifiPortKey, result.Port);
                PlayerPrefs.Save();
            }
            return true;
        }
    }
}
