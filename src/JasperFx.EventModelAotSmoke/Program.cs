// jasperfx#1364: AddDiscoveredEventModels, proven end to end under Native AOT.
//
// The app in the issue. Nothing references the generated JasperFx.Generated.DiscoveredEventModels manifest by type:
// AddDiscoveredEventModels finds it by name, so under PublishAot it survives trimming only if the generated
// DiscoveredEventModelsRoots rooted it. Before the fix the publish was clean and the binary crashed in
// ActivatorUtilities, because the scan it fell back to found ClaimsModel but not its constructor.
//
// Exit codes, which build/Build.cs (smoke-test-aot-event-model) asserts on:
//   0  the model was built from the manifest, with its slice and the generated shapes, and AddEventModel<T>()
//      attached the same shapes (jasperfx#1365)
//   2  the manifest was trimmed, and registration said so, naming this assembly (jasperfx#1366): what the
//      negative control must produce
//   3  the manifest was found, but the model came out wrong

using Claims;
using JasperFx.Events.EventModeling;
using Microsoft.Extensions.DependencyInjection;

var assembly = typeof(ClaimsModel).Assembly;
var services = new ServiceCollection();

try
{
    services.AddDiscoveredEventModels(assembly);
}
catch (InvalidOperationException e) when (e.Message.Contains($"'{assembly.GetName().Name}'", StringComparison.Ordinal))
{
    Console.Error.WriteLine($"NOT FOUND: {e.Message}");
    return 2;
}

using var provider = services.BuildServiceProvider();

var failures = 0;
foreach (var source in provider.GetServices<IEventModelDefinitionSource>())
{
    var model = (await source.TryCreateAsync(provider, CancellationToken.None))!;
    var slices = string.Join(", ", model.Slices.Select(x => x.Name));
    var shapes = string.Join(", ", model.Shapes.Select(x => x.Type.Name).Order(StringComparer.Ordinal));
    Console.WriteLine($"model {model.Name}: slices [{slices}], shapes [{shapes}]");

    if (model.Name != "Claims" || slices != "ReportClaim" || shapes != "ClaimReported, ReportClaim")
    {
        Console.Error.WriteLine("MISBEHAVED: expected model Claims: slices [ReportClaim], shapes [ClaimReported, ReportClaim]");
        failures++;
    }

    // jasperfx#1438: a message's delivery, its ordering key named by expression, read under AOT
    var messages = string.Join("; ", (model.Messages ?? []).Select(x => x.Describe()[0]));
    Console.WriteLine($"model {model.Name}: messages [{messages}]");
    if (messages != "ClaimReported: AtLeastOnce, ordered by ClaimId")
    {
        Console.Error.WriteLine("MISBEHAVED: expected messages [ClaimReported: AtLeastOnce, ordered by ClaimId]");
        failures++;
    }
}

if (provider.GetServices<IEventModelDefinitionSource>().Count() != 1)
{
    Console.Error.WriteLine("MISBEHAVED: expected exactly one Event Model source, for ClaimsModel");
    failures++;
}

// jasperfx#1365: one definition registered on its own gets the same generated shapes, here from the manifest the
// roots kept.
var single = new ServiceCollection().AddEventModel<ClaimsModel>();
using (var singleProvider = single.BuildServiceProvider())
{
    var model = (await singleProvider.GetServices<IEventModelDefinitionSource>().Single()
        .TryCreateAsync(singleProvider, CancellationToken.None))!;
    var shapes = string.Join(", ", model.Shapes.Select(x => x.Type.Name).Order(StringComparer.Ordinal));
    Console.WriteLine($"AddEventModel<ClaimsModel>(): shapes [{shapes}]");

    if (shapes != "ClaimReported, ReportClaim")
    {
        Console.Error.WriteLine("MISBEHAVED: AddEventModel<ClaimsModel>() should carry shapes [ClaimReported, ReportClaim]");
        failures++;
    }
}

return failures == 0 ? 0 : 3;

namespace Claims
{
    public record ReportClaim(Guid ClaimId, string PolicyNumber);

    public record ClaimReported(Guid ClaimId, string PolicyNumber);

    public class ClaimsModel : EventModelDefinition
    {
        public override string Name => "Claims";

        public override void Configure(EventModelBuilder model)
        {
            model.Command<ReportClaim>().Emits<ClaimReported>();
            model.Message<ClaimReported>().Delivery(DeliveryGuarantee.AtLeastOnce).OrderedBy(x => x.ClaimId);
        }
    }
}
