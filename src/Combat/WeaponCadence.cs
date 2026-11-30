using System;
using System.Collections.Generic;

namespace TCAMultiplayer.Combat
{
    // Input timestamps may arrive out of order. A late valid shot must not be
    // rejected just because the next shot reached the host first.
    internal sealed class WeaponCadence
    {
        private readonly List<double> _accepted = new List<double>();
        internal bool TryTake(double time, double now, double interval, int simultaneous = 1)
        {
            if (double.IsNaN(time) || double.IsInfinity(time) || time < now - 1 || time > now + .15
                || interval <= 0 || double.IsNaN(interval) || simultaneous < 1 || simultaneous > 64) return false;
            _accepted.RemoveAll(t => t < now - 2);
            int adjacent = 0;
            foreach (double previous in _accepted)
                if (Math.Abs(previous - time) < interval * .9 && ++adjacent >= simultaneous) return false;
            if (_accepted.Count >= 4096) return false;
            _accepted.Add(time);
            return true;
        }
    }
}
