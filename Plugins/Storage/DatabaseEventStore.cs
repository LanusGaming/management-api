using Management.Api.Data;
using Management.Api.Plugins.Language;
using Management.Api.Plugins.Runtime;
using Microsoft.EntityFrameworkCore;

namespace Management.Api.Plugins.Storage;

// The event store for the running API. Reads come from memory (expressions evaluate synchronously):
// the last 31 days of occurrences, the open states and the pending checks, loaded at startup. Every
// write goes to the database first and then into memory, so memory never holds unsaved data.
// Shared by all plugins' queues, so memory access is locked.
public sealed class DatabaseEventStore(IServiceScopeFactory scopes) : IEventStore
{
    // The longest window plus the retention margin: nothing older can be asked for
    public static readonly TimeSpan CachedHistory = Checker.MaxWindow + PluginEngine.RetentionMargin;

    private readonly object _sync = new();
    private readonly Dictionary<(string Plugin, string Event), List<Occurrence>> _history = new();
    private readonly Dictionary<long, State> _openStates = new();
    private readonly Dictionary<long, PendingCheck> _checks = new();

    public async Task LoadAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var since = now - CachedHistory;

        var occurrences = await db.Events.AsNoTracking()
            .Where(o => o.Time >= since)
            .OrderBy(o => o.Time).ThenBy(o => o.Id)
            .ToListAsync(cancellationToken);
        var states = await db.States.AsNoTracking().Where(s => s.EndedAt == null).ToListAsync(cancellationToken);
        var checks = await db.PendingChecks.AsNoTracking().ToListAsync(cancellationToken);

        lock (_sync)
        {
            _history.Clear();
            foreach (var occurrence in occurrences)
                HistoryOf(occurrence.Plugin, occurrence.Event).Add(occurrence);
            _openStates.Clear();
            foreach (var state in states)
                _openStates[state.Id] = state;
            _checks.Clear();
            foreach (var check in checks)
                _checks[check.Id] = check;
        }
    }

    public IReadOnlyList<Occurrence> History(string plugin, string eventName, string? key,
        DateTimeOffset from, bool fromInclusive, DateTimeOffset to)
    {
        lock (_sync)
        {
            if (!_history.TryGetValue((plugin, eventName), out var list))
                return [];
            return list
                .Where(o => (key is null || o.Key == key) && (fromInclusive ? o.Time >= from : o.Time > from) && o.Time <= to)
                .OrderBy(o => o.Time).ThenBy(o => o.Id)
                .ToList();
        }
    }

    public State? OpenState(string plugin, string eventName, string? key)
    {
        lock (_sync)
            return _openStates.Values.FirstOrDefault(s => s.Plugin == plugin && s.Event == eventName && s.Key == key);
    }

    // Only open states are kept in memory; the engine only asks for states it might end
    public State? State(long id)
    {
        lock (_sync)
            return _openStates.GetValueOrDefault(id);
    }

    public IReadOnlyList<State> OpenStates(string plugin)
    {
        lock (_sync)
            return _openStates.Values.Where(s => s.Plugin == plugin).OrderBy(s => s.Id).ToList();
    }

    public IReadOnlyList<State> AllOpenStates()
    {
        lock (_sync)
            return _openStates.Values.OrderBy(s => s.Id).ToList();
    }

    public IReadOnlyList<PendingCheck> DueChecks(string plugin, DateTimeOffset now)
    {
        lock (_sync)
            return _checks.Values.Where(c => c.Plugin == plugin && c.DueAt <= now)
                .OrderBy(c => c.DueAt).ThenBy(c => c.Id).ToList();
    }

    // When the next check of any plugin is due (for the scheduler)
    public DateTimeOffset? NextDue()
    {
        lock (_sync)
            return _checks.Count == 0 ? null : _checks.Values.Min(c => c.DueAt);
    }

    public async Task AddOccurrenceAsync(Occurrence occurrence)
    {
        await WithDb(db =>
        {
            db.Events.Add(occurrence);
            return db.SaveChangesAsync();
        });
        lock (_sync)
            HistoryOf(occurrence.Plugin, occurrence.Event).Add(occurrence);
    }

    public async Task AddStateAsync(State state)
    {
        await WithDb(db =>
        {
            db.States.Add(state);
            return db.SaveChangesAsync();
        });
        lock (_sync)
            _openStates[state.Id] = state;
    }

    public async Task UpdateStateAsync(State state)
    {
        await WithDb(db =>
        {
            db.States.Update(state);
            return db.SaveChangesAsync();
        });
        lock (_sync)
        {
            if (state.IsOpen)
                _openStates[state.Id] = state;
            else
                _openStates.Remove(state.Id);
        }
    }

    public async Task AddCheckAsync(PendingCheck check)
    {
        await WithDb(db =>
        {
            db.PendingChecks.Add(check);
            return db.SaveChangesAsync();
        });
        lock (_sync)
            _checks[check.Id] = check;
    }

    public async Task RemoveCheckAsync(PendingCheck check)
    {
        await WithDb(db => db.PendingChecks.Where(c => c.Id == check.Id).ExecuteDeleteAsync());
        lock (_sync)
            _checks.Remove(check.Id);
    }

    public async Task PruneAsync(string plugin, IReadOnlyDictionary<string, TimeSpan> keep, DateTimeOffset now)
    {
        foreach (var (eventName, span) in keep)
        {
            var cutoff = now - span;
            await WithDb(db => db.Events
                .Where(o => o.Plugin == plugin && o.Event == eventName && o.Time < cutoff)
                .ExecuteDeleteAsync());
            lock (_sync)
                if (_history.TryGetValue((plugin, eventName), out var list))
                    list.RemoveAll(o => o.Time < cutoff);
        }

        // Events with a severity stay in the database, but memory only needs what a window can reach
        lock (_sync)
            foreach (var ((owner, _), list) in _history)
                if (owner == plugin)
                    list.RemoveAll(o => o.Time < now - CachedHistory);
    }

    private List<Occurrence> HistoryOf(string plugin, string eventName)
    {
        if (!_history.TryGetValue((plugin, eventName), out var list))
            _history[(plugin, eventName)] = list = [];
        return list;
    }

    private async Task WithDb(Func<AppDbContext, Task> action)
    {
        using var scope = scopes.CreateScope();
        await action(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }
}
