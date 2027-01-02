from __future__ import annotations

import math
from pathlib import Path
import unittest

from cultnet_py import (
    CultNetSimulationConsensusOptions,
    CultNetSimulationObservation,
    CultNetSimulationObservationHub,
    compute_simulation_claim_hash,
    simulation_observation,
    validate_observation_weight,
)
from cultnet_py.interop_peer import (
    build_state,
    observation_weight,
    simulation_candidate_responses,
)


def _wire_obs(weight: object = 1.0, *, witness: str = "w-1", frame: int = 1) -> dict[str, object]:
    payload = simulation_observation(
        message_id=f"msg-{witness}-{frame}",
        witness_runtime_id=witness,
        shard_id="arena",
        shard_epoch=1,
        frame=frame,
        subject_id="bob",
        claim_kind="hit",
        claim_hash=compute_simulation_claim_hash("hit", str(frame)),
    ).to_wire()
    payload["observation"]["weight"] = weight
    return payload


class Wave2ObservationWeightHardeningTests(unittest.TestCase):
    def test_from_wire_and_validator_reject_invalid_weights_strictly(self) -> None:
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
        ]
        for bad in invalid_weights:
            with self.subTest(bad=bad):
                with self.assertRaises(ValueError):
                    validate_observation_weight(bad)
                with self.assertRaises(ValueError):
                    CultNetSimulationObservation.from_wire(_wire_obs(bad))
                with self.assertRaises(ValueError):
                    observation_weight({"weight": bad})

        self.assertEqual(validate_observation_weight(1.0), 1.0)
        self.assertEqual(validate_observation_weight(100.0), 100.0)
        self.assertEqual(
            CultNetSimulationObservation.from_wire(_wire_obs(100.0)).weight,
            100.0,
        )

    def test_hub_validates_before_append_and_bounds_max_observations(self) -> None:
        hub = CultNetSimulationObservationHub(
            CultNetSimulationConsensusOptions(minimum_witnesses=1),
            max_observations=3,
        )
        for bad in (True, False, None, float("nan"), float("inf"), float("-inf"), 0.0, -1.0, 100.1):
            with self.subTest(bad=bad):
                with self.assertRaises(ValueError):
                    hub.submit_candidate_objects(_wire_obs(bad))
                self.assertEqual(len(hub.observations), 0)

        for frame in range(1, 6):
            hub.submit_candidate_objects(_wire_obs(1.0, witness=f"w-{frame}", frame=frame))

        self.assertEqual(len(hub.observations), 3)
        self.assertEqual([obs["frame"] for obs in hub.observations], [3, 4, 5])

        # Also respect max_observations on CultNetSimulationConsensusOptions.
        options_hub = CultNetSimulationObservationHub(
            CultNetSimulationConsensusOptions(max_observations=2),
        )
        for frame in range(1, 5):
            options_hub.submit_candidate_objects(_wire_obs(1.0, witness=f"wo-{frame}", frame=frame))
        self.assertEqual([obs["frame"] for obs in options_hub.observations], [3, 4])

    def test_interop_peer_rejects_invalid_observation_weight_without_mutating_state(self) -> None:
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
        for bad in (True, False, None, float("nan"), float("inf"), -1.0, 0.0, 1e300):
            with self.subTest(bad=bad):
                responses = simulation_candidate_responses(state, _wire_obs(bad))
                self.assertEqual(len(responses), 1)
                self.assertEqual(responses[0]["schemaVersion"], "cultnet.error.v0")
                self.assertEqual(responses[0]["code"], "message_invalid")
                self.assertEqual(responses[0]["details"]["field"], "weight")
                self.assertEqual(state.observations, {})

        with self.assertRaises(ValueError):
            observation_weight({"weight": math.nan})
        with self.assertRaises(ValueError):
            observation_weight({"weight": 1e300})


if __name__ == "__main__":
    unittest.main()
