using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Remote4K
{
    sealed class Gateway : IDisposable
    {
        readonly TcpListener listener;
        readonly string engineSecret;
        readonly object sync = new object();
        readonly Dictionary<string, string> authorized = new Dictionary<string, string>();
        readonly Dictionary<TcpClient, string> sessions = new Dictionary<TcpClient, string>();
        DateTime validUntil;
        volatile bool disposed;

        internal Gateway(string engineSecret)
        {
            this.engineSecret = engineSecret;
            listener = new TcpListener(IPAddress.Loopback, Platform.GatewayPort);
            listener.ExclusiveAddressUse = true;
            listener.Start(16);
            Accept();
        }

        internal void Update(IEnumerable<Pair> pairs)
        {
            lock (sync)
            {
                authorized.Clear();
                foreach (var pair in pairs.Where(p => p.role == "host" && p.status == "approved"))
                    if (Platform.IsKey(pair.id) && Platform.IsKey(pair.key)) authorized.Add(pair.id, pair.key);
                validUntil = DateTime.UtcNow.AddSeconds(35);
                foreach (var session in sessions)
                    if (session.Value != null && !authorized.ContainsKey(session.Value)) session.Key.Close();
            }
        }

        internal void Revoke(string id)
        {
            lock (sync)
            {
                authorized.Remove(id);
                foreach (var session in sessions)
                    if (session.Value == id) session.Key.Close();
            }
        }

        async void Accept()
        {
            while (!disposed)
            {
                TcpClient client;
                try { client = await listener.AcceptTcpClientAsync().ConfigureAwait(false); }
                catch (ObjectDisposedException) { return; }
                catch (SocketException) { return; }
                lock (sync)
                {
                    if (disposed || sessions.Count >= 16)
                    {
                        client.Close();
                        continue;
                    }
                    sessions.Add(client, null);
                }
                Forward(client);
            }
        }

        async void Forward(TcpClient remote)
        {
            try
            {
                using (remote)
                using (var engine = new TcpClient())
                {
                    var stream = remote.GetStream();
                    var nonce = RandomData();
                    string id;
                    using (var deadline = new Timer(_ => remote.Close(), null, 8000, Timeout.Infinite))
                    {
                        await stream.WriteAsync(nonce, 0, nonce.Length).ConfigureAwait(false);
                        var hello = await Read(stream, 128).ConfigureAwait(false);
                        id = Encoding.ASCII.GetString(hello, 0, 64);
                        var clientNonce = hello.Skip(64).Take(32).ToArray();
                        var proof = hello.Skip(96).ToArray();
                        string key;
                        lock (sync)
                        {
                            if (disposed || validUntil < DateTime.UtcNow || !Platform.IsKey(id)
                                || !authorized.TryGetValue(id, out key)
                                || !Same(proof, Proof(key, "client", id, nonce, clientNonce))) return;
                            sessions[remote] = id;
                        }
                        var reply = Proof(key, "host", id, nonce, clientNonce)
                            .Concat(Encoding.ASCII.GetBytes(engineSecret)).ToArray();
                        await engine.ConnectAsync(IPAddress.Loopback, Platform.EnginePort).ConfigureAwait(false);
                        await stream.WriteAsync(reply, 0, reply.Length).ConfigureAwait(false);
                    }
                    using (var lease = new Timer(_ =>
                    {
                        lock (sync)
                            if (validUntil < DateTime.UtcNow || !authorized.ContainsKey(id)) remote.Close();
                    }, null, 2000, 2000))
                        await Relay(stream, engine.GetStream()).ConfigureAwait(false);
                }
            }
            catch (IOException) {}
            catch (SocketException) {}
            catch (ObjectDisposedException) {}
            finally { lock (sync) sessions.Remove(remote); }
        }

        internal static async Task Connect(Pair pair, string localIp)
        {
            if (!Platform.IsKey(pair.id) || !Platform.IsKey(pair.key)
                || !Platform.OverlayIp(pair.ip) || !Platform.IsOverlayInterface(localIp))
                throw new InvalidOperationException("请等被控电脑准备好后重试。");
            var remote = new TcpClient(new IPEndPoint(IPAddress.Parse(localIp), 0));
            var local = new TcpListener(IPAddress.Loopback, 0);
            try
            {
                string secret;
                using (var deadline = new Timer(_ => remote.Close(), null, 8000, Timeout.Infinite))
                {
                    await remote.ConnectAsync(IPAddress.Parse(pair.ip), Platform.OverlayPort);
                    var stream = remote.GetStream();
                    var nonce = await Read(stream, 32);
                    var clientNonce = RandomData();
                    var hello = Encoding.ASCII.GetBytes(pair.id).Concat(clientNonce)
                        .Concat(Proof(pair.key, "client", pair.id, nonce, clientNonce)).ToArray();
                    await stream.WriteAsync(hello, 0, hello.Length);
                    var reply = await Read(stream, 96);
                    if (!Same(reply.Take(32).ToArray(), Proof(pair.key, "host", pair.id, nonce, clientNonce)))
                        throw new InvalidDataException("被控端的设备授权校验失败。");
                    secret = Encoding.ASCII.GetString(reply, 32, 64);
                }
                local.ExclusiveAddressUse = true;
                local.Start(1);
                Platform.OpenDesktop(((IPEndPoint)local.LocalEndpoint).Port, secret);
                ConnectDesktop(local, remote);
            }
            catch
            {
                local.Stop();
                remote.Close();
                throw;
            }
        }

        static async void ConnectDesktop(TcpListener local, TcpClient remote)
        {
            using (remote)
            using (var wait = new Timer(_ => local.Stop(), null, 15000, Timeout.Infinite))
            {
                try
                {
                    using (var desktop = await local.AcceptTcpClientAsync().ConfigureAwait(false))
                    {
                        local.Stop();
                        await Relay(desktop.GetStream(), remote.GetStream()).ConfigureAwait(false);
                    }
                }
                catch (IOException) {}
                catch (SocketException) {}
                catch (ObjectDisposedException) {}
                catch (InvalidOperationException) {}
                finally { local.Stop(); }
            }
        }

        static async Task Relay(Stream left, Stream right)
        {
            var toLeft = right.CopyToAsync(left);
            var toRight = left.CopyToAsync(right);
            var completed = await Task.WhenAny(toLeft, toRight).ConfigureAwait(false);
            await completed.ConfigureAwait(false);
        }

        static byte[] RandomData()
        {
            var bytes = new byte[32];
            using (var random = RandomNumberGenerator.Create()) random.GetBytes(bytes);
            return bytes;
        }

        static byte[] Proof(string key, string role, string id, byte[] nonce, byte[] clientNonce)
        {
            using (var mac = new HMACSHA256(Platform.Bytes(key)))
                return mac.ComputeHash(Encoding.ASCII.GetBytes("Remote4K/v1:" + role + ":" + id)
                    .Concat(nonce).Concat(clientNonce).ToArray());
        }

        static bool Same(byte[] a, byte[] b)
        {
            if (a.Length != b.Length) return false;
            int difference = 0;
            for (int index = 0; index < a.Length; ++index) difference |= a[index] ^ b[index];
            return difference == 0;
        }

        static async Task<byte[]> Read(Stream stream, int length)
        {
            var data = new byte[length];
            for (int offset = 0; offset < length;)
            {
                var read = await stream.ReadAsync(data, offset, length - offset).ConfigureAwait(false);
                if (read == 0) throw new EndOfStreamException();
                offset += read;
            }
            return data;
        }

        public void Dispose()
        {
            lock (sync)
            {
                if (disposed) return;
                disposed = true;
                listener.Stop();
                foreach (var client in sessions.Keys) client.Close();
            }
        }
    }
}
