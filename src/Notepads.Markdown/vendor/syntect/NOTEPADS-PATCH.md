# Notepads scoped execution patch

Upstream: syntect 5.3.0, MIT, tag commit `e4670846ecf16d8832db6c43d531bec466214e27`.
Crates.io archive SHA256: `656B45C05D95A5704399AEEF6BD0DDEC7B2B3531B7C9E900ABBF7C4D2190C925`.

The original licenses, serialized syntax assets and `Cargo.toml.orig` are preserved.
`NOTEPADS-UPSTREAM.json` lists every original file/hash; `NOTEPADS.patch` records the
four modified parsing files and one added parsing file. Modified files retain upstream
copyright/license and add 2026 modification attribution. `NOTEPADS-SYNTAX-NOTICES.txt`
preserves the active syntax dump's Packages root license and per-file/directory exceptions.
It does not describe the entire Sublime Packages repository as MIT.

The retained `NOTEPADS.patch` describes the initial scoped-execution changes in
`src/parsing/{execution,mod,regex,parser,syntax_definition}.rs`. The current
`Cargo.toml` additionally selects the local `../fancy-regex-0.16.2` dependency and
enables its default-disabled `notepads-low-memory` feature. Current modified-file
hashes, including this manifest wiring, are recorded in `../forks.json`.
No serialized fields, grammar patterns, default dumps, syntax priorities, or original
stack-depth behavior are changed. The crate version remains 5.3.0, and the fancy-regex
version requirement remains 0.16.2.

The current fancy-regex backend also shares successfully compiled expressions
from deserialized grammar regexes through a bounded Weak index. `Regex::new`,
including dynamic capture/backreference substitution, bypasses that index.
`Clone` retains sharing eligibility; serialization remains only the pattern
string. The product compiler has one fixed Oniguruma-compatible configuration
within its build profile. No user-supplied compiler options enter the shared key.
The index starts at 64 entries and grows fallibly to at most 8192 entries;
bucket capacity is at most twice that bound. Retained key capacity is at most
1 MiB, and expressions longer than 16 KiB bypass sharing. While saturated
admissions keep failing, expired-key sweeps occur at most once per 64 publish
attempts. Successful insertion or reuse of an expired same-key entry resets
the cooldown. Slot and retained
key-capacity limits bound the index metadata, not compiled
models, concurrent search scratch pools or process memory. Compilation, search
and strong-Arc destruction occur outside the index mutex. Optional cache
allocation failure or mutex poisoning bypasses reuse; successful shared values
retain no request control, monitor, source text or model. Typed failures and
the existing cooperative checkpoints remain in the controlled parser path.

The additive Rust API is:

```rust
let mut control = ExecutionControl::new(&mut monitor);
let ops = parse_state.parse_line_with_control(line, syntax_set, &mut control)?;
```

Use one borrowed control across all lines of one block. `ExecutionMonitor::checkpoint(stage,
units)` borrows the owner's cancellation, actual clock-based deadline and checked accounting.
Zero units still require an actual deadline/cancellation observation. Units are parser events,
not regex VM instructions. The product owner must use a separately funded highlight Operation
whose failure does not poison the Markdown/body Operation, and must own aggregate execution,
cache and allocation bounds. This library does not create a second budget or publication owner.

`ParsingError::Execution` carries `ExecutionError`: cancellation/deadline/work/resource stops,
the first regex compile/search error with its actual backend `Error` source, or an attempt to
reuse a terminated control. `termination()` retains only a compact first terminal marker.
Any parser error poisons that block control. Reuse returns immediately without monitor calls
or parser mutations. Discard ParseState, ScopeStack and all temporary tokens after any error.

The controlled regex path uses `OnceCell::get_or_try_init`; successful shared regex compilation
stores no borrowed control. A failed compile is not cached as success. Backend runtime errors
are propagated before post-call cancellation observations. Parser searches propagate Result,
do not cache fatal as a negative match, and stop before visiting further patterns. The controlled
MatchIter path checks its own include traversal loop and uses iteration rather than recursive
skipping. Token, context, cached-pattern, capture, scope-operation and backreference work also
has cooperative checkpoints. Legacy bool regex methods and the original parse_line entry
remain available; the product must use the new controlled path.

Opaque regex compile/search calls, lazy context decoding, OnceCell/index-mutex waiting and allocation
cannot be preempted. The patch provides no hard wall-time, instruction-count or RSS bound and
does not meter third-party allocations. The known upstream C# Strings 38-position fancy-regex
difference is unchanged. First product allowlist remains C++, Rust, JSON, JavaScript and Python;
the dump's 75 syntaxes do not imply 75 qualified languages.

The separate development/test lock aligns regex-automata 0.4.9 / regex-syntax
0.8.5 to the product's 0.4.18 / 0.8.11. The published syntect archive omits its
testdata directory, so the entire upstream library test suite cannot be run
directly from this archive. This is separate from lexical correctness results.

Current validation entry: `scripts/Test-Rust.ps1 -Layer Core` from the module root.
The retained parsing tests and Notepads highlight tests cover the controlled path.
Core and All also run `../../tests/regex-source`, which compiles this crate's
actual regex adapter and execution source, including the private sharing index.
Full AOT/MSIX/UI qualification is recorded separately in the task verification.
