namespace JasperFx.Events.Projections.Definitions;

/// <summary>
/// One part of a projection's code, hashed by JasperFx.Events.SourceGenerator at compile time (jasperfx#1575,
/// marten#6006). A projection's definition reads these back, so that a change to a handler body shows up as a
/// changed component without anything reading a method body at runtime.
/// </summary>
/// <remarks>
/// <para>
/// The generator emits one attribute per conventional handler of a projection class, of the document it builds or of a
/// self-aggregating type (<c>Apply(OrderPlaced)</c>, <c>Create(OrderPlaced)</c>, <c>ShouldDelete(OrderCancelled)</c>,
/// <c>Evolve(...)</c>, <c>Project(...)</c>), and one named <see cref="ClassComponent" /> for everything else in
/// the class: constructors, <c>Identity&lt;T&gt;(...)</c> lambdas, fields, helper methods. The statements in a
/// projection's constructor that only set how it runs are apart from that, as <see cref="OptionsComponent" />.
/// </para>
/// <para>
/// The hash is over the tokens of the declaration without whitespace and comments, so reformatting does not
/// change it. Renaming a local does. It does not follow calls: a helper method in another class can change
/// without changing any hash.
/// </para>
/// <para>
/// The type is named by string because an attribute at assembly scope cannot name a private nested or
/// <c>file</c> type with <c>typeof</c>.
/// </para>
/// </remarks>
[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
public sealed class ProjectionCodeHashAttribute : Attribute
{
    /// <summary>The component that covers everything in a class but its conventional handlers.</summary>
    public const string ClassComponent = "class";

    /// <summary>
    /// The component that covers the options a projection sets in its constructor to decide how it runs, such as its
    /// batch size or its cache limit. They change no document.
    /// </summary>
    public const string OptionsComponent = "options";

    /// <summary>
    /// The hashing scheme of this version's source generator. 1 is JasperFx.Events up to 3.43. 2, from 3.44, also hashes
    /// the class of the document, and keeps <see cref="OptionsComponent" /> apart from the class.
    /// </summary>
    public const int CurrentScheme = 2;

    public ProjectionCodeHashAttribute(string typeName, string component, string hash)
    {
        TypeName = typeName;
        Component = component;
        Hash = hash;
    }

    /// <summary>
    /// The <see cref="Type.FullName" /> of the projection class or aggregate the code belongs to. For a generic
    /// type, the name of its generic type definition.
    /// </summary>
    public string TypeName { get; }

    /// <summary>
    /// <c>Apply(OrderPlaced)</c> and the like for a handler, named by the method and its parameter types, or
    /// <see cref="ClassComponent" />.
    /// </summary>
    public string Component { get; }

    /// <summary>The hash, as lower-case hexadecimal.</summary>
    public string Hash { get; }

    /// <summary>
    /// How the hash was computed. Two hashes made under different schemes cannot be compared, and a comparison
    /// says so instead of reporting a change. An attribute that doesn't say is from the first scheme, whatever version
    /// reads it.
    /// </summary>
    public int Scheme { get; set; } = 1;

    /// <summary>
    /// On the <see cref="ClassComponent" /> of a projection class: the class or a base class of it does something with its
    /// version other than setting it, or has a base class in another project where that can't be seen. No part of the
    /// hash. See <see cref="ProjectionDefinition.ReadsVersion" />.
    /// </summary>
    public bool ReadsVersion { get; set; }
}
