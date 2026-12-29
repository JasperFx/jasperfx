using System.Runtime.CompilerServices;
using JasperFx.Events.Projections.Definitions;
using Microsoft.Extensions.DependencyInjection;

namespace JasperFx.Events.TestSupport;

/// <summary>
/// Thrown by <see cref="ProjectionDefinitionAssertions" /> when a build's projection definitions differ from the
/// lock file. The message is the report <c>projections fingerprint --check</c> prints.
/// </summary>
public class ProjectionDefinitionMismatchException : Exception
{
    public ProjectionDefinitionMismatchException(string message, ProjectionDefinitionCheck? check = null) : base(message)
    {
        Check = check;
    }

    /// <summary>The comparison, or null when the lock file could not be read.</summary>
    public ProjectionDefinitionCheck? Check { get; }
}

/// <summary>
/// The check of <c>projections fingerprint --check</c> from a unit test (jasperfx#1575): compare the projection
/// definitions of an event store with a lock file that is checked in, and fail the test when they differ. It
/// needs the store built and nothing more: no database.
/// </summary>
/// <remarks>
/// <para>
/// A relative path is read from the directory of the test's source file, so the lock file can sit beside the
/// test. Set the environment variable <see cref="UpdateEnvironmentVariable" /> to <c>true</c> and run the test to
/// write the file again, as with a snapshot test.
/// </para>
/// </remarks>
public static class ProjectionDefinitionAssertions
{
    /// <summary>Set to <c>true</c> (or <c>1</c>) to write the lock file instead of checking it.</summary>
    public const string UpdateEnvironmentVariable = "JASPERFX_UPDATE_PROJECTION_LOCK";

    /// <summary>
    /// Fail unless the projection definitions of this store are the ones in the lock file.
    /// </summary>
    /// <param name="store">The event store, built as the application builds it.</param>
    /// <param name="path">
    /// The lock file. A relative path is taken from the directory of the calling source file.
    /// </param>
    /// <param name="failOn">What fails the check. By default any difference.</param>
    /// <param name="callerFilePath">Supplied by the compiler.</param>
    /// <returns>The comparison, when it passed.</returns>
    /// <exception cref="ProjectionDefinitionMismatchException">The definitions differ, or there is no lock file.</exception>
    public static ProjectionDefinitionCheck AssertProjectionDefinitionsMatch(this IEventStore store,
        string path = ProjectionDefinitionLock.DefaultFileName,
        ProjectionCheckFailOn failOn = ProjectionCheckFailOn.Any,
        [CallerFilePath] string callerFilePath = "")
    {
        return AssertProjectionDefinitionsMatch([store], path, failOn, callerFilePath);
    }

    /// <summary>
    /// Fail unless the projection definitions of every event store registered in these services are the ones in
    /// the lock file. Pass <c>host.Services</c>.
    /// </summary>
    /// <inheritdoc cref="AssertProjectionDefinitionsMatch(IEventStore,string,ProjectionCheckFailOn,string)" />
    public static ProjectionDefinitionCheck AssertProjectionDefinitionsMatch(this IServiceProvider services,
        string path = ProjectionDefinitionLock.DefaultFileName,
        ProjectionCheckFailOn failOn = ProjectionCheckFailOn.Any,
        [CallerFilePath] string callerFilePath = "")
    {
        return AssertProjectionDefinitionsMatch(services.GetServices<IEventStore>(), path, failOn, callerFilePath);
    }

    /// <summary>
    /// Fail unless the projection definitions of these stores are the ones in the lock file.
    /// </summary>
    /// <inheritdoc cref="AssertProjectionDefinitionsMatch(IEventStore,string,ProjectionCheckFailOn,string)" />
    public static ProjectionDefinitionCheck AssertProjectionDefinitionsMatch(IEnumerable<IEventStore> stores,
        string path = ProjectionDefinitionLock.DefaultFileName,
        ProjectionCheckFailOn failOn = ProjectionCheckFailOn.Any,
        [CallerFilePath] string callerFilePath = "")
    {
        var file = resolve(path, callerFilePath);
        var current = ProjectionDefinitionLock.For(stores);

        if (shouldUpdate())
        {
            current.WriteTo(file);
            return current.CheckAgainst(current);
        }

        ProjectionDefinitionLock recorded;
        try
        {
            recorded = ProjectionDefinitionLock.ReadFrom(file);
        }
        catch (Exception e) when (e is FileNotFoundException or FormatException)
        {
            throw new ProjectionDefinitionMismatchException(
                $"{e.Message}{System.Environment.NewLine}From a test: run it once with the environment variable {UpdateEnvironmentVariable}=true, and check the file in.");
        }

        var check = current.CheckAgainst(recorded);
        if (check.Fails(failOn))
        {
            throw new ProjectionDefinitionMismatchException(
                check.Describe() + System.Environment.NewLine +
                $"Lock file: {file}{System.Environment.NewLine}" +
                $"When the change is intended, bump the version of the projection where the answer asks for it, then write the lock file again by running this test with {UpdateEnvironmentVariable}=true.",
                check);
        }

        return check;
    }

    private static bool shouldUpdate()
    {
        var value = System.Environment.GetEnvironmentVariable(UpdateEnvironmentVariable);
        return string.Equals(value, "true", StringComparison.OrdinalIgnoreCase) || value == "1";
    }

    private static string resolve(string path, string callerFilePath)
    {
        if (Path.IsPathRooted(path) || string.IsNullOrEmpty(callerFilePath)) return path;

        var directory = Path.GetDirectoryName(callerFilePath);
        return string.IsNullOrEmpty(directory) ? path : Path.Combine(directory, path);
    }
}
