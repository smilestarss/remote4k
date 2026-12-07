using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace Remote4K
{
    static class Overlay
    {
        sealed class NodeStatus
        {
            public string BackendState { get; set; }
            public SelfNode Self { get; set; }
        }
        sealed class SelfNode
        {
            public string HostName { get; set; }
            public string[] TailscaleIPs { get; set; }
            public string[] Tags { get; set; }
        }

        static NodeStatus Status()
        {
            return Platform.Json.Deserialize<NodeStatus>(Platform.Run(Platform.Tailscale,
                "status --json", "检查 Tailscale"));
        }

        internal static string Current(Broker broker)
        {
            if (!File.Exists(Platform.Tailscale)) return "";
            var status = Status();
            if (status.BackendState != "Running" || status.Self == null ||
                status.Self.HostName != broker.HostName || status.Self.Tags == null ||
                !status.Self.Tags.Contains("tag:remote4k")) return "";
            return (status.Self.TailscaleIPs ?? new string[0]).FirstOrDefault(
                ip => Platform.OverlayIp(ip) && Platform.IsOverlayInterface(ip)) ?? "";
        }

        internal static bool HasOtherProfile(Broker broker)
        {
            if (!File.Exists(Platform.Tailscale)) return false;
            var status = Status();
            return status.Self != null && status.Self.TailscaleIPs != null
                && status.Self.TailscaleIPs.Length > 0 && status.Self.HostName != broker.HostName;
        }

        internal static async Task<string> Join(Broker broker)
        {
            var existing = await Task.Run(() => Current(broker));
            if (existing.Length != 0) return existing;
            existing = await Task.Run(() => Resume(broker));
            if (existing.Length != 0) return existing;
            var response = await broker.Call<Reply>("enroll", new {});
            if (response.key == null || !System.Text.RegularExpressions.Regex.IsMatch(
                response.key, @"\Atskey-auth-[A-Za-z0-9_-]{10,200}\z"))
                throw new InvalidDataException("入网密钥无效。");
            string path = Path.Combine(Platform.Home, "enroll-" + Guid.NewGuid().ToString("N"));
            try
            {
                File.WriteAllText(path, response.key);
                await Task.Run(() => Platform.Run(Platform.Tailscale,
                    "login --auth-key=" + Platform.Quote("file:" + path) + " --hostname=" + broker.HostName
                    + " --nickname=" + broker.HostName + " --accept-dns=false --accept-routes=false --shields-up=false",
                    "加入远控网络", 45));
            }
            finally { if (File.Exists(path)) File.Delete(path); }

            for (int attempt = 0; attempt < 15; ++attempt)
            {
                var address = await Task.Run(() => Current(broker));
                if (address.Length != 0) return address;
                await Task.Delay(1000);
            }
            throw new InvalidOperationException("Tailscale 未分配可用地址。");
        }

        static string Resume(Broker broker)
        {
            var status = Status();
            if (status.Self == null || status.Self.HostName != broker.HostName)
            {
                try { Platform.Run(Platform.Tailscale, "switch " + broker.HostName, "恢复远控网络", 10); }
                catch (InvalidOperationException) { return ""; }
                status = Status();
            }
            if (status.BackendState == "Stopped" && status.Self != null
                && status.Self.HostName == broker.HostName && status.Self.Tags != null
                && status.Self.Tags.Contains("tag:remote4k"))
                Platform.Run(Platform.Tailscale, "up --accept-dns=false --accept-routes=false --shields-up=false",
                    "恢复远控网络", 25);
            return Current(broker);
        }

        internal static void PublishGateway()
        {
            Platform.Run(Platform.Tailscale, "serve --bg --tcp=" + Platform.OverlayPort
                + " tcp://127.0.0.1:" + Platform.GatewayPort, "开启私有远控通道");
        }
    }
}
