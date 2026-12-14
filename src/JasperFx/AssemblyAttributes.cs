using System.Runtime.CompilerServices;

[assembly:InternalsVisibleTo("CoreTests")]
[assembly:InternalsVisibleTo("CommandLineTests")]
[assembly:InternalsVisibleTo("CodegenTests")]
[assembly:InternalsVisibleTo("EventStoreTests")]

// jasperfx#1368: EventModelBuilder stamps a fluent Label<T>() on every copy of the type through EventModelTypeMap
[assembly:InternalsVisibleTo("JasperFx.Events")]

// jasperfx#1417: ApplyCriteriaTo moved to JasperFx.DynamicLinq and reports against the same criterion as Untranslatable
[assembly:InternalsVisibleTo("JasperFx.DynamicLinq")]
