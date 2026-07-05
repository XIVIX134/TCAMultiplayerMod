using System;
using System.Collections.Generic;

namespace TCAMultiplayer.Protocol
{
    /// <summary>
    /// Dispatches received packets to registered handlers by PacketType.
    /// First byte of data = PacketType enum value.
    /// </summary>
    public class PacketRouter
    {
        private readonly Dictionary<PacketType, List<Action<ulong, byte[]>>> _handlers
            = new Dictionary<PacketType, List<Action<ulong, byte[]>>>();
        // Route used to snapshot the handler list with ToArray() on EVERY
        // packet — at 1000+ packets/s that alone was steady GC garbage. The
        // snapshot is now cached and only rebuilt when registration changes.
        private readonly Dictionary<PacketType, Action<ulong, byte[]>[]> _snapshots
            = new Dictionary<PacketType, Action<ulong, byte[]>[]>();

        /// <summary>
        /// Register a handler for a specific packet type.
        /// Multiple systems may observe the same packet type.
        /// </summary>
        public void Register(PacketType type, Action<ulong, byte[]> handler)
        {
            if (handler == null) throw new ArgumentNullException(nameof(handler));
            if (!_handlers.TryGetValue(type, out var handlers))
            {
                handlers = new List<Action<ulong, byte[]>>();
                _handlers[type] = handlers;
            }
            if (!handlers.Contains(handler))
            {
                handlers.Add(handler);
                _snapshots[type] = handlers.ToArray();
            }
        }

        /// <summary>
        /// Unregister all handlers for a specific packet type.
        /// </summary>
        public void Unregister(PacketType type)
        {
            _handlers.Remove(type);
            _snapshots.Remove(type);
        }

        /// <summary>
        /// Unregister a specific handler for a packet type.
        /// </summary>
        public void Unregister(PacketType type, Action<ulong, byte[]> handler)
        {
            if (handler == null) return;
            if (!_handlers.TryGetValue(type, out var handlers)) return;
            handlers.Remove(handler);
            if (handlers.Count == 0)
            {
                _handlers.Remove(type);
                _snapshots.Remove(type);
            }
            else
            {
                _snapshots[type] = handlers.ToArray();
            }
        }

        /// <summary>
        /// Route a received packet to its registered handler.
        /// First byte of data is the PacketType enum value.
        /// Unknown types are logged and skipped (never crash).
        /// </summary>
        public void Route(ulong fromPeerId, byte[] data)
        {
            if (data == null || data.Length == 0)
            {
                Core.Log.Warning("[PacketRouter] Received null/empty data, skipping");
                return;
            }

            var packetType = (PacketType)data[0];

            if (_snapshots.TryGetValue(packetType, out var snapshot) && snapshot.Length > 0)
            {
                long probeStart = Core.PerfProbe.Enabled ? Core.PerfProbe.Begin() : Core.PerfProbe.DisabledProbe;
                foreach (var handler in snapshot)
                {
                    try
                    {
                        handler(fromPeerId, data);
                    }
                    catch (Exception ex)
                    {
                        Core.Log.Error($"[PacketRouter] Handler for {packetType} threw: {ex.Message}\n{ex.StackTrace}");
                    }
                }
                Core.PerfProbe.EndPacket((byte)packetType, probeStart);
            }
            else
            {
                Core.Log.Warning($"[PacketRouter] No handler registered for packet type {packetType} (0x{(byte)packetType:X2})");
            }
        }

        /// <summary>
        /// Check if a handler is registered for a packet type.
        /// </summary>
        public bool HasHandler(PacketType type)
        {
            return _handlers.TryGetValue(type, out var handlers) && handlers.Count > 0;
        }

        /// <summary>
        /// Clear all registered handlers.
        /// </summary>
        public void Clear()
        {
            _handlers.Clear();
        }

        /// <summary>
        /// Get the number of packet types with at least one registered handler.
        /// </summary>
        public int HandlerCount => _handlers.Count;

        /// <summary>
        /// Get the number of handlers registered for a specific packet type.
        /// </summary>
        public int GetHandlerCount(PacketType type)
        {
            return _handlers.TryGetValue(type, out var handlers) ? handlers.Count : 0;
        }
    }
}
