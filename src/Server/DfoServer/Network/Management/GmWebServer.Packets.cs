using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace DfoServer.Network.Management;

internal static partial class GmWebServer
{
    static void MapPacketQueries(WebApplication app, PacketCapture capture, ServerOptions options,
        DateTimeOffset startedAt, SemaphoreSlim requests, CancellationToken stop, bool tokenGate = false)
    {
        app.MapGet("/api/packets", (HttpContext http) => Query(http, records: true));
        app.MapGet("/api/packets/sessions", (HttpContext http) => Query(http));
        app.MapGet("/api/packets/status", (HttpContext http) => Query(http));

        async Task Query(HttpContext http, bool records = false)
        {
            string authority = new HostString(http.Connection.LocalIpAddress!.ToString(), http.Connection.LocalPort).ToString();
            string localhost = $"localhost:{http.Connection.LocalPort}";
            bool loopback = http.Connection.RemoteIpAddress is { } peer && System.Net.IPAddress.IsLoopback(peer);
            string? host = http.Request.Host.Value;
            string origin = http.Request.Headers.Origin.ToString();
            bool sameHost = host == authority || loopback && host == localhost;
            bool sameOrigin = origin.Length == 0 || origin == "http://" + authority || loopback && origin == "http://" + localhost;
            // 令牌模式支持公网 Host（NAT 部署时与网卡地址不同）：只要求 Host 端口等于真实端口，Origin 与该 Host 同源。
            if (tokenGate)
            {
                sameHost |= (http.Request.Host.Port ?? 80) == http.Connection.LocalPort;
                sameOrigin |= origin == "http://" + host;
            }
            if (!sameHost || !sameOrigin)
            {
                http.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            if (http.Request.ContentLength is > 0 || http.Request.Headers.ContainsKey("Transfer-Encoding") ||
                http.Request.Headers.Sum(header => header.Key.Length + header.Value.ToString().Length + 4) > 8192)
            {
                http.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }
            if (!await requests.WaitAsync(0, http.RequestAborted))
            {
                http.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                return;
            }
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted, stop);
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                int? connection = PacketQueries.ConnectionFilter(http.Request.QueryString.Value ?? "");
                if (!records && connection is not null)
                    throw new InvalidDataException("Connection filter requires packet records");
                object result = records ? capture.Recent(connection) : http.Request.Path == "/api/packets/sessions"
                    ? capture.Sessions() : PacketQueries.Status(capture, options, startedAt);
                await http.Response.WriteAsJsonAsync(result, cancellationToken: deadline.Token);
            }
            catch (InvalidDataException)
            {
                http.Response.StatusCode = StatusCodes.Status400BadRequest;
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested)
            {
                http.Abort();
            }
            catch (IOException)
            {
                http.Abort();
            }
            finally
            {
                requests.Release();
            }
        }
    }
}
