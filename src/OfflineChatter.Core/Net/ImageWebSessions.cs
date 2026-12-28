using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using OfflineChatter.Core.Diagnostics;
using OfflineChatter.Core.Storage;

namespace OfflineChatter.Core.Net;

/// <summary>One image web listener. Only digests of random tickets may reach disk.</summary>
internal sealed class ImageWebSessions
{
    private const int LifetimeDays = 30;
    private const int Limit = 64;
    private readonly string? _file;
    private readonly string _scope;
    private readonly string _name;
    private readonly string _attributes;
    private readonly object _gate = new();
    private readonly Dictionary<string, DateTime> _temporary = new();
    private Dictionary<string, DateTime> _remembered = new();

    internal ImageWebSessions(string? file, string credentialId, int port, bool secure)
    {
        _file = file;
        _name = (secure ? "__Secure-" : "") + "oc_image_" + port.ToString(CultureInfo.InvariantCulture);
        _attributes = "; Path=/api/; HttpOnly; SameSite=Strict" + (secure ? "; Secure" : "");
        // Replacing the protected password changes the namespace without writing a password verifier.
        _scope = _name + "\n" + credentialId + "\n";
        if (file == null) return;
        try
        {
            var stored = JsonFile.Read<Dictionary<string, DateTime>>(file);
            if (stored != null) _remembered = Recent(stored, DateTime.UtcNow);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Log.Warn("ImageWeb", "Cannot restore browser sessions");
        }
    }

    private static Dictionary<string, DateTime> Recent(Dictionary<string, DateTime> tickets, DateTime now) =>
        tickets.Where(t => t.Value > now && t.Value <= now.AddDays(LifetimeDays))
            .OrderByDescending(t => t.Value).Take(Limit).ToDictionary(t => t.Key, t => t.Value);

    private string Digest(string token)
    {
        using var sha = SHA256.Create();
        return Convert.ToBase64String(sha.ComputeHash(Encoding.UTF8.GetBytes(_scope + token)));
    }

    private string? Ticket(AuthProxy.RequestHead request)
    {
        foreach (var h in request.Headers)
        {
            if (!h.Key.Equals("Cookie", StringComparison.OrdinalIgnoreCase)) continue;
            foreach (var part in h.Value.Split(';'))
            {
                var value = part.Trim();
                if (value.Length == _name.Length + 1 + 43 && value.StartsWith(_name + "=", StringComparison.Ordinal))
                    return Digest(value.Substring(_name.Length + 1));
            }
        }
        return null;
    }

    internal bool Accepts(AuthProxy.RequestHead request, DateTime now)
    {
        if (Ticket(request) is not { } key) return false;
        lock (_gate)
            return _temporary.TryGetValue(key, out var end) && end > now ||
                   _remembered.TryGetValue(key, out end) && end > now;
    }

    internal string Change(AuthProxy.RequestHead request, bool login, bool remember, DateTime now)
    {
        var old = Ticket(request);
        string? token = null;
        if (login)
        {
            var bytes = new byte[32];
            using var rng = RandomNumberGenerator.Create();
            rng.GetBytes(bytes);
            token = Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }
        lock (_gate)
        {
            var next = Recent(_remembered, now);
            var modified = old != null && next.Remove(old);
            if (token != null && remember)
            {
                next[Digest(token)] = now.AddDays(LifetimeDays);
                modified = true;
            }
            if (modified)
            {
                next = Recent(next, now);
                if (_file != null) JsonFile.WriteAtomic(_file, next);
                _remembered = next;
            }
            if (old != null) _temporary.Remove(old);
            if (token != null && !remember)
            {
                if (_temporary.Count >= Limit) _temporary.Remove(_temporary.OrderBy(t => t.Value).First().Key);
                _temporary[Digest(token)] = now.AddHours(12);
            }
        }
        var age = !login ? "; Max-Age=0" : remember ? "; Max-Age=2592000" : "";
        return _name + "=" + token + _attributes + age;
    }
}
