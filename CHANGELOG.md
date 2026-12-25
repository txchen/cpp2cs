# Changelog

## 0.30.0

- `verify` matches cross-type and static field reads, small inlined helpers and functional literals across conditional branches. Policy `cpp2cs.m4.21` requires a new baseline.
- Reconcile core library scopes and inherited member signatures. Check Unity lifetime operators per receiver. Ignore redundant cold null traps under dominating guards.
- `check-reachability` narrows dispatch for proven factory returns. It reports stripped Unity package enumerators on stdout. Strict mode keeps them in the stub gate.

## 0.29.0

- `verify` compares field types without assembly qualifications. Metadata findings identify the owner and field. Policy `cpp2cs.m4.20` requires a new baseline.
- Match raw Unity null tests to native branches. Keep dropped Unity lifetime checks and unsafe nullable keys at HIGH.
- Recognize integer constant construction, backing fields, static storage and inlined getter chains.
- `verify-shaders` compares distinct program groups for repeated names. It follows sampled texture arguments and skips integer immediates and unused output lanes.
- `audit-assets --portability` checks private callers for device guards and recognizes lifecycle event cleanup.
- `check-reachability` labels Editor and test targets on stdout without changing the gate.
