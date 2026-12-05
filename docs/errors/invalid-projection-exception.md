# InvalidProjectionException

`JasperFx.Events.Projections.InvalidProjectionException` in the `JasperFx.Events` package.

A projection's configuration breaks the rules, so the projection can't run. It's thrown when the store builds its projections, usually at application startup. The message lists every problem it found, often one per method signature.

Common causes:

- A conventional `Apply`, `Create` or `ShouldDelete` method with a signature the projection can't use.
- **"No source-generated dispatcher found".** Conventional methods are dispatched by code that the `JasperFx.Events` source generator writes at build time. There is no runtime fallback, so the projection fails here when the generator didn't run for it. Two common reasons: the projection must be `partial` and isn't (build diagnostic [`JFXEVT003`](/codegen/diagnostics#jfxevt003)), or a project reference suppressed the analyzer.
- An invalid natural key setup on the aggregate. The build-time natural key diagnostics `JFXEVT010` to `JFXEVT018` report most of these first.

## What to do

- Read the whole message: it names each invalid method and why it's invalid.
- For a missing dispatcher, see [Projection Apply Dispatch](/codegen/projection-apply-dispatch) and check the build output for [`JFXEVT` diagnostics](/codegen/diagnostics).

## Related

- [Build Diagnostics](/codegen/diagnostics)
- [Projection Apply Dispatch](/codegen/projection-apply-dispatch)
- [ApplyEventException](./apply-event-exception)

<AiSkillCallout covers="JasperFx.Events.Projections.InvalidProjectionException" />
