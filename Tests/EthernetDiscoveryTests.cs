using System;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Reachy.ControlApp;
using Reachy.Sdk.Joint;

internal static class EthernetDiscoveryTests
{
    private static int _checks;

    private static void Check(bool condition, string description)
    {
        if (!condition) throw new Exception("FAILED: " + description);
        Console.WriteLine("PASS: " + description);
        _checks++;
    }

    private sealed class RobotService : JointService.JointServiceBase
    {
        internal string[] Names = { "neck_yaw", "r_shoulder_pitch" };
        internal int ReadCalls;
        internal int PositionCalls;
        internal int MotionCalls;
        internal float? Position = 0.25f;

        public override Task<JointsId> GetAllJointsId(Empty request, ServerCallContext context)
        {
            ReadCalls++;
            var result = new JointsId();
            result.Names.Add(Names);
            return Task.FromResult(result);
        }

        public override Task<JointsState> GetJointsState(JointsStateRequest request, ServerCallContext context)
        {
            PositionCalls++;
            var result = new JointsState();
            foreach (JointId id in request.Ids)
            {
                result.Ids.Add(id);
                result.States.Add(new JointState { PresentPosition = Position });
            }
            return Task.FromResult(result);
        }

        public override Task<JointsCommandAck> SendJointsCommands(JointsCommand request, ServerCallContext context)
        {
            MotionCalls++;
            throw new Exception("Discovery must never send motion commands.");
        }
    }

    private static async Task RunAsync(bool live, bool wifiLive)
    {
        Check(ReachyEthernetDiscovery.IsWired(NetworkInterfaceType.Ethernet) &&
            ReachyEthernetDiscovery.IsWired(NetworkInterfaceType.GigabitEthernet), "wired adapter types are accepted");
        Check(!ReachyEthernetDiscovery.IsWired(NetworkInterfaceType.Wireless80211) &&
            !ReachyEthernetDiscovery.IsWired(NetworkInterfaceType.Tunnel), "Wi-Fi and VPN tunnels are excluded from Ethernet discovery");
        var local = new ReachyEthernetDiscovery.LocalAddress
        {
            Name = "Test Ethernet", Address = IPAddress.Parse("192.168.1.10"), Mask = IPAddress.Parse("255.255.255.0")
        };
        Check(ReachyEthernetDiscovery.IsPeerInSubnet(local, IPAddress.Parse("192.168.1.109")), "same-subnet robot is eligible");
        Check(!ReachyEthernetDiscovery.IsPeerInSubnet(local, IPAddress.Parse("192.168.2.109")), "different subnet is excluded");
        Check(!ReachyEthernetDiscovery.IsPeerInSubnet(local, IPAddress.Parse("192.168.1.10")), "own PC / local simulator is excluded");
        Check(!ReachyEthernetDiscovery.IsPeerInSubnet(local, IPAddress.Parse("192.168.1.0")) &&
            !ReachyEthernetDiscovery.IsPeerInSubnet(local, IPAddress.Parse("192.168.1.255")), "network and broadcast addresses are excluded");
        Check(!ReachyEthernetDiscovery.IsPeerInSubnet(local, IPAddress.IPv6Loopback), "IPv6 address is not mistaken for IPv4 SDK endpoint");
        IPAddress[] subnet = ReachyEthernetDiscovery.EnumerateSmallSubnet(local).ToArray();
        Check(subnet.Length == 253 && subnet.Contains(IPAddress.Parse("192.168.1.109")), "/24 discovery covers peer hosts only");
        local.Mask = IPAddress.Parse("255.255.255.252");
        Check(ReachyEthernetDiscovery.EnumerateSmallSubnet(local).Single().Equals(IPAddress.Parse("192.168.1.9")), "/30 discovery respects the actual mask");
        local.Address = IPAddress.Parse("169.254.124.122");
        local.Mask = IPAddress.Parse("255.255.0.0");
        Check(ReachyEthernetDiscovery.IsLinkLocal(local.Address) && !ReachyEthernetDiscovery.EnumerateSmallSubnet(local).Any(),
            "automatic /16 address is identified without a 65k-host scan");
        Check(ReachyEthernetDiscovery.IsPeerInSubnet(local, IPAddress.Parse(ReachyEthernetDiscovery.DirectEthernetFallbackHost)),
            "robot's direct Ethernet fallback is reachable from the PC automatic subnet");
        local.Address = IPAddress.Parse("192.168.3.8");
        local.Mask = IPAddress.Parse("255.255.254.0");
        Check(!ReachyEthernetDiscovery.EnumerateSmallSubnet(local).Any() &&
            ReachyEthernetDiscovery.EnumerateSmallSubnet(local, maxHostMask: 511).Count() == 509,
            "Wi-Fi discovery can cover a /23 without enlarging Ethernet discovery");
        var firstWifi = new ReachyEthernetDiscovery.Result { Host = "192.168.1.104", Port = 50055 };
        var sameWifi = new ReachyEthernetDiscovery.Result { Host = firstWifi.Host, Port = 3972 };
        var secondWifi = new ReachyEthernetDiscovery.Result { Host = "192.168.1.105", Port = 50055 };
        Check(ReachyEthernetDiscovery.SelectWifiResult(new[] { null, firstWifi, sameWifi }) == firstWifi && firstWifi.Wireless,
            "several ports of one Reachy resolve to one Wi-Fi robot");
        Check(ReachyEthernetDiscovery.SelectWifiResult(new[] { firstWifi, secondWifi }).Ambiguous,
            "two discovered Reachys require an explicit choice");
        Check(!ReachyEthernetDiscovery.SelectWifiResult(Array.Empty<ReachyEthernetDiscovery.Result>()).Found,
            "no verified Wi-Fi response leaves the client disconnected");

        var service = new RobotService();
        var port = new ServerPort("127.0.0.1", 0, ServerCredentials.Insecure);
        var server = new Server { Services = { JointService.BindService(service) }, Ports = { port } };
        server.Start();
        int boundPort = server.Ports.Single().BoundPort;
        try
        {
            var result = await ReachyEthernetDiscovery.VerifyServiceAsync("127.0.0.1", boundPort, "Fixture Ethernet", CancellationToken.None);
            Check(result != null && result.Found && result.Port == boundPort && result.InterfaceName == "Fixture Ethernet",
                "Reachy joint service is verified and discovered settings are returned");
            Check(service.ReadCalls == 1 && service.PositionCalls == 1 && service.MotionCalls == 0,
                "discovery reads joint positions without sending motion commands");
            service.Position = null;
            Check(await ReachyEthernetDiscovery.VerifyServiceAsync("127.0.0.1", boundPort, "Fixture", CancellationToken.None) == null,
                "SDK with joint names but missing positions is rejected");
            service.Position = float.NaN;
            Check(await ReachyEthernetDiscovery.VerifyServiceAsync("127.0.0.1", boundPort, "Fixture", CancellationToken.None) == null,
                "SDK with invalid joint positions is rejected");
            service.Names = new string[0];
            Check(await ReachyEthernetDiscovery.VerifyServiceAsync("127.0.0.1", boundPort, "Fixture", CancellationToken.None) == null,
                "empty joint service is rejected");
            service.Names = new[] { "unrelated_motor" };
            Check(await ReachyEthernetDiscovery.VerifyServiceAsync("127.0.0.1", boundPort, "Fixture", CancellationToken.None) == null,
                "unrelated robot joint names are rejected");
        }
        finally { await server.ShutdownAsync(); }

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            int portNumber = ((IPEndPoint)listener.LocalEndpoint).Port;
            var stopwatch = Stopwatch.StartNew();
            Check(await ReachyEthernetDiscovery.VerifyServiceAsync("127.0.0.1", portNumber, "Fixture", CancellationToken.None) == null &&
                stopwatch.Elapsed < TimeSpan.FromSeconds(4), "an open TCP port without Reachy is rejected within the deadline");
            using (var cancellation = new CancellationTokenSource(100))
            {
                bool canceled = false;
                try { await ReachyEthernetDiscovery.VerifyServiceAsync("127.0.0.1", portNumber, "Fixture", cancellation.Token); }
                catch (OperationCanceledException) { canceled = true; }
                Check(canceled, "shutdown cancellation interrupts an outstanding probe");
            }
        }
        finally { listener.Stop(); }

        if (live)
        {
            using (var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(12)))
            {
                var result = await ReachyEthernetDiscovery.DiscoverAsync(new[] { "192.168.1.109" }, new[] { 50055, 3972 }, cancellation.Token);
                Console.WriteLine("LIVE: " + result.Message);
                var routes = await ReachyEthernetDiscovery.FindManagementRoutesAsync(Array.Empty<string>(), null, cancellation.Token);
                Console.WriteLine("LIVE SSH routes: " + string.Join(", ", routes.Select(route => route.host + " via " + route.source)));
                Check(routes.Where(route => route.host.Contains(":")).All(route =>
                    IPAddress.TryParse(route.host, out var peer) && IPAddress.TryParse(route.source, out var source) &&
                    peer.IsIPv6LinkLocal && source.IsIPv6LinkLocal && peer.ScopeId != 0 && peer.ScopeId == source.ScopeId),
                    "IPv6 management probes are scoped to their wired interface");
            }
        }
        if (wifiLive)
        {
            using (var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(25)))
            {
                var elapsed = Stopwatch.StartNew();
                var result = await ReachyEthernetDiscovery.DiscoverWifiAsync(new[] { "192.168.1.118" },
                    new[] { 50055, 3972 }, cancellation.Token);
                Console.WriteLine($"LIVE Wi-Fi ({elapsed.Elapsed.TotalSeconds:F1}s): {result.Message}");
                Check(result.Found && result.Wireless && result.Host != "192.168.1.118" &&
                    ReachyEthernetDiscovery.FindWifiSource(result.Host) != null,
                    "stale saved IP is replaced by a read-only verified Reachy on the Wi-Fi route");
            }
        }
        Console.WriteLine("All " + _checks + " checks passed.");
    }

    private static int Main(string[] args)
    {
        try { RunAsync(args.Contains("--live"), args.Contains("--wifi-live")).GetAwaiter().GetResult(); return 0; }
        catch (Exception exception) { Console.Error.WriteLine(exception); return 1; }
    }
}
