namespace TCAMultiplayer.Game
{
    // Shared ordering/end state survives disposal and repair of a replica body.
    // Canonical world lifetime, not packet silence, ends a replica.
    internal class CampaignReplicaLifetime
    {
        public uint LastSequenceNumber;
        public bool HasReceivedSequence;
        public bool IsEnded;

        public bool TryReceive(uint sequence, bool isAlive)
        {
            uint delta = unchecked(sequence - LastSequenceNumber);
            if (IsEnded || (HasReceivedSequence && (delta == 0 || delta >= 0x80000000u)))
                return false;
            LastSequenceNumber = sequence;
            HasReceivedSequence = true;
            IsEnded = !isAlive;
            return true;
        }
    }
}
