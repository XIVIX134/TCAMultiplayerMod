using System;
using System.Collections.Generic;
using System.IO;

namespace TCAMultiplayer.Protocol
{
    internal sealed class WorldScoreState
    {
        internal sealed class Player
        {
            internal ulong Id;
            internal int Kills, Deaths, Assists, Points;
        }
        internal Player[] Players = Array.Empty<Player>();
        internal int[] TeamKills = new int[4];
        internal int[] TeamPoints = new int[4];
        internal byte[] Serialize()
        {
            using (var s = new MemoryStream())
            using (var w = new BinaryWriter(s))
            {
                if (Players.Length < 1 || Players.Length > 8 || TeamKills.Length != 4 || TeamPoints.Length != 4) throw new InvalidDataException();
                w.Write((byte)Players.Length);
                foreach (var p in Players) { w.Write(p.Id); w.Write(p.Kills); w.Write(p.Deaths); w.Write(p.Assists); w.Write(p.Points); }
                foreach (int kills in TeamKills) w.Write(kills);
                foreach (int pts in TeamPoints) w.Write(pts);
                return s.ToArray();
            }
        }
        internal static WorldScoreState Deserialize(byte[] bytes)
        {
            if (bytes == null || bytes.Length < 57 || bytes.Length > 225) return null;
            try
            {
                using (var s = new MemoryStream(bytes, false))
                using (var r = new BinaryReader(s))
                {
                    int count = r.ReadByte();
                    if (count < 1 || count > 8 || bytes.Length != 33 + count * 24) return null;
                    var state = new WorldScoreState { Players = new Player[count] };
                    var ids = new HashSet<ulong>();
                    for (int i = 0; i < count; i++)
                    {
                        var p = new Player { Id = r.ReadUInt64(), Kills = r.ReadInt32(), Deaths = r.ReadInt32(), Assists = r.ReadInt32(), Points = r.ReadInt32() };
                        if (p.Id == 0 || !ids.Add(p.Id) || p.Kills < 0 || p.Deaths < 0 || p.Assists < 0) return null;
                        state.Players[i] = p;
                    }
                    for (int i = 0; i < 4; i++) { state.TeamKills[i] = r.ReadInt32(); if (state.TeamKills[i] < 0) return null; }
                    for (int i = 0; i < 4; i++) { state.TeamPoints[i] = r.ReadInt32(); }
                    return state;
                }
            }
            catch (IOException) { return null; }
        }
    }
}
