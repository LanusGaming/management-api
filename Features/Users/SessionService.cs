using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Management.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace Management.Api.Features.Users;

// Creates, checks and ends sessions (docs/api.md, section 3). The cookie holds a random value; the
// database holds its hash. All sessions are held in memory: loaded once at startup (LoadAsync, before the
// first request), added on login, removed on logout. So the cache is the authority: a session missing from
// it is invalid, and checking one costs no database read. The database only keeps them across restarts,
// which also means rows changed there by hand only count after a restart. "Last used" is written at most
// once a minute. A session only knows its user's id: name and role are looked up where they're needed, so
// they're never out of date. Deleting a user has to end their sessions here too (EndForUserAsync).
public sealed class SessionService(IServiceScopeFactory scopes, TimeProvider time)
{
    public const string CookieName = "session";
    public static readonly TimeSpan IdleTimeout = TimeSpan.FromDays(7);
    public static readonly TimeSpan MaxAge = TimeSpan.FromDays(30);
    private static readonly TimeSpan LastUsedPrecision = TimeSpan.FromMinutes(1);

    private readonly ConcurrentDictionary<string, CachedSession> _cache = new();

    private sealed class CachedSession(long userId, DateTimeOffset createdAt, DateTimeOffset lastUsedAt)
    {
        public long UserId { get; } = userId;
        public DateTimeOffset CreatedAt { get; } = createdAt;
        public DateTimeOffset LastUsedAt { get; set; } = lastUsedAt;
    }

    // Fills the cache with every session in the database. Program.cs runs this before the API takes requests.
    public async Task LoadAsync()
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var rows = await db.Sessions.AsNoTracking().ToListAsync();

        _cache.Clear();
        foreach (var row in rows)
            _cache[row.Id] = new CachedSession(row.UserId, row.CreatedAt, row.LastUsedAt);
    }

    // A new session for the user; returns the value for the cookie
    public async Task<string> CreateAsync(long userId, string? userAgent)
    {
        var token = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        var now = time.GetUtcNow();

        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var id = Hash(token);
        db.Sessions.Add(new Session
        {
            Id = id,
            UserId = userId,
            CreatedAt = now,
            LastUsedAt = now,
            UserAgent = userAgent is { Length: > 300 } ? userAgent[..300] : userAgent,
        });
        await db.SaveChangesAsync();

        _cache[id] = new CachedSession(userId, now, now);
        return token;
    }

    // The user id of a valid session, or null (unknown, or ended by its time limits)
    public async Task<long?> ValidateAsync(string token)
    {
        var id = Hash(token);
        if (!_cache.TryGetValue(id, out var session))
            return null;

        var now = time.GetUtcNow();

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

        return session.UserId;
    }

    public Task EndAsync(string token) => RemoveAsync(Hash(token));

    // Ends every session of a user: when the user is deleted, or to log them out everywhere
    public async Task EndForUserAsync(long userId)
    {
        foreach (var (id, session) in _cache)
            if (session.UserId == userId)
                _cache.TryRemove(id, out _);

        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.Sessions.Where(s => s.UserId == userId).ExecuteDeleteAsync();
    }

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
