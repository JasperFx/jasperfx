# JasperFx.Events.AspNetCore

Store-neutral HTTP logic for the ASP.NET Core integrations of Critter Stack stores (Marten, Polecat,
Fisher). It holds the logic their streaming results share, not their result types:

- `HttpETags`: format a Guid or numeric version as an entity tag, and match `If-None-Match`
- `ConditionalResponses`: the 200 / 304 / 404 decision for a document, aggregate or stream
- `CursorPageEnvelope`: write `{"items":[…],"nextCursor":"…"}` around a page's items without decoding them,
  under the store's own continuation header

Applications normally get it through `Marten.AspNetCore`, `Polecat.AspNetCore` or `Fisher.AspNetCore`.
See the JasperFx documentation, "ASP.NET Core Helpers", for details.
