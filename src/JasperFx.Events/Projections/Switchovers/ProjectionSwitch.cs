namespace JasperFx.Events.Projections.Switchovers;

/// <summary>
///     The changes of a record that more than one caller makes.
/// </summary>
internal static class ProjectionSwitch
{
    public static ProjectionCopyRecord Begin(this ProjectionCopyRecord record, DateTimeOffset now, string requestedBy)
        => record with
        {
            State = ProjectionCopyState.Switching,
            SwitchId = Guid.NewGuid(),
            SwitchRequestedAt = now,
            SwitchRequestedBy = requestedBy
        };

    public static ProjectionCopyRecord GiveUp(this ProjectionCopyRecord record, DateTimeOffset now,
        IReadOnlyList<ProjectionCopyProblem> problems, IReadOnlyList<ProjectionCopyProblem>? notices = null)
        => record with
        {
            State = ProjectionCopyState.Building,
            SwitchId = null,
            SwitchRequestedAt = null,
            SwitchRequestedBy = null,
            ReadySince = null,
            LastAttempt = record.ToAttempt(now, false) with { Problems = problems, Notices = notices ?? [] }
        };

    /// <summary>What the store writes in the switch.</summary>
    public static ProjectionCopyRecord Complete(this ProjectionCopyRecord record, DateTimeOffset now)
        => record with
        {
            State = ProjectionCopyState.Switched,
            SwitchId = null,
            SwitchRequestedAt = null,
            SwitchRequestedBy = null,
            ReadySince = null,
            SwitchedAt = now,
            SwitchedBy = record.SwitchRequestedBy,
            // Every node ran this definition, so it wrote into both sets of tables last
            RetiredDefinition = record.Definition,
            LastAttempt = record.ToAttempt(now, true)
        };

    private static ProjectionSwitchAttempt ToAttempt(this ProjectionCopyRecord record, DateTimeOffset now, bool switched)
        => new()
        {
            SwitchId = record.SwitchId ?? Guid.Empty,
            Direction = record.Direction,
            RequestedAt = record.SwitchRequestedAt ?? now,
            EndedAt = now,
            RequestedBy = record.SwitchRequestedBy,
            Switched = switched
        };

    /// <summary>
    ///     May the tables of a record in state <see cref="ProjectionCopyState.Removing" /> go? Once every node that ran a
    ///     part of the copy has stopped, or hasn't been heard of for as long as its report was good for.
    /// </summary>
    public static bool CanRemove(ProjectionCopyRecord record, ProjectionCopySnapshot snapshot)
        => snapshot.Shards.Where(x => x.IsFor(record))
            .All(x => x.Stage == ProjectionCopyStage.Released || !x.IsValidAt(snapshot.Now));

    /// <summary>
    ///     Is every live shard with progress stopped, with its copy at the same position? Answers with what is missing,
    ///     and with nothing when the store can switch.
    /// </summary>
    public static IReadOnlyList<ProjectionCopyProblem> NotCaughtUp(ProjectionCopyRecord record,
        ProjectionCopySnapshot snapshot, IReadOnlyList<ProjectionPosition> expected,
        Func<string?, bool> isRegisteredTenant)
    {
        var reports = snapshot.Shards.Where(x => x.IsFor(record) && x.SwitchId == record.SwitchId)
            .ToDictionary(x => x.ShardIdentity);
        var problems = new List<ProjectionCopyProblem>();

        foreach (var (name, position) in expected)
        {
            if (!reports.TryGetValue(name.Identity, out var report))
            {
                problems.Add(new ProjectionCopyProblem(ProjectionCopyCodes.NotReported,
                    "No node answered the switch for this shard, so nobody knows whether it is stopped.").On(name));
            }
            else if (report.Stage != ProjectionCopyStage.CaughtUp)
            {
                problems.Add(report.Problem?.On(name) ?? new ProjectionCopyProblem(ProjectionCopyCodes.NotCaughtUp,
                    report.Stage == ProjectionCopyStage.LiveStopped
                        ? $"The copy did not reach position {report.LivePosition} in time. It is at {report.CopyPosition}."
                        : "The live shard did not stop in time.").On(name));
            }
            else if (report.LivePosition != position || report.CopyPosition != position)
            {
                problems.Add(new ProjectionCopyProblem(ProjectionCopyCodes.NotSamePosition,
                    $"The live shard was stopped at {report.LivePosition} and is at {position} now, so something else runs it.")
                    .On(name));
            }
        }

        // And the ones without progress: a shard that isn't stopped could commit its first batch in the middle of this
        var names = expected.Select(x => x.Name.Identity).ToHashSet();
        foreach (var report in snapshot.Shards.Where(x =>
                     x.IsFor(record) && x.IsValidAt(snapshot.Now) && !names.Contains(x.ShardIdentity)))
        {
            if (report.SwitchId == record.SwitchId && report.Stage == ProjectionCopyStage.CaughtUp) continue;
            if (!ShardName.TryParse(report.ShardIdentity, out var name) || !isRegisteredTenant(name!.TenantId)) continue;

            problems.Add(new ProjectionCopyProblem(ProjectionCopyCodes.NotCaughtUp,
                "The live shard did not stop in time.").On(name));
        }

        return problems;
    }
}
