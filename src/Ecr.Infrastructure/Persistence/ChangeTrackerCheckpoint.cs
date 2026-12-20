using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// Change tracker checkpoint at the start of a transaction: before the execution strategy retries,
/// it returns the tracker to the state it had BEFORE the failed attempt (L6-15 / N1-03).
/// </summary>
/// <remarks>
/// ⛔ What used to happen. A retry (1205, a dropped connection) runs the closure a second time over the SAME tracker, while the database
/// rolled back everything the first attempt did. The tracker, though, remembered its effects. An entity loaded
/// BEFORE the transaction and changed in the closure was "accepted" (<c>Unchanged</c>) by the first successful <c>SaveChanges</c>;
/// when the rollback came later (commit, the next statement), the retry saw no difference between the tracker and
/// the database, so the change was silently lost while the handler answered 200. A deleted entity after acceptance
/// became <c>Detached</c>, a modified one stayed with the already modified values, so the domain state check
/// ("the sheet is already submitted") refused on the second attempt.
///
/// ⚠ Why not <c>SaveChanges(acceptAllChangesOnSuccess: false)</c> + <c>AcceptAllChanges()</c> after
/// the commit (as the audit recorded it). A transactional closure often saves MORE than once: add →
/// save → use the generated key → save again. Without acceptance after each save,
/// the second <c>SaveChanges</c> would insert the first one again. So the saves stay as they were, and the state is
/// RESTORED before the retry.
///
/// ⚠ What is stored. Only what is really needed:
/// <list type="bullet">
/// <item>Every entity that was in the tracker at the start, to tell it apart from one created by the attempt
/// (the retry detaches the latter, as before).</item>
/// <item>Entities that were already <c>Modified</c> or <c>Deleted</c> at the start (changed by the caller BEFORE
/// the transaction): state, original and current values, the list of modified properties.</item>
/// <item>Entities that were clean at the start, at the moment of the first save that touches them
/// (<see cref="DbContext.SavingChanges"/>): original values BEFORE acceptance. The current values are restored
/// equal to the original ones, so the closure repeats the change exactly as it did the first time.</item>
/// <item>Entities added (<c>Added</c>) by the caller BEFORE the transaction (AN-101): current values and which
/// of them are temporary (the IDENTITY key and FKs to a principal not yet inserted). The first attempt inserted and
/// accepted them (<c>Unchanged</c> with the real key, or <c>Detached</c> if the closure also
/// deleted them), and after the rollback the retry inserted nothing: the row was silently lost, the handler answered
/// 200. Before the retry each becomes <c>Added</c> again with the values at the start and the same
/// temporary keys; principal-dependent links are kept by key value, without
/// relying on navigation fixup. A client-assigned (non-temporary) key stays as it was.</item>
/// </list>
/// </remarks>
internal sealed class ChangeTrackerCheckpoint : IDisposable
{
    private readonly DbContext _db;
    private readonly HashSet<object> _tracked = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<object, Snapshot> _snapshots = new(ReferenceEqualityComparer.Instance);
    private readonly List<AddedSnapshot> _added = [];

    /// <summary>Takes the checkpoint and starts tracking saves.</summary>
    /// <param name="db">The context.</param>
    public ChangeTrackerCheckpoint(DbContext db)
    {
        ArgumentNullException.ThrowIfNull(db);
        _db = db;

        // ⚠ `Entries()` itself runs DetectChanges: the caller's changes BEFORE the transaction show up as Modified.
        foreach (var entry in db.ChangeTracker.Entries())
        {
            // ⚠ Added ones are NOT in `_tracked`: restore step 1 detaches them, step 4 adds them again.
            if (entry.State == EntityState.Added)
            {
                _added.Add(AddedSnapshot.Of(entry));
                continue;
            }

            _tracked.Add(entry.Entity);

            if (entry.State is EntityState.Modified or EntityState.Deleted)
            {
                _snapshots[entry.Entity] = Snapshot.OfCallerChange(entry);
            }
        }

        db.SavingChanges += OnSavingChanges;
    }

    /// <summary>Stops tracking saves.</summary>
    public void Dispose() => _db.SavingChanges -= OnSavingChanges;

    /// <summary>
    /// Returns the tracker to its state at the start of the transaction: what the attempt created is detached, what was modified and
    /// saved is restored, what the caller added is <c>Added</c> again.
    /// </summary>
    public void Restore()
    {
        // 1. Everything that was not in the tracker at the start (the attempt created or reloaded it), and what the
        //    caller added (step 4 adds it again).
        foreach (var entry in _db.ChangeTracker.Entries()
                     .Where(e => !_tracked.Contains(e.Entity))
                     .ToList())
        {
            entry.State = EntityState.Detached;
        }

        // 2. Unsaved changes of entities that were in the tracker at the start but never reached
        //    any save: the original values were not accepted, so we return the current ones to them.
        foreach (var entry in _db.ChangeTracker.Entries()
                     .Where(e => _tracked.Contains(e.Entity)
                                 && !_snapshots.ContainsKey(e.Entity)
                                 && e.State is EntityState.Modified or EntityState.Deleted)
                     .ToList())
        {
            entry.CurrentValues.SetValues(entry.OriginalValues);
            entry.State = EntityState.Unchanged;
        }

        // 3. Saved by the first attempt (and rolled back with it): from the checkpoint.
        foreach (var snapshot in _snapshots.Values)
        {
            snapshot.Apply(_db.Entry(snapshot.Entity));
        }

        // 4. Added by the caller BEFORE the transaction (AN-101): step 1 detached them, whatever the
        //    attempt did with them (inserted and accepted, modified, deleted), and now they are Added again as at the start.
        foreach (var added in _added)
        {
            added.Apply(_db.Entry(added.Entity));
        }
    }

    private void OnSavingChanges(object? sender, SavingChangesEventArgs e)
    {
        foreach (var entry in _db.ChangeTracker.Entries())
        {
            if (entry.State is EntityState.Modified or EntityState.Deleted
                && _tracked.Contains(entry.Entity)
                && !_snapshots.ContainsKey(entry.Entity))
            {
                _snapshots[entry.Entity] = Snapshot.OfClosureChange(entry);
            }
        }
    }

    /// <summary>An entity added by the caller BEFORE the transaction: values at the start and temporary properties.</summary>
    private sealed class AddedSnapshot
    {
        private readonly PropertyValues _current;
        private readonly string[] _temporary;

        private AddedSnapshot(object entity, PropertyValues current, string[] temporary)
        {
            Entity = entity;
            _current = current;
            _temporary = temporary;
        }

        public object Entity { get; }

        public static AddedSnapshot Of(EntityEntry entry)
            => new(
                entry.Entity,
                entry.CurrentValues.Clone(),
                [.. entry.Properties.Where(p => p.IsTemporary).Select(p => p.Metadata.Name)]);

        public void Apply(EntityEntry entry)
        {
            // ⚠ The entity is detached (step 1): the identity map has neither its real key from the first
            // attempt nor the temporary one. The values are as at the start; temporary ones are marked temporary again,
            // so EF does not send them in the INSERT (IDENTITY), and the dependent's FK matches the principal's temporary key.
            entry.State = EntityState.Added;
            entry.CurrentValues.SetValues(_current);
            foreach (var name in _temporary)
            {
                entry.Property(name).IsTemporary = true;
            }
        }
    }

    private sealed class Snapshot
    {
        private readonly EntityState _state;
        private readonly PropertyValues _original;
        private readonly PropertyValues? _current;
        private readonly HashSet<string> _modified;

        private Snapshot(
            object entity, EntityState state, PropertyValues original, PropertyValues? current, HashSet<string> modified)
        {
            Entity = entity;
            _state = state;
            _original = original;
            _current = current;
            _modified = modified;
        }

        public object Entity { get; }

        /// <summary>An entity already modified or deleted by the caller BEFORE the transaction: restored as it was.</summary>
        public static Snapshot OfCallerChange(EntityEntry entry)
            => new(
                entry.Entity,
                entry.State,
                entry.OriginalValues.Clone(),
                entry.CurrentValues.Clone(),
                [.. entry.Properties.Where(p => p.IsModified).Select(p => p.Metadata.Name)]);

        /// <summary>An entity clean at the start: restored clean, with the original values before the save.</summary>
        public static Snapshot OfClosureChange(EntityEntry entry)
            => new(entry.Entity, EntityState.Unchanged, entry.OriginalValues.Clone(), current: null, []);

        public void Apply(EntityEntry entry)
        {
            // ⚠ `Unchanged` attaches even a detached (deleted and accepted) entity by its key; an already
            // tracked modified one merely "accepts" the values, which the code below overwrites immediately.
            entry.State = EntityState.Unchanged;
            entry.OriginalValues.SetValues(_original);
            entry.CurrentValues.SetValues(_current ?? _original);

            switch (_state)
            {
                case EntityState.Modified:
                    entry.State = EntityState.Modified;
                    foreach (var property in entry.Properties.Where(p => !p.Metadata.IsPrimaryKey()))
                    {
                        property.IsModified = _modified.Contains(property.Metadata.Name);
                    }

                    break;

                case EntityState.Deleted:
                    entry.State = EntityState.Deleted;
                    break;

                default:
                    // `SetValues` could have marked properties modified; a clean one is exactly Unchanged.
                    entry.State = EntityState.Unchanged;
                    break;
            }
        }
    }
}
