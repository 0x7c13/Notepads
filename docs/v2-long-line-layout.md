# Long physical-line layout

This work retains the visible physical-line working set and moves eligible
long-line geometry off the UI thread. Changes are local on `v2`; build/test
results are separate from hosted CI and from compositor presentation timing.

## Ownership and budgets

- `LineLayoutCache` retains visible physical rows independently of its bounded
  offscreen page pool. Forty-eight 324,379-byte rows can retain about 89 MiB of
  character/style/position arrays; this is not a whole-process memory ceiling.
- Eligible UTF-8 LTR unwrapped rows of at least 64 KiB start with a small root
  descriptor. The UI alone reads `Document`/`CellBuffer`, copying at most 64 KiB
  per chunk with a shared 2 ms **soft** timer budget across the viewport.
- Immutable jobs own their copied text/styles, font format, factory and
  typography. Workers never read a live document, editor, surface or window.
- Two cooperative pumps prefer Prepare/Validate/Preview/retirement over Full.
  Full yields after 64 measurement segments or a 64 KiB preparation/conversion
  block. Copying and Ready jobs hold no execution permit. The 256 MiB pending
  admission budget allows one oversized job when otherwise empty so it can
  progress; it is not a total-process allocation cap.
- A separate 32 MiB LRU keys measured segment widths by retained font format and
  real bytes. Cancellation transfers the UI reference under the queue mutex.
  Each task and callback pins the native module; each callback registers its
  own final module release once. Normal retirement frees large arrays off UI.

## Accurate preview and fallback

Whole-line validation precedes publication: valid UTF-8, uniform styles,
representation/control checks and paragraph eligibility must all pass. Rows
requiring RTL/paragraph geometry, wrapping, incompatible decorations, EOL/fold
captions, forced case or exact caret geometry use the accurate existing path.
Preview measurement follows canonical `BreakFinder` subdivision (at most 128
segments), and painting checks both current pixel coverage and a real-byte
safe tail. A preview is never an exact line end or a navigation/hit-test result.

Job targets are frozen at submission, using the intended saved LTR origin or
the diff pane's actual projection. A scrollbar visibility change can delay
projection until a later XAML layout turn. Retained deep logical diff intent
can advance beyond a prefix's safe coverage when its measured width grows.
An explicit anchored LTR restore with at least two visible long-row candidates
can publish nonzero saved X without exact width preflight for every visible row.
Single-long-row nonzero restores retain exact preflight to avoid dispatch overhead.
Candidate counting excludes gaps, annotation-only subrows and exact-caret rows,
and is repeated after scrollbar layout. Full background eligibility is still
validated separately. The absolute saved offset remains valid even
beyond the eventual line end, matching the existing restore contract. Implicit
interior-caret restores, RTL and wrapping retain their exact geometry paths.
An implicit caret-zero restore waits for verified leading geometry before
omitting exact caret reveal: an unvalidated descriptor may still contain an
RTL paragraph in LTR base direction. Rejection uses exact reveal, and waiting
marks the viewport for repair even if Full completes without a prefix.
The compositor update callback consumes redraw coalescing flags on entry and
exit, including preflight waits, so failure and edit repairs can invalidate
again even when no text paint has run.

An uncovered pending row paints its base/mark background and annotations; text,
selection highlighting and caret geometry are deferred. This can last multiple
frames, especially at deep X, until a covering verified prefix or Full exists.
The logical selection is retained. All stream-selection ranges can share a
covering verified prefix; their complete boundary list keys the paint index.
With multiple carets, each caret's own row stays exact, as do rectangular and
relevant interior/block geometries. A lone insertion caret at a confirmed LTR
line start can wait with its row. Adding an offscreen caret does not discard
covered text.
Do not synchronously materialize every selected row just to fill a placeholder.
The cold-selection tests observe pending/deferred frame state and final exact
coordinates; they are not pixel/color screenshot assertions.

Only the background phase of a multi-phase frame may adopt a newly Ready job.
Later phases reuse that frame's decision. Completion/failure repairs include
all annotation subrows of the physical line. Job/creation/adoption failures
retain failure state and repaint through the exact path instead of endlessly
submitting the same failing work. Exact queries can promote their own pending
row and must also schedule repair and publish its complete width.

## Invalidation and progress

Text/style/tab changes cancel snapshots and advance the layout generation;
document replacement, visibility, fonts, zoom, DPI and wrapping invalidate the
corresponding state. Adoption rechecks generation, style clock, source start
and length. Net-zero CRLF/Unicode-EOL boundary changes invalidate neighboring
physical rows, not just the changed byte's current row.

The style epoch follows actual `ChangeStyle` notifications rather than every
`EnsureStyledTo` request. Local range acknowledgement accepts only a single
observed epoch; storage resets/gaps trigger full text/style revalidation.
`ResetSyntaxStyles` also advances the epoch unconditionally: unchanged zero
styles or disabled storage send no `ChangeStyle`. When both increments happen,
the deliberate gap takes the full revalidation path. `SafeSegment` does not
advance the epoch and did not do so before this work.

The layout timer refreshes visible rows before work and after width publication.
After dropping the last pending row it reconciles deferred width intent before
stopping. Hide/unload cancels work and releases retained rows; showing schedules
repair even if the virtual surface has reused old pixels.

## Reproduction

Use the unified preserving runner in a clean checkout:

```powershell
./scripts/Test.ps1 -Suite Integration -Group LongLines -Platform ARM64
./scripts/Test.ps1 -Suite Integration -Group LongLinePerformance -Platform ARM64 -TimeoutSeconds 600
./scripts/Test.ps1 -Suite Integration -Group LongLinePerformance -Platform ARM64 -TimeoutSeconds 600 `
    -LongLineInputPath 'C:\path\chrys-feature-atlas.html'
```

`LongLines` is default correctness: generated 48-row working-set assertions
with two warm scroll steps, cold selected rows, qualification/tail cases,
exact queries, failure/phase interleavings, cancellation, epoch/range changes
and width/visibility repair. Saved nonzero-X cases include changed origins,
scrollbar appearance, EOF, offsets beyond line ends and visible caret fallback.
Cold and covered multi-stream cases include combining/emoji UTF-8 in both paint
phase modes. No timing percentile is a pass threshold.
`LongLinePerformance` is opt-in: 24-step warm scroll samples, single-line,
repeated/distinct 48-row and short controls plus DirectWrite trials. It also runs
three trials per fixture and mode: five fixtures (including two-row threshold
controls) across shallow/deep saved-X restore, adding an offscreen caret to
covered text, and cold multi-caret scrolling, for 60 `FOLLOWUP` samples. These
trials calibrate exactly 48 physical rows with the horizontal scrollbar visible;
scrollbar appearance is exercised separately by correctness tests. The covered
case pauses Full until after observing the mutation's first paint.

The default performance input is deterministic generated SVG-in-HTML, version 1,
with a 324,379-byte UTF-8 line at zero-based row 446 and enough short trailing
rows. The optional original input must be UTF-8, have that same row/byte shape
and at least 484 LF-separated lines (the final row-435 viewport plus a partial-row
margin). It is copied only into the owned GUID run
directory, with source/staged SHA-256 equality and an evidence receipt. Its
contents are not repository data. Ambient package files do not choose a fixture.

Phase reports/results and preservation receipts live under
`artifacts/isolated-uwp/<run>`; numeric traces are in the reported owned
`LocalState/WorkspaceTests/<run>/long-line-trace` directory. Each binary trace
chunk has five uint64 header words (magic, QPC frequency, generation, dropped
count, record-word count), followed by ABI-2 ten-word numeric records without
source text. Compare input hashes and idle desktop conditions before timing A/B.

## Measurement and coverage limits

- Correct-text readiness uses per-physical-line native paint stamps on the
  request QPC clock. Background-only `Painted` is not correct text, and native
  paint is not compositor presentation. CPU counters use 100 ns units with
  OS-dependent sampling granularity, not a fixed 100 Hz sampling contract.
- The legacy `afterFirstPaintMs` Full-wait field starts when its helper is
  entered, often after correct-preview waiting. Use absolute request/adoption
  QPC records for request-to-Full latency. Completed worker scopes can overlap;
  their summed wall time is not exclusive CPU or continuous UI blocking.
- `FOLLOWUP` samples freeze `firstPaintRows` in the accepted paint event.
  `fullSettledMs` observes no pending layouts or layout timer; it does not wait
  for compositor presentation. `workerSettledMs` additionally observes the
  active-pump counter at zero, rather than joining OS callback return.
  Process CPU includes trace/sampling overhead and all process threads, while
  stage CPU names its narrower native scopes. CPU and sampled private-memory
  values stop before text-copy and exact-reference verification. A blocked
  baseline provides fewer sampling opportunities, so sampled peaks are not
  allocation maxima. Compare repeated frozen builds without concurrent builds.
- Deep-X jobs can remain background-only while Full is pending. Async preview
  of one isolated long line can be slower than a short synchronous layout.
  The historical 1.16 s hot-scroll wait was not reproduced or explained.
- Existing coverage does not certify quota/LRU saturation under contention,
  two live editors sharing one document, host occlusion/live DPI transitions,
  real IME/TSF devices, or every architecture. Unicode-EOL net-zero cases have
  Document/cache tests; CRLF half-deletion also has Editor integration coverage.
- App Release tests enable diagnostics; product non-diagnostic build/export
  checks are separate. Diagnostic methods, fault hooks and the function member
  for paint-phase interleaving are all guarded by `NOTEPADS_EDITOR_DIAGNOSTICS`.
