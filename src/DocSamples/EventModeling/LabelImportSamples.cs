using JasperFx.Events.EventModeling;

namespace DocSamples.EventModeling;

// jasperfx#1370: how an Event Model import resolves a board written in the domain's language against labelled code.

public static class LabelImportSamples
{
    public static string NameForCard(EventModelDescriptor assembled, string title, Func<string, string> inferName,
        List<(string Code, string Text)> callouts)
    {
        #region sample_resolving_board_titles_by_label

        // Everything the code knows: every type the assembled model stores, with its label, and the fields of its
        // shapes. An importer that scans source files adds what it finds with AddType(name, label) and
        // AddField(type, member, label) instead
        var lookup = EventModelLabelLookup.For(assembled);

        var match = lookup.ResolveType(title);

        // A title that names no type falls through to the import's own inference. When the code carries labels, the
        // title is called out: it matched no label, or it matched the label of more than one type
        if (match.CalloutCode is { } code) callouts.Add((code, match.Callout!));

        // "Schaden gemeldet" is ClaimReported; "Schaden storniert" becomes SchadenStorniert, as before labels
        return match.Type?.Name ?? inferName(title);

        #endregion
    }
}
