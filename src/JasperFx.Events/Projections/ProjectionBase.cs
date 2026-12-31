#nullable enable
using System.Diagnostics.CodeAnalysis;
using JasperFx.Descriptors;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace JasperFx.Events.Projections;

public abstract class ProjectionBase : EventFilterable, IHasLogger
{
    private readonly List<Type> _publishedTypes = new();

    protected ProjectionBase()
    {
        Name = GetType().Name;
    }

    public ILogger? Logger { get; set; } = NullLogger.Instance;

    /// <summary>
    /// Override this to customize how this projection will attach to
    /// logging
    /// </summary>
    /// <param name="loggerFactory"></param>
    public virtual void AttachLogger(ILoggerFactory loggerFactory)
    {
        Logger = loggerFactory.CreateLogger(GetType());
    }

    protected void replaceOptions(AsyncOptions sourceOptions)
    {
        Options = sourceOptions;
    }


    [ChildDescription]
    public AsyncOptions Options { get; private set; } = new();

    /// <summary>
    ///     Descriptive name for this projection in the async daemon. The default is the type name of the projection
    /// </summary>
    [DisallowNull]
    public string Name { get; set; } 

    /// <summary>
    /// Specify that this projection is a non 1 version of the original projection definition to opt
    /// into any JasperFx Event Store's parallel blue/green deployment of this projection.
    /// </summary>
    public uint Version
    {
        get => _version;
        set
        {
            _version = value;
            if (_ownVersion.HasValue) _ownVersion = value;
        }
    }

    private uint _version = 1;
    private uint? _ownVersion;

    /// <summary>
    /// marten#5247: the version this projection was given itself, when <see cref="OverwriteVersion" /> replaced it with
    /// the one of its composite. Null when nothing did.
    /// </summary>
    internal uint? OwnVersion => _ownVersion;

    /// <summary>
    /// jasperfx#480, for blue/green projection deploys. When a new version of this projection
    /// (Version > 1) starts up behind a prior version's persisted progression, the async daemon first
    /// replays up to the prior version's mark with side effects suppressed, and only emits side
    /// effects (raised events / published messages) for events past that mark. Default is true as of
    /// JasperFx 3.0 (jasperfx#1075).
    /// </summary>
    public bool GateSideEffectsBehindPriorVersion
    {
        get => Options.GateSideEffectsBehindPriorVersion;
        set => Options.GateSideEffectsBehindPriorVersion = value;
    }

    public void OverwriteVersion(uint version)
    {
        // Not through the property, which takes a version as the projection's own. A store may do this more than once
        _ownVersion ??= _version;
        _version = version;
    }

    /// <summary>
    ///     The projection lifecycle that governs when this projection is executed
    /// </summary>
    public ProjectionLifecycle Lifecycle { get; set; } = ProjectionLifecycle.Async;

    public virtual void AssembleAndAssertValidity()
    {
        // Nothing
    }

    /// <summary>
    ///     Just recording which document types are published by this projection
    /// </summary>
    /// <param name="publishedType"></param>
    protected void RegisterPublishedType(Type publishedType)
    {
        _publishedTypes.Add(publishedType);
    }

    public virtual IEnumerable<Type> PublishedTypes()
    {
        return _publishedTypes.Concat(Options.StorageTypes).Distinct().ToArray();
    }
}
