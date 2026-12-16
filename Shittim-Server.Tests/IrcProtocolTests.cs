using System.Net;
using System.Net.Sockets;
using Shittim.Services.IrcClient;
using Xunit;

namespace Shittim_Server.Tests;

public class IrcProtocolTests
{
    [Fact]
    public async Task PingGetsPongWithTheSameToken()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
            using var serverClient = await listener.AcceptTcpClientAsync();
            var server = new IrcServer(IPAddress.Loopback, 0, null!, null!, null!);
            var serving = server.HandleMessageAsync(serverClient);
            using var reader = new StreamReader(client.GetStream());
            using var writer = new StreamWriter(client.GetStream()) { AutoFlush = true };

            await writer.WriteLineAsync("NICK clan_1");
            Assert.StartsWith(":server 001", await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)));
            await writer.WriteLineAsync("USER user_1 8 * :Sensei");
            await writer.WriteLineAsync("PING :keepalive");
            Assert.Equal("PONG :keepalive", await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)));

            client.Close();
            await serving.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            listener.Stop();
        }
    }
}
