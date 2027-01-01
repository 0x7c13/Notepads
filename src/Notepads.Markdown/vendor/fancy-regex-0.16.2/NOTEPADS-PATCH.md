# Notepads changes

Based on the exact `fancy-regex` 0.16.2 published crate, archive SHA256
`998b056554fbe42e03ae0e152895cd1a7e1002aec800fdc6635d20270260c46f`,
upstream commit `68d300b2853cfb390a99020719114c22254878e5`.
Original sources, notices and `Cargo.toml.orig` are preserved.
`NOTEPADS-UPSTREAM.json` records every original archive file/hash; the current
modified and added files are bound by `../forks.json` and `../../FORKS.md`.

The opt-in `notepads-low-memory` feature disables eager one-pass capture tables
in the common delegated-regex compiler. Full and hybrid DFA acceleration and
cache-pool capacity/sharding keep their upstream defaults. Concurrent searches
retain the upstream pool's reuse of warm scratch state. Pattern syntax, Unicode,
Oniguruma compatibility, backtracking limits and error handling retain their
existing behavior. The default feature set is unchanged.
The common entry covers both ordinary regexes and delegates in the Fancy VM;
this avoids changing the existing propagation of builder options to that VM.
The VM's temporary Unicode case-insensitive backreference matcher is unchanged.

Notepads enables this feature only through the vendored syntect dependency.
Cargo features unify for this package identity; new consumers must account for
that profile. The separate registry `fancy-regex` 0.14.0 dependency is unchanged.

The active Cargo manifest requires exactly regex-automata 0.4.18, matching the
existing product lock and the graph used for product validation. The
archive's original Cargo.lock is retained only as upstream development-lock
provenance. Current module and test validation use the product-aligned graph.
The local `.gitignore` removes the archive's `Cargo.lock` exclusion so that
ordinary Git staging and source snapshots retain this original file. Its bytes
and original hash are unchanged; it is not the active product lock.
The syntax-pack tool lock moves from regex-automata 0.4.19 to 0.4.18; its fixed
grammar sources and pack bytes are unchanged. Syntect's separate development
lock aligns regex-automata 0.4.9 / regex-syntax 0.8.5 to 0.4.18 / 0.8.11.

The existing cache-pool behavior, owner-thread fast path and shard count are
unchanged. This profile does not cap scratch caches, release the global syntax
set on document close, or bound whole-process memory. This crate adds no interner or
new shared cache; the syntect modification notice describes its separate,
bounded sharing of compiled grammar expressions.
Allocation and timing effects depend on workload and concurrency; this profile
does not imply the same reduction for every short file, private bytes or RSS.

Upstream regression sources remain in `tests/`; Notepads lexical regressions are
in `../../crates/markdown-core/src/highlight/tests.rs`. Fixed source hashes are
verified by `../../scripts/Test-FixedAssets.ps1 -Check Forks`. Performance and
AOT/UI qualification require their own current-source validation.
The module Core/All test entry points also run `../../tests/regex-source`, which
compiles the actual syntect regex adapter and execution source against the
product-aligned fancy-regex dependency.

Modifications Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
