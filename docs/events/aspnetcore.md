# ASP.NET Core Helpers

`JasperFx.Events.AspNetCore` holds the HTTP logic that the ASP.NET Core integrations of Marten,
Polecat and Fisher share: entity tags, conditional responses, the keyset ("cursor") page envelope, and
the stream and event response shapes.
Applications normally use it through `Marten.AspNetCore`, `Polecat.AspNetCore` or `Fisher.AspNetCore`,
whose `StreamOne<T>`, `StreamAggregate<T>`, `StreamPagedByCursor<T>` and other results call into it.
A store or library author writing a new streaming result can call it directly.

It holds **logic, plus the two response records every store declared field for field**:
`StreamStateResponse` and `EventResponse` (see below). Each store's result types (`StreamOne<T>`,
`StreamPagedByCursor<T>`, `CursorPagedResult<T>` and the rest) stay in the store's own namespace, and so
do the stores' own `StreamStateResponse` and `EventResponse` records, because assemblies compiled
against a store look them up there.

## Entity tags: `HttpETags`

```csharp
using JasperFx.Events.AspNetCore;

HttpETags.Format(17L);                 // "\"17\""  (stream version or numeric revision)
HttpETags.Format(documentGuidVersion); // "\"3f2504e0-4f89-11d3-9a0c-0305e82c3301\""
HttpETags.Format(guidVersion, revision); // the Guid version if there is one, else the revision, else null

if (HttpETags.IfNoneMatchMatches(httpContext, etag))
{
    // the client's cached copy is current
}
```

Every formatted tag is a strong, quoted, opaque value. `IfNoneMatchMatches` follows the rules for
`If-None-Match`:

- **Weak comparison.** A `W/` prefix on either side is ignored, and it is recognized in either case
  (`w/` too).
- **Lists.** Each header value may be a comma-separated list, and every value of the header is read.
- **Wildcard.** `*` matches any current representation.
- **No tag, no match.** A null or empty tag never matches, `*` included: with no validator to send
  back, there is nothing a `304` could confirm.

`HttpETags.Matches(StringValues, string?)` applies the same rules to header values without a context.

## Conditional responses: `ConditionalResponses`

The 200 / 304 / 404 decision for a single document, an aggregate or a stream:

```csharp
var etag = HttpETags.Format(state.Version);

switch (ConditionalResponses.Apply(httpContext, found: state != null, etag))
{
    case ConditionalOutcome.NotFound:     // 404, empty body: done
    case ConditionalOutcome.NotModified:  // 304 with the ETag header, empty body: done
        return;

    case ConditionalOutcome.WriteBody:    // the ETag header is set; write the body
        httpContext.Response.StatusCode = OnFoundStatus;
        await writeBodyAsync(httpContext);
        return;
}
```

`Apply` writes everything except the body, and leaves the success status (200, or 201 from a POST) to
the caller. `Decide` returns the same outcome without touching the response. `WriteNotFound` and
`WriteNotModified` write those two responses on their own, for a store that can tell whether the
request matches before it reads the body.

## Cursor pages: `CursorPageEnvelope`

Writes one keyset page as `{"items":[…],"nextCursor":"…"}`, with `nextCursor` null after the last
page, and the same cursor in a response header:

```csharp
await CursorPageEnvelope.WriteAsync(httpContext, page.ItemsUtf8, page.NextCursor,
    continuationHeader: "Marten-Continuation", statusCode: OnFoundStatus, contentType: ContentType);
```

- **The items are copied as the store read them.** Overloads take the items as a UTF-8 JSON array in a
  `Stream` or `ReadOnlyMemory<byte>`, as a JSON array string, or as a list of JSON documents. None of
  them decodes the items, and none concatenates the page into one string. The byte overloads avoid every
  copy, so prefer them where the store's page read can hand over bytes. `Content-Length` is set whenever
  the length is known up front.
- **The continuation header is the store's.** Marten sends `Marten-Continuation`, Polecat
  `Polecat-Continuation` and Fisher `x-next-cursor`. Clients depend on each, so it is an argument and
  never defaulted. It is left off after the last page.
- **The cursor is a JSON string.** Quotes, backslashes and control characters are escaped and nothing
  else, so a cursor in the stores' `v1:` base64 format comes out exactly as each store wrote it before.
  `EncodeCursor` exposes the encoding.

## Stream and event responses: `StreamStateResponse` and `EventResponse` <Badge type="tip" text="3.42" />

The bodies `StreamEventState` and `StreamEvents` write. Neither `StreamState` nor `IEvent` goes on the
wire directly: both carry a `System.Type`, which System.Text.Json refuses to serialize and which would
leak an assembly-qualified name into an API. The aggregate type goes out as its simple name, and an
event is told apart by its `EventTypeName` alias, never its .NET type name.

```csharp
using JasperFx.Events.AspNetCore;

var state = await session.Events.FetchStreamStateAsync(streamId);
var body = StreamStateResponse.From(state);    // Id, Key, Version, AggregateTypeName, LastTimestamp, Created, IsArchived

var events = await session.Events.FetchStreamAsync(streamId);
var bodies = EventResponse.From(events);       // one EventResponse per event, in order
```

`EventResponse` carries `Id`, `Version`, `Sequence`, `StreamId`, `StreamKey`, `EventTypeName`,
`Timestamp`, `TenantId`, `IsArchived`, `CausationId`, `CorrelationId`, `Headers` and `Data`. The JSON is
the same as each store's own record of the same name writes, property for property, so moving a store's
results onto these changes nothing a client sees.

Marten, Polecat and Fisher each declared these two records in their own ASP.NET Core package
(`EventStreamResponses.cs`). Those stay, so code compiled against `Marten.AspNetCore.EventResponse` and
its siblings keeps working. A store moves onto the shared records by writing them from its results, and
marking its own `[Obsolete]` with a pointer here. The store's own records can then be removed in its
next major version.

## Adopting it in a store

Each store keeps its public types and header names, and swaps their bodies for calls into this
package:

1. Reference `JasperFx.Events.AspNetCore` from the store's ASP.NET Core package.
2. Make the store's own `ETagHelpers` forward to `HttpETags` (`Format` and `IfNoneMatchMatches`). Where
   it is public (Polecat, Fisher), it stays public with the same members until a major version.
3. Replace the 304 / 404 / `ETag` header code in `StreamOne<T>`, `StreamAggregate<T>` and the
   aggregate-by-key results with `ConditionalResponses.Apply`, or with `WriteNotFound` and
   `WriteNotModified` where the store decides before reading the body.
4. Replace the envelope writing in `StreamPagedByCursor<T>` with `CursorPageEnvelope.WriteAsync`,
   passing the store's existing continuation header constant. `CursorPagedResult<T>` stays as the store's
   OpenAPI type.
5. Have `StreamEventState` and `StreamEvents` write `StreamStateResponse` and `EventResponse` from this
   package, and mark the store's own records of those names `[Obsolete]`, pointing here. Keep them, with
   their `From` methods, until a major version.
6. Run the store's enrollment in `StreamingResultsCompliance` (`JasperFx.Events.ComplianceTests.DotNet`):
   its results should not change.

Two behaviors become the same in every store: an empty tag never matches (Marten's rule; Polecat and
Fisher let `*` match one), and a `w/` prefix counts as weak (Marten's rule; Polecat and Fisher required
`W/`). Neither arises from a store's own results, which never send an empty tag.
