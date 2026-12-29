namespace JasperFx.Events.Projections.Definitions;

/// <summary>
/// Marks an assembly whose projection base classes belong to a framework and not to an application: an event
/// store, or a library of projection base types (jasperfx#1575). A projection's definition leaves the code of
/// such base classes out, so that upgrading the framework does not read as a change to every projection, and
/// the source generator emits no <see cref="ProjectionCodeHashAttribute" /> for the assembly.
/// </summary>
/// <remarks>
/// JasperFx.Events, Marten, Polecat, Fisher and their EF Core packages are treated this way by name, so
/// released versions of them need nothing.
/// </remarks>
[AttributeUsage(AttributeTargets.Assembly)]
public sealed class ProjectionFrameworkAssemblyAttribute : Attribute;
