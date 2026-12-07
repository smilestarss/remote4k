using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;

namespace Remote4K
{
    static class Platform
    {
        internal const int OverlayPort = 42118;
        internal const int EnginePort = 42119;
        internal const int GatewayPort = 42120;
        internal static readonly string Home = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Remote4K");
        internal static readonly string InstalledApp = Path.Combine(Home, "Remote4K.exe");
        internal static readonly JavaScriptSerializer Json = new JavaScriptSerializer();
        internal static readonly HttpClient Http = new HttpClient(new HttpClientHandler
        {
            AllowAutoRedirect = false
        }) { Timeout = TimeSpan.FromSeconds(18) };
        static readonly string ProgramFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        internal static string Tailscale { get { return Path.Combine(ProgramFiles, @"Tailscale\tailscale.exe"); } }
        internal static string RustDesk
        {
            get
            {
                using (var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\RustDesk"))
                {
                    var path = key == null ? null : key.GetValue("InstallLocation") as string;
                    if (!String.IsNullOrWhiteSpace(path) && Path.IsPathRooted(path))
                    {
                        string exe = Path.Combine(path, "RustDesk.exe");
                        if (File.Exists(exe)) return exe;
                    }
                }
                using (var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\RustDesk"))
                {
                    var value = key == null ? null : key.GetValue("ImagePath") as string;
                    var match = Regex.Match(value ?? "", "^(?:\"([^\"]+\\.exe)\"|(.+?\\.exe))(?:\\s|$)", RegexOptions.IgnoreCase);
                    if (match.Success)
                    {
                        var exe = Environment.ExpandEnvironmentVariables(match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value);
                        if (Path.IsPathRooted(exe) && File.Exists(exe)) return exe;
                    }
                }
                return Path.Combine(ProgramFiles, @"RustDesk\RustDesk.exe");
            }
        }

        internal static string RandomHex()
        {
            var bytes = new byte[32];
            using (var random = RandomNumberGenerator.Create()) random.GetBytes(bytes);
            return Hex(bytes);
        }

        internal static string Hex(byte[] bytes) { return BitConverter.ToString(bytes).Replace("-", "").ToLowerInvariant(); }
        internal static byte[] Bytes(string hex)
        {
            if (!IsKey(hex)) throw new InvalidDataException("设备授权格式错误。");
            return Enumerable.Range(0, 32).Select(i => Convert.ToByte(hex.Substring(i * 2, 2), 16)).ToArray();
        }
        internal static bool IsKey(string value) { return value != null && Regex.IsMatch(value, @"\A[a-f0-9]{64}\z"); }

        internal static string Secret(string name, bool create)
        {
            Directory.CreateDirectory(Home);
            var path = Path.Combine(Home, name + ".bin");
            if (!File.Exists(path))
            {
                if (!create) throw new InvalidOperationException("请以当前 Windows 管理员账户完成首次配置。");
                var protectedBytes = ProtectedData.Protect(Encoding.ASCII.GetBytes(RandomHex()), null, DataProtectionScope.CurrentUser);
                try
                {
                    using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        file.Write(protectedBytes, 0, protectedBytes.Length);
                }
                catch (IOException) { if (!File.Exists(path)) throw; }
            }
            var value = Encoding.ASCII.GetString(ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser));
            if (!IsKey(value)) throw new InvalidDataException("本机密钥文件无效。");
            return value;
        }

        internal static bool OverlayIp(string value)
        {
            IPAddress address;
            if (!IPAddress.TryParse(value, out address) || address.ToString() != value) return false;
            var bytes = address.GetAddressBytes();
            return bytes.Length == 4 && bytes[0] == 100 && bytes[1] >= 64 && bytes[1] <= 127;
        }
        internal static bool IsOverlayInterface(string address)
        {
            return NetworkInterface.GetAllNetworkInterfaces().Any(nic =>
                (nic.Name.IndexOf("Tailscale", StringComparison.OrdinalIgnoreCase) >= 0
                || nic.Description.IndexOf("Tailscale", StringComparison.OrdinalIgnoreCase) >= 0)
                && nic.OperationalStatus == OperationalStatus.Up
                && nic.GetIPProperties().UnicastAddresses.Any(ip => ip.Address.ToString() == address));
        }

        internal static string Quote(string value)
        {
            return "\"" + Regex.Replace(value, "(\\\\*)\"|(\\\\+)$", match =>
                match.Groups[1].Success ? match.Groups[1].Value + match.Groups[1].Value + "\\\"" :
                match.Value + match.Value) + "\"";
        }

        internal static string Run(string exe, string args, string description, int seconds = 20)
        {
            var info = new ProcessStartInfo(exe, args)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using (var process = Process.Start(info))
            {
                var stdout = process.StandardOutput.ReadToEndAsync();
                var stderr = process.StandardError.ReadToEndAsync();
                if (!process.WaitForExit(seconds * 1000))
                {
                    try { process.Kill(); } catch (InvalidOperationException) {}
                    throw new InvalidOperationException(description + "超时。");
                }
                if (process.ExitCode != 0 && process.ExitCode != 3010)
                    throw new InvalidOperationException(description + "失败（" + process.ExitCode + "）。");
                Task.WaitAll(new Task[] { stdout, stderr });
                return stdout.Result.Trim();
            }
        }

        static bool Administrator()
        {
            using (var identity = WindowsIdentity.GetCurrent())
                return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }

        internal static void Elevate(string operation)
        {
            using (var process = Process.Start(new ProcessStartInfo(Application.ExecutablePath, operation)
            {
                UseShellExecute = true, Verb = "runas"
            }))
            {
                process.WaitForExit();
                if (process.ExitCode != 0) throw new InvalidOperationException("组件准备失败。");
            }
        }

        internal static void Setup(bool host)
        {
            if (!Administrator()) throw new InvalidOperationException("需要管理员权限来安装组件。");
            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
            if (!File.Exists(Tailscale))
                Install("https://pkgs.tailscale.com/stable/tailscale-setup-1.106.4-amd64.msi",
                    "9686848637e3f499532ef714bfe30709b15515f2b9a7173da95cc0ca549ac3ad", "Tailscale", "TS_NOLAUNCH=1");
            if (!File.Exists(RustDesk))
                Install("https://github.com/rustdesk/rustdesk/releases/download/1.5.4/rustdesk-1.5.4-x86_64.msi",
                    "ed73b724f3e35adadf5c8ec424a03fee88729b37b7553379719a50f2b99c65fd", "RustDesk",
                    "FIREWALLRULES=N INSTALLPRINTER=N CREATEDESKTOPSHORTCUTS=N");
            if (!File.Exists(RustDesk) || !File.Exists(Tailscale))
                throw new InvalidOperationException("组件安装后未找到程序。请重启电脑后重试。");
            if (!host) return;

            var secret = Secret("engine", false);
            SetOption("direct-server", "N");
            SetOption("whitelist", "127.0.0.1,::ffff:127.0.0.1");
            SetOption("custom-rendezvous-server", "127.0.0.1");
            SetOption("relay-server", "127.0.0.1");
            SetOption("approve-mode", "password");
            SetOption("verification-method", "use-permanent-password");
            SetOption("enable-terminal", "N");
            SetOption("enable-tunnel", "N");
            SetOption("enable-camera", "N");
            SetOption("direct-access-port", EnginePort.ToString());
            var result = Run(RustDesk, "--password " + secret, "设置本机远控凭据");
            if (!result.Contains("Done!")) throw new InvalidOperationException("RustDesk 未确认设置本机远控凭据。");
            SetOption("direct-server", "Y");
            File.WriteAllText(Path.Combine(Home, "host-ready"), RustDesk);
        }

        static void SetOption(string name, string value)
        {
            Run(RustDesk, "--option " + name + " " + value, "配置 RustDesk");
            var actual = Run(RustDesk, "--option " + name, "检查 RustDesk 设置");
            if (!String.Equals(actual, value, StringComparison.Ordinal))
                throw new InvalidOperationException("RustDesk 未应用设置 " + name + "。");
        }

        static void Install(string url, string sha256, string label, string flags)
        {
            string directory = Path.Combine(Path.GetTempPath(), "Remote4K-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            string package = Path.Combine(directory, label + ".msi");
            try
            {
                using (var web = new WebClient()) web.DownloadFile(url, package);
                using (var file = File.OpenRead(package))
                using (var sha = SHA256.Create())
                    if (Hex(sha.ComputeHash(file)) != sha256) throw new InvalidDataException(label + " 安装包校验失败。");
                Run(Path.Combine(Environment.SystemDirectory, "msiexec.exe"),
                    "/i " + Quote(package) + " /qn /norestart " + flags, "安装 " + label, 300);
            }
            finally
            {
                if (File.Exists(package)) File.Delete(package);
                Directory.Delete(directory);
            }
        }

        internal static void OpenDesktop(int port, string secret)
        {
            if (!IsKey(secret)) throw new InvalidDataException("连接凭据无效。");
            Process.Start(new ProcessStartInfo(RustDesk,
                "--connect 127.0.0.1:" + port + " --password " + secret) { UseShellExecute = false });
        }

        internal static void EnableAutostart()
        {
            Directory.CreateDirectory(Home);
            if (!String.Equals(Application.ExecutablePath, InstalledApp, StringComparison.OrdinalIgnoreCase))
                File.Copy(Application.ExecutablePath, InstalledApp, true);
            using (var key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run"))
                key.SetValue("Remote4K", Quote(InstalledApp) + " --background");
        }
    }

    sealed class Pair
    {
        public string id { get; set; }
        public string role { get; set; }
        public string status { get; set; }
        public string peer { get; set; }
        public string ip { get; set; }
        public string key { get; set; }
        public string code { get; set; }
        public override string ToString() { return peer + (status == "pending" ? "（等待确认）" : ""); }
    }

    sealed class Reply
    {
        public string id { get; set; }
        public string url { get; set; }
        public string key { get; set; }
        public string error { get; set; }
        public Pair[] pairs { get; set; }
    }

    sealed class Broker
    {
        internal readonly string Origin;
        readonly string deviceKey;
        internal Broker(string origin)
        {
            var uri = new Uri(origin);
            if (uri.Scheme != Uri.UriSchemeHttps || uri.AbsolutePath != "/" ||
                uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
                throw new ArgumentException("配对服务地址需为 HTTPS 域名。");
            Origin = uri.GetLeftPart(UriPartial.Authority);
            byte[] scope;
            using (var sha = SHA256.Create()) scope = sha.ComputeHash(Encoding.UTF8.GetBytes(Origin));
            deviceKey = Platform.Secret("device-" + Platform.Hex(scope), true);
        }
        internal string HostName
        {
            get
            {
                using (var sha = SHA256.Create())
                    return "r4k-" + Platform.Hex(sha.ComputeHash(Platform.Bytes(deviceKey))).Substring(0, 18);
            }
        }
        internal async Task<T> Call<T>(string endpoint, object body)
        {
            using (var request = new HttpRequestMessage(HttpMethod.Post, Origin + "/api/" + endpoint))
            {
                request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", deviceKey);
                request.Content = new StringContent(Platform.Json.Serialize(body), Encoding.UTF8, "application/json");
                using (var response = await Platform.Http.SendAsync(request))
                {
                    var text = await response.Content.ReadAsStringAsync();
                    if (!response.IsSuccessStatusCode)
                    {
                        string error = null;
                        try { error = Platform.Json.Deserialize<Reply>(text).error; } catch (ArgumentException) {}
                        throw new InvalidOperationException(error ?? "无法访问配对服务。");
                    }
                    return Platform.Json.Deserialize<T>(text);
                }
            }
        }
    }
}
