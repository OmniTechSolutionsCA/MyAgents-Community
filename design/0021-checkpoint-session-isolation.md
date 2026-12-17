# Checkpoint session isolation

Status: Proposed  
Target: MyAgents.Core  
Tracking: #114, #167, #168

## 1. Problem

Sanitized filenames can collide, case-insensitive file systems conflate session IDs, and long IDs exceed filename limits. Preserve existing snapshots while isolating ordinal session IDs. Distributed locking and cross-process concurrent mutation are outside this unit.

## 2. Verified platform constraints

At base commit 6e57bd0, `MyAgents.Core/Workflows/FileSystemCheckpointer.cs:49-66` serializes saves under an instance-local session lock; lines 70-100 load and delete without that lock. Lines 105-109 sanitize invalid filename characters. `MyAgents.Core/Workflows/WorkflowSnapshot.cs:25` defines the snapshot containing its session ID. The checkpointer is documented for single-node use at `FileSystemCheckpointer.cs:11-14`.

## 3. Proposed contracts

No public API changes. Store new snapshots under a fixed-length lowercase SHA-256 digest of the exact UTF-16 code units of the ID, with a versioned prefix. Validate nonblank IDs. Validate the embedded ID using ordinal comparison on every read.

## 4. Execution and failure semantics

Load prefers the new filename and verifies its ID. If absent, inspect the old sanitized path only when it is a safe, bounded single filename. A matching legacy file is read without mutation; a mismatch is treated as absent. Saving writes the new path and leaves legacy files intact. Delete removes a matching legacy file as well as the new file, avoiding resurrection; it never removes an unrelated legacy snapshot. A malformed or mismatched new-format file fails explicitly. Legacy read is not migration and cannot recover data already overwritten. The legacy file must not be removed until a verified matching read. Concurrent processes sharing a directory are unsupported; #169 remains separate.

## 5. Risks and mitigations

Legacy names may be ambiguous: verify embedded IDs, refuse to infer ownership. A digest collision is exceptionally unlikely, not mathematically impossible; verify the embedded ID. Legacy paths with unsafe special names or excessive length are skipped to avoid filesystem errors and traversal. Existing saves remain usable; new files are not readable by older versions.

## 6. Deterministic test plan

In MyAgents_Testing, test sanitized-name and case variants, long and path-like IDs, ordinal identity, matching and mismatching legacy files, new-format mismatch, delete without resurrection, repeated saves, and invalid IDs. Test full suite and live integration separately. Existing Community tests remain unchanged per user instruction.
