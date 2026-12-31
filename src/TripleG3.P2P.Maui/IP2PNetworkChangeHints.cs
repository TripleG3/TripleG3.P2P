namespace TripleG3.P2P.Maui;

/// <summary>
/// A source of advisory network-change hints. A hint does not establish whether any peer is reachable.
/// </summary>
public interface IP2PNetworkChangeHints
{
    /// <summary>Occurs when the source observes a possible network change; carries no network or peer data.</summary>
    event EventHandler? Changed;
}
