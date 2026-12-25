using Casazen.Core.Agents;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Entities;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Casazen.Infrastructure.Agents.Services.Suggestions;

/// <summary>
/// Writes what a person did in the same save as what the person changed: both stay or neither does. It looks only at the changes in the catalogue, and never at their text.
/// </summary>
public sealed class OperatorActionInterceptor(OperatorActionWriter writer) : SaveChangesInterceptor
{
    private readonly Dictionary<Guid, OperatorAction> _messages = [];
    private readonly List<OperatorAction> _staged = [];

    public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(eventData);
        if (eventData.Context is AppDbContext db && writer.Person is { } person)
            await StageAsync(db, person.OrgId, person.UserId, cancellationToken);
        return result;
    }

    public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
    {
        if (_staged.Count > 0)
        {
            writer.LookForHabits(_staged[0].OrgId, _staged[0].UserId, _staged.Select(action => action.ActionCode));
            _staged.Clear();
        }

        return ValueTask.FromResult(result);
    }

    public override Task SaveChangesFailedAsync(DbContextErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(eventData);

        // Who saves again after a refused save tries another action, or the same one: it is written then.
        foreach (var action in _staged)
        {
            if (eventData.Context is { } db)
                db.Entry(action).State = EntityState.Detached;
            foreach (var message in _messages.Where(pair => pair.Value == action).Select(pair => pair.Key).ToList())
                _messages.Remove(message);
        }

        _staged.Clear();
        return Task.CompletedTask;
    }

    private async Task StageAsync(AppDbContext db, Guid orgId, string userId, CancellationToken ct)
    {
        var changes = OperatorActionReader.Relevant(db);
        if (changes.Count == 0 || !await writer.IsWantedAsync(db, orgId, ct))
            return;

        foreach (var change in changes)
        {
            if (change.Entity is not (OtaMessage or GuestMessage) || change.State == EntityState.Added || !_messages.TryGetValue(OperatorActionReader.IdOf(change), out var known))
                continue;

            if (change.State == EntityState.Deleted)
            {
                db.OperatorActions.Remove(known);
                _messages.Remove(OperatorActionReader.IdOf(change));
            }
            else if (OperatorActionReader.TemplateOf(change) is { } template)
            {
                known.Conditions = OperatorActionConditions.Join([.. OperatorActionConditions.Split(known.Conditions).Situation, template]);
            }
        }

        foreach (var draft in await new OperatorActionReader(db, orgId, userId, writer.Now).ReadAsync(changes, ct))
        {
            var action = writer.RowOf(orgId, userId, draft);
            db.OperatorActions.Add(action);
            _staged.Add(action);
            if (draft.MessageId is { } message)
                _messages[message] = action;
        }
    }
}
