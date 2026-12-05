# DcbConcurrencyException

`JasperFx.Events.DcbConcurrencyException` in the `JasperFx.Events` package.

A Dynamic Consistency Boundary (DCB) check failed. A decision was made against a boundary: the events matching a tag query, read at some sequence. Before the decision committed, a new event that matches the same tag query was appended.

When the store can tell, the message says which tag values moved and which event did it. `ConflictingTags`, `ConflictingSequence` and `ConflictingEventType` carry the same details. `Query` and `LastSeenSequence` describe the boundary as it was read.

It derives from [ConcurrencyException](./concurrency-exception), so concurrency retry policies cover it.

## What to do

- Retry the command. Read the boundary again, decide again and append again.
- If conflicts are frequent, check that the boundary isn't wider than the decision needs. Every tag in the query is a reason for another writer to conflict with you.

## Related

- [ConcurrencyException](./concurrency-exception)

<AiSkillCallout covers="JasperFx.Events.DcbConcurrencyException" />
