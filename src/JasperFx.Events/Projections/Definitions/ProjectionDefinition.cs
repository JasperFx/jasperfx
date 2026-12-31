using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace JasperFx.Events.Projections.Definitions;

/// <summary>
/// How much of a projection's code the source generator saw (jasperfx#1575).
/// </summary>
public enum ProjectionCodeVisibility
{
    /// <summary>
    /// Every class of the projection that an application can change was hashed at compile time.
    /// </summary>
    Visible,

    /// <summary>
    /// Some classes were hashed and some were not. <see cref="ProjectionDefinition.CodeNotes" /> names the ones
    /// that were not.
    /// </summary>
    Partial,

    /// <summary>
    /// The source generator saw none of it: F#, an explicit <c>IProjection</c>, a class in an assembly built
    /// without the generator. The definition holds structure only, and a comparison says so.
    /// </summary>
    NotVisible
}

/// <summary>
/// The definition of one projection at one version, as readable components and not as one hash (jasperfx#1575,
/// marten#6006). Two definitions are compared with <see cref="ProjectionDefinitionComparison.Compare" />, which
/// lists the components that differ and says what kind of rebuild the change needs.
/// </summary>
/// <remarks>
/// <para>
/// <b>Structure</b> is read at runtime from types and member signatures: the document's members, the identity,
/// the handled event types with their kinds of handler, the kinds of identity rule. <b>Code</b> is what
/// JasperFx.Events.SourceGenerator hashed at compile time and wrote into the assembly as
/// <see cref="ProjectionCodeHashAttribute" />. Nothing reads a method body at runtime.
/// </para>
/// <para>
/// The name and the version are the key. A version bump is a new definition, not a changed one.
/// </para>
/// <para>
/// A definition is immutable and compares by value. <see cref="ToJson" /> is the form to store or to check in:
/// keys in ordinal order, one component per line, <c>\n</c> line endings on every platform.
/// </para>
/// </remarks>
public sealed partial class ProjectionDefinition : IEquatable<ProjectionDefinition>
{
    private readonly SortedDictionary<string, string> _components;

    public ProjectionDefinition(string name, uint version, int scheme, ProjectionCodeVisibility code,
        IEnumerable<string> codeNotes, IEnumerable<KeyValuePair<string, string>> components,
        IEnumerable<ProjectionDefinition>? members = null)
    {
        Name = name ?? throw new ArgumentNullException(nameof(name));
        Version = version;
        Scheme = scheme;
        Code = code;
        CodeNotes = codeNotes.Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToArray();

        _components = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in components) _components[pair.Key] = pair.Value;

        Members = (members ?? []).OrderBy(x => x.Name, StringComparer.Ordinal).ThenBy(x => x.Version).ToArray();
    }

    /// <summary>The projection's name. With <see cref="Version" />, the key of a definition.</summary>
    public string Name { get; }

    /// <summary>The projection's declared version.</summary>
    public uint Version { get; }

    /// <summary>
    /// The hashing scheme of the code components, or 0 when there are none. Two definitions with different
    /// schemes have code that cannot be compared.
    /// </summary>
    public int Scheme { get; }

    /// <summary>How much of the projection's code the source generator saw.</summary>
    public ProjectionCodeVisibility Code { get; }

    /// <summary>
    /// What the source generator did not see, and why. Empty when <see cref="Code" /> is
    /// <see cref="ProjectionCodeVisibility.Visible" />.
    /// </summary>
    public IReadOnlyList<string> CodeNotes { get; }

    /// <summary>
    /// Every component by key, in ordinal order of the key. See <see cref="DefinitionKeys" /> for the keys.
    /// </summary>
    public IReadOnlyDictionary<string, string> Components => _components;

    /// <summary>
    /// For a composite projection, the definition of each member. A composite has one version for all of them.
    /// </summary>
    public IReadOnlyList<ProjectionDefinition> Members { get; }

    /// <summary>
    /// Can the projection do different things under another version with the same code, because its class reads
    /// <see cref="ProjectionBase.Version" />, for example in <c>if (Version > 1)</c>? Also true when that can't be seen, as
    /// for a class the source generator didn't hash. For a composite, true when it is for one of its members. Null for a
    /// definition that was read from a file or a database.
    /// </summary>
    /// <remarks>
    /// Only a fact about the running build. It isn't written with the definition, and it takes no part in comparing two of
    /// them.
    /// </remarks>
    public bool? ReadsVersion { get; internal init; }

    /// <summary>Does the definition hold any code component?</summary>
    public bool HasCode => _components.Keys.Any(DefinitionKeys.IsCode);

    public bool Equals(ProjectionDefinition? other)
    {
        if (other is null) return false;
        if (ReferenceEquals(this, other)) return true;

        return Name == other.Name
               && Version == other.Version
               && Scheme == other.Scheme
               && Code == other.Code
               && CodeNotes.SequenceEqual(other.CodeNotes, StringComparer.Ordinal)
               && _components.Count == other._components.Count
               && _components.SequenceEqual(other._components)
               && Members.SequenceEqual(other.Members);
    }

    /// <summary>
    /// Is <paramref name="other" /> the same definition as far as both of them know? Unlike <see cref="Equals(ProjectionDefinition)" />
    /// this passes over a component that one of the two doesn't have because it was recorded before that component was
    /// part of a definition (marten#5247): the event types of a composite and the versions of its members.
    /// </summary>
    /// <remarks>
    /// Such a component is always there in a definition recorded since, whatever its value. So when it's missing nothing
    /// is known about it, and that is no change to the projection.
    /// </remarks>
    public bool IsSameAs(ProjectionDefinition? other)
    {
        if (Equals(other)) return true;

        return other is not null
               && Name == other.Name
               && Version == other.Version
               && Scheme == other.Scheme
               && Code == other.Code
               && CodeNotes.SequenceEqual(other.CodeNotes, StringComparer.Ordinal)
               && _components.Keys.Union(other._components.Keys, StringComparer.Ordinal).All(sameComponent)
               && Members.Count == other.Members.Count
               && Members.Zip(other.Members).All(x => x.First.IsSameAs(x.Second));

        bool sameComponent(string key)
        {
            var here = _components.TryGetValue(key, out var mine);
            var there = other._components.TryGetValue(key, out var theirs);

            return here && there ? mine == theirs : DefinitionKeys.IsMissingWhenRecordedEarlier(key);
        }
    }

    // The same definition at another version, for comparing two versions of a composite. Without the components that
    // leftOut names, and with other members when there are any given.
    internal ProjectionDefinition With(uint version, Func<string, bool>? leftOut = null,
        IReadOnlyList<ProjectionDefinition>? members = null)
        => new(Name, version, Scheme, Code, CodeNotes, _components.Where(x => leftOut?.Invoke(x.Key) != true),
            members ?? Members) { ReadsVersion = ReadsVersion };

    public override bool Equals(object? obj) => Equals(obj as ProjectionDefinition);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Name, StringComparer.Ordinal);
        hash.Add(Version);
        foreach (var pair in _components)
        {
            hash.Add(pair.Key, StringComparer.Ordinal);
            hash.Add(pair.Value, StringComparer.Ordinal);
        }

        return hash.ToHashCode();
    }

    public override string ToString() => $"{Name} (version {Version}, {_components.Count} components)";

    /// <summary>
    /// The definition as JSON, the same text for the same definition on every machine: keys in ordinal order,
    /// one component per line, <c>\n</c> line endings, no trailing line feed.
    /// </summary>
    public string ToJson()
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, WriterOptions))
        {
            WriteTo(writer);
        }

        return Encoding.UTF8.GetString(stream.GetBuffer(), 0, (int)stream.Length);
    }

    /// <summary>Read a definition written by <see cref="ToJson" />.</summary>
    /// <exception cref="FormatException">The text is not a definition.</exception>
    public static ProjectionDefinition FromJson(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return ReadFrom(document.RootElement);
        }
        catch (JsonException e)
        {
            throw new FormatException("This is not a projection definition: " + e.Message, e);
        }
    }

    // '<', '>', '+' and '`' appear in type names and are left as they are, so the file reads. Nothing here is
    // written into HTML.
    internal static readonly JsonWriterOptions WriterOptions = new()
    {
        Indented = true,
        IndentSize = 2,
        NewLine = "\n",
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    internal void WriteTo(Utf8JsonWriter writer, string? store = null)
    {
        writer.WriteStartObject();

        if (store != null) writer.WriteString("store", store);
        writer.WriteString("name", Name);
        writer.WriteNumber("version", Version);
        writer.WriteNumber("scheme", Scheme);
        writer.WriteString("code", codeText(Code));

        if (CodeNotes.Count > 0)
        {
            writer.WriteStartArray("codeNotes");
            foreach (var note in CodeNotes) writer.WriteStringValue(note);
            writer.WriteEndArray();
        }

        writer.WriteStartObject("components");
        foreach (var pair in _components) writer.WriteString(pair.Key, pair.Value);
        writer.WriteEndObject();

        if (Members.Count > 0)
        {
            writer.WriteStartArray("members");
            foreach (var member in Members) member.WriteTo(writer);
            writer.WriteEndArray();
        }

        writer.WriteEndObject();
    }

    internal static ProjectionDefinition ReadFrom(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            throw new FormatException("A projection definition is a JSON object.");
        }

        var name = element.TryGetProperty("name", out var nameElement) && nameElement.ValueKind == JsonValueKind.String
            ? nameElement.GetString()!
            : throw new FormatException("A projection definition needs a \"name\".");

        var version = element.TryGetProperty("version", out var versionElement) && versionElement.TryGetUInt32(out var v)
            ? v
            : throw new FormatException($"The definition of projection '{name}' needs a \"version\".");

        var scheme = element.TryGetProperty("scheme", out var schemeElement) && schemeElement.TryGetInt32(out var s) ? s : 0;

        var code = element.TryGetProperty("code", out var codeElement)
            ? parseCode(codeElement.GetString(), name)
            : ProjectionCodeVisibility.NotVisible;

        var notes = new List<string>();
        if (element.TryGetProperty("codeNotes", out var notesElement) && notesElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var note in notesElement.EnumerateArray()) notes.Add(note.GetString() ?? string.Empty);
        }

        var components = new List<KeyValuePair<string, string>>();
        if (element.TryGetProperty("components", out var componentsElement) &&
            componentsElement.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in componentsElement.EnumerateObject())
            {
                components.Add(new KeyValuePair<string, string>(property.Name, property.Value.GetString() ?? string.Empty));
            }
        }

        var members = new List<ProjectionDefinition>();
        if (element.TryGetProperty("members", out var membersElement) && membersElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var member in membersElement.EnumerateArray()) members.Add(ReadFrom(member));
        }

        return new ProjectionDefinition(name, version, scheme, code, notes, components, members);
    }

    private static string codeText(ProjectionCodeVisibility code) => code switch
    {
        ProjectionCodeVisibility.Visible => "visible",
        ProjectionCodeVisibility.Partial => "partial",
        _ => "not visible"
    };

    private static ProjectionCodeVisibility parseCode(string? text, string name) => text switch
    {
        "visible" => ProjectionCodeVisibility.Visible,
        "partial" => ProjectionCodeVisibility.Partial,
        "not visible" => ProjectionCodeVisibility.NotVisible,
        _ => throw new FormatException(
            $"The definition of projection '{name}' has \"code\": \"{text}\". It is one of \"visible\", \"partial\" and \"not visible\".")
    };
}

/// <summary>
/// The keys of a <see cref="ProjectionDefinition" />'s components. A key is a kind, and for most kinds a subject
/// after a colon: <c>document.member:Total</c>, <c>event:Orders.OrderPlaced</c>,
/// <c>code:Orders.Order:Apply(OrderPlaced)</c>.
/// </summary>
public static class DefinitionKeys
{
    /// <summary>The kind of projection: <c>SingleStreamProjection</c>, <c>MultiStreamProjection</c>, ...</summary>
    public const string Kind = "kind";

    /// <summary><c>Inline</c> or <c>Async</c>.</summary>
    public const string Lifecycle = "lifecycle";

    /// <summary>The document type.</summary>
    public const string Document = "document";

    /// <summary>
    /// <c>document.member:{path}</c> to the member's type. A member of a nested type is <c>Address.City</c>, and
    /// one of a collection's element type is <c>Lines[].Sku</c>.
    /// </summary>
    public const string DocumentMember = "document.member:";

    /// <summary>The identity type of the document.</summary>
    public const string Identity = "identity";

    /// <summary>How one identity's events are found. See <see cref="IdentityAccessClass" />.</summary>
    public const string IdentityAccess = "identity.access";

    /// <summary>
    /// <c>identity.rule:{subject}</c> to the kinds of rule declared for it: <c>Identity</c>, <c>Identities</c>,
    /// <c>IdentityFromStream</c>, <c>FanOut</c> for an event type; <c>IdentityFromTag</c> for
    /// <c>tag:{tag type}</c>; <c>CustomGrouping</c>, a custom slicer and the tenancy grouping under their own
    /// subjects.
    /// </summary>
    public const string IdentityRule = "identity.rule:";

    /// <summary>
    /// <c>event:{event type}</c> to its kinds of handler: <c>Apply</c>, <c>Create</c>, <c>ShouldDelete</c>,
    /// <c>DeleteEvent</c>, <c>Project</c>, or <c>handled</c> when the type is handled in a way signatures do not
    /// show (an <c>Evolve</c> method, <c>IncludeType</c>).
    /// </summary>
    public const string Event = "event:";

    /// <summary><c>all</c> when the projection takes every event type.</summary>
    public const string Events = "events";

    /// <summary>The stream type the projection is filtered to, when it is.</summary>
    public const string StreamTypeFilter = "filter.streamType";

    /// <summary><c>true</c> when the projection reads archived events.</summary>
    public const string IncludeArchived = "filter.includeArchived";

    /// <summary>
    /// The number of shards of an async projection (<see cref="AsyncOptions.ShardCount" />) when it has more than one
    /// (marten#6005). The documents it builds are the same with any number, but the shards of a changed number don't
    /// start until the projection is rebuilt or has a new version.
    /// </summary>
    public const string ShardCount = "shard.count";

    /// <summary><c>composite.stage:{n}</c> to the names of the stage's members.</summary>
    public const string CompositeStage = "composite.stage:";

    /// <summary>
    /// jasperfx#1580: <c>numbers</c> when a composite runs its stages in the order of their numbers
    /// (<c>RunStagesInNumberOrder</c>) and they were registered in another order. Not there otherwise, when the order is
    /// the order of registration as before.
    /// </summary>
    public const string CompositeStageOrder = "composite.stageOrder";

    /// <summary>
    /// The document types of other members that the projection says it reads
    /// (<see cref="AsyncOptions.ReadsDocumentsOf{T}" />), or <c>none</c>
    /// (<see cref="AsyncOptions.ReadsNoOtherMember" />). Not there when it says nothing.
    /// </summary>
    public const string ReadsDocumentsOf = "composite.reads";

    /// <summary>
    /// The projection says that the finished documents of earlier stages are enough for it
    /// (<see cref="AsyncOptions.UpstreamStateIsEnough" />). Not there when it doesn't.
    /// </summary>
    public const string UpstreamStateIsEnough = "composite.upstreamStateIsEnough";

    /// <summary>
    /// The event types that a composite projection is limited to with <c>IncludeType&lt;T&gt;()</c>, or
    /// <see cref="EveryEventType" />. Always there for a composite. When it's missing, the definition was recorded before
    /// 3.44, and nothing is known about it.
    /// </summary>
    public const string EventTypeFilter = "filter.eventTypes";

    /// <summary>The value of <see cref="EventTypeFilter" /> for a composite that isn't limited to some event types.</summary>
    public const string EveryEventType = "all";

    /// <summary>
    /// The version that a member of a composite was given itself, where the store gives every member the version of the
    /// composite. Always there for such a member, also when it's 1. When it's missing, the definition was recorded before
    /// 3.44, or the store leaves members their own version.
    /// </summary>
    public const string MemberVersion = "composite.memberVersion";

    // Added after definitions were being recorded (marten#5247). Both are always written, so that a definition without
    // them can be told from one with the default. A key that joins them has to be written always, too.
    internal static bool IsMissingWhenRecordedEarlier(string key) => key is EventTypeFilter or MemberVersion;

    // What a change of these needs is nothing: the documents are the same
    internal static bool SaysNothingAboutDocuments(string key)
        => key is Lifecycle or IdentityAccess or UpstreamStateIsEnough or ReadsDocumentsOf or MemberVersion;

    /// <summary>
    /// <c>code:{type}:{component}</c> to a hash from the source generator. The component is a handler, such as
    /// <c>Apply(OrderPlaced)</c>, <c>options</c> for the options that only decide how the projection runs, or
    /// <c>class</c> for the rest of the class.
    /// </summary>
    public const string Code = "code:";

    // Code that decides how a projection runs, or what it does beside its documents. A rebuild doesn't run side effects
    internal static bool IsCodeBesideTheDocuments(string key)
        => IsCode(key) && CodeComponent(key) is { } component &&
           (component == ProjectionCodeHashAttribute.OptionsComponent ||
            component.StartsWith("RaiseSideEffects(", StringComparison.Ordinal));

    // "1:c8469836029b4e9b" where an assembly was built with an earlier source generator than the rest
    internal static string? SchemeOfHash(string hash)
        => hash.IndexOf(':') is var colon && colon < 0 ? null : hash[..colon];

    /// <summary>Is this the key of a code component?</summary>
    public static bool IsCode(string key) => key.StartsWith(Code, StringComparison.Ordinal);

    /// <summary>The type a code component belongs to: <c>Orders.Order</c> of <c>code:Orders.Order:Apply(OrderPlaced)</c>.</summary>
    public static string CodeOwner(string key)
    {
        if (!IsCode(key)) return string.Empty;

        // The component never holds a colon outside its parameter list, and a type name can ("global::" is not
        // written), so the owner ends at the last colon before the first parenthesis.
        var parenthesis = key.IndexOf('(', Code.Length);
        var end = parenthesis < 0 ? key.Length - 1 : parenthesis;
        var colon = key.LastIndexOf(':', end);

        return colon <= Code.Length ? key[Code.Length..] : key[Code.Length..colon];
    }

    /// <summary>The handler or <c>class</c> of a code component.</summary>
    public static string CodeComponent(string key)
    {
        var owner = CodeOwner(key);
        var start = Code.Length + owner.Length + 1;
        return start <= key.Length ? key[start..] : string.Empty;
    }
}
