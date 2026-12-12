using System;
using System.Collections.Generic;

namespace TCAMultiplayer.Transport
{
    /// <summary>
    /// Transport abstraction for multiplayer networking.
    /// Supports N peers, reliable/unreliable messaging, and both host and client modes.
    /// 
    /// THREADING MODEL:
    /// - Concrete implementations receive data on a background thread
    /// - Received data goes into a ConcurrentQueue internally
    /// - Update() MUST be called from the main Unity thread to drain the queue
    /// - All events (OnDataReceived, OnPeerConnected, OnPeerDisconnected) fire on the main thread during Update()
    /// - Send/Broadcast may be called from any thread
    /// </summary>
    public interface ITransport : IDisposable
    {
        /// <summary>Fired on main thread when data arrives from a peer. Args: (peerId, data)</summary>
        event Action<ulong, byte[]> OnDataReceived;

        /// <summary>Fired on main thread when a new peer connects. Args: (peerId)</summary>
        event Action<ulong> OnPeerConnected;

        /// <summary>Fired on main thread when a peer disconnects. Args: (peerId)</summary>
        event Action<ulong> OnPeerDisconnected;

        /// <summary>True if this transport is hosting (server mode)</summary>
        bool IsHost { get; }

        /// <summary>True if connected (as host or client)</summary>
        bool IsConnected { get; }

        /// <summary>Local peer ID assigned during connection</summary>
        ulong LocalPeerId { get; }

        /// <summary>Set of currently connected peer IDs</summary>
        IReadOnlyCollection<ulong> ConnectedPeers { get; }

        /// <summary>
        /// Start hosting on the specified port.
        /// Host is automatically assigned PeerId = 1.
        /// </summary>
        void StartHost(int port);

        /// <summary>
        /// Connect to a host at the given address and port.
        /// PeerId is assigned by the host during handshake.
        /// </summary>
        void Connect(string address, int port);

        /// <summary>
        /// Disconnect from the session, cleaning up all resources.
        /// </summary>
        void Disconnect();

        /// <summary>
        /// Disconnect one peer. Hosts use this to reject a specific client
        /// without ending the whole session. Clients may only target peer 1.
        /// </summary>
        void DisconnectPeer(ulong peerId);

        /// <summary>
        /// Send data to a specific peer.
        /// Thread-safe — may be called from any thread.
        /// </summary>
        /// <param name="peerId">Target peer</param>
        /// <param name="data">Raw packet bytes</param>
        /// <param name="reliable">If true, guaranteed delivery with ordering</param>
        void Send(ulong peerId, byte[] data, bool reliable);

        /// <summary>
        /// Broadcast data to all connected peers.
        /// Thread-safe — may be called from any thread.
        /// </summary>
        /// <param name="data">Raw packet bytes</param>
        /// <param name="reliable">If true, guaranteed delivery with ordering</param>
        /// <param name="except">Optional peer to exclude from broadcast (typically the sender)</param>
        void Broadcast(byte[] data, bool reliable, ulong? except = null);

        /// <summary>
        /// MUST be called every frame from the main Unity thread.
        /// Drains the receive queue and fires events.
        /// Also handles keepalive and timeout checks.
        /// </summary>
        void Update();
    }

    /// <summary>
    /// Allows the session layer to inspect a bounded number of handshakes at full
    /// transport capacity. This is not permission to join or receive game state.
    /// </summary>
    internal interface ITransportAdmission
    {
        Func<bool> CanAcceptPendingConnection { get; set; }
        /// <summary>True once the session layer has admitted the wire as a lobby member.</summary>
        Func<ulong, bool> IsAdmittedWire { get; set; }
        int ConnectionLimit { get; }
    }

    /// <summary>Maximum frame size supported by the transport's unreliable send path.</summary>
    internal interface ITransportFrameLimits
    {
        int MaxFrameBytes { get; }
    }

    /// <summary>
    /// Optional capability for transports that provide native reliable framing
    /// (e.g., SteamNetworkingSockets). Allows ReliabilityLayer to send reliable
    /// payloads directly through the transport's reliable lane without fragmenting
    /// them into tiny unreliable datagrams or triggering TCP-over-TCP retransmit storms.
    /// </summary>
    internal interface IReliableFrameTransport
    {
        int MaxReliableFrameBytes { get; }
        /// <summary>
        /// Monotonic per-peer connection generation (0 while disconnected/recovering).
        /// Increments when the underlying reliable stream is replaced so ReliabilityLayer
        /// knows previously queued messages must be retransmitted on the new stream.
        /// </summary>
        ulong GetReliableConnectionEpoch(ulong peerId);
        /// <summary>
        /// Bytes currently queued unsent in the native transport's reliable send buffer
        /// for this peer (used for backpressure during bulk transfers).
        /// </summary>
        int GetPendingReliableBytes(ulong peerId);
        /// <summary>
        /// Recommended reliable send-buffer ceiling (bytes) scaled to the transport's
        /// current pacing rate so slow uplinks avoid bloat while fast links stay full.
        /// </summary>
        int ReliableBufferBytes(ulong peerId);
        /// <summary>
        /// Attempts to hand a reliable frame to the native transport. Returns false if the
        /// connection is unavailable or the native send buffer rejected the frame.
        /// </summary>
        bool TrySendReliableFrame(ulong peerId, byte[] data);
    }

    /// <summary>
    /// Optional transport capability: send a payload that lives inside a larger
    /// buffer without first copying it into an exact-size array.
    ///
    /// Contract:
    /// - The payload is buffer[offset .. offset + length).
    /// - The caller guarantees at least 10 writable bytes BEFORE offset
    ///   (see <see cref="Protocol.PacketWriter.FrameHeadroom"/>); the transport
    ///   may stamp its wire header into that headroom in place.
    /// - The transport must not retain the buffer after the call returns.
    /// - Wire bytes must be identical to Send/Broadcast with an exact-size array.
    /// </summary>
    internal interface IFrameSendTransport
    {
        /// <summary>Send a buffer segment to one peer. Same semantics as <see cref="ITransport.Send"/>.</summary>
        void SendFrame(ulong peerId, byte[] buffer, int offset, int length, bool reliable);

        /// <summary>Broadcast a buffer segment to all peers. Same semantics as <see cref="ITransport.Broadcast"/>.</summary>
        void BroadcastFrame(byte[] buffer, int offset, int length, bool reliable, ulong? except = null);
    }
}
