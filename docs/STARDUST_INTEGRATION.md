# Stardust 2.1 Nano integration status

## Verified model artifacts

The [model card](https://huggingface.co/Aurora-Plus/Stardust-2.1-Nano) and Hub metadata declare Apache-2.0. The repository file listing contains no separate license file. The inspected Hub revision was `011d087e82d1e9bd175c5c2ffa3b8e6b6d7a90a5`.

The checkpoint is `stardust_student_tiny.pt`, a 24,721-byte PyTorch ZIP serialization containing a `state_dict` and config. Its downloaded bytes matched the Hugging Face LFS SHA-256 `68d4620df9b6c91ab7597d48e5cb7a6a5e980fa72a90a1d46140c0e8e2b6b825`. The archive was inspected without unpickling or loading model code. The config reports `StardustStudentTiny`, 5,153 parameters, `seq_len=29`, `in_dim=6`, and `recommended_threshold=2.0`.

The card describes `Conv1d(6→32, kernel=5, padding=2)` and `Conv1d(32→32, kernel=3, padding=1)`, each followed by ReLU; concatenated adaptive average/max pooling; and `Linear(64→16→1)`. It accepts `(batch, 29, 6)`. The example derives six values from each cursor/target tuple: clipped `dx/100`, clipped `dy/100`, `log1p(distance)/4`, clipped cursor speed `/20`, and sine/cosine of wrapped angle error. The first cursor velocity is zero; degenerate distance/speed uses `(sin, cos) = (0, 1)`.

Its output is a raw logit; the card describes sigmoid as an optional probability transform and the checkpoint threshold as a logit threshold. No verdict or confidence interpretation is implemented here.

## Input and integration blockers

The card requires 29 ordered coordinate observations: cursor X/Y and target X/Y. It gives six derived features, but the checkpoint config also lists `feature_indices` `[0, 1, 2, 5, 8, 9]`, which the card's six-feature example extractor does not use. Coordinate units, coordinate-space conventions, target association, and expected sample cadence are also unspecified. These discrepancies need clarification before feature preprocessing or inference can be trusted.

The Roblox and Siege integrations currently classify process identity. `GameProcessMonitor` collects process ID, start time, and window handle. Neither integration provides cursor or target coordinates. The existing frame sampler provides 320x180 BGRA images at up to one sample per second; deriving cursor or target coordinates from those images would be unsupported and is not done.

`KinematicFrame`, `KinematicWindow`, and `IKinematicWindowSource` define an asynchronous input contract carrying raw coordinates, absolute and recording-relative timestamps, a recording ID, coordinate-space metadata, and source provenance. Windows must contain exactly 29 frames. No producer connects this contract to game integrations or the image sampler.

Before adding a producer or inference adapter, the project needs:

- A legitimate, user-authorized source for both cursor and target coordinates, with documented provenance.
- A stable coordinate space, units, target-selection/association semantics, and expected sampling cadence compatible with the model's preprocessing.
- Clarification of the `feature_indices` discrepancy and validation of the checkpoint's preprocessing against the model author's implementation.
- A reviewed local inference runtime and safe checkpoint-loading approach. The repository provides a PyTorch `.pt` checkpoint and model-card example, but no ONNX export or .NET inference dependency; no dependency was installed and no checkpoint code was executed.

Process inspection remains limited to process classification. No protected-memory inspection, injection, or anti-cheat interaction is part of this integration.
