using System.Net;
using System.Net.Sockets;
using EventTests.Daemon;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Shouldly;

namespace EventTests.Subscriptions;

// jasperfx#1549: SubscriptionExecutionBase.executeRange caught every OperationCanceledException without looking at
// whose cancellation it was. HttpClient reports its own timeout as a TaskCanceledException, so a subscription that
// called another service and timed out was dropped on the floor: no log, no pause, and the page never redelivered.
public class subscription_execution_cancellation_tests
{
    private readonly RecordingLogger theLogger = new();
    private readonly ISubscriptionAgent theAgent = Substitute.For<ISubscriptionAgent>();
    private readonly IEventDatabase theDatabase = Substitute.For<IEventDatabase>();

    public subscription_execution_cancellation_tests()
    {
        theAgent.Metrics.Returns(Substitute.For<ISubscriptionMetrics>());
        theAgent.Name.Returns(new ShardName("CallsRemoteService"));
        theDatabase.Identifier.Returns("db1");
    }

    private RunsDelegate executionThat(Func<CancellationToken, Task> body)
        => new(theDatabase, theLogger, body);

    private EventRange range() => new(theAgent, 0, 5);

    [Fact]
    public async Task an_httpclient_timeout_is_reported_as_a_failure()
    {
        Exception? thrown = null;
        var execution = executionThat(async token =>
        {
            try
            {
                // Accepts the connection and never answers, so this is HttpClient's own timeout
                using var listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                var port = ((IPEndPoint)listener.LocalEndpoint).Port;

                using var client = new HttpClient { Timeout = TimeSpan.FromMilliseconds(250) };
                await client.GetAsync($"http://127.0.0.1:{port}/", token);
            }
            catch (Exception e)
            {
                thrown = e;
                throw;
            }
        });

        await execution.ProcessRangeAsync(range());

        // Guards the test itself: the client's timeout, not the execution being stopped
        thrown.ShouldBeOfType<TaskCanceledException>().InnerException.ShouldBeOfType<TimeoutException>();

        await theAgent.Received(1).ReportCriticalFailureAsync(thrown!);
        await theAgent.DidNotReceive().MarkSuccessAsync(Arg.Any<long>());
        theLogger.Entries.ShouldContain(x => x.Level == LogLevel.Error && ReferenceEquals(x.Exception, thrown), theLogger.Describe());
    }

    [Fact]
    public async Task an_operation_canceled_exception_that_is_not_the_executions_own_is_reported()
    {
        using var someoneElses = new CancellationTokenSource();
        await someoneElses.CancelAsync();
        var failure = new OperationCanceledException(someoneElses.Token);

        var execution = executionThat(_ => Task.FromException(failure));

        await execution.ProcessRangeAsync(range());

        await theAgent.Received(1).ReportCriticalFailureAsync(failure);
        await theAgent.DidNotReceive().MarkSuccessAsync(Arg.Any<long>());
    }

    [Fact]
    public async Task a_cancellation_from_the_execution_stopping_is_still_discarded()
    {
        RunsDelegate? execution = null;
        execution = executionThat(async token =>
        {
            await execution!.HardStopAsync();
            token.ThrowIfCancellationRequested();
        });

        await execution.ProcessRangeAsync(range());

        await theAgent.DidNotReceive().ReportCriticalFailureAsync(Arg.Any<Exception>());
        await theAgent.DidNotReceive().MarkSuccessAsync(Arg.Any<long>());
        theLogger.Entries.ShouldNotContain(x => x.Level >= LogLevel.Information && x.Exception != null, theLogger.Describe());
    }

    [Fact]
    public async Task a_range_that_succeeds_is_marked()
    {
        var execution = executionThat(_ => Task.CompletedTask);

        await execution.ProcessRangeAsync(range());

        await theAgent.Received(1).MarkSuccessAsync(5);
        await theAgent.DidNotReceive().ReportCriticalFailureAsync(Arg.Any<Exception>());
    }

    [Fact]
    public void an_httpclient_timeout_is_a_transient_failure_so_a_supervisor_restarts_the_shard()
    {
        var timeout = new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout",
            new TimeoutException("The operation was canceled."));

        var failure = ShardFailure.For(timeout, DateTimeOffset.UtcNow, shardWasStopping: false);

        failure.IsTransient.ShouldBeTrue();
        failure.Category.ShouldNotBe(ShardFailureCategory.ProgressionOutOfOrder);
    }

    public class RunsDelegate(IEventDatabase database, ILogger logger, Func<CancellationToken, Task> body)
        : SubscriptionExecutionBase(database, new ShardName("CallsRemoteService"), logger)
    {
        protected override Task executeRangeAsync(IEventDatabase database, EventRange range, ShardExecutionMode mode,
            CancellationToken cancellationToken) => body(cancellationToken);
    }
}
