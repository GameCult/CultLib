using System;
using System.Collections.Generic;

namespace GameCult.Einherjar
{
    /// <summary>
    /// Lightweight deterministic multi-agent reservation and attack-token coordinator.
    /// Prevents multiple actors from dogpiling a single target, loot pod, or smart object.
    /// Uses explicit simulation time (<c>simTime</c>) and deterministic TTL leases.
    /// </summary>
    public sealed class EinherjarCoordinator
    {
        private struct ClaimEntry
        {
            public uint ActorId;
            public double ExpiresAt;
        }

        private struct TokenEntry
        {
            public uint ActorId;
            public double ExpiresAt;
        }

        private readonly object _gate = new object();
        private readonly Dictionary<ulong, ClaimEntry> _claims = new Dictionary<ulong, ClaimEntry>();
        private readonly Dictionary<uint, List<TokenEntry>> _tokenPools = new Dictionary<uint, List<TokenEntry>>();

        /// <summary>
        /// Attempts to claim <paramref name="resourceHandle"/> for <paramref name="actorId"/> until
        /// <c>simTime + ttlSec</c>. Re-entering by the current owner refreshes the lease TTL.
        /// </summary>
        public bool TryClaim(ulong resourceHandle, uint actorId, double simTime, double ttlSec)
        {
            if (resourceHandle == 0 || actorId == 0 || !IsValidTime(simTime) || !IsValidPositiveDuration(ttlSec))
            {
                return false;
            }

            lock (_gate)
            {
                if (_claims.TryGetValue(resourceHandle, out ClaimEntry existing))
                {
                    if (simTime < existing.ExpiresAt && existing.ActorId != actorId)
                    {
                        return false;
                    }
                }

                _claims[resourceHandle] = new ClaimEntry
                {
                    ActorId = actorId,
                    ExpiresAt = simTime + ttlSec
                };
                return true;
            }
        }

        /// <summary>
        /// Releases a claim on <paramref name="resourceHandle"/> if currently held by <paramref name="actorId"/>.
        /// </summary>
        public bool ReleaseClaim(ulong resourceHandle, uint actorId)
        {
            if (resourceHandle == 0 || actorId == 0)
            {
                return false;
            }

            lock (_gate)
            {
                if (_claims.TryGetValue(resourceHandle, out ClaimEntry existing) && existing.ActorId == actorId)
                {
                    _claims.Remove(resourceHandle);
                    return true;
                }
                return false;
            }
        }

        /// <summary>
        /// Returns the actor ID currently holding an unexpired claim on <paramref name="resourceHandle"/>, or 0 if unclaimed.
        /// </summary>
        public uint GetClaimOwner(ulong resourceHandle, double simTime)
        {
            if (resourceHandle == 0 || !IsValidTime(simTime))
            {
                return 0;
            }

            lock (_gate)
            {
                if (_claims.TryGetValue(resourceHandle, out ClaimEntry existing))
                {
                    if (simTime < existing.ExpiresAt)
                    {
                        return existing.ActorId;
                    }
                    _claims.Remove(resourceHandle);
                }
                return 0;
            }
        }

        /// <summary>
        /// Attempts to acquire or refresh a concurrent attack/slot token in <paramref name="poolId"/>
        /// for <paramref name="actorId"/>, enforcing at most <paramref name="maxConcurrent"/> active holders.
        /// </summary>
        public bool TryAcquireToken(uint poolId, uint actorId, int maxConcurrent, double simTime, double ttlSec)
        {
            if (actorId == 0 || maxConcurrent <= 0 || !IsValidTime(simTime) || !IsValidPositiveDuration(ttlSec))
            {
                return false;
            }

            lock (_gate)
            {
                if (!_tokenPools.TryGetValue(poolId, out List<TokenEntry>? list))
                {
                    list = new List<TokenEntry>(Math.Min(maxConcurrent, 8));
                    _tokenPools[poolId] = list;
                }

                PrunePool(list, simTime);

                for (int i = 0; i < list.Count; i++)
                {
                    if (list[i].ActorId == actorId)
                    {
                        list[i] = new TokenEntry
                        {
                            ActorId = actorId,
                            ExpiresAt = simTime + ttlSec
                        };
                        return true;
                    }
                }

                if (list.Count >= maxConcurrent)
                {
                    return false;
                }

                list.Add(new TokenEntry
                {
                    ActorId = actorId,
                    ExpiresAt = simTime + ttlSec
                });
                return true;
            }
        }

        /// <summary>
        /// Releases a concurrent token in <paramref name="poolId"/> held by <paramref name="actorId"/>.
        /// </summary>
        public bool ReleaseToken(uint poolId, uint actorId)
        {
            if (actorId == 0)
            {
                return false;
            }

            lock (_gate)
            {
                if (!_tokenPools.TryGetValue(poolId, out List<TokenEntry>? list))
                {
                    return false;
                }

                for (int i = 0; i < list.Count; i++)
                {
                    if (list[i].ActorId == actorId)
                    {
                        list.RemoveAt(i);
                        return true;
                    }
                }
                return false;
            }
        }

        /// <summary>
        /// Returns the number of unexpired active tokens currently held in <paramref name="poolId"/>.
        /// </summary>
        public int GetActiveTokenCount(uint poolId, double simTime)
        {
            if (!IsValidTime(simTime))
            {
                return 0;
            }

            lock (_gate)
            {
                if (!_tokenPools.TryGetValue(poolId, out List<TokenEntry>? list))
                {
                    return 0;
                }
                PrunePool(list, simTime);
                return list.Count;
            }
        }

        /// <summary>
        /// Removes all expired claims and token leases at <paramref name="simTime"/>.
        /// </summary>
        public void PruneExpired(double simTime)
        {
            if (!IsValidTime(simTime))
            {
                return;
            }

            lock (_gate)
            {
                List<ulong>? expiredClaims = null;
                foreach (KeyValuePair<ulong, ClaimEntry> kvp in _claims)
                {
                    if (simTime >= kvp.Value.ExpiresAt)
                    {
                        expiredClaims ??= new List<ulong>();
                        expiredClaims.Add(kvp.Key);
                    }
                }
                if (expiredClaims != null)
                {
                    for (int i = 0; i < expiredClaims.Count; i++)
                    {
                        _claims.Remove(expiredClaims[i]);
                    }
                }

                foreach (List<TokenEntry> list in _tokenPools.Values)
                {
                    PrunePool(list, simTime);
                }
            }
        }

        /// <summary>
        /// Clears all resource claims and token pools.
        /// </summary>
        public void Clear()
        {
            lock (_gate)
            {
                _claims.Clear();
                _tokenPools.Clear();
            }
        }

        private static void PrunePool(List<TokenEntry> list, double simTime)
        {
            for (int i = list.Count - 1; i >= 0; i--)
            {
                if (simTime >= list[i].ExpiresAt)
                {
                    list.RemoveAt(i);
                }
            }
        }

        private static bool IsValidTime(double simTime)
            => !double.IsNaN(simTime) && !double.IsInfinity(simTime);

        private static bool IsValidPositiveDuration(double ttlSec)
            => !double.IsNaN(ttlSec) && !double.IsInfinity(ttlSec) && ttlSec > 0d;
    }
}
