using JasperFx;
using JasperFx.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;

namespace CommandLineTests;

// GH-1546: --urls, --http_ports and --https_ports send RunJasperFxCommands straight to IHost.RunAsync().
// A host that failed to start there used to exit with 0, so a container platform took it for a clean exit.
public class exit_code_with_reserved_aspnetcore_flags
{
    public static TheoryData<string[]> ReservedFlags => new()
    {
        new[] { "--urls", "http://localhost:5999" },
        new[] { "--http_ports", "5999" },
        new[] { "--https_ports", "5998" },
        new[] { "--URLS", "http://localhost:5999" }
    };

    [Theory]
    [MemberData(nameof(ReservedFlags))]
    public async Task a_host_that_cannot_start_exits_with_1(string[] args)
    {
        var host = Host.CreateDefaultBuilder()
            .ConfigureServices(services => services.AddSingleton<IHostedService, FailsToStart>())
            .Build();

        var exitCode = await host.RunJasperFxCommands(args).TimeoutAfterAsync(10000);

        exitCode.ShouldBe(1);
    }

    [Fact]
    public async Task a_host_that_cannot_start_exits_with_1_without_the_flags_too()
    {
        var host = Host.CreateDefaultBuilder()
            .ConfigureServices(services => services.AddSingleton<IHostedService, FailsToStart>())
            .Build();

        var exitCode = await host.RunJasperFxCommands([]).TimeoutAfterAsync(10000);

        exitCode.ShouldBe(1);
    }

    [Theory]
    [MemberData(nameof(ReservedFlags))]
    public async Task a_host_that_stops_normally_exits_with_0(string[] args)
    {
        var host = Host.CreateDefaultBuilder().Build();
        var lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
        lifetime.ApplicationStarted.Register(() => lifetime.StopApplication());

        var exitCode = await host.RunJasperFxCommands(args).TimeoutAfterAsync(10000);

        exitCode.ShouldBe(0);
    }

    public class FailsToStart : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken)
            => throw new InvalidOperationException("This service cannot start");

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
