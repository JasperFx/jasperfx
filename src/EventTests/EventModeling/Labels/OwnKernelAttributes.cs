// Attributes a domain project declares itself when it references no framework at all. Only the name has to match
// JasperFx's: the label is the constructor parameter named label, else the constructor's only string argument, or a
// named argument called Label.

namespace EventTests.EventModeling.Labels.OwnKernel
{
    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Property | AttributeTargets.Parameter)]
    public sealed class EventModelLabelAttribute(string text) : Attribute
    {
        public string Text { get; } = text;
    }
}

namespace EventTests.EventModeling.Labels.OwnKernelWithProperty
{
    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Property | AttributeTargets.Parameter)]
    public sealed class EventModelLabelAttribute : Attribute
    {
        public string? Label { get; set; }
    }
}

namespace EventTests.EventModeling.Labels.OwnKernelWithCulture
{
    // A culture before the label: the parameter's name, not its position, says which string is the label
    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Property | AttributeTargets.Parameter)]
    public sealed class EventModelLabelAttribute(string culture, string label) : Attribute
    {
        public string Culture { get; } = culture;
        public string Label { get; } = label;
    }
}

namespace EventTests.EventModeling.Labels.OwnKernelWithTwoTexts
{
    // Two strings and neither named label: no way to tell which is the label, so neither is
    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Property | AttributeTargets.Parameter)]
    public sealed class EventModelLabelAttribute(string culture, string text) : Attribute
    {
        public string Culture { get; } = culture;
        public string Text { get; } = text;
    }
}

namespace EventTests.EventModeling.Labels.OwnKernelWithOrder
{
    // One string among other arguments: it is the label
    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Property | AttributeTargets.Parameter)]
    public sealed class EventModelLabelAttribute(int order, string text) : Attribute
    {
        public int Order { get; } = order;
        public string Text { get; } = text;
    }
}
