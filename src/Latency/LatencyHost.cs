using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Logging;

namespace BTPlayer.Latency;

internal sealed record LocalNetwork(string Name, IPAddress Address, int Prefix)
{
    public override string ToString() => $"{Name}   ·   {Address}";

    public static IEnumerable<LocalNetwork> Available() =>
        from adapter in NetworkInterface.GetAllNetworkInterfaces()
        where adapter.OperationalStatus == OperationalStatus.Up &&
            adapter.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211
        let properties = adapter.GetIPProperties()
        from ip in properties.UnicastAddresses
        where IsPrivate(ip.Address) && ip.PrefixLength > 0
        orderby properties.GatewayAddresses.Count descending
        select new LocalNetwork(adapter.Name, ip.Address, ip.PrefixLength);

    internal static bool IsPrivate(IPAddress ip) => ip.AddressFamily == AddressFamily.InterNetwork &&
        ip.GetAddressBytes() is [10, ..] or [192, 168, ..] or [172, >= 16 and <= 31, ..];

    public bool Allows(IPAddress remote)
    {
        if (IPAddress.IsLoopback(Address)) return IPAddress.IsLoopback(remote);
        if (!IsPrivate(remote) || remote.Equals(Address) || Prefix is < 1 or > 32) return false;
        uint local = BinaryPrimitives.ReadUInt32BigEndian(Address.GetAddressBytes());
        uint peer = BinaryPrimitives.ReadUInt32BigEndian(remote.GetAddressBytes());
        return (local ^ peer) >> (32 - Prefix) == 0;
    }
}

// Only the sender page and one short-lived WebSocket are served. The phone
// sends either an acknowledgement or a compact series of band levels.
internal static class LatencyHost
{
    public static async Task RunAsync(LocalNetwork network, Action<string> ready,
        Action<WebSocket, CancellationToken> measure, CancellationToken token, bool media = false)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
        builder.Configuration.Sources.Clear();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(server =>
        {
            server.AddServerHeader = false;
            server.Limits.MaxConcurrentConnections = 8;
            server.Limits.MaxConcurrentUpgradedConnections = 1;
            server.Limits.MaxRequestBodySize = 0;
            server.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(5);
            server.Listen(network.Address, 0, listen => listen.Protocols = HttpProtocols.Http1);
        });
        await using var app = builder.Build();
        var path = "/" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        using var source = new StreamReader(typeof(LatencyHost).Assembly.GetManifestResourceStream("BTPlayer.Sender.html")!);
        string page = source.ReadToEnd().Replace("__MODE__", media ? "media" : "probe");
        string origin = "";
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int claimed = 0;
        app.UseWebSockets();
        app.Run(async context =>
        {
            var request = context.Request;
            var response = context.Response;
            if (request.Method != "GET" || $"http://{request.Host}" != origin ||
                context.Connection.RemoteIpAddress is not IPAddress peer || !network.Allows(peer))
            {
                response.StatusCode = 404;
                return;
            }
            response.Headers.CacheControl = "no-store";
            response.Headers["Referrer-Policy"] = "no-referrer";
            response.Headers["X-Frame-Options"] = "DENY";
            if (request.Path == path)
            {
                response.Headers.ContentSecurityPolicy = $"default-src 'none'; media-src blob:; style-src 'unsafe-inline'; script-src 'unsafe-inline'; connect-src ws://{request.Host}; base-uri 'none'";
                response.ContentType = "text/html; charset=utf-8";
                await response.WriteAsync(page, context.RequestAborted);
                return;
            }
            if (request.Path != path + "/probe" || !context.WebSockets.IsWebSocketRequest ||
                request.Headers.Origin != origin || Interlocked.CompareExchange(ref claimed, 1, 0) != 0)
            {
                response.StatusCode = 404;
                return;
            }
            try
            {
                using var socket = await context.WebSockets.AcceptWebSocketAsync();
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, context.RequestAborted);
                await Task.Factory.StartNew(() => measure(socket, linked.Token), linked.Token,
                    TaskCreationOptions.LongRunning, TaskScheduler.Default);
                finished.TrySetResult();
            }
            catch (Exception ex) when (ex is WebSocketException or OperationCanceledException)
            {
                finished.TrySetResult();
            }
            catch (Exception ex) { finished.TrySetException(ex); }
        });

        await app.StartAsync(token);
        try
        {
            origin = app.Urls.Single();
            ready(origin + path);
            await finished.Task.WaitAsync(token);
        }
        finally
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await app.StopAsync(timeout.Token);
        }
    }
}
