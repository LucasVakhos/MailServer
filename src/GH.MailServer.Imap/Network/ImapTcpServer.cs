
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace GH.MailServer.Imap.Network;

public class ImapTcpServer
{
    private readonly TcpListener _listener;

    public ImapTcpServer(int port = 143)
    {
        _listener = new TcpListener(IPAddress.Any, port);
    }

    public async Task StartAsync()
    {
        _listener.Start();
        while (true)
        {
            var client = await _listener.AcceptTcpClientAsync();
            _ = Task.Run(() => HandleClient(client));
        }
    }

    private async Task HandleClient(TcpClient client)
    {
        using var stream = client.GetStream();
        var buffer = new byte[4096];

        await stream.WriteAsync(Encoding.UTF8.GetBytes("* OK IMAP Server Ready
"));

        while (true)
        {
            int read = await stream.ReadAsync(buffer);
            if (read <= 0) break;

            var cmd = Encoding.UTF8.GetString(buffer, 0, read);

            var response = "* OK Command received " + cmd + "
";
            await stream.WriteAsync(Encoding.UTF8.GetBytes(response));
        }
    }
}
