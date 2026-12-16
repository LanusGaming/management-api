using Management.Api.Features.Users;
using Management.Api.Tests.Runtime;
using Management.Api.Tests.Storage;
using Microsoft.EntityFrameworkCore;

namespace Management.Api.Tests.Users;

// Against a throwaway TimescaleDB (MGMT_TEST_DB), like the storage tests
[Collection(DatabaseCollection.Name)]
public class SessionServiceTests(DatabaseFixture database)
{
    private async Task<(SessionService Sessions, ManualTime Time, User User)> StartAsync()
    {
        var db = database.NewContext();
        await db.Database.ExecuteSqlRawAsync("""TRUNCATE "Users", "Sessions" RESTART IDENTITY CASCADE""");
        var user = new User { Name = "tester", PasswordHash = "unused", Role = Role.Admin, CreatedAt = EngineHarness.Start };
        db.Users.Add(user);
        await db.SaveChangesAsync();

        var time = new ManualTime(EngineHarness.Start);
        return (await RestartAsync(time), time, user);
    }

    // A fresh service, as after an API restart: Program.cs loads it before the first request
    private async Task<SessionService> RestartAsync(ManualTime time)
    {
        var sessions = new SessionService(database.Scopes, time);
        await sessions.LoadAsync();
        return sessions;
    }

    private async Task<Session?> Row(string token) =>
        await database.NewContext().Sessions.AsNoTracking().FirstOrDefaultAsync(s => s.Id == SessionService.Hash(token));

    [DatabaseFact]
    public async Task A_session_is_valid_until_it_is_ended()
    {
        var (sessions, _, user) = await StartAsync();

        var token = await sessions.CreateAsync(user.Id, "Firefox");

        Assert.Equal(user.Id, await sessions.ValidateAsync(token));
        var row = await Row(token);
        Assert.NotNull(row);
        Assert.NotEqual(token, row.Id); // only the hash is stored
        Assert.Equal("Firefox", row.UserAgent);

        await sessions.EndAsync(token);
        Assert.Null(await sessions.ValidateAsync(token));
        Assert.Null(await Row(token));
    }

    [DatabaseFact]
    public async Task Unknown_values_are_refused()
    {
        var (sessions, _, user) = await StartAsync();
        await sessions.CreateAsync(user.Id, null);

        Assert.Null(await sessions.ValidateAsync("not-a-session"));
    }

    [DatabaseFact]
    public async Task An_unused_session_ends_after_7_days()
    {
        var (sessions, time, user) = await StartAsync();
        var token = await sessions.CreateAsync(user.Id, null);

        time.Now += TimeSpan.FromDays(7);
        Assert.NotNull(await sessions.ValidateAsync(token)); // exactly 7 days: still valid, and now used again

        time.Now += TimeSpan.FromDays(7) + TimeSpan.FromSeconds(1);
        Assert.Null(await sessions.ValidateAsync(token));
        Assert.Null(await Row(token));
    }

    [DatabaseFact]
    public async Task A_used_session_still_ends_30_days_after_login()
    {
        var (sessions, time, user) = await StartAsync();
        var token = await sessions.CreateAsync(user.Id, null);

        for (var day = 6; day <= 30; day += 6)
        {
            time.Now = EngineHarness.Start + TimeSpan.FromDays(day);
            Assert.NotNull(await sessions.ValidateAsync(token));
        }

        time.Now = EngineHarness.Start + TimeSpan.FromDays(30) + TimeSpan.FromSeconds(1);
        Assert.Null(await sessions.ValidateAsync(token));
    }

    [DatabaseFact]
    public async Task Last_used_is_written_at_most_once_a_minute()
    {
        var (sessions, time, user) = await StartAsync();
        var token = await sessions.CreateAsync(user.Id, null);

        time.Now += TimeSpan.FromSeconds(30);
        await sessions.ValidateAsync(token);
        Assert.Equal(EngineHarness.Start, (await Row(token))!.LastUsedAt);

        time.Now += TimeSpan.FromSeconds(31);
        await sessions.ValidateAsync(token);
        Assert.Equal(time.Now, (await Row(token))!.LastUsedAt);
    }

    [DatabaseFact]
    public async Task A_restarted_api_still_knows_the_session()
    {
        var (sessions, time, user) = await StartAsync();
        var token = await sessions.CreateAsync(user.Id, null);

        var afterRestart = await RestartAsync(time);
        Assert.Equal(user.Id, await afterRestart.ValidateAsync(token));
    }

    [DatabaseFact]
    public async Task A_logout_after_a_restart_stays_a_logout()
    {
        var (sessions, time, user) = await StartAsync();
        var token = await sessions.CreateAsync(user.Id, null);
        var afterRestart = await RestartAsync(time);

        // Before, the first check after a restart read the database, and a logout at that moment could be
        // put back into the cache by it. Now nothing adds to the cache except a login.
        await Task.WhenAll(afterRestart.ValidateAsync(token), afterRestart.EndAsync(token));

        Assert.Null(await afterRestart.ValidateAsync(token));
        Assert.Null(await Row(token));
        Assert.Null(await (await RestartAsync(time)).ValidateAsync(token));
    }

    [DatabaseFact]
    public async Task The_memory_is_the_authority_until_the_next_restart()
    {
        var (sessions, time, user) = await StartAsync();
        var token = await sessions.CreateAsync(user.Id, null);

        // Rows changed by hand only count after a restart (docs/api.md, section 3)
        await database.NewContext().Sessions.ExecuteDeleteAsync();
        Assert.NotNull(await sessions.ValidateAsync(token));
        Assert.Null(await (await RestartAsync(time)).ValidateAsync(token));
    }

    [DatabaseFact]
    public async Task Ended_sessions_are_refused_after_a_restart_too()
    {
        var (sessions, time, user) = await StartAsync();
        var token = await sessions.CreateAsync(user.Id, null);

        time.Now += TimeSpan.FromDays(8);
        var afterRestart = await RestartAsync(time); // loads it, although it ended while the API was down
        Assert.Null(await afterRestart.ValidateAsync(token));
        Assert.Null(await Row(token));
    }

    [DatabaseFact]
    public async Task Ending_a_users_sessions_leaves_other_users_logged_in()
    {
        var (sessions, _, user) = await StartAsync();
        var db = database.NewContext();
        var other = new User { Name = "other", PasswordHash = "unused", Role = Role.Viewer, CreatedAt = EngineHarness.Start };
        db.Users.Add(other);
        await db.SaveChangesAsync();
        var first = await sessions.CreateAsync(user.Id, null);
        var second = await sessions.CreateAsync(user.Id, null);
        var others = await sessions.CreateAsync(other.Id, null);

        await sessions.EndForUserAsync(user.Id);

        Assert.Null(await sessions.ValidateAsync(first));
        Assert.Null(await sessions.ValidateAsync(second));
        Assert.Null(await Row(first));
        Assert.Equal(other.Id, await sessions.ValidateAsync(others));
        Assert.NotNull(await Row(others));
    }

    [DatabaseFact]
    public async Task Cleanup_deletes_ended_sessions_only()
    {
        var (sessions, time, user) = await StartAsync();
        var old = await sessions.CreateAsync(user.Id, null);
        time.Now += TimeSpan.FromDays(8);
        var recent = await sessions.CreateAsync(user.Id, null);

        await sessions.DeleteExpiredAsync();

        Assert.Null(await Row(old));
        Assert.NotNull(await Row(recent));
    }
}
