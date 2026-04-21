using System;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Windows;
using System.Windows.Controls;

namespace TDM.Tabs.NetTools
{
    public partial class NetToolsTab : UserControl
    {
        public NetToolsTab()
        {
            InitializeComponent();
            LoadLocalInfo();
            StatusText.Text = "Ready.";
        }

        private void RefreshInfoBtn_Click(object sender, RoutedEventArgs e)
        {
            LoadLocalInfo();
            StatusText.Text = "Network info refreshed.";
        }

        private void LoadLocalInfo()
        {
            var sb = new StringBuilder();

            var interfaces = NetworkInterface
                .GetAllNetworkInterfaces()
                .Where(n =>
                    n.OperationalStatus == OperationalStatus.Up
                    && n.NetworkInterfaceType != NetworkInterfaceType.Loopback
                )
                .ToList();

            if (interfaces.Count == 0)
            {
                LocalInfoBox.Text = "No active network adapters found.";
                return;
            }

            foreach (var nic in interfaces)
            {
                var ipProps = nic.GetIPProperties();
                var ipv4 = ipProps
                    .UnicastAddresses.Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork)
                    .Select(a => a.Address.ToString())
                    .ToList();

                if (ipv4.Count == 0)
                    continue;

                sb.AppendLine($"Adapter: {nic.Name}");
                sb.AppendLine($"Type:    {nic.NetworkInterfaceType}");
                foreach (var ip in ipv4)
                    sb.AppendLine($"IPv4:    {ip}");

                var gateway = ipProps
                    .GatewayAddresses.FirstOrDefault(g => g.Address.AddressFamily == AddressFamily.InterNetwork)
                    ?.Address.ToString();
                if (!string.IsNullOrWhiteSpace(gateway))
                    sb.AppendLine($"Gateway: {gateway}");

                sb.AppendLine();
            }

            LocalInfoBox.Text = sb.Length == 0 ? "No IPv4 data available." : sb.ToString();
        }

        private async void PingBtn_Click(object sender, RoutedEventArgs e)
        {
            var host = (PingHostBox.Text ?? "").Trim();
            if (string.IsNullOrWhiteSpace(host))
            {
                StatusText.Text = "Enter a host or IP to ping.";
                return;
            }

            PingBtn.IsEnabled = false;
            StatusText.Text = $"Pinging {host}...";

            try
            {
                using var ping = new Ping();
                var reply = await ping.SendPingAsync(host, 2500);

                if (reply.Status == IPStatus.Success)
                {
                    PingOutputBox.Text =
                        $"Host: {host}\n"
                        + $"Address: {reply.Address}\n"
                        + $"Roundtrip: {reply.RoundtripTime} ms\n"
                        + "Status: Success";
                    StatusText.Text = "Ping completed.";
                }
                else
                {
                    PingOutputBox.Text = $"Host: {host}\nStatus: {reply.Status}";
                    StatusText.Text = "Ping failed.";
                }
            }
            catch (Exception ex)
            {
                PingOutputBox.Text = $"Ping error: {ex.Message}";
                StatusText.Text = "Ping failed.";
            }
            finally
            {
                PingBtn.IsEnabled = true;
            }
        }

        private async void DnsBtn_Click(object sender, RoutedEventArgs e)
        {
            var host = (DnsHostBox.Text ?? "").Trim();
            if (string.IsNullOrWhiteSpace(host))
            {
                StatusText.Text = "Enter a host for DNS lookup.";
                return;
            }

            DnsBtn.IsEnabled = false;
            StatusText.Text = $"Resolving {host}...";

            try
            {
                var addresses = await Dns.GetHostAddressesAsync(host);
                if (addresses.Length == 0)
                {
                    DnsOutputBox.Text = "No addresses found.";
                    StatusText.Text = "DNS lookup completed.";
                    return;
                }

                var sb = new StringBuilder();
                sb.AppendLine($"Host: {host}");
                sb.AppendLine("Addresses:");
                foreach (var address in addresses)
                    sb.AppendLine($"- {address}");

                DnsOutputBox.Text = sb.ToString();
                StatusText.Text = "DNS lookup completed.";
            }
            catch (Exception ex)
            {
                DnsOutputBox.Text = $"DNS lookup error: {ex.Message}";
                StatusText.Text = "DNS lookup failed.";
            }
            finally
            {
                DnsBtn.IsEnabled = true;
            }
        }
    }
}
