using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

namespace Remote4K
{
    static class Program
    {
        [STAThread]
        static int Main(string[] arguments)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
            if (arguments.Length == 1 && (arguments[0] == "--setup" || arguments[0] == "--setup-host"))
            {
                try { Platform.Setup(arguments[0] == "--setup-host"); return 0; }
                catch (Exception error)
                {
                    MessageBox.Show(error.Message, "Remote4K", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return 1;
                }
            }
            if (!Environment.Is64BitOperatingSystem ||
                Environment.GetEnvironmentVariable("PROCESSOR_ARCHITECTURE") != "AMD64")
            {
                MessageBox.Show("此版本支持 Windows x64。", "Remote4K");
                return 1;
            }

            Directory.CreateDirectory(Platform.Home);
            if (arguments.Length == 2 && arguments[0] == "--invite")
            {
                const string prefix = "remote4k://pair/";
                var uri = arguments[1];
                if (!uri.StartsWith(prefix, StringComparison.Ordinal) || !Platform.IsKey(uri.Substring(prefix.Length)))
                    return 1;
                File.WriteAllText(Path.Combine(Platform.Home, "incoming"), uri.Substring(prefix.Length));
            }

            bool first;
            using (var instance = new Mutex(true, @"Local\Remote4K-" +
                System.Security.Principal.WindowsIdentity.GetCurrent().User.Value, out first))
            {
                if (!first) return 0;
                try
                {
                    DesktopForm.RegisterLinks();
                    Application.Run(new DesktopForm(new Broker(BuildConfig.BrokerOrigin),
                        arguments.Length == 1 && arguments[0] == "--background"));
                    return 0;
                }
                catch (Exception error)
                {
                    MessageBox.Show(error.Message, "Remote4K", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return 1;
                }
            }
        }
    }

    sealed class DesktopForm : Form
    {
        readonly Broker broker;
        readonly bool background;
        readonly FlowLayoutPanel stack = new FlowLayoutPanel();
        readonly Label state = new Label();
        readonly ComboBox devices = new ComboBox();
        readonly Button invite = new Button();
        readonly Button paste = new Button();
        readonly Button connect = new Button();
        readonly Button revoke = new Button();
        readonly System.Windows.Forms.Timer poll = new System.Windows.Forms.Timer { Interval = 3000 };
        readonly NotifyIcon tray;
        Gateway gateway;
        bool hostPrepared;
        bool registered;
        bool busy;
        bool quit;
        bool allowNetworkChange;
        string myAddress;
        string lastPublished;
        string inviteToken;
        string autoConnectId;
        Pair[] pairs = new Pair[0];

        internal DesktopForm(Broker broker, bool background)
        {
            this.broker = broker;
            this.background = background;
            hostPrepared = File.Exists(Path.Combine(Platform.Home, "host-ready"));
            Text = "Remote4K";
            ClientSize = new Size(490, 358);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            Font = new Font("Microsoft YaHei UI", 10);
            BackColor = Color.White;
            stack.Dock = DockStyle.Fill;
            stack.Padding = new Padding(22, 16, 22, 12);
            stack.FlowDirection = FlowDirection.TopDown;
            stack.WrapContents = false;
            Controls.Add(stack);
            stack.Controls.Add(new Label { Text = "我的远程桌面", AutoSize = true, Font = new Font(Font.FontFamily, 18, FontStyle.Bold) });
            Configure(connect, "连接我的电脑", async () => await Connect());
            Configure(invite, "邀请我的另一台电脑", async () => await Invite());
            Configure(paste, "粘贴邀请", async () => await Claim(Clipboard.ContainsText() ? Clipboard.GetText() : ""));
            devices.Width = 430;
            devices.DropDownStyle = ComboBoxStyle.DropDownList;
            devices.SelectedIndexChanged += (sender, args) => UpdateButtons();
            stack.Controls.Add(devices);
            Configure(revoke, "撤销这台设备的权限", async () => await Revoke());
            state.Size = new Size(433, 65);
            state.Text = "正在连接配对服务…";
            stack.Controls.Add(state);
            var menu = new ContextMenuStrip();
            menu.Items.Add("打开 Remote4K", null, (sender, args) => Reveal());
            menu.Items.Add("退出并关闭远控通道", null, (sender, args) =>
            {
                quit = true;
                Close();
            });
            tray = new NotifyIcon { Icon = SystemIcons.Application, Text = "Remote4K", ContextMenuStrip = menu };
            tray.DoubleClick += (sender, args) => Reveal();
            Shown += async (sender, args) =>
            {
                if (background) { tray.Visible = true; Hide(); }
                await Work(RefreshPairings);
                poll.Start();
            };
            poll.Tick += async (sender, args) => await Work(RefreshPairings);
            FormClosing += (sender, args) =>
            {
                if (hostPrepared && !quit && args.CloseReason == CloseReason.UserClosing)
                {
                    args.Cancel = true;
                    tray.Visible = true;
                    Hide();
                    return;
                }
                poll.Stop();
                if (gateway != null) gateway.Dispose();
                tray.Dispose();
            };
            UpdateButtons();
        }

        internal static void RegisterLinks()
        {
            if (!String.Equals(Application.ExecutablePath, Platform.InstalledApp, StringComparison.OrdinalIgnoreCase))
                File.Copy(Application.ExecutablePath, Platform.InstalledApp, true);
            using (var type = Registry.CurrentUser.CreateSubKey(@"Software\Classes\remote4k"))
            {
                type.SetValue("", "URL:Remote4K invitation");
                type.SetValue("URL Protocol", "");
                using (var command = type.CreateSubKey(@"shell\open\command"))
                    command.SetValue("", Platform.Quote(Platform.InstalledApp) + " --invite \"%1\"");
            }
        }

        void Reveal() { Show(); WindowState = FormWindowState.Normal; Activate(); }

        void Configure(Button button, string text, Func<Task> action)
        {
            button.Text = text;
            button.Size = new Size(430, 37);
            button.Click += async (sender, args) => await Work(action);
            stack.Controls.Add(button);
        }

        void UpdateButtons()
        {
            var selection = devices.SelectedItem as Pair;
            connect.Enabled = !busy && pairs.Any(p => p.role == "controller" && p.status == "approved");
            invite.Enabled = !busy;
            paste.Enabled = !busy;
            revoke.Enabled = !busy && selection != null && selection.role == "host" && selection.status == "approved";
        }

        async Task Work(Func<Task> action)
        {
            if (busy || IsDisposed) return;
            busy = true;
            UpdateButtons();
            try { await action(); }
            catch (Exception error)
            {
                if (!IsDisposed) state.Text = error is System.Net.Sockets.SocketException
                    ? "暂时无法连接对方。请确认被控端开机且 Remote4K 正在运行。" : error.Message;
            }
            finally
            {
                busy = false;
                if (!IsDisposed) UpdateButtons();
            }
        }

        async Task Register()
        {
            if (registered) return;
            await broker.Call<Reply>("register", new { name = Environment.MachineName });
            registered = true;
        }

        async Task RefreshPairings()
        {
            await Register();
            var delivery = Path.Combine(Platform.Home, "incoming");
            if (File.Exists(delivery))
            {
                inviteToken = File.ReadAllText(delivery);
                File.Delete(delivery);
                Reveal();
            }
            if (Platform.IsKey(inviteToken))
            {
                string incoming = inviteToken;
                inviteToken = null;
                await Claim(broker.Origin + "/pair#" + incoming);
            }

            pairs = (await broker.Call<Reply>("state", new {})).pairs ?? new Pair[0];
            if (gateway != null) gateway.Update(pairs);
            ShowDevices();
            var initialPair = pairs.FirstOrDefault(p => p.id == autoConnectId && p.status == "approved");
            if (initialPair != null)
            {
                await EnsureNetwork();
                if (Platform.OverlayIp(initialPair.ip))
                {
                    autoConnectId = null;
                    await Gateway.Connect(initialPair, myAddress);
                    state.Text = "已打开 RustDesk 远控窗口。";
                    return;
                }
                state.Text = "已授权，正在等待被控端启用通道…";
                return;
            }

            foreach (var p in pairs.Where(p => p.role == "host" && p.status == "pending"))
            {
                Reveal();
                var message = "设备「" + p.peer + "」请求控制这台电脑。\n\n请确认另一台电脑显示相同的核对码 " +
                    p.code + "。\n\n选择「是」即允许并记住这台设备。";
                var decision = MessageBox.Show(this, message, "允许并记住设备", MessageBoxButtons.YesNo,
                    MessageBoxIcon.Question, MessageBoxDefaultButton.Button2);
                var accept = decision == DialogResult.Yes;
                if (accept)
                {
                    await ConfirmProfile();
                    await PrepareHost();
                }
                await broker.Call<Reply>("decision", new { id = p.id, accept });
            }

            if (pairs.Any(p => p.role == "host" && p.status == "pending"))
            {
                pairs = (await broker.Call<Reply>("state", new {})).pairs ?? new Pair[0];
                ShowDevices();
            }
            if (pairs.Any(p => p.role == "host" && p.status == "approved") && hostPrepared)
            {
                var active = await Task.Run(() => Overlay.Current(broker));
                if (active.Length == 0 && !allowNetworkChange && await Task.Run(() => Overlay.HasOtherProfile(broker)))
                {
                    if (Visible) await ConfirmProfile();
                    else { if (gateway != null) { gateway.Dispose(); gateway = null; } return; }
                }
                await EnsureNetwork(false);
                if (gateway == null)
                {
                    var ready = new Gateway(Platform.Secret("engine", false));
                    try { await Task.Run(() => Overlay.PublishGateway()); gateway = ready; }
                    catch { ready.Dispose(); throw; }
                }
                gateway.Update(pairs);
                await PublishAddress();
                var supports4K = Screen.AllScreens.Any(s => s.Bounds.Width >= 3840 && s.Bounds.Height >= 2160);
                state.Text = supports4K ? "可远控。已检测到 3840×2160 或更高分辨率。" :
                    "可远控。当前被控屏幕低于 3840×2160。";
            }
            else if (gateway != null)
            {
                gateway.Dispose();
                gateway = null;
            }
            else
            {
                var pending = pairs.FirstOrDefault(p => p.role == "controller" && p.status == "pending");
                if (pending != null) state.Text = "等待被控电脑允许。核对码 " + pending.code;
                else if (pairs.Any(p => p.role == "controller")) state.Text = "选择设备后点击「连接我的电脑」。";
                else if (!state.Text.Contains("邀请")) state.Text = "可邀请另一台电脑，或粘贴收到的邀请。";
            }
        }

        void ShowDevices()
        {
            var selection = devices.SelectedItem as Pair;
            var oldId = selection == null ? "" : selection.id;
            devices.BeginUpdate();
            devices.Items.Clear();
            devices.Items.AddRange(pairs.Cast<object>().ToArray());
            if (devices.Items.Count != 0)
            {
                var index = Array.FindIndex(pairs, item => item.id == oldId);
                devices.SelectedIndex = Math.Max(0, index);
            }
            devices.EndUpdate();
        }

        async Task Invite()
        {
            await Register();
            var response = await broker.Call<Reply>("invite", new {});
            Clipboard.SetText(response.url);
            state.Text = "邀请已复制。把链接发到另一台电脑，10 分钟内使用。";
        }

        async Task Claim(string link)
        {
            Uri uri;
            if (!Uri.TryCreate(link.Trim(), UriKind.Absolute, out uri) ||
                uri.GetLeftPart(UriPartial.Authority) != broker.Origin || uri.AbsolutePath != "/pair"
                || uri.Query.Length != 0 || !Platform.IsKey(uri.Fragment.TrimStart('#')))
                throw new InvalidOperationException("请复制完整的 Remote4K 邀请链接。");
            await Register();
            var pair = await broker.Call<Pair>("claim", new { invite = uri.Fragment.Substring(1) });
            autoConnectId = pair.id;
            state.Text = "等待被控电脑允许。核对码 " + pair.code;
        }

        async Task ConfirmProfile()
        {
            if (allowNetworkChange || !await Task.Run(() => Overlay.HasOtherProfile(broker))) return;
            if (MessageBox.Show(this,
                "本机另有一个 Tailscale 网络正在使用。远控时需要切换到 Remote4K 网络。是否继续？",
                "切换远控网络", MessageBoxButtons.YesNo, MessageBoxIcon.Question,
                MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                throw new InvalidOperationException("已取消网络切换。");
            allowNetworkChange = true;
        }

        async Task PrepareHost()
        {
            if (hostPrepared) return;
            if (File.Exists(Platform.RustDesk) && MessageBox.Show(this,
                "本机已有 RustDesk。作为被控端启用时会把 RustDesk 的接入设置改为 Remote4K 专用。继续？",
                "使用已有 RustDesk", MessageBoxButtons.YesNo, MessageBoxIcon.Question,
                MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                throw new InvalidOperationException("已取消使用已有 RustDesk。");
            Platform.Secret("engine", true);
            state.Text = "正在准备被控端组件…";
            await Task.Run(() => Platform.Elevate("--setup-host"));
            hostPrepared = true;
            Platform.EnableAutostart();
        }

        async Task EnsureNetwork(bool publish = true)
        {
            await ConfirmProfile();
            if (!File.Exists(Platform.RustDesk) || !File.Exists(Platform.Tailscale))
            {
                state.Text = "正在下载并安装远控组件…";
                await Task.Run(() => Platform.Elevate("--setup"));
            }
            myAddress = await Overlay.Join(broker);
            if (publish) await PublishAddress();
        }

        async Task PublishAddress()
        {
            if (myAddress != lastPublished)
            {
                await broker.Call<Reply>("address", new { ip = myAddress });
                lastPublished = myAddress;
            }
        }

        async Task Connect()
        {
            var selected = devices.SelectedItem as Pair;
            var pair = selected != null && selected.role == "controller" && selected.status == "approved" ? selected :
                pairs.FirstOrDefault(item => item.role == "controller" && item.status == "approved");
            if (pair == null) return;
            await EnsureNetwork();
            var fresh = await broker.Call<Reply>("state", new {});
            pair = fresh.pairs.FirstOrDefault(p => p.id == pair.id && p.status == "approved");
            if (pair == null) throw new InvalidOperationException("这台电脑已撤销授权。");
            await Gateway.Connect(pair, myAddress);
            state.Text = "已打开 RustDesk 远控窗口。";
        }

        async Task Revoke()
        {
            var pair = devices.SelectedItem as Pair;
            if (pair == null || pair.role != "host") return;
            await broker.Call<Reply>("revoke", new { id = pair.id });
            if (gateway != null) gateway.Revoke(pair.id);
            await RefreshPairings();
            state.Text = "已撤销「" + pair.peer + "」的远控权限。";
        }
    }
}
