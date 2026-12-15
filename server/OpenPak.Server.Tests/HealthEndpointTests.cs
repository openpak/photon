using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using OpenPak.Server.Core;
using OpenPak.Server.Host;
using OpenPak.Server.LoadBalancing;
using Xunit;

namespace OpenPak.Server.Tests;

/// <summary>
/// The health endpoint exists so something outside this process can tell a
/// running server from a silent one — the UDP listeners cannot answer that.
/// Its player count has to come from live rooms, or a status page would report
/// a number nobody is behind.
/// </summary>
public class HealthEndpointTests
{
    [Fact]
    public void HealthAnswersOk()
    {
        var json = HealthHostedService.Payload("/health", new RoomRegistry(), out var status);
        Assert.Equal(200, status);
        Assert.Contains("\"ok\"", json);
    }

    [Fact]
    public void PlayersCountsLiveRoomMembership()
    {
        var rooms = new RoomRegistry();
        var a = rooms.GetOrCreate("ROOM-A");
        a.AddActor();
        a.AddActor();
        rooms.GetOrCreate("ROOM-B").AddActor();

        var json = HealthHostedService.Payload("/players", rooms, out var status);
        Assert.Equal(200, status);
        Assert.Contains("\"players\":3", json);
        Assert.Contains("\"rooms\":2", json);
    }

    [Fact]
    public void EmptyServerReportsZeroRatherThanFailing()
    {
        // An idle server is healthy; "nobody is playing" and "not running" are
        // different answers and the endpoint must distinguish them.
        var json = HealthHostedService.Payload("/players", new RoomRegistry(), out var status);
        Assert.Equal(200, status);
        Assert.Contains("\"players\":0", json);
    }

    [Fact]
    public void UnknownPathIsNotFound()
    {
        HealthHostedService.Payload("/admin", new RoomRegistry(), out var status);
        Assert.Equal(404, status);
    }

    [Fact]
    public async Task HealthEndpointClosesConnectionCleanlyWithoutReset()
    {
        int port;
        using (var probe = new TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            port = ((IPEndPoint)probe.LocalEndpoint).Port;
        }
        var cfg = new ServerConfig();
        cfg.Server.HealthPort = port;
        var svc = new HealthHostedService(new RoomRegistry(), cfg, new NodeDirectory(new HttpClient(), null, null, null, null), new ErasureHub());
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await svc.StartAsync(cts.Token);
        try
        {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(IPAddress.Loopback, port, cts.Token);
            using var stream = tcp.GetStream();
            var req = Encoding.ASCII.GetBytes("GET /health HTTP/1.1\r\nHost: localhost\r\n\r\n");
            await stream.WriteAsync(req, cts.Token);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var raw = await reader.ReadToEndAsync(cts.Token);
            Assert.Contains("200 OK", raw);
            Assert.Contains("Connection: close", raw, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("\"ok\"", raw);
        }
        finally
        {
            await svc.StopAsync(CancellationToken.None);
        }
    }
}
