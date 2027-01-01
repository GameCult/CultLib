using System;

namespace GameCult.Einherjar
{
    /// <summary>
    /// Execution status returned by a behavior tree node.
    /// </summary>
    public enum BtStatus : byte
    {
        /// <summary>The node failed.</summary>
        Failure = 0,

        /// <summary>The node succeeded.</summary>
        Success = 1,

        /// <summary>The node is still running and should be resumed or re-evaluated on the next tick.</summary>
        Running = 2
    }

    /// <summary>
    /// Minimal blackboard contract supplying tick delta time for <see cref="BtCooldown{TBlackboard}"/>.
    /// </summary>
    public interface IBtBlackboard
    {
        /// <summary>Simulation step delta time in seconds.</summary>
        float Dt { get; }
    }

    /// <summary>
    /// Base class for allocation-free compositional behavior tree nodes operating on a typed blackboard.
    /// </summary>
    public abstract class BtNode<TBlackboard> where TBlackboard : class, IBtBlackboard
    {
        /// <summary>Evaluates the node against <paramref name="bb"/>.</summary>
        public abstract BtStatus Tick(TBlackboard bb);

        /// <summary>Resets any stateful node memory (such as running child index or cooldown timers).</summary>
        public virtual void Reset()
        {
        }
    }

    /// <summary>
    /// Evaluates children in order and returns the first non-<see cref="BtStatus.Failure"/> status.
    /// </summary>
    public sealed class BtSelector<TBlackboard> : BtNode<TBlackboard> where TBlackboard : class, IBtBlackboard
    {
        private readonly BtNode<TBlackboard>[] _children;

        /// <summary>Creates a selector over <paramref name="children"/>.</summary>
        public BtSelector(params BtNode<TBlackboard>[] children)
        {
            _children = children ?? throw new ArgumentNullException(nameof(children));
        }

        /// <inheritdoc />
        public override BtStatus Tick(TBlackboard bb)
        {
            for (int i = 0; i < _children.Length; i++)
            {
                BtStatus st = _children[i].Tick(bb);
                if (st != BtStatus.Failure)
                {
                    return st;
                }
            }
            return BtStatus.Failure;
        }

        /// <inheritdoc />
        public override void Reset()
        {
            for (int i = 0; i < _children.Length; i++)
            {
                _children[i].Reset();
            }
        }
    }

    /// <summary>
    /// Evaluates children in order until all succeed or one returns non-<see cref="BtStatus.Success"/>.
    /// </summary>
    public sealed class BtSequence<TBlackboard> : BtNode<TBlackboard> where TBlackboard : class, IBtBlackboard
    {
        private readonly BtNode<TBlackboard>[] _children;

        /// <summary>Creates a sequence over <paramref name="children"/>.</summary>
        public BtSequence(params BtNode<TBlackboard>[] children)
        {
            _children = children ?? throw new ArgumentNullException(nameof(children));
        }

        /// <inheritdoc />
        public override BtStatus Tick(TBlackboard bb)
        {
            for (int i = 0; i < _children.Length; i++)
            {
                BtStatus st = _children[i].Tick(bb);
                if (st != BtStatus.Success)
                {
                    return st;
                }
            }
            return BtStatus.Success;
        }

        /// <inheritdoc />
        public override void Reset()
        {
            for (int i = 0; i < _children.Length; i++)
            {
                _children[i].Reset();
            }
        }
    }

    /// <summary>
    /// Sequence node that remembers the child that returned <see cref="BtStatus.Running"/> and resumes from it.
    /// </summary>
    public sealed class BtMemSequence<TBlackboard> : BtNode<TBlackboard> where TBlackboard : class, IBtBlackboard
    {
        private readonly BtNode<TBlackboard>[] _children;
        private int _runningIndex;

        /// <summary>Creates a stateful memory sequence over <paramref name="children"/>.</summary>
        public BtMemSequence(params BtNode<TBlackboard>[] children)
        {
            _children = children ?? throw new ArgumentNullException(nameof(children));
        }

        /// <inheritdoc />
        public override BtStatus Tick(TBlackboard bb)
        {
            for (int i = _runningIndex; i < _children.Length; i++)
            {
                BtStatus st = _children[i].Tick(bb);
                if (st == BtStatus.Running)
                {
                    _runningIndex = i;
                    return BtStatus.Running;
                }
                if (st == BtStatus.Failure)
                {
                    _runningIndex = 0;
                    return BtStatus.Failure;
                }
            }
            _runningIndex = 0;
            return BtStatus.Success;
        }

        /// <inheritdoc />
        public override void Reset()
        {
            _runningIndex = 0;
            for (int i = 0; i < _children.Length; i++)
            {
                _children[i].Reset();
            }
        }
    }

    /// <summary>
    /// Leaf predicate node returning <see cref="BtStatus.Success"/> when true and <see cref="BtStatus.Failure"/> otherwise.
    /// </summary>
    public sealed class BtCondition<TBlackboard> : BtNode<TBlackboard> where TBlackboard : class, IBtBlackboard
    {
        private readonly Func<TBlackboard, bool> _predicate;

        /// <summary>Creates a condition node backed by <paramref name="predicate"/>.</summary>
        public BtCondition(Func<TBlackboard, bool> predicate)
        {
            _predicate = predicate ?? throw new ArgumentNullException(nameof(predicate));
        }

        /// <inheritdoc />
        public override BtStatus Tick(TBlackboard bb) => _predicate(bb) ? BtStatus.Success : BtStatus.Failure;
    }

    /// <summary>
    /// Decorator node enforcing a cooldown in simulation seconds (<see cref="IBtBlackboard.Dt"/>) after child success.
    /// </summary>
    public sealed class BtCooldown<TBlackboard> : BtNode<TBlackboard> where TBlackboard : class, IBtBlackboard
    {
        private readonly BtNode<TBlackboard> _child;
        private readonly float _cooldownSec;
        private float _remaining;

        /// <summary>Creates a cooldown decorator over <paramref name="child"/>.</summary>
        public BtCooldown(float cooldownSec, BtNode<TBlackboard> child)
        {
            _cooldownSec = float.IsFinite(cooldownSec) && cooldownSec > 0f ? cooldownSec : 0f;
            _child = child ?? throw new ArgumentNullException(nameof(child));
        }

        /// <inheritdoc />
        public override BtStatus Tick(TBlackboard bb)
        {
            if (_remaining > 0f)
            {
                float dt = float.IsFinite(bb.Dt) && bb.Dt > 0f ? bb.Dt : 0f;
                _remaining = MathF.Max(0f, _remaining - dt);
                return BtStatus.Failure;
            }
            BtStatus st = _child.Tick(bb);
            if (st == BtStatus.Success && _cooldownSec > 0f)
            {
                _remaining = _cooldownSec;
            }
            return st;
        }

        /// <inheritdoc />
        public override void Reset()
        {
            _remaining = 0f;
            _child.Reset();
        }
    }

    /// <summary>
    /// Leaf action node delegating execution to a callback.
    /// </summary>
    public sealed class BtAction<TBlackboard> : BtNode<TBlackboard> where TBlackboard : class, IBtBlackboard
    {
        private readonly Func<TBlackboard, BtStatus> _execute;

        /// <summary>Creates an action leaf node backed by <paramref name="execute"/>.</summary>
        public BtAction(Func<TBlackboard, BtStatus> execute)
        {
            _execute = execute ?? throw new ArgumentNullException(nameof(execute));
        }

        /// <inheritdoc />
        public override BtStatus Tick(TBlackboard bb) => _execute(bb);
    }
}
