using JasperFx.Core.Reflection;
using JasperFx.Events.Grouping;
using JasperFx.Events.Projections;
using JasperFx.Events.Projections.Composite;

namespace JasperFx.Events.Aggregation;

public abstract partial class JasperFxMultiStreamProjectionBase<TDoc, TId, TOperations, TQuerySession>
{
    internal override CompositeMemberSources sourcesInComposite
    {
        get
        {
            // The rules for what other members hand over find no stored event, so they don't have to be inverted
            var rules = _defaultSlicer.Rules;
            if (_customSlicer != null || _defaultSlicer.HasLookupGrouping ||
                TenancyGrouping == TenancyGrouping.RollUpByTenant || !rules.HasUpstreamRules)
            {
                return CompositeMemberSources.Stored(IdentitySources);
            }

            if (rules.HasOnlyUpstreamRules) return CompositeMemberSources.OnlyInputs;
            if (Options.SliceIndex != null || TenancyGrouping == TenancyGrouping.AcrossTenants)
            {
                return CompositeMemberSources.Stored(IdentitySources);
            }

            var access = rules.ClassifyStored();
            return CompositeMemberSources.Stored(
                access.Class is IdentityAccessClass.Stream or IdentityAccessClass.Tag
                    ? new IdentitySourcePlan(access, rules.HasStreamRules, rules.TagTypes, false, false, false)
                    : new IdentitySourcePlan(access, false, [], false, false, false));
        }
    }

    internal override string? describeOutputUse(Type output)
    {
        if (TenancyGrouping == TenancyGrouping.RollUpByTenant) return "it takes every event of a tenant";
        if (_customSlicer != null) return null;

        foreach (var (kind, subject) in _defaultSlicer.Rules.Declared)
        {
            // A tag is on a stored event, and what a custom grouping takes is only known to itself
            if (kind is "IdentityFromTag" or "CustomGrouping" || subject == null) continue;
            if (UpstreamTypes.Takes(subject, output)) return $"it groups by {subject.ShortNameInCode()}";
        }

        return null;
    }

    internal override string? describeCustomGrouping()
        => _customSlicer != null ? "it has a custom slicer"
            : _defaultSlicer.HasLookupGrouping ? "it has a custom grouping, which is given a session"
            : null;
}
