using JasperFx.Events.Projections.Definitions;

// jasperfx#1575: the projection base classes in this assembly are the store's, not an application's. Their code
// is left out of every projection definition, so a new version of this package does not read as a change to
// every projection.
[assembly: ProjectionFrameworkAssembly]
