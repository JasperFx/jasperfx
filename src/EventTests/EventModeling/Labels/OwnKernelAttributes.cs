// Attributes a domain project declares itself when it references no framework at all. Only the name has to match
// JasperFx's: the label is the constructor's string argument, or a named argument called Label.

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
