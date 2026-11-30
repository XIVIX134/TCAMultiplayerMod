using TCAMultiplayer.Protocol;

namespace TCAMultiplayer.Sync
{
    // Bounded causal prerequisites for applying the local aircraft's budget.
    // Values are host-confirmed request IDs, never another ammunition ledger.
    // Taking the greatest prerequisite is safe only because the actor carries
    // a contiguous terminal prefix supplied by WorldInputGate, not a max ACK.
    internal sealed class NativeInputCoverage
    {
        private WorldScope _scope;
        private uint _life, _epoch, _gun, _countermeasure, _release;

        internal static bool Covers(uint request, uint covered)
            => request != 0 && covered != 0 && (request == covered || ReplicatedWorld.Newer(covered, request));

        internal void Observe(WorldScope scope, uint life, uint epoch, WorldInputKind kind, uint sequence)
        {
            if (!scope.IsValid || life == 0 || epoch == 0 || sequence == 0) return;
            if (!_scope.Equals(scope) || _life != life || _epoch != epoch)
            { Reset(); _scope = scope; _life = life; _epoch = epoch; }
            switch (kind)
            {
                case WorldInputKind.GunShot: Advance(ref _gun, sequence); break;
                case WorldInputKind.Countermeasure: Advance(ref _countermeasure, sequence); break;
                case WorldInputKind.MunitionRelease: Advance(ref _release, sequence); break;
            }
        }

        private static void Advance(ref uint previous, uint sequence)
        { if (previous == 0 || ReplicatedWorld.Newer(sequence, previous)) previous = sequence; }

        internal bool Satisfied(WorldScope scope, uint life, WorldActorState state)
        {
            if (state == null) return false;
            if (!_scope.Equals(scope) || life != _life || state.LoadoutEpoch != _epoch) return true;
            return (_gun == 0 || Covers(_gun, state.GunInputSequence))
                && (_countermeasure == 0 || Covers(_countermeasure, state.CountermeasureInputSequence))
                && (_release == 0 || Covers(_release, state.ReleaseInputSequence));
        }

        internal void Reset() { _scope = default; _life = _epoch = _gun = _countermeasure = _release = 0; }
    }
}
