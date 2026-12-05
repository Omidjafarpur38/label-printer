namespace LabelPrinter.Agent.Core.Printing;

public enum AdapterKind { Spooler, Qz }

/// <summary>
/// Opt-in switches. Every default reproduces the pre-existing behaviour: all payloads are Raw, sent through the
/// Windows spooler to the one configured queue. Unknown or absent configuration therefore changes nothing.
/// </summary>
public sealed record PrintFeatures(
    bool RichFormats = false,
    AdapterKind RichAdapter = AdapterKind.Spooler,
    bool RemoteCommands = false,
    RenderOptions? Render = null,
    QzSettings? Qz = null)
{
    public static readonly PrintFeatures Off = new();
}
