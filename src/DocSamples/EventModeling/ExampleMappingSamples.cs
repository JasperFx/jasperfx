using JasperFx.Events.EventModeling;

namespace DocSamples.EventModeling;

// jasperfx#1307: Example Mapping on a slice -- rules and questions -- on the incident assignment feature
// the consistency boundary samples declare.

#region sample_declaring_rules_and_questions

public class IncidentAssignmentRules : EventModelDefinition
{
    public override string Name => "Helpdesk";

    public override void Configure(EventModelBuilder model)
    {
        model.Command<AssignIncident>()
            // What has to hold. Each rule wants at least one specification claiming it
            .Rule("An agent holds at most five open incidents")
            .Rule("An incident has one assignee at a time")
            // What nobody in the room could answer
            .Question("Does an incident on hold count toward an agent's five?");
    }
}

#endregion

public static class ExampleMappingUsageSamples
{
    #region sample_reading_the_example_map

    public static void read_the_example_map(EventModelSliceDescriptor slice, IReadOnlyDictionary<string, bool> passed)
    {
        var map = slice.ExampleMap;

        foreach (var rule in map.Rules)
        {
            // The descriptor does the grouping. The verdict is yours, from your own run evidence
            var state = !rule.HasExamples ? "no examples"
                : rule.Specifications.Any(id => passed.TryGetValue(id, out var ok) && !ok) ? "in progress"
                : rule.Specifications.All(passed.ContainsKey) ? "done"
                : "not run yet";

            Console.WriteLine($"{rule.Text} ({(rule.Declared ? "declared" : "claimed only")}): {state}");

            foreach (var identity in rule.Specifications)
            {
                Console.WriteLine($"  {identity}");
            }
        }

        foreach (var identity in map.SpecificationsWithoutRule)
        {
            Console.WriteLine($"(no rule) {identity}");
        }

        foreach (var question in map.Questions)
        {
            Console.WriteLine($"? {question}");
        }

        if (map.IsSplitCandidate)
        {
            Console.WriteLine($"{map.Rules.Count} rules: think about splitting this slice");
        }

        // A rule nobody has an example for, or a claim on a rule the slice doesn't declare
        foreach (var hotspot in slice.RuleHotspots)
        {
            Console.WriteLine($"⚠ {hotspot.Origin}: {hotspot.Rule}");
        }
    }

    #endregion
}
