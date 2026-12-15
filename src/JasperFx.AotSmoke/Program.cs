// AOT smoke test (jasperfx#213).
//
// This program touches a representative cross-section of the AOT-clean
// JasperFx + JasperFx.Events surface. The csproj sets IsAotCompatible=true
// and promotes the AOT analyzer warning codes to errors, so any change that
// adds [RequiresDynamicCode] / [RequiresUnreferencedCode] to an API exercised
// here — or any change to this file that calls into a reflective JasperFx
// surface — fails the build in CI.
//
// Intentionally *not* exercised here (those carry AOT annotations by design):
//   - CommandFactory / CommandExecutor / CommandLineHostingExtensions
//     (reflective command discovery; AOT-clean path is the source-generated
//     DiscoveredCommands manifest, which is itself the smoke test for the
//     JasperFx.SourceGenerator's CommandLine output)
//   - GenericFactoryCache.BuildAs<T> (the delegate-factory overloads are
//     annotated [RequiresDynamicCode] because the default factory calls
//     MakeGenericType; an AOT consumer supplies its own AOT-safe factory)

using JasperFx;
using JasperFx.Events;
using JasperFx.Events.Tags;
using Microsoft.Extensions.DependencyInjection;

// --- JasperFx.Events.Event.For<T> ---------------------------------------
// Generic factory for IEvent<T>; AOT-clean for closed-over T.

IEvent<SampleEvent> evt = Event.For(new SampleEvent("hello"));
IEvent<SampleEvent> tenantEvt = Event.For("tenant-a", new SampleEvent("hello"));
if (evt.Data.Message != tenantEvt.Data.Message)
{
    Console.Error.WriteLine("Event.For<T> regression.");
    return 1;
}

// --- TagTypeRegistration.FromUnwrapper<TTag, TInner> -------------------------
// The DCB tag registration an AOT consumer uses. Create<TTag>() discovers the
// inner type with ValueTypeInfo and closes TagTypeRegistration<,> with
// MakeGenericType, which has no native code to run; naming TInner and passing
// the unwrapper closes the generic at compile time instead.

var tag = TagTypeRegistration.FromUnwrapper<SampleTag, Guid>(x => x.Value, "sample");
var tagValue = Guid.NewGuid();
if (tag.SimpleType != typeof(Guid) || !tagValue.Equals(tag.ExtractValue(new SampleTag(tagValue))))
{
    Console.Error.WriteLine("TagTypeRegistration.FromUnwrapper<TTag, TInner> regression.");
    return 1;
}

// --- [DcbTag] (jasperfx#1342) -------------------------------------------------
// An event's declared DCB tags, read through the reader JasperFx.Events.SourceGenerator emits rather than by
// reflection, and applied wherever the event is built.

var registry = new EventRegistry();
registry.RegisterTagType<SampleTag, Guid>(x => x.Value, "sample");
var tagged = registry.BuildEvent(new SampleTagged(new SampleTag(tagValue), "hello"));
if (tagged.Tags is not { Count: 1 } tags || !tags[0].Value.Equals(new SampleTag(tagValue)))
{
    Console.Error.WriteLine("[DcbTag] regression: the declared tag was not applied.");
    return 1;
}

// --- AggregateVersioning.VersionMemberFor (jasperfx#1403) ------------------
// The non-generic version-member rule Marten, Polecat, Fisher and Wolverine call for a Type they hold,
// instead of closing AggregateVersioning<T> by reflection (whose constructor a native image may have
// trimmed, wolverine#6478). Its parameter carries [DynamicallyAccessedMembers], so passing a typeof()
// is warning-free and the members it reads survive trimming.

if (JasperFx.Events.Aggregation.AggregateVersioning.VersionMemberFor(typeof(SampleVersioned))?.Name != nameof(SampleVersioned.Version))
{
    Console.Error.WriteLine("AggregateVersioning.VersionMemberFor regression.");
    return 1;
}

// --- CritterStackDefaults / AddJasperFx --------------------------------
// Regression for #312. These are the unified 2.0 codegen-mode entry points
// the per-store opts.GeneratedCodeMode obsoletion recommends as replacement.
// They previously carried [RequiresUnreferencedCode] which fired IL2026
// for every IsAotCompatible consumer even when JasperFx.SourceGenerator
// was wired — locking AOT consumers onto the obsolete per-store form.
// The annotation has been pushed down to the inner fallback path that
// only runs when the source-generated DiscoveredCommands manifest is absent.
// Per the AOT publishing guide, set the application assembly explicitly
// before calling CritterStackDefaults to short-circuit the stack-walk
// fallback in JasperFxOptions.

JasperFxOptions.RememberedApplicationAssembly = typeof(SampleEvent).Assembly;

var services = new ServiceCollection();
services.CritterStackDefaults(jfx =>
{
    jfx.ServiceName = "jasperfx-aot-smoke";
});

Console.WriteLine("JasperFx AOT smoke OK.");
return 0;

internal readonly record struct SampleEvent(string Message);
internal readonly record struct SampleTag(Guid Value);
internal record SampleTagged([property: DcbTag] SampleTag Tag, string Message);

internal class SampleVersioned
{
    public Guid Id { get; set; }
    public long Version { get; set; }
}
