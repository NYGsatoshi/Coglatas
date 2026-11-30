using System.Transactions;
using System.Runtime.CompilerServices;
using Coglatas.Application.Common.Interfaces;
using Coglatas.Domain.Entities;
using Coglatas.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Coglatas.Infrastructure.Persistence;

public sealed class UserRepository(AppDbContext dbContext) : IUserRepository
{
    public Task<User?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default)
    {
        return dbContext.Users.FirstOrDefaultAsync(user => user.Id == id, cancellationToken);
    }

    public Task<User?> GetByNormalizedEmailAsync(string normalizedEmail, CancellationToken cancellationToken = default)
    {
        return dbContext.Users.FirstOrDefaultAsync(user => user.NormalizedEmail == normalizedEmail, cancellationToken);
    }

    public async Task<IReadOnlyList<User>> SearchActiveAsync(string query, int take, CancellationToken cancellationToken = default)
    {
        var normalized = query.Trim().ToUpperInvariant();
        return await dbContext.Users.AsNoTracking()
            .Where(user => user.DeletedAt == null && user.Status == UserStatus.Active && user.DisplayName.ToUpper().Contains(normalized))
            .OrderBy(user => user.DisplayName).ThenBy(user => user.Id).Take(take).ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<User>> GetActiveByIdsAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken = default)
    {
        if (ids.Count == 0) return [];
        return await dbContext.Users.AsNoTracking().Where(user => ids.Contains(user.Id) && user.DeletedAt == null && user.Status == UserStatus.Active).ToListAsync(cancellationToken);
    }

    public async Task AddAsync(User user, CancellationToken cancellationToken = default)
    {
        await dbContext.Users.AddAsync(user, cancellationToken);
    }
}

public sealed class InviteRepository(AppDbContext dbContext) : IInviteRepository
{
    public Task<Invite?> GetByTokenHashAsync(string tokenHash, CancellationToken cancellationToken = default)
    {
        return dbContext.Invites.FirstOrDefaultAsync(invite => invite.TokenHash == tokenHash, cancellationToken);
    }

    public async Task<Invite?> GetByTokenHashForUpdateAsync(string tokenHash, CancellationToken cancellationToken = default)
    {
        if (!dbContext.Database.IsRelational() || dbContext.Database.CurrentTransaction is null)
        {
            return await GetByTokenHashAsync(tokenHash, cancellationToken);
        }

        // Resolve through EF first so the normal Tenant query filter remains the
        // visibility boundary. Only a visible Invite is then locked by primary key.
        // Reloading after FOR UPDATE is required because another transaction may
        // have committed AcceptedAt while this transaction was waiting for the lock.
        var invite = await GetByTokenHashAsync(tokenHash, cancellationToken);
        if (invite is null)
        {
            return null;
        }

        await dbContext.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT 1 FROM invites WHERE \"Id\" = {invite.Id} FOR UPDATE",
            cancellationToken);
        await dbContext.Entry(invite).ReloadAsync(cancellationToken);
        return invite;
    }
}

public sealed class SessionRepository(AppDbContext dbContext) : ISessionRepository
{
    public Task<Session?> GetCurrentByIdWithUserAsync(Guid sessionId, CancellationToken cancellationToken = default) =>
        dbContext.Sessions.AsNoTracking().Include(session => session.User)
            .FirstOrDefaultAsync(session => session.Id == sessionId, cancellationToken);

    public async Task AddAsync(Session session, CancellationToken cancellationToken = default)
    {
        await dbContext.Sessions.AddAsync(session, cancellationToken);
    }

    public Task<Session?> GetByIdWithUserAsync(Guid sessionId, CancellationToken cancellationToken = default)
    {
        return dbContext.Sessions
            .Include(session => session.User)
            .FirstOrDefaultAsync(session => session.Id == sessionId, cancellationToken);
    }

    public async Task<bool> RevokeAsync(Guid sessionId, DateTimeOffset revokedAt, CancellationToken cancellationToken = default)
    {
        var session = await dbContext.Sessions.FirstOrDefaultAsync(item => item.Id == sessionId, cancellationToken);
        if (session is not null && !session.RevokedAt.HasValue)
        {
            session.RevokedAt = revokedAt;
            return true;
        }

        return false;
    }

    public async Task<int> RevokeUserSessionsAsync(Guid userId, DateTimeOffset revokedAt, Guid? exceptSessionId = null, CancellationToken cancellationToken = default)
    {
        var account = await dbContext.Users.FirstOrDefaultAsync(user => user.Id == userId, cancellationToken);
        if (account is null)
        {
            return 0;
        }

        var previousGeneration = account.SessionGeneration;
        account.SessionGeneration = Guid.NewGuid();

        // The account change, generation, and revocations are saved together.
        // A session missed by this query still carries the previous generation.
        var activeSessions = await dbContext.Sessions
            .Where(session => session.UserId == userId && !session.RevokedAt.HasValue)
            .ToListAsync(cancellationToken);
        var count = 0;
        foreach (var session in activeSessions)
        {
            if (session.Id == exceptSessionId && session.AccountGeneration == previousGeneration)
            {
                session.AccountGeneration = account.SessionGeneration;
            }
            else
            {
                session.RevokedAt = revokedAt;
                count++;
            }
        }

        return count;
    }
}

public sealed class EfUnitOfWork(
    AppDbContext dbContext,
    ITaskExecutionScopeRepository? taskExecutionScopes = null) : ITaskCommandUnitOfWork
{
    private readonly ConditionalWeakTable<UploadSaveOutcome, UploadTracking> _uploads = new();

    public UploadSaveOutcome BeginUploadSave()
    {
        var outcome = new UploadSaveOutcome();
        var entries = dbContext.ChangeTracker.Entries().ToArray();
        // A caller with pending work retains complete control of that work. Do not
        // discard or restore its state on the basis of an upload failure.
        var canDiscard = entries.All(entry => entry.State == EntityState.Unchanged) &&
            taskExecutionScopes?.HasPendingSourcePolicyDocuments != true;
        var existing = new Dictionary<object, PropertyValues>(ReferenceEqualityComparer.Instance);
        foreach (var entry in entries) existing.Add(entry.Entity, entry.CurrentValues.Clone());
        _uploads.Add(outcome, new UploadTracking(existing, canDiscard));
        return outcome;
    }

    public bool TryDiscardFailedUploadChanges(UploadSaveOutcome outcome)
    {
        if (!_uploads.TryGetValue(outcome, out var tracking))
            return (!dbContext.Database.IsRelational() || dbContext.Database.CurrentTransaction is null) &&
                TryDiscardFailedUploadChanges();
        if (!tracking.CanDiscard || outcome.Disposition != UploadCommitDisposition.NotCommitted ||
            Transaction.Current is not null ||
            (dbContext.Database.IsRelational() && dbContext.Database.GetEnlistedTransaction() is not null) ||
            taskExecutionScopes?.HasPendingSourcePolicyDocuments == true)
            return false;

        tracking.CapturePendingWrites(dbContext);
        foreach (var entry in tracking.Writes.Where(entry => tracking.Existing.ContainsKey(entry.Entity)))
        {
            var original = tracking.Existing[entry.Entity];
            entry.CurrentValues.SetValues(original);
            entry.OriginalValues.SetValues(original);
            entry.State = EntityState.Unchanged;
        }
        var introduced = tracking.Writes.Where(entry => !tracking.Existing.ContainsKey(entry.Entity)).ToList();
        var remaining = introduced.ToList();
        while (remaining.Count > 0)
        {
            // Required dependents must detach before their principals. Derive the
            // order from the actual EF relationship keys, never a table-name list.
            var leaf = remaining.FirstOrDefault(principal => !remaining.Any(dependent =>
                !ReferenceEquals(principal.Entity, dependent.Entity) && DependsOn(dependent, principal)));
            if (leaf is null) return false;
            leaf.State = EntityState.Detached;
            remaining.Remove(leaf);
        }
        // Detach does not remove CLR collection members. Remove only introduced
        // writes from retained graphs so a later DetectChanges cannot rediscover them.
        foreach (var entry in dbContext.ChangeTracker.Entries().ToArray())
        foreach (var navigation in entry.Metadata.GetNavigations().Where(navigation => navigation.IsCollection))
        foreach (var removed in introduced.Where(removed => navigation.TargetEntityType.IsAssignableFrom(removed.Metadata)))
            navigation.GetCollectionAccessor()?.Remove(entry.Entity, removed.Entity);
        dbContext.ChangeTracker.DetectChanges();
        var attached = dbContext.ChangeTracker.Entries().Select(entry => entry.Entity).ToHashSet(ReferenceEqualityComparer.Instance);
        if (introduced.Any(entry => attached.Contains(entry.Entity))) return false;
        _uploads.Remove(outcome);
        return true;
    }

    private static bool DependsOn(EntityEntry dependent, EntityEntry principal) =>
        dependent.Metadata.GetForeignKeys().Any(key => key.PrincipalEntityType.IsAssignableFrom(principal.Metadata) &&
            key.Properties.Select(property => dependent.Property(property.Name).CurrentValue)
                .SequenceEqual(key.PrincipalKey.Properties.Select(property => principal.Property(property.Name).CurrentValue)));

    private sealed class UploadTracking(Dictionary<object, PropertyValues> existing, bool canDiscard)
    {
        public Dictionary<object, PropertyValues> Existing { get; } = existing;
        public bool CanDiscard { get; } = canDiscard;
        public List<EntityEntry> Writes { get; } = [];
        public void CapturePendingWrites(AppDbContext context)
        {
            foreach (var entry in context.ChangeTracker.Entries().Where(entry => entry.State is EntityState.Added or EntityState.Modified or EntityState.Deleted))
                if (!Writes.Any(write => ReferenceEquals(write.Entity, entry.Entity))) Writes.Add(entry);
        }
    }

    public void ClearTaskCommandTracking()
    {
        dbContext.ChangeTracker.Clear();
        taskExecutionScopes?.ClearPendingSourcePolicyDocuments();
    }

    public Task<int> SaveChangesAsync(CancellationToken cancellationToken = default) =>
        SaveWithPolicyDocumentsAsync(cancellationToken);

    public bool TryDiscardFailedUploadChanges()
    {
        if (Transaction.Current is not null ||
            (dbContext.Database.IsRelational() &&
             (dbContext.Database.CurrentTransaction is not null || dbContext.Database.GetEnlistedTransaction() is not null)))
        {
            return false;
        }
        ClearTaskCommandTracking();
        return true;
    }

    public async Task<int> SaveUploadChangesAsync(UploadSaveOutcome outcome, CancellationToken cancellationToken = default)
    {
        outcome.Disposition = UploadCommitDisposition.Unknown;
        if (_uploads.TryGetValue(outcome, out var tracking)) tracking.CapturePendingWrites(dbContext);
        if (dbContext.Database.IsRelational() && dbContext.Database.CurrentTransaction is { SupportsSavepoints: true } caller &&
            Transaction.Current is null && dbContext.Database.GetEnlistedTransaction() is null && tracking?.CanDiscard == true)
        {
            var savepoint = "upload_" + Guid.NewGuid().ToString("N");
            await caller.CreateSavepointAsync(savepoint, cancellationToken);
            int count;
            try
            {
                count = await SaveWithPolicyDocumentsAsync(cancellationToken);
            }
            catch
            {
                try
                {
                    await caller.RollbackToSavepointAsync(savepoint, CancellationToken.None);
                    outcome.Disposition = UploadCommitDisposition.NotCommitted;
                }
                catch
                {
                    // The caller still owns its transaction; uncertain writes retain bytes.
                }
                throw;
            }
            // Release acknowledgement can be lost after PostgreSQL removed the
            // savepoint. Rolling back to that missing name would abort the caller's
            // transaction. Preserve its final decision and retain Unknown instead.
            await caller.ReleaseSavepointAsync(savepoint, cancellationToken);
            return count;
        }
        if (!dbContext.Database.IsRelational() || dbContext.Database.CurrentTransaction is not null ||
            Transaction.Current is not null || dbContext.Database.GetEnlistedTransaction() is not null)
        {
            return await SaveWithPolicyDocumentsAsync(cancellationToken);
        }

        IDbContextTransaction? transaction = null;
        var commitStarted = false;
        var preservingFailure = false;
        try
        {
            try
            {
                transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);
            }
            catch
            {
                try
                {
                    if (!_uploads.TryGetValue(outcome, out _)) ClearTaskCommandTracking();
                    outcome.Disposition = UploadCommitDisposition.NotCommitted;
                }
                catch
                {
                    // No save ran, but an undiscarded scope still cannot authorize deletion.
                }
                throw;
            }

            var count = await SaveWithPolicyDocumentsAsync(cancellationToken);
            commitStarted = true;
            await transaction.CommitAsync(cancellationToken);
            outcome.Disposition = UploadCommitDisposition.Committed;
            return count;
        }
        catch
        {
            preservingFailure = true;
            if (transaction is not null)
            {
                try
                {
                    await transaction.RollbackAsync(CancellationToken.None);
                    if (!commitStarted)
                    {
                        if (!_uploads.TryGetValue(outcome, out _)) ClearTaskCommandTracking();
                        outcome.Disposition = UploadCommitDisposition.NotCommitted;
                    }
                }
                catch
                {
                    // Rollback/discard cannot replace the initiating error or prove an uncertain commit.
                }
            }
            throw;
        }
        finally
        {
            if (transaction is not null)
            {
                try
                {
                    await transaction.DisposeAsync();
                }
                catch when (preservingFailure)
                {
                    // Preserve the first failure. An acknowledged commit remains Committed.
                }
            }
        }
    }

    public async Task<T> ExecuteInTransactionAsync<T>(
        Func<CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken = default)
    {
        if (!dbContext.Database.IsRelational() || dbContext.Database.CurrentTransaction is not null)
        {
            return await operation(cancellationToken);
        }

        await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            var result = await operation(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return result;
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            ClearTaskCommandTracking();
            throw;
        }
    }

    public async Task<bool> LockCurrentAccountForSessionIssuanceAsync(User user, CancellationToken cancellationToken = default)
    {
        if (dbContext.Database.IsRelational())
        {
            await LockAccountRowAsync(user.Id, cancellationToken);
        }

        // Compare before refreshing: an already tracked account may predate a committed security change.
        var entry = dbContext.Entry(user);
        var persisted = await entry.GetDatabaseValuesAsync(cancellationToken);
        if (persisted is null || persisted.GetValue<Guid>(nameof(User.SessionGeneration)) != user.SessionGeneration ||
            persisted.GetValue<SystemRole>(nameof(User.SystemRole)) != user.SystemRole ||
            persisted.GetValue<string>(nameof(User.PasswordHash)) != user.PasswordHash ||
            persisted.GetValue<string>(nameof(User.NormalizedEmail)) != user.NormalizedEmail)
        {
            return false;
        }

        // Use current lockout and lifecycle fields as well as the validated credential snapshot.
        entry.CurrentValues.SetValues(persisted);
        entry.OriginalValues.SetValues(persisted);
        entry.State = EntityState.Unchanged;
        return true;
    }

    public async Task<bool> LockAndReloadAccountAsync(User user, CancellationToken cancellationToken = default)
    {
        if (!dbContext.Database.IsRelational())
        {
            return true;
        }

        await LockAccountRowAsync(user.Id, cancellationToken);
        var entry = dbContext.Entry(user);
        await entry.ReloadAsync(cancellationToken);
        return entry.State != EntityState.Detached;
    }

    private async Task LockAccountRowAsync(Guid userId, CancellationToken cancellationToken)
    {
        if (dbContext.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("Account locking requires an active transaction.");
        }

        await dbContext.Database.ExecuteSqlAsync(
            $"SELECT 1 FROM users WHERE \"Id\" = {userId} FOR NO KEY UPDATE",
            cancellationToken);
    }

    public async Task LockInviteAcceptanceMembershipsAsync(
        Guid tenantId,
        Guid workspaceId,
        Guid userId,
        CancellationToken cancellationToken = default)
    {
        if (!dbContext.Database.IsRelational() || dbContext.Database.CurrentTransaction is null)
        {
            return;
        }

        // Keep lock ordering stable across every Invite acceptance. This prevents a
        // concurrent Tenant/Workspace suspension from being read as an older state
        // and then overwritten by acceptance after the administrator commits.
        await dbContext.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT 1 FROM tenant_users WHERE \"TenantId\" = {tenantId} AND \"UserId\" = {userId} FOR UPDATE",
            cancellationToken);
        await dbContext.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT 1 FROM workspace_members WHERE \"WorkspaceId\" = {workspaceId} AND \"UserId\" = {userId} FOR UPDATE",
            cancellationToken);
    }

    public async Task<TaskCommandSaveOutcome> SaveTaskCommandAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await SaveWithPolicyDocumentsAsync(cancellationToken);
            return TaskCommandSaveResult.Saved;
        }
        catch (DbUpdateConcurrencyException)
        {
            ClearTaskCommandTracking();
            return TaskCommandSaveResult.ConcurrencyConflict;
        }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException
            {
                SqlState: PostgresErrorCodes.UniqueViolation
            } postgres)
        {
            ClearTaskCommandTracking();
            return new TaskCommandSaveOutcome(TaskCommandSaveResult.UniqueConflict, postgres.ConstraintName);
        }
        catch
        {
            taskExecutionScopes?.ClearPendingSourcePolicyDocuments();
            throw;
        }
    }

    private async Task<int> SaveWithPolicyDocumentsAsync(CancellationToken cancellationToken)
    {
        if (taskExecutionScopes?.HasPendingSourcePolicyDocuments != true)
        {
            return await dbContext.SaveChangesAsync(cancellationToken);
        }

        if (!dbContext.Database.IsRelational())
        {
            var nonRelationalCount = await dbContext.SaveChangesAsync(cancellationToken);
            await taskExecutionScopes.FlushPendingSourcePolicyDocumentsAsync(cancellationToken);
            return nonRelationalCount;
        }

        if (dbContext.Database.CurrentTransaction is not null)
        {
            var nestedCount = await dbContext.SaveChangesAsync(cancellationToken);
            await taskExecutionScopes.FlushPendingSourcePolicyDocumentsAsync(cancellationToken);
            return nestedCount;
        }

        await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            var count = await dbContext.SaveChangesAsync(cancellationToken);
            await taskExecutionScopes.FlushPendingSourcePolicyDocumentsAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return count;
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            taskExecutionScopes.ClearPendingSourcePolicyDocuments();
            throw;
        }
    }
}
