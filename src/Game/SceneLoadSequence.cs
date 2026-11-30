using System.Threading.Tasks;

namespace TCAMultiplayer.Game
{
    // Native Unity loads cannot be cancelled halfway through. New requests wait for
    // the old operation and its cleanup, while stale owners lose permission to commit.
    internal sealed class SceneLoadSequence
    {
        private Task _tail = Task.CompletedTask;
        private long _version;

        internal sealed class Ticket
        {
            private readonly SceneLoadSequence _owner;
            private readonly long _version;
            private readonly TaskCompletionSource<bool> _done =
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            internal Task Previous { get; }
            internal Task Completion => _done.Task;
            internal bool IsCurrent => _owner._version == _version;
            internal Ticket(SceneLoadSequence owner, long version, Task previous)
            { _owner = owner; _version = version; Previous = previous; }
            internal void Complete() => _done.TrySetResult(true);
        }

        internal Ticket Begin()
        {
            var ticket = new Ticket(this, ++_version, _tail);
            _tail = ticket.Completion;
            return ticket;
        }

        internal void Invalidate() => _version++;
        internal Task WhenIdle => _tail;
    }
}
