using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using DfoServer.Game.Auth;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DfoServer.Network.Management;

internal static class RegistrationHttpsServer
{
    const int MaximumBodyBytes = 4096;
    static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    internal static async Task RunAsync(int port, string certificatePath, Func<string, string, RegistrationResult> register,
        TaskCompletionSource ready, CancellationToken stop)
    {
        string? password = Environment.GetEnvironmentVariable("S5A9_REGISTRATION_CERT_PASSWORD");
        using var certificate = X509CertificateLoader.LoadPkcs12FromFile(certificatePath, password);
        DateTime now = DateTime.UtcNow;
        if (!certificate.HasPrivateKey || now < certificate.NotBefore.ToUniversalTime() || now > certificate.NotAfter.ToUniversalTime())
            throw new InvalidDataException("Registration certificate is not currently valid or has no private key");
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] });
        // Only this explicitly configured TLS endpoint may be exposed; ignore ambient ASP.NET endpoint configuration.
        builder.Configuration.Sources.Clear();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(server =>
        {
            server.Limits.MaxRequestBodySize = MaximumBodyBytes;
            server.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(10);
            server.Limits.KeepAliveTimeout = TimeSpan.FromSeconds(15);
            server.Limits.MaxConcurrentConnections = 256;
            server.ListenAnyIP(port, endpoint => endpoint.UseHttps(certificate));
        });
        await using var app = builder.Build();
        var limiter = new RegistrationRateLimiter();
        var concurrency = new SemaphoreSlim(32, 32);
        app.MapGet("/health", () => Results.Json(new { ok = true }));
        app.MapPost("/api/register", async (HttpContext context) =>
        {
            if (context.Request.Headers.ContainsKey("Origin"))
                return Results.Json(new { ok = false, code = "origin_forbidden", message = "跨域请求不允许" }, statusCode: 403);
            if (context.Request.ContentLength is > MaximumBodyBytes ||
                !MediaTypeHeaderValue.TryParse(context.Request.ContentType, out var contentType) ||
                !string.Equals(contentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase))
                return Results.Json(new { ok = false, code = "invalid_request", message = "请求无效" }, statusCode: 400);

            IPAddress peer = context.Connection.RemoteIpAddress ?? IPAddress.None;
            if (peer.IsIPv4MappedToIPv6) peer = peer.MapToIPv4();
            if (!limiter.TryAllow(peer.ToString(), DateTimeOffset.UtcNow))
            {
                context.Response.Headers.RetryAfter = "60";
                return Results.Json(new { ok = false, code = "rate_limited", message = "请求过于频繁，请稍后重试" }, statusCode: 429);
            }
            if (!concurrency.Wait(0))
            {
                context.Response.Headers.RetryAfter = "5";
                return Results.Json(new { ok = false, code = "rate_limited", message = "请求过于频繁，请稍后重试" }, statusCode: 429);
            }
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
                byte[] body = await ReadBody(context.Request, timeout.Token);
                using var json = JsonDocument.Parse(body);
                if (json.RootElement.ValueKind != JsonValueKind.Object ||
                    !json.RootElement.TryGetProperty("account", out var accountNode) || accountNode.ValueKind != JsonValueKind.String ||
                    !json.RootElement.TryGetProperty("password", out var passwordNode) || passwordNode.ValueKind != JsonValueKind.String)
                    return Invalid();
                string account = accountNode.GetString()!.Trim().ToLowerInvariant();
                string passwordValue = passwordNode.GetString()!;
                if (!LoginCredentials.IsAccount(account) || passwordValue.Length is < 6 or > 64)
                    return Invalid();
                RegistrationResult result = register(account, passwordValue);
                return result switch
                {
                    RegistrationResult.Created => Results.Json(new { ok = true, account, message = "注册成功" }, statusCode: 201, options: JsonOptions),
                    RegistrationResult.AccountExists => Results.Json(new { ok = false, code = "account_exists", message = "账号已存在" }, statusCode: 409, options: JsonOptions),
                    _ => Invalid()
                };
            }
            catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested)
            {
                return Results.Json(new { ok = false, code = "request_timeout", message = "请求无效" }, statusCode: 400);
            }
            catch (JsonException)
            {
                return Invalid();
            }
            catch (BadHttpRequestException)
            {
                return Invalid();
            }
            catch (Exception)
            {
                return Results.Json(new { ok = false, code = "storage_unavailable", message = "注册服务暂不可用，请稍后重试" }, statusCode: 503);
            }
            finally
            {
                concurrency.Release();
            }
        });
        try
        {
            await app.StartAsync(stop);
            ready.TrySetResult();
            await app.WaitForShutdownAsync(stop);
        }
        finally
        {
            await app.StopAsync(CancellationToken.None);
            concurrency.Dispose();
        }
    }

    static IResult Invalid() => Results.Json(new { ok = false, code = "invalid_request", message = "账号或密码格式无效" }, statusCode: 400, options: JsonOptions);

    static async Task<byte[]> ReadBody(HttpRequest request, CancellationToken stop)
    {
        using var output = new MemoryStream();
        byte[] buffer = new byte[1024];
        while (true)
        {
            int count = await request.Body.ReadAsync(buffer, stop);
            if (count == 0) return output.ToArray();
            if (output.Length + count > MaximumBodyBytes) throw new JsonException("Request body too large");
            output.Write(buffer, 0, count);
        }
    }

    sealed class RegistrationRateLimiter
    {
        const int MaximumClients = 4096;
        readonly object gate = new();
        readonly Dictionary<string, Bucket> clients = new(StringComparer.Ordinal);
        DateTimeOffset globalStart;
        int globalCount;

        internal bool TryAllow(string ip, DateTimeOffset now)
        {
            lock (gate)
            {
                if (now - globalStart >= TimeSpan.FromMinutes(1))
                {
                    globalStart = now;
                    globalCount = 0;
                }
                if (globalCount >= 120) return false;
                if (!clients.TryGetValue(ip, out var bucket))
                {
                    if (clients.Count >= MaximumClients)
                    {
                        foreach (string key in clients.Where(pair => now - pair.Value.Start >= TimeSpan.FromMinutes(2)).Select(pair => pair.Key).ToArray())
                            clients.Remove(key);
                        if (clients.Count >= MaximumClients) return false;
                    }
                    clients.Add(ip, bucket = new(now));
                }
                if (now - bucket.Start >= TimeSpan.FromMinutes(1))
                    clients[ip] = bucket = new(now);
                if (bucket.Count >= 8) return false;
                bucket.Count++;
                globalCount++;
                return true;
            }
        }

        sealed class Bucket(DateTimeOffset start)
        {
            internal DateTimeOffset Start { get; } = start;
            internal int Count { get; set; }
        }
    }
}
