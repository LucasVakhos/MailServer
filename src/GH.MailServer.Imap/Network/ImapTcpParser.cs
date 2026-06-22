
using System.Net.Sockets;
using System.Text;

namespace GH.MailServer.Imap.Network;

public class ImapTcpParser
{
    public async Task Handle(TcpClient client)
    {
        var stream = client.GetStream();
        var buffer = new byte[8192];

        await Send(stream, "* OK IMAP Ready");

        while (true)
        {
            int read = await stream.ReadAsync(buffer);
            if (read <= 0) break;

            var input = Encoding.UTF8.GetString(buffer,0,read).Trim();

            var parts = input.Split(' ',2);
            var tag = parts[0];
            var cmd = parts.Length>1 ? parts[1] : "";

            var response = Process(tag, cmd);
            await Send(stream, response);
        }
    }

    string Process(string tag, string cmd)
    {
        cmd = cmd.ToUpperInvariant();

        if (cmd.StartsWith("CAPABILITY"))
            return "* CAPABILITY IMAP4rev1 IDLE UIDPLUS
"+tag+" OK";

        if (cmd.StartsWith("LOGIN"))
            return tag+" OK LOGIN completed";

        if (cmd.StartsWith("SELECT"))
            return "* 1 EXISTS
"+tag+" OK [READ-WRITE] SELECT completed";

        if (cmd.StartsWith("FETCH"))
            return "* 1 FETCH (FLAGS (\Seen))
"+tag+" OK FETCH completed";

        if (cmd.StartsWith("IDLE"))
            return "+ idling";

        return tag+" BAD unknown command";
    }

    async Task Send(NetworkStream s, string msg)
    {
        var data = Encoding.UTF8.GetBytes(msg+"
");
        await s.WriteAsync(data);
    }
}
