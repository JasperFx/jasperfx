using System.Runtime.CompilerServices;

[assembly:InternalsVisibleTo("CoreTests")]
[assembly:InternalsVisibleTo("CommandLineTests")]
[assembly:InternalsVisibleTo("CodegenTests")]
[assembly:InternalsVisibleTo("EventStoreTests")]

// jasperfx#1368: EventModelBuilder stamps a fluent Label<T>() on every copy of the type through EventModelTypeMap
[assembly:InternalsVisibleTo("JasperFx.Events")]

// jasperfx#1417: DynamicQuery.ResetEngine, so the engine package's tests can prove the by-name lookup from a cold start
[assembly:InternalsVisibleTo("JasperFx.DynamicLinq.Tests")]
