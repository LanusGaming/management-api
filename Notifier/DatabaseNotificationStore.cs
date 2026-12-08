using Management.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace Management.Api.Notifier;

// Notifications in the database. Only the notification service uses it, from its single queue.
public sealed class DatabaseNotificationStore(IServiceScopeFactory scopes) : INotificationStore
{
    public Task AddAsync(OutgoingNotification notification) => WithDb(db =>
    {
        db.Notifications.Add(notification);
        return db.SaveChangesAsync();
    });

    public Task UpdateAsync(OutgoingNotification notification) => WithDb(db =>
    {
        db.Notifications.Update(notification);
        return db.SaveChangesAsync();
    });

    public Task<IReadOnlyList<OutgoingNotification>> DueAsync(DateTimeOffset now) => Query(q => q
        .Where(n => n.Status == NotificationStatus.Pending && n.DueAt <= now));

    public Task<IReadOnlyList<OutgoingNotification>> PendingAsync(long stateId, params NotificationKind[] kinds) => Query(q => q
        .Where(n => n.Status == NotificationStatus.Pending && n.StateId == stateId && kinds.Contains(n.Kind)));

    public Task<IReadOnlyList<OutgoingNotification>> PendingAsync(string plugin, string eventName, string? key,
        params NotificationKind[] kinds) => Query(q => q
        .Where(n => n.Status == NotificationStatus.Pending && n.Plugin == plugin && n.Event == eventName
                    && n.Key == key && kinds.Contains(n.Kind)));

    public async Task<bool> AnySentAsync(long stateId, params NotificationKind[] kinds)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.Notifications.AnyAsync(n => n.StateId == stateId && n.Status == NotificationStatus.Sent && kinds.Contains(n.Kind));
    }

    public async Task<DateTimeOffset?> LastSentAsync(string plugin, string eventName, string? key, NotificationChannel channel)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.Notifications
            .Where(n => n.Status == NotificationStatus.Sent && n.Kind == NotificationKind.Trigger && n.Plugin == plugin
                        && n.Event == eventName && n.Key == key && n.Channel == channel)
            .MaxAsync(n => n.SentAt);
    }

    private async Task<IReadOnlyList<OutgoingNotification>> Query(
        Func<IQueryable<OutgoingNotification>, IQueryable<OutgoingNotification>> filter)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await filter(db.Notifications.AsNoTracking()).OrderBy(n => n.DueAt).ThenBy(n => n.Id).ToListAsync();
    }

    private async Task WithDb(Func<AppDbContext, Task> action)
    {
        using var scope = scopes.CreateScope();
        await action(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }
}
