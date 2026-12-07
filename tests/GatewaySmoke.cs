using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Remote4K;

static class GatewaySmoke
{
    static int Main()
    {
        var mock = new TcpListener(IPAddress.Loopback, Platform.EnginePort);
        mock.ExclusiveAddressUse = true;
        mock.Start();
        try
        {
            var secret = Platform.RandomHex();
            var pair = new Pair
            {
                id = Platform.RandomHex(), key = Platform.RandomHex(), role = "host", status = "approved"
            };
            using (var gateway = new Gateway(secret))
            {
                Rejected(pair, pair.key);
                gateway.Update(new[] { pair });
                Rejected(pair, Platform.RandomHex());
                var engineTask = mock.AcceptTcpClientAsync();
                using (var client = Open(pair, pair.key))
                {
                    var network = client.GetStream();
                    if (Encoding.ASCII.GetString(Read(network, 96), 32, 64) != secret)
                        throw new Exception("Authorized gateway did not provide the test engine credential.");
                    if (!engineTask.Wait(3000)) throw new Exception("The gateway did not reach the test desktop.");
                    using (var engine = engineTask.Result)
                    {
                        engine.ReceiveTimeout = 3000;
                        network.WriteByte(42);
                        if (engine.GetStream().ReadByte() != 42) throw new Exception("Desktop bytes were not forwarded.");
                        engine.GetStream().WriteByte(77);
                        if (network.ReadByte() != 77) throw new Exception("Response bytes were not forwarded.");
                        gateway.Revoke(pair.id);
                        try { if (network.ReadByte() != -1) throw new Exception("Revoked connection remained open."); }
                        catch (IOException error) { CheckClosed(error); }
                    }
                }
                Rejected(pair, pair.key);
            }
            Console.WriteLine("Gateway smoke test passed.");
            return 0;
        }
        finally { mock.Stop(); }
    }

    static TcpClient Open(Pair pair, string key)
    {
        var client = new TcpClient { ReceiveTimeout = 3000, SendTimeout = 3000 };
        try
        {
            client.Connect(IPAddress.Loopback, Platform.GatewayPort);
            var stream = client.GetStream();
            var serverNonce = Read(stream, 32);
            var clientNonce = Platform.Bytes(Platform.RandomHex());
            byte[] mac;
            using (var hmac = new HMACSHA256(Platform.Bytes(key)))
                mac = hmac.ComputeHash(Encoding.ASCII.GetBytes("Remote4K/v1:client:" + pair.id)
                    .Concat(serverNonce).Concat(clientNonce).ToArray());
            var message = Encoding.ASCII.GetBytes(pair.id).Concat(clientNonce).Concat(mac).ToArray();
            stream.Write(message, 0, message.Length);
            return client;
        }
        catch { client.Dispose(); throw; }
    }

    static void Rejected(Pair pair, string key)
    {
        using (var client = Open(pair, key))
        {
            try
            {
                if (client.GetStream().ReadByte() != -1) throw new Exception("Gateway accepted an unauthorized client.");
            }
            catch (IOException error) { CheckClosed(error); }
        }
    }

    static void CheckClosed(IOException error)
    {
        var socket = error.InnerException as SocketException;
        if (socket == null || socket.SocketErrorCode != SocketError.ConnectionReset
            && socket.SocketErrorCode != SocketError.ConnectionAborted) throw error;
    }

    static byte[] Read(Stream source, int length)
    {
        var bytes = new byte[length];
        for (int offset = 0; offset < length;)
        {
            int read = source.Read(bytes, offset, length - offset);
            if (read == 0) throw new EndOfStreamException();
            offset += read;
        }
        return bytes;
    }
}
