using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using DfoServer.Game.Accounts;
using DfoServer.Game.Auth;
using DfoServer.Network.Management;
using DfoServer.Persistence;
using DfoServer.Testing;

namespace DfoServer;

internal static class RegistrationTests
{
    internal static async Task RunCoreAsync()
    {
        int checks = TestCheck.Count;
        string folder = Path.Combine(Path.GetTempPath(), "ServerS5A9-registration-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            string path = Path.Combine(folder, "game.db");
            var repository = new AuthenticationRepository(path);
            var authentication = new AuthenticationService(repository);
            var owners = new AccountOwners();
            var service = new RegistrationService(authentication, repository, owners);
            foreach (string account in new[] { "", new string('a', 31), "bad name", "用户名" })
                TestCheck.That(service.Register(account, "validPass1") == RegistrationResult.InvalidInput, "account rule is enforced");
            foreach (string password in new[] { "12345", new string('x', 65) })
                TestCheck.That(service.Register("valid_user", password) == RegistrationResult.InvalidInput, "password bounds are enforced");
            TestCheck.That(service.Register("valid_user", "validPass1") == RegistrationResult.Created, "valid registration persists");
            string digest = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes("validPass1"))).ToLowerInvariant();
            TestCheck.That(authentication.VerifyOrCreateLogin("valid_user", digest, IPAddress.Loopback, "matched-client", TimeSpan.FromMinutes(1)).Succeeded,
                "registered password authenticates through the existing login service");
            var first = repository.Find("valid_user")!;
            RegistrationResult duplicateResult = service.Register("valid_user", "replacement");
            var afterDuplicate = repository.Find("valid_user")!;
            TestCheck.That(duplicateResult == RegistrationResult.AccountExists && afterDuplicate.Revision == first.Revision &&
                afterDuplicate.Password.Hash.SequenceEqual(first.Password.Hash) && afterDuplicate.Password.Salt.SequenceEqual(first.Password.Salt),
                "duplicate registration leaves original credential unchanged");
            TestCheck.That(!authentication.VerifyOrCreateLogin("valid_user",
                Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes("replacement"))), IPAddress.Loopback, "matched-client", TimeSpan.FromMinutes(1)).Succeeded,
                "duplicate password is not accepted");
            TestCheck.That(service.Register(" Mixed_User ", "MixedPass1") == RegistrationResult.Created &&
                authentication.VerifyOrCreateLogin("MIXED_USER", Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes("MixedPass1"))),
                    IPAddress.Loopback, "matched-client", TimeSpan.FromMinutes(1)).Succeeded &&
                service.Register("MIXED_USER", "OtherPass1") == RegistrationResult.AccountExists,
                "mixed-case trimmed registration normalizes and collides with lowercase login identity");

            var parallel = Enumerable.Range(0, 8).Select(_ => Task.Run(() => service.Register("race_account", "parallelPass"))).ToArray();
            RegistrationResult[] results = await Task.WhenAll(parallel);
            TestCheck.That(results.Count(result => result == RegistrationResult.Created) == 1 &&
                results.All(result => result is RegistrationResult.Created or RegistrationResult.AccountExists), "concurrent same-name registrations create exactly one account");

            string? oldPort = Environment.GetEnvironmentVariable("S5A9_REGISTRATION_PORT");
            string? oldCertificate = Environment.GetEnvironmentVariable("S5A9_REGISTRATION_CERTIFICATE");
            try
            {
                Environment.SetEnvironmentVariable("S5A9_REGISTRATION_PORT", null);
                Environment.SetEnvironmentVariable("S5A9_REGISTRATION_CERTIFICATE", null);
                var defaults = ServerOptions.Load();
                TestCheck.That(defaults.RegistrationPort == 0 && defaults.RegistrationCertificate is null, "registration is disabled by default");
                Environment.SetEnvironmentVariable("S5A9_REGISTRATION_PORT", "23105");
                Environment.SetEnvironmentVariable("S5A9_REGISTRATION_CERTIFICATE", Path.Combine(folder, "env.pfx"));
                var environment = ServerOptions.Load();
                TestCheck.That(environment.RegistrationPort == 23105 && environment.RegistrationCertificate == Path.GetFullPath(Path.Combine(folder, "env.pfx")),
                    "registration environment settings are accepted");
                var commandLineOverride = ServerOptions.Load(new Dictionary<string, string>
                {
                    ["--registration-port"] = "23106", ["--registration-certificate"] = Path.Combine(folder, "cli.pfx")
                });
                TestCheck.That(commandLineOverride.RegistrationPort == 23106 && commandLineOverride.RegistrationCertificate == Path.GetFullPath(Path.Combine(folder, "cli.pfx")),
                    "explicit command line overrides environment settings");
                Environment.SetEnvironmentVariable("S5A9_REGISTRATION_PORT", "invalid");
                try { _ = ServerOptions.Load(); throw new InvalidOperationException("invalid registration environment port was accepted"); }
                catch (InvalidDataException) { }
            }
            finally
            {
                Environment.SetEnvironmentVariable("S5A9_REGISTRATION_PORT", oldPort);
                Environment.SetEnvironmentVariable("S5A9_REGISTRATION_CERTIFICATE", oldCertificate);
            }
            RejectOptions(new Dictionary<string, string> { ["--registration-port"] = "23105" });
            var failedReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                await RegistrationHttpsServer.RunAsync(23105, Path.Combine(folder, "missing.pfx"), service.Register, failedReady, CancellationToken.None);
                throw new InvalidOperationException("missing certificate unexpectedly started registration");
            }
            catch (System.Security.Cryptography.CryptographicException)
            {
                TestCheck.That(!failedReady.Task.IsCompletedSuccessfully, "missing certificate fails closed before listener readiness");
            }
            RejectOptions(new Dictionary<string, string> { ["--registration-port"] = "23100", ["--registration-certificate"] = Path.Combine(folder, "missing.pfx") });
            await RunHttpsBoundary(folder, path, owners);
            Console.WriteLine($"PASS {TestCheck.Count - checks} public registration assertions");
        }
        finally
        {
            TestFiles.DeleteDirectory(folder, true);
        }
    }

    static async Task RunHttpsBoundary(string folder, string dbPath, AccountOwners owners)
    {
        string pfxPath = Path.Combine(folder, "test-cert.pfx");
        using (var key = RSA.Create(2048))
        {
            var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
            using var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
            byte[] pfx = generated.Export(X509ContentType.Pfx);
            using var imported = X509CertificateLoader.LoadPkcs12(pfx, null);
            TestCheck.That(imported.HasPrivateKey, "imported test PFX retains its private key for Kestrel");
            File.WriteAllBytes(pfxPath, pfx);
        }
        int port;
        using (var socket = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0))
        {
            socket.Start();
            port = ((IPEndPoint)socket.LocalEndpoint).Port;
        }
        var repository = new AuthenticationRepository(dbPath);
        var auth = new AuthenticationService(repository);
        var registration = new RegistrationService(auth, repository, owners);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stop = new CancellationTokenSource();
        Task server = RegistrationHttpsServer.RunAsync(port, pfxPath, (account, password) =>
            account == "storage_failure" ? throw new IOException("private storage detail") : registration.Register(account, password), ready, stop.Token);
        try
        {
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(10));
            using var handler = new HttpClientHandler { ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator };
            using var client = new HttpClient(handler) { BaseAddress = new Uri($"https://localhost:{port}") };
            var health = await client.GetAsync("/health");
            TestCheck.That(health.IsSuccessStatusCode, "HTTPS health endpoint responds");
            var created = await client.PostAsJsonAsync("/api/register", new { account = "https_user", password = "httpsPass1" });
            TestCheck.That(created.StatusCode == HttpStatusCode.Created, "HTTPS registration returns 201");
            var duplicate = await client.PostAsJsonAsync("/api/register", new { account = "https_user", password = "httpsPass2" });
            TestCheck.That(duplicate.StatusCode == HttpStatusCode.Conflict, "duplicate returns 409");
            var normalized = await client.PostAsJsonAsync("/api/register", new { account = " Mixed_Https ", password = "httpsPass3" });
            string normalizedReply = await normalized.Content.ReadAsStringAsync();
            TestCheck.That(normalized.StatusCode == HttpStatusCode.Created && normalizedReply.Contains("mixed_https", StringComparison.Ordinal),
                "HTTP success returns the normalized account");
            using var originRequest = new HttpRequestMessage(HttpMethod.Post, "/api/register") { Content = JsonContent.Create(new { account = "origin_user", password = "validPass1" }) };
            originRequest.Headers.TryAddWithoutValidation("Origin", "https://attacker.invalid");
            var origin = await client.SendAsync(originRequest);
            TestCheck.That(origin.StatusCode == HttpStatusCode.Forbidden, "Origin requests are refused");
            var invalid = await client.PostAsync("/api/register", new StringContent("{broken", Encoding.UTF8, "application/json"));
            TestCheck.That(invalid.StatusCode == HttpStatusCode.BadRequest, "invalid JSON returns 400");
            var wrongContentType = await client.PostAsync("/api/register", new StringContent("{}", Encoding.UTF8, "text/plain"));
            TestCheck.That(wrongContentType.StatusCode == HttpStatusCode.BadRequest, "non-JSON content type returns 400");
            using var oversized = new HttpRequestMessage(HttpMethod.Post, "/api/register") { Content = new ChunkedPayloadContent() };
            oversized.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
            var tooLarge = await client.SendAsync(oversized);
            TestCheck.That(tooLarge.StatusCode == HttpStatusCode.BadRequest, "oversized chunked body returns 400");
            var storageFailure = await client.PostAsJsonAsync("/api/register", new { account = "storage_failure", password = "validPass1" });
            string storageBody = await storageFailure.Content.ReadAsStringAsync();
            TestCheck.That(storageFailure.StatusCode == HttpStatusCode.ServiceUnavailable && !storageBody.Contains("private storage detail", StringComparison.Ordinal),
                "storage exception returns generic 503 without exception details");
            HttpResponseMessage? limited = null;
            for (int i = 0; i < 12; i++)
                limited = await client.PostAsync("/api/register", new StringContent("{}", Encoding.UTF8, "application/json"));
            TestCheck.That(limited?.StatusCode == (HttpStatusCode)429 && limited.Headers.RetryAfter is not null,
                "bounded per-IP limiter returns 429 with Retry-After");
        }
        finally
        {
            stop.Cancel();
            try { await server; }
            catch (OperationCanceledException) { }
        }
    }

    sealed class ChunkedPayloadContent : HttpContent
    {
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
        protected override Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context) =>
            stream.WriteAsync(new byte[MaximumPayloadBytes]).AsTask();
        protected override Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context, CancellationToken cancellationToken) =>
            stream.WriteAsync(new byte[MaximumPayloadBytes], cancellationToken).AsTask();
        const int MaximumPayloadBytes = 8192;
    }

    static void RejectOptions(IReadOnlyDictionary<string, string> arguments)
    {
        try { _ = ServerOptions.Load(arguments); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("registration options accepted an invalid endpoint configuration");
    }
}
