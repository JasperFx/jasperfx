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
    public uint Version { get; set; } = 1;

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

    /// <summary>
    /// The version of this projection that keeps running next to <see cref="Version" />, and that readers are served
    /// from, while <see cref="Version" /> is built. Null, the default, runs <see cref="Version" /> alone. Set it with
    /// <c>KeepPriorVersion()</c> on a projection that supports it (marten#6420).
    /// </summary>
    /// <remarks>
    /// Both versions run this same projection object under the same <see cref="Name" />, each with its own shards and
    /// progression rows. <see cref="Version" /> performs no side effects for as long as a prior version is registered.
    /// </remarks>
    public uint? PriorVersion { get; protected set; }

    public void OverwriteVersion(uint version)
    {
        Version = version;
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
