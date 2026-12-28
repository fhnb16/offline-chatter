using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using OfflineChatter.Core.Engine;
using OfflineChatter.Core.Images;
using OfflineChatter.Core.Net;
using Xunit;

namespace OfflineChatter.Core.Tests;

public sealed class ImageWebSessionTests
{
    private static ImageWebHost Host(int port, string? file = null, string credential = "protected-value") =>
        new("127.0.0.1", port, "", "test-Пароль", false, _ => null,
            (_, _, _, _) => Task.FromResult(new HttpResponseMessage { Content = new StringContent("ok") }),
            file, credential);

    private static HttpClient Browser(int port)
    {
        var client = new HttpClient(new HttpClientHandler { UseProxy = false, UseCookies = false })
        {
            BaseAddress = new Uri($"http://127.0.0.1:{port}/"),
            Timeout = TimeSpan.FromSeconds(10)
        };
        client.DefaultRequestHeaders.Add("X-Image-Web", "1");
        return client;
    }

    [Fact]
    public void ChildWithRedirectedInputDoesNotKeepWebPortAfterShutdown()
    {
        var port = EngineProcess.FreePort();
        using var host = Host(port);
        host.Start(null, "", port);
        // Like an engine with redirected streams, findstr waits for input until the pipe closes.
        using var child = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "findstr.exe"), "unused")
        {
            UseShellExecute = false, RedirectStandardInput = true, CreateNoWindow = true
        })!;
        try
        {
            host.Dispose();
            using var replacement = Host(port);
            replacement.Start(null, "", port);
            Assert.False(child.HasExited);
        }
        finally
        {
            child.StandardInput.Close();
            if (!child.WaitForExit(10000)) child.Kill();
        }
    }

    [Fact]
    public async Task BusyListenerIsNotHijackedAndSamePortRecoversWhenReleased()
    {
        var busy = new TcpListener(IPAddress.Loopback, 0);
        busy.Start();
        try
        {
            var port = ((IPEndPoint)busy.LocalEndpoint).Port;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var host = Host(port);
            SocketError? reason = null;
            var starting = host.StartAsync(null, "", port, error => reason = error, timeout.Token);
            Assert.Equal(SocketError.AddressAlreadyInUse, reason);
            Assert.False(starting.IsCompleted);
            Assert.Empty(host.Url);
            busy.Stop();
            await starting;
            Assert.Equal($"http://127.0.0.1:{port}/", host.Url);
            using var client = Browser(port);
            using var result = await client.GetAsync("api/options", timeout.Token);
            Assert.Equal(HttpStatusCode.Unauthorized, result.StatusCode);
        }
        finally { busy.Stop(); }
    }

    [Fact]
    public async Task CancelledStartupCannotLeaveAnOrphanListener()
    {
        var busy = new TcpListener(IPAddress.Loopback, 0);
        busy.Start();
        try
        {
            var port = ((IPEndPoint)busy.LocalEndpoint).Port;
            using var host = Host(port);
            using var stop = new CancellationTokenSource();
            var starting = host.StartAsync(null, "", port, null, stop.Token);
            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => starting);
            Assert.False(host.Running);
            busy.Stop();
            using var replacement = Host(port);
            replacement.Start(null, "", port);
        }
        finally { busy.Stop(); }
    }

    [Fact]
    public async Task CookieRestoresAfterRestartButNotAfterLogoutOrPasswordChange()
    {
        using var temp = new TempDir();
        var file = temp.Combine("sessions.json");
        var port = EngineProcess.FreePort();
        using var browser = Browser(port);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        var auth = Convert.ToBase64String(Encoding.UTF8.GetBytes("test-Пароль"));
        using (var host = Host(port, file))
        {
            await host.StartAsync(null, "", port, null, ct);
            using var invalid = await browser.PostAsync("api/session", null, ct);
            Assert.Equal(HttpStatusCode.Unauthorized, invalid.StatusCode);
            Assert.False(invalid.Headers.Contains("Set-Cookie"));
            using var request = new HttpRequestMessage(HttpMethod.Post, "api/session");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", auth);
            request.Headers.Add("X-Image-Remember", "1");
            using var login = await browser.SendAsync(request, ct);
            Assert.Equal(HttpStatusCode.NoContent, login.StatusCode);
            var cookie = login.Headers.GetValues("Set-Cookie").Single();
            Assert.Contains("HttpOnly", cookie);
            Assert.Contains("SameSite=Strict", cookie);
            Assert.Contains("Path=/api/", cookie);
            Assert.Contains("Max-Age=2592000", cookie);
            Assert.DoesNotContain("Secure", cookie);
            Assert.DoesNotContain(auth, cookie);
            var stored = File.ReadAllText(file);
            Assert.DoesNotContain(auth, stored);
            Assert.DoesNotContain(cookie.Split(';')[0].Split('=')[1], stored);
            browser.DefaultRequestHeaders.Add("Cookie", cookie.Split(';')[0]);
            Assert.Equal("ok", await browser.GetStringAsync("api/options"));
        }
        using (var changed = Host(port, file, "changed"))
        {
            await changed.StartAsync(null, "", port, null, ct);
            using var rejected = await browser.GetAsync("api/options", ct);
            Assert.Equal(HttpStatusCode.Unauthorized, rejected.StatusCode);
        }
        using (var restarted = Host(port, file))
        {
            await restarted.StartAsync(null, "", port, null, ct);
            Assert.Equal("ok", await browser.GetStringAsync("api/options"));
            using var renew = await browser.PostAsync("api/session", null, ct);
            Assert.Equal(HttpStatusCode.Unauthorized, renew.StatusCode);
            browser.DefaultRequestHeaders.Remove("X-Image-Web");
            using var csrf = await browser.PostAsync("api/logout", null, ct);
            Assert.Equal(HttpStatusCode.Forbidden, csrf.StatusCode);
            browser.DefaultRequestHeaders.Add("X-Image-Web", "1");
            Assert.Equal("ok", await browser.GetStringAsync("api/options"));
            using var logout = await browser.PostAsync("api/logout", null, ct);
            Assert.Contains("Max-Age=0", logout.Headers.GetValues("Set-Cookie").Single());
        }
        using var last = Host(port, file);
        await last.StartAsync(null, "", port, null, ct);
        using var replay = await browser.GetAsync("api/options", ct);
        Assert.Equal(HttpStatusCode.Unauthorized, replay.StatusCode);
    }

    [Fact]
    public void LogoutRevokesOnlyOneBrowserAcrossRestarts()
    {
        using var temp = new TempDir();
        var file = temp.Combine("tickets.json");
        var now = DateTime.UtcNow;
        var store = new ImageWebSessions(file, "scope", 8085, false);
        var req = AuthProxy.ParseHead("POST /api/session HTTP/1.1\r\nHost: localhost\r\n\r\n")!;
        AuthProxy.RequestHead Login()
        {
            var cookie = store.Change(req, true, true, now);
            return AuthProxy.ParseHead("GET /api/options HTTP/1.1\r\nCookie: " + cookie.Split(';')[0] + "\r\n\r\n")!;
        }
        var phone = Login();
        var tablet = Login();
        store.Change(phone, false, false, now);
        var next = new ImageWebSessions(file, "scope", 8085, false);
        Assert.False(next.Accepts(phone, now));
        Assert.True(next.Accepts(tablet, now));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ExpiryAndSecureCookieScopeAreEnforced(bool remember)
    {
        using var temp = new TempDir();
        var file = temp.Combine("tickets.json");
        var now = DateTime.UtcNow;
        var store = new ImageWebSessions(file, "scope", 8443, true);
        var req = AuthProxy.ParseHead("POST /api/session HTTP/1.1\r\nHost: localhost\r\n\r\n")!;
        var cookie = store.Change(req, true, remember, now);
        Assert.Contains("; Secure", cookie);
        Assert.Equal(remember, cookie.Contains("Max-Age="));
        var next = AuthProxy.ParseHead("GET /api/options HTTP/1.1\r\nCookie: other=x; " + cookie.Split(';')[0] + "\r\n\r\n")!;
        Assert.True(store.Accepts(next, now));
        Assert.False(store.Accepts(next, now.AddDays(30)));
        Assert.False(new ImageWebSessions(file, "scope", 8443, false).Accepts(next, now));
        Assert.False(new ImageWebSessions(file, "scope", 8444, true).Accepts(next, now));
        Assert.Equal(remember, new ImageWebSessions(file, "scope", 8443, true).Accepts(next, now));
    }
}
