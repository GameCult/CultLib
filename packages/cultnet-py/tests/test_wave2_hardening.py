from __future__ import annotations

import math
from pathlib import Path
import threading
import unittest

from cultnet_py import (
    CultNetSimulationConsensusOptions,
    CultNetSimulationObservation,
    CultNetSimulationObservationHub,
    compute_simulation_claim_hash,
    parse_message,
    simulation_observation,
    validate_observation_weight,
)
from cultnet_py.interop_peer import (
    build_state,
    observation_weight,
    simulation_candidate_responses,
)


def _wire_obs(
    weight: object = 1.0,
    *,
    witness: str = "w-1",
    frame: int = 1,
    claim_hash: str | None = None,
) -> dict[str, object]:
    payload = simulation_observation(
        message_id=f"msg-{witness}-{frame}",
        witness_runtime_id=witness,
        shard_id="arena",
        shard_epoch=1,
        frame=frame,
        subject_id="bob",
        claim_kind="hit",
        claim_hash=claim_hash or compute_simulation_claim_hash("hit", str(frame)),
    ).to_wire()
    payload["observation"]["weight"] = weight
    return payload


class Wave2ObservationWeightHardeningTests(unittest.TestCase):
    def test_from_wire_and_validator_reject_invalid_weights_including_big_int_overflow(self) -> None:
        invalid_weights: list[object] = [
            True,
            False,
            None,
            "1.0",
            float("nan"),
            float("inf"),
            float("-inf"),
            0.0,
            -0.0,
            -1.0,
            100.1,
            10**400,
        ]
        for bad in invalid_weights:
            with self.subTest(bad=bad):
                with self.assertRaises(ValueError):
                    validate_observation_weight(bad)
                with self.assertRaises(ValueError):
                    CultNetSimulationObservation.from_wire(_wire_obs(bad))
                with self.assertRaises(ValueError):
                    observation_weight({"weight": bad})

        with self.assertRaises(ValueError):
            validate_observation_weight(1.0, max_weight=10**400)

        self.assertEqual(validate_observation_weight(1.0), 1.0)
        self.assertEqual(validate_observation_weight(100.0), 100.0)
        self.assertEqual(
            CultNetSimulationObservation.from_wire(_wire_obs(100.0)).weight,
            100.0,
        )

    def test_hub_validates_before_append_bounds_max_observations_and_is_thread_safe(self) -> None:
        hub = CultNetSimulationObservationHub(
            CultNetSimulationConsensusOptions(minimum_witnesses=1),
            max_observations=3,
        )
        for bad in (True, False, None, float("nan"), float("inf"), float("-inf"), 0.0, -1.0, 100.1, 10**400):
            with self.subTest(bad=bad):
                with self.assertRaises(ValueError):
                    hub.submit_candidate_objects(_wire_obs(bad))
                self.assertEqual(len(hub.observations), 0)

        for frame in range(1, 6):
            hub.submit_candidate_objects(_wire_obs(1.0, witness=f"w-{frame}", frame=frame))

        self.assertEqual(len(hub.observations), 3)
        self.assertEqual([obs["frame"] for obs in hub.observations], [3, 4, 5])

        # Post-init mutation of max_observations to <= 0 raises ValueError rather than IndexError.
        hub.max_observations = 0
        with self.assertRaises(ValueError):
            hub.submit_candidate_objects(_wire_obs(1.0, witness="w-6", frame=6))

        # Also respect max_observations on CultNetSimulationConsensusOptions under concurrency.
        options_hub = CultNetSimulationObservationHub(
            CultNetSimulationConsensusOptions(max_observations=8),
        )
        errors: list[BaseException] = []

        def worker(tid: int) -> None:
            try:
                for step in range(25):
                    options_hub.submit_candidate_objects(
                        _wire_obs(1.0, witness=f"t-{tid}-{step}", frame=step + 1)
                    )
            except BaseException as exc:  # pragma: no cover - test assertion
                errors.append(exc)

        threads = [threading.Thread(target=worker, args=(tid,)) for tid in range(4)]
        for t in threads:
            t.start()
        for t in threads:
            t.join()
        self.assertEqual(errors, [])
        self.assertEqual(len(options_hub.observations), 8)

    def test_interop_peer_enforces_unit_weight_and_rejects_invalid_weight_without_mutating_state(self) -> None:
        schema_path = (
            Path(__file__).resolve().parents[3]
            / "contracts"
            / "cultnet"
            / "interop"
            / "cultnet.interop-note.schema.json"
        )
        state = build_state(
            runtime_id="py-interop",
            runtime_kind="python",
            display_name="Py Interop",
            agent_id="agent",
            schema_path=str(schema_path),
        )
        honest_claim = compute_simulation_claim_hash("hit", "honest")
        forged_claim = compute_simulation_claim_hash("hit", "forged")

        for bad in (100.0, 1.1, True, False, None, float("nan"), float("inf"), -1.0, 0.0, 1e300, 10**400):
            with self.subTest(bad=bad):
                responses = simulation_candidate_responses(
                    state,
                    _wire_obs(bad, witness="forger", frame=1, claim_hash=forged_claim),
                )
                self.assertEqual(len(responses), 1)
                self.assertEqual(responses[0]["schemaVersion"], "cultnet.error.v0")
                self.assertEqual(responses[0]["code"], "message_invalid")
                self.assertEqual(responses[0]["details"]["field"], "weight")
                self.assertEqual(state.observations, {})
                if not isinstance(bad, int) or (-2**63 <= bad < 2**64):
                    import msgpack
                    parsed = parse_message(msgpack.packb(responses[0], use_bin_type=True))
                    self.assertEqual(parsed.body["code"], "message_invalid")

        # Two honest unit-weight witnesses still reach quorum cleanly.
        r1 = simulation_candidate_responses(state, _wire_obs(1.0, witness="honest-1", frame=1, claim_hash=honest_claim))
        r2 = simulation_candidate_responses(state, _wire_obs(1.0, witness="honest-2", frame=1, claim_hash=honest_claim))
        self.assertEqual(len(r1), 1)
        self.assertEqual(r2[0]["claimHash"], honest_claim)
        self.assertEqual(r2[0]["supportWeight"], 2.0)

        with self.assertRaises(ValueError):
            observation_weight({"weight": math.nan})
        with self.assertRaises(ValueError):
            observation_weight({"weight": 1e300})
        with self.assertRaises(ValueError):
            observation_weight({"weight": 10**400})


if __name__ == "__main__":
    unittest.main()
