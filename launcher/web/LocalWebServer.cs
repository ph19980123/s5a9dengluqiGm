// S5A9Launcher.Web —— 本地 web 服务（127.0.0.1:15104）
// 参考界面里的「本地 15104 web」这一项：登录器启动时在本机起一个极简 HTTP 服务，
// 给「测试连接」的第四项探测用，同时提供一个本地状态页（不上网、只监听回环地址）。
// 用裸 TcpListener 而不是 HttpListener：HttpListener 需要 urlacl 授权，普通用户跑不起来。

using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace S5A9Launcher.Web;

internal sealed class LocalWebServer : IDisposable
{
    private readonly TcpListener _listener;
    private readonly Func<JsonObject> _statusProvider;
    private readonly CancellationTokenSource _cts = new();
    private readonly DateTime _startedAt = DateTime.Now;
    private readonly int _port;

    public int Port => _port;

    private LocalWebServer(TcpListener listener, int port, Func<JsonObject> statusProvider)
    {
        _listener = listener;
        _port = port;
        _statusProvider = statusProvider;
    }

    /// <summary>启动本地服务；端口被占用时返回 null（调用方只记日志，不影响登录器其它功能）。</summary>
    public static LocalWebServer? TryStart(int port, Func<JsonObject> statusProvider)
    {
        try
        {
            var listener = new TcpListener(IPAddress.Loopback, port);
            listener.Start();
            var server = new LocalWebServer(listener, port, statusProvider);
            _ = server.AcceptLoopAsync();
            Log.Write("本地 web 服务已启动：http://127.0.0.1:" + port + "/");
            return server;
        }
        catch (Exception ex)
        {
            Log.Write("本地 web 服务启动失败（端口 " + port + "）：" + ex.Message);
            return null;
        }
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (Exception ex)
            {
                Log.Write("本地 web 接受连接失败：" + ex.Message);
                continue;
            }
            _ = HandleClientAsync(client);
        }
    }

    private async Task HandleClientAsync(TcpClient client)
    {
        try
        {
            using (client)
            {
                client.NoDelay = true;
                using var stream = client.GetStream();
                var buffer = new byte[2048];
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                var read = await stream.ReadAsync(buffer, timeout.Token).ConfigureAwait(false);
                if (read <= 0) return;

                var head = Encoding.ASCII.GetString(buffer, 0, read);
                var firstLine = head.Split('\n')[0].Trim();
                var parts = firstLine.Split(' ');
                var path = parts.Length >= 2 ? parts[1] : "/";

                var (contentType, body) = BuildResponse(path);
                var bytes = Encoding.UTF8.GetBytes(body);
                var header =
                    "HTTP/1.1 200 OK\r\n" +
                    "Content-Type: " + contentType + "; charset=utf-8\r\n" +
                    "Content-Length: " + bytes.Length + "\r\n" +
                    "Cache-Control: no-store\r\n" +
                    "Connection: close\r\n\r\n";
                var headerBytes = Encoding.ASCII.GetBytes(header);
                await stream.WriteAsync(headerBytes, timeout.Token).ConfigureAwait(false);
                await stream.WriteAsync(bytes, timeout.Token).ConfigureAwait(false);
                await stream.FlushAsync(timeout.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            Log.Write("本地 web 处理请求失败：" + ex.Message);
        }
    }

    private (string ContentType, string Body) BuildResponse(string path)
    {
        var clean = path.Split('?')[0].TrimEnd('/');
        if (clean.Equals("/api/status", StringComparison.OrdinalIgnoreCase))
        {
            var json = _statusProvider();
            json["uptimeSec"] = (int)(DateTime.Now - _startedAt).TotalSeconds;
            json["service"] = "S5A9Launcher.Web 本地 web 服务";
            json["port"] = _port;
            return ("application/json", json.ToJsonString());
        }

        if (clean.Length == 0 || clean.Equals("/index.html", StringComparison.OrdinalIgnoreCase) || clean == "/")
        {
            var s = _statusProvider();
            var host = s["host"]?.ToString() ?? "-";
            var html = new StringBuilder();
            html.Append("<!doctype html><html lang=\"zh-CN\"><head><meta charset=\"utf-8\">");
            html.Append("<title>S5A9 本地服务状态</title><style>");
            html.Append("body{background:#0b0b0f;color:#e8e2d4;font:14px/1.7 'Microsoft YaHei',sans-serif;padding:32px}");
            html.Append("h1{font-size:20px;color:#e0b871;margin:0 0 16px}code{color:#9fd0a0}");
            html.Append("li{margin:2px 0}</style></head><body><h1>S5A9 本地 web 服务</h1><ul>");
            html.Append("<li>服务器：<code>").Append(host).Append("</code></li>");
            html.Append("<li>频道 / 游戏 / GM 端口：<code>")
                .Append(s["channelPort"]).Append(" / ").Append(s["gamePort"]).Append(" / ").Append(s["gmPort"])
                .Append("</code></li>");
            html.Append("<li>客户端目录：<code>").Append(s["clientDir"]).Append("</code></li>");
            html.Append("<li>客户端就绪：<code>").Append(s["clientOk"]).Append("</code></li>");
            html.Append("<li>服务端就绪：<code>").Append(s["serverOk"]).Append("</code></li>");
            html.Append("<li>运行时长：<code>").Append((int)(DateTime.Now - _startedAt).TotalSeconds).Append(" s</code></li>");
            html.Append("</ul><p>本页仅监听 127.0.0.1，供登录器内部自检使用。</p></body></html>");
            return ("text/html", html.ToString());
        }

        return ("application/json", new JsonObject { ["ok"] = false, ["error"] = "not found" }.ToJsonString());
    }

    public void Dispose()
    {
        try { _cts.Cancel(); } catch (Exception ex) { Log.Write("本地 web 停止时忽略：" + ex.Message); }
        try { _listener.Stop(); } catch (Exception ex) { Log.Write("本地 web 监听停止时忽略：" + ex.Message); }
        _cts.Dispose();
    }
}
