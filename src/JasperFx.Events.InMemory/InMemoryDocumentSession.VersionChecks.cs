using JasperFx.Core.Reflection;
using JasperFx.Metadata;

namespace JasperFx.Events.InMemory;

// jasperfx#1503: the version-checked delete and expected-version assertion of marten#6285 and marten#6379, for the
// document compliance facts. Internal: the in-memory store has no session interface of its own to put them on, and
// the compliance fixture reaches them directly. Guid versions only; this store has no numeric revisions, so every
// revision check is refused for the reason a real store refuses one on a type without them.
public partial class InMemoryDocumentSession
{
    internal void DeleteExpectedVersion<T>(object id, Guid version) where T : notnull
    {
        var member = requireGuidVersion<T>(nameof(DeleteExpectedVersion));
        _pending.Add(changes =>
        {
            checkStoredVersion<T>(id, version, member);
            _store.Remove(typeof(T), _tenantId, id);
            changes.RecordDeleted(typeof(T), id);
        });
    }

    internal void AssertExpectedVersion<T>(object id, Guid version) where T : notnull
    {
        var member = requireGuidVersion<T>(nameof(AssertExpectedVersion));
        _pending.Add(_ => checkStoredVersion<T>(id, version, member));
    }

    internal static void RefuseRevisionCheck<T>(string operation)
        => throw new InvalidOperationException(
            $"{typeof(T).FullNameInCode()} does not use numeric revisions, so {operation} cannot check a revision. The in-memory store has no numeric revisions.");

    private System.Reflection.MemberInfo? requireGuidVersion<T>(string operation)
    {
        var member = _store.MappedVersionMembers.GetValueOrDefault(typeof(T));
        if (!_store.OptimisticConcurrencyTypes.Contains(typeof(T)) ||
            (!typeof(IVersioned).IsAssignableFrom(typeof(T)) && member is null))
        {
            throw new InvalidOperationException(
                $"{typeof(T).FullNameInCode()} does not use Guid optimistic concurrency, so {operation} cannot check a version.");
        }

        return member;
    }

    // At commit, against what is stored in this session's tenant: a missing row and a soft-deleted row are both a
    // concurrency failure, because the caller expected the document at a version.
    private void checkStoredVersion<T>(object id, Guid version, System.Reflection.MemberInfo? member)
    {
        var storage = _store.StorageFor(typeof(T), _tenantId);
        var scope = _store.ScopeFor(typeof(T), _tenantId);

        if (!storage.TryGetValue(id, out var raw) || raw is not T || _store.IsDeleted(typeof(T), scope, id) ||
            VersionOf(raw, member) != version)
        {
            throw new ConcurrencyException(typeof(T), id);
        }
    }
}
