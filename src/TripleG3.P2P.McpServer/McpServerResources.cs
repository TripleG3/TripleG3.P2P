using ModelContextProtocol.Server;
using System.ComponentModel;

namespace TripleG3.P2P.McpServer;

[McpServerResourceType]
public static class McpServerResources
{
    [McpServerResource(UriTemplate = "p2p://api-reference", Name = "P2P API reference"), Description("Core TripleG3.P2P API guidance.")]
    public static string ApiReference() => "Use SerialBusFactory.CreateUdp or CreateTcp for typed messaging. Use ConnectedDeviceHub<TDeviceDescriptor,TConnectionRoute,TStreamDescriptor> for in-memory membership and dispatch planning. Use PeerFileTransferClient for direct file transfer or IPeerTransferSession for reusable multiplexed transfers. Use LengthPrefixed for new contracts.";

    [McpServerResource(UriTemplate = "p2p://transport-comparison", Name = "Transport comparison"), Description("Transport selection guidance.")]
    public static string TransportComparison() => "UDP is low latency and best effort. TCP is reliable and ordered per connection. File transfer is a separate direct TCP streaming protocol with receiver consent.";

    [McpServerResource(UriTemplate = "p2p://security-guidance", Name = "Security guidance"), Description("Security guidance for generated P2P code.")]
    public static string SecurityGuidance() => "The host owns identity, discovery, consent and authorization. Serial buses and direct file transfers do not provide authenticated encryption; SHA-256 is integrity checking, not peer authentication. Use an authenticated, encrypted channel and bind each peer certificate to the intended device. For confidential peer-transfer grants use ConnectAuthenticatedAsync/AcceptAuthenticatedAsync over mutually authenticated TLS and require an authorizer on both peers; legacy raw TCP sends its initial grant in plaintext. Validate payload limits and destination paths, and do not rely on NoOpCipher for security.";

    [McpServerResource(UriTemplate = "p2p://file-transfer-protocol", Name = "File transfer protocol"), Description("Direct peer-to-peer file transfer behavior.")]
    public static string FileTransferProtocol() => "The sender offers a file over a dedicated TCP connection. The receiver's TransferRequested event must explicitly accept with a destination path or reject. Transfers stream through a temporary .part file and verify SHA-256 before completion.";

    [McpServerResource(UriTemplate = "p2p://connected-device-hub", Name = "Connected device hub"), Description("Boundary and usage guidance for generic connected-device membership and routing.")]
    public static string ConnectedDeviceHub() => "ConnectedDeviceHub is synchronous and in-memory. Hosts add already-trusted DeviceConnection values, query immutable snapshots, and publish returned ConnectedDeviceDispatch plans through a selected transport. Stable DeviceId and replaceable ConnectionId values prevent stale disconnects and routes from affecting a reconnect. The hub does not authenticate, persist, execute payloads, or open network connections.";

    [McpServerResource(UriTemplate = "p2p://live-session-control", Name = "Live session control"), Description("Transport-neutral live-session state and data-plane ownership guidance.")]
    public static string LiveSessionControl() => "ConnectedDeviceHub coordinates offer, answer, start, active, stop, stopped, and failure states. Stream kind and descriptor values are host-defined and opaque. Hosts publish control dispatches and own file, audio, video, screen-capture, rendering, and remote-input data planes. Disconnecting or replacing a participating connection fails the session and revokes stale routes.";

    [McpServerResource(UriTemplate = "p2p://peer-transfer-session", Name = "Peer transfer session"), Description("Reusable multiplexed peer-transfer session guidance.")]
    public static string PeerTransferSession() => "IPeerTransferSession carries multiple independent raw-text or file transfers over one reusable session. For confidential grants, use the authenticated TLS entry points and a host authorizer on both sides; legacy TCP sends its initial grant in plaintext. A completed write does not prove peer receipt. Experimental v2 control and transfer sessions require mutually authenticated TLS and host certificate binding, or an explicitly host-attested channel, and do not fall back to v1. The host owns discovery, trust, authorization, payload interpretation, delivery recovery and session disposal.";

    [McpServerResource(UriTemplate = "p2p://maui-lifecycle", Name = "MAUI lifecycle integration"), Description("Opt-in lifecycle and Android foreground-service boundaries.")]
    public static string MauiLifecycle() => "TripleG3.P2P.Maui is an optional .NET 11 package; the MCP server remains a platform-neutral .NET 10 stdio process and does not start app services. The host explicitly starts P2PSessionSupervisor with a cancellation-aware runner that owns discovery, authentication, authorization and disposal. Attach all MAUI windows to P2PWindowLifecycle: Deactivated alone does not suspend; all tracked windows stopped or destroyed suspend foreground-only work; a visible window resumes a still-requested operation. AndroidP2PSession starts an opt-in user-visible connectedDevice foreground service from a focused activity after required permissions; host manifest and runtime prerequisites apply. Doze, network changes, process death and user stop can interrupt it; no unattended restart or guaranteed socket is provided. WindowsP2PSession supports explicitly requested work while the process remains alive and handles power suspend/resume; it does not keep Windows awake or restart a terminated process. Android and Windows native behavior is not device-qualified; iOS and Mac Catalyst background services are not implemented.";
}
