# Keeping a Prior Version of a Projection

A new version of an async aggregate projection processes all events again, into documents of its own. Until it has caught
up, readers need the version before it. `KeepPriorVersion()` runs both versions from one registration, so one deployment is
enough:

```csharp
public TripProjection()
{
    Version = 3;

    // Version 2 stays the one that is served, until a later deployment removes this line
    KeepPriorVersion(2);
}
```

- The same projection object runs both versions, each with its own shards and progression: `Trip:V3:All` and `Trip:V2:All`.
  Only version 3 processes history again. Version 2 goes on where it was, with the current code.
- Version 2 performs the side effects. Version 3 is silent for as long as version 2 is registered, also after it has caught
  up.
- A rebuild rebuilds version 3. Version 2 keeps running.
- The projection lag health check looks at version 2, because that is what everybody reads.

The prior version has to be a lower version of an async projection that is registered on its own. A member of a composite
projection can't keep one yet.

## For Event Store Authors

Two versions need two sets of documents, so a store has to opt in. A store that does not refuses a projection with
`KeepPriorVersion()` when it validates its configuration.

1. Override `CanKeepPriorVersions` on your `ProjectionGraph`.
2. Implement `IEventStore<TOperations, TQuerySession>.OpenSession(database, tenantId, shardName)`, and bind the session to
   the documents of `shardName.Version`. Do the same for the batch you start for an `EventRange`, whose `ShardName` has the
   version too.
3. Let every other session use the documents of `PriorVersion`. `AsyncShardsPublishingType()` already returns the shards of
   that version.
4. Tear down only the documents and the progression of `Version` for a rebuild.
