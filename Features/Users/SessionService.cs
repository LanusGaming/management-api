using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Management.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace Management.Api.Features.Users;

// Who is behind a valid session
public sealed record SessionUser(long Id, string Name, Role Role);

// Creates, checks and ends sessions (docs/api.md, section 3). The cookie holds a random value; the
// database holds its hash. Checked sessions are cached in memory, so a request costs no database read,
// and "last used" is written at most once a minute.
public sealed class SessionService(IServiceScopeFactory scopes, TimeProvider time)
{
    public const string CookieName = "session";
    public static readonly TimeSpan IdleTimeout = TimeSpan.FromDays(7);
    public static readonly TimeSpan MaxAge = TimeSpan.FromDays(30);
    private static readonly TimeSpan LastUsedPrecision = TimeSpan.FromMinutes(1);

    private readonly ConcurrentDictionary<string, CachedSession> _cache = new();

    private sealed class CachedSession(SessionUser user, DateTimeOffset createdAt, DateTimeOffset lastUsedAt)
    {
        public SessionUser User { get; } = user;
        public DateTimeOffset CreatedAt { get; } = createdAt;
        public DateTimeOffset LastUsedAt { get; set; } = lastUsedAt;
    }

    // A new session for the user; returns the value for the cookie
    public async Task<string> CreateAsync(User user, string? userAgent)
    {
        var token = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        var now = time.GetUtcNow();

        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.Sessions.Add(new Session
        {
            Id = Hash(token),
            UserId = user.Id,
            CreatedAt = now,
            LastUsedAt = now,
            UserAgent = userAgent is { Length: > 300 } ? userAgent[..300] : userAgent,
        });
        await db.SaveChangesAsync();
        return token;
    }

    // The user of a valid session, or null (unknown, or ended by its time limits)
    public async Task<SessionUser?> ValidateAsync(string token)
    {
        var id = Hash(token);
        var now = time.GetUtcNow();

        if (!_cache.TryGetValue(id, out var session))
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var row = await db.Sessions.AsNoTracking().Include(s => s.User).FirstOrDefaultAsync(s => s.Id == id);
            if (row is null)
                return null;
            session = _cache.GetOrAdd(id, new CachedSession(
                new SessionUser(row.User.Id, row.User.Name, row.User.Role), row.CreatedAt, row.LastUsedAt));
        }

        if (now - session.LastUsedAt > IdleTimeout || now - session.CreatedAt > MaxAge)
        {
            await RemoveAsync(id);
            return null;
        }

        if (now - session.LastUsedAt >= LastUsedPrecision)
        {
            session.LastUsedAt = now;
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.Sessions.Where(s => s.Id == id).ExecuteUpdateAsync(s => s.SetProperty(x => x.LastUsedAt, now));
        }

        return session.User;
    }

    public Task EndAsync(string token) => RemoveAsync(Hash(token));

    // Deletes the rows of sessions that ended by their time limits (they're refused anyway)
    public async Task DeleteExpiredAsync()
    {
        var now = time.GetUtcNow();
        var idleSince = now - IdleTimeout;
        var createdBefore = now - MaxAge;

        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.Sessions.Where(s => s.LastUsedAt < idleSince || s.CreatedAt < createdBefore).ExecuteDeleteAsync();
        foreach (var (id, session) in _cache)
            if (session.LastUsedAt < idleSince || session.CreatedAt < createdBefore)
                _cache.TryRemove(id, out _);
    }

    private async Task RemoveAsync(string id)
    {
        _cache.TryRemove(id, out _);
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.Sessions.Where(s => s.Id == id).ExecuteDeleteAsync();
    }

    public static string Hash(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
}

// Deletes ended sessions once an hour
public sealed class SessionCleanup(SessionService sessions, TimeProvider time, ILogger<SessionCleanup> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await sessions.DeleteExpiredAsync();
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                logger.LogWarning(e, "Deleting ended sessions failed");
            }
            await Task.Delay(TimeSpan.FromHours(1), time, stoppingToken);
        }
    }
}
