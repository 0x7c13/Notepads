# Long physical-line layout

This work retains the visible physical-line working set and moves eligible
long-line geometry off the UI thread. Changes are local on `v2`; build/test
results are separate from hosted CI and from compositor presentation timing.

## Ownership and budgets

- `LineLayoutCache` retains visible physical rows independently of its bounded
  offscreen page pool. Forty-eight 324,379-byte rows can retain about 89 MiB of
  character/style/position arrays; this is not a whole-process memory ceiling.
- Eligible UTF-8 LTR unwrapped rows start with a small descriptor at 64 KiB,
  or 8 KiB for documents without style storage. Eligibility uses the content
  length excluding the line terminator.
  The UI alone reads `Document`/`CellBuffer`, copying at most 64 KiB
  per chunk with a shared 2 ms **soft** timer budget across the viewport.
- Immutable jobs own their copied text/styles, font format, factory and
  typography. Workers never read a live document, editor, surface or window.
- Three cooperative pumps prioritize preparation, validation, previews and
  retirement over full measurement. One-shot paint previews may overtake
  at most 32 queued tasks in succession before another high-priority task
  runs. Two pumps can process full paragraphs. On machines reporting six
  or more hardware threads, a third paragraph may run with a fourth pump
  available for other work. Each paragraph is still limited to 1 MiB of
  source. This can increase peak memory used by DirectWrite. Taking a result
  releases its paragraph slot immediately. Cancelled jobs keep their slot
  until destruction. Validation can reserve a free paragraph slot immediately.
  The UI retries admission for waiting jobs and can adopt up to three results
  per tick within the shared budget. The analyzed path checks cancellation
  between font mappings and shaping runs. A single DirectWrite call can still
  run to completion. The extra pump rechecks eligibility between tasks.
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
When scrolling at the left edge, the first background paint phase can already
show newly exposed unstyled rows. The UI starts synchronous prefix measurements within a 4 ms soft budget
that extends to 10 ms only for indexed rows with default representations.
During UTF-16 indexing of unstyled UTF-8 with standard line endings,
the loader records up to 65,536 long rows containing only printable ASCII,
U+4000–9FFF and U+1F300–1FAFF. An edit invalidates the affected entry.
Line insertion/removal or encoding changes discard the table. With only
default UTF-8 representations, the UI needs just 768 contiguous bytes from
these rows. Otherwise it checks a whole contiguous row up to 128 KiB.
The initial width measurement may create pending layouts before the first
paint. Indexed rows still get one budgeted paint attempt. Unindexed rows
up to 128 KiB can also use the initial 4 ms budget after a restore, with
the same whole-row checks as a scroll. Restored unindexed rows of 64 KiB
or more with an active selection and no preview still wait for background
validation.
At byte zero an indexed row with default representations can restore the implicit LTR
caret without waiting for a worker to confirm the same property.
The paint pass discards the artificial final segment of the prefix and
measures at most 16 complete segments, or 32 for a selection split that
needs a real-byte tail. Further segments in the lookahead do not disqualify
an already covering prefix. At the left edge, when no stream selection splits
the row, measurement can stop at the first segment that covers
the viewport plus 32 pixels. A selection boundary between two ASCII
characters at byte offset 2300 or later cannot split a canonical preview
shorter than 2000 bytes, even allowing 300 bytes for subdivision.
Closer boundaries and non-ASCII boundaries retain the real-byte tail check.
If a non-ASCII selection endpoint lies at or beyond the cut, the final
grapheme in the prefix must start beyond the subdivision lookahead. Otherwise
the full row could move a foreground break back into the visible text.
The check reads only the preview. Caret breaks outside the row do not
participate in its paint segment cache key.
When a selection splits a previously painted prefix or the viewport widens,
an eligible descriptor can extend the prefix within the existing budget,
even after a pan temporarily left the row uncovered. If the extension runs
out of segments, the wider prefix remains available when shrinking the
viewport. Only a larger segment budget can trigger another attempt.
The longer prefix must still pass
the selection coverage check. A short preview retains the original segments
even when changing selections would otherwise evict them. Translucent
selection edges use those same segments so a kerning pair split across
two runs cannot change the highlight when full layout arrives. The worker handles
insufficient coverage and keeps the wider of the two available previews.

On a cold left-edge paint with one empty stream selection, the UI also
submits one-shot measurements for indexed rows starting four display rows
ahead, within the first 64 rows of the repaint. When restoring a verified
first row at caret zero after measuring the initial extent, these jobs
start one row ahead. The remaining rows share one fresh time budget after
the first row, so that first-use font setup cannot consume the entire
viewport budget. Ordinary scrolling keeps the original deadline.
Each job owns only a
768-byte copy. The UI checks readiness once when it reaches that row and
never waits. Jobs without a usable preview retire at the end of the paint
pass. When a worker has already proved the bounded prefix too narrow,
the UI skips a duplicate measurement. Failure to measure or install an
optional prefix leaves that row pending for the normal snapshot repair.
Ordinary scrolls stop drawing ready jobs after 11 ms, or 15 ms if
already into the final third of the batch. When restoring the verified
first row described above, ready jobs share a 20 ms window after the
first row. The UI never waits for a worker, and the separate synchronous
measurement limit stays at 10 ms. This soft limit accounts for
drawing work that measurement alone cannot remove. In separate background
and text passes, it limits adoption during the background pass only.
It cannot bound the later text pass. An unused ready prefix
can enter the return cache without marking that row painted. A subsequent
idle tick can adopt it after checking the current document, style, selection
coverage and viewport, then request a repaint before full geometry arrives.
Full snapshot jobs can use the same document proof under default
representations. Edits, selections and hit testing still use exact layout.

A one-shot job can hand off up to eight measured DirectWrite layouts after
publishing its geometry. The UI paint surface accepts these and its own
measurements into 48 temporary slots of at most 300 UTF-16 units. Both
tables probe one adjacent slot on collision. The UI drawing cache reuses
one immutable typography configuration per realized font. A short
unsplit mixed-text row measured on the UI thread can use the same handoff.
On a width miss, a numeric margin label of up to 32 ASCII digits can
pass its measured layout to the same paint surface. Its width cache still
retains only the text and width.
For mixed UTF-8 segments of 101 to 300 bytes the UI position cache can
also retain raw advances in 128 lazily allocated slots. A hit requires
identical bytes, style and the same live font. A clear releases the slots.
Small runs below the position-cache threshold and parallel line layout
keep their previous measurement path. No worker holds a paint surface.

On return, a row can have cached positions after its drawing segments
have been evicted. After three synchronous drawing misses in the current
pass, subsequent restored rows can request one-shot drawing layouts.
These jobs bypass cached widths, transfer only measured layouts, and
never alter the retained positions. Late results are discarded. A row
completed on a partial tile after a deferred paint queues a full-row repair.

For repeated measurements on a drawing surface the font's drawing cache
keeps a two-way 2 KiB index into existing entries. A fresh measured layout
can replace a previously drawn exact-size entry for an externally clipped
draw. Existing callers keep their original immutable object. A hit requires matching the full
UTF-16 text and original measurement dimensions. It reads cluster metrics
without handing the published layout back to a mutable prefix slot. A
measurement hit refreshes both its cache entry and its place in the
two-way index even if the draw hits a separate exact-size copy. A 1 KiB
reverse table unlinks evicted slots without hashing the text again.
Neither table retains layouts or additional text.

Reuse requires the same factory, font format and UTF-16 text. Resetting
the measurement bounds causes DirectWrite to lay out the text again on
the next draw. An externally clipped unwrapped layout with leading LTR
alignment, top-to-bottom flow, near paragraph alignment and no trimming
can keep its measurement box. Prefetch uses the exact drawing dimensions.
The pixel cache compares those dimensions with the requested draw rectangle
without resizing a measured layout. A size-sensitive layout lookup still
rejects mismatched actual bounds even if the cache key matches.

For supplementary characters, a modern Direct2D target can use the existing
DirectWrite renderer with the target clip. One font retains up to eight
verified colour format decisions. A single natural, upright level-zero glyph
must translate to one unchanged COLR paint tree. Faces with simulations,
bitmap, SVG or unknown alternative formats do not qualify. The cache holds
the face, glyph index, em size and paint feature level. Each draw uses the
current glyph geometry, origin and brush. No pixels or device resources are
cached by this optimization. Unsupported targets use the system renderer.

During a streamed load the detached document is allocated on a worker.
Loads of at least 1 MiB use partial reads up to 256 KiB. Each read checks
for LF once. Complete runs of two-byte and ordinary three-byte scalars
are validated together. Complete F0 sequences check the restricted
second byte locally. Other leading bytes and split sequences use the
streaming state machine. Publication still requires a verified EOF.
The UTF-16 index counts printable ASCII blocks and selected complete
multibyte scalars directly. Unrecognized bytes retain the general counter.

An uncovered paint at a distant horizontal offset or past the time budget
does not count as a left-edge measurement attempt. Both worker and UI
measurements keep complete segments for smaller viewports. A pending row
whose last paint was deferred keeps the faster preview timer cadence.
Each view lazily retains up to 512 unstyled prefixes of at most 1,024 bytes.
Reuse requires matching document generation, style clock, physical line,
source range, style and current viewport coverage. Cancellation clears the
table. After two vertical moves less than 48 ms apart at the left edge, new
full jobs for covered indexed rows wait until 48 ms after the latest scroll.
Uncovered rows and existing
jobs can still advance. The layout timer resumes full work automatically.

Both paths use canonical `BreakFinder` subdivision. Painting requires pixel
coverage and a real-byte tail for selection splits. Exact navigation, hit
testing and full width use complete geometry.

Dense bidirectional paragraphs still require whole-paragraph analysis. The
bounded run layout permits a complete final level-zero span of up to 192
printable ASCII units. Other spans and cross-font proofs retain the 128-unit
limit. Within one shaping pass, 256 temporary slots can reuse glyph output
after matching the entire context, slice, font face, format, size, level and
script. Each run owns its output slice for subsequent edit-prefix reuse.
Paragraphs containing Arabic number signs that can reshape digits across
resolved level boundaries stay on native DirectWrite layout.

Each font fallback query stops at the next script or resolved level
boundary. A fallback face can cover the first letter of another script
even when the base font should resume there. After an edit, only complete
contexts that match in both paragraphs can retain their mappings.

One font-mapping pass has 64 temporary slots for repeated Arabic and
Hebrew mappings and standalone spaces. Each key includes the complete
requested span of up to ten UTF-16 units and two units on each side,
limited to printable ASCII and ordinary letters in those scripts.
Two DirectWrite queries must agree on a real face, unit scale and
mapped length. A third query must agree while reading only the span
and its two following units. Other mappings still go through DirectWrite.
Script analysis and resolved levels are evaluated for every occurrence.

After shaping, the first trailing whitespace cluster starts a separate
level-zero run, even if the remaining whitespace spans multiple fallback
fonts. A space and its combining marks count as one whitespace cluster.
This matches DirectWrite's draw origins. Hit testing
binary-searches visual runs, then walks only the selected run in glyph order.
On analyzed rows, character ownership uses the painted cluster edges.
Rectangular selection takes the midpoint of those same edges. Accumulating
widths again from an absolute origin can shift a midpoint across the box
edge supplied by another row, even when the shift is less than a pixel.
Visual navigation retains the painted caret positions.

Insertion queries preserve DirectWrite affinity by accumulating whole
cluster advances from the absolute run origin. They switch the entire run
to painted boundaries when its right edge reaches 262,144 DIP or rounding
moves a boundary by at least half the smaller adjacent cluster width.
The insertion midpoint uses local cluster geometry. Two adjacent characters
can share an insertion position while owning different parts of the row.

On a long analyzed row, accumulating individual glyph advances can give
a smaller result than placing the visual runs end to end. The scroll
extent includes the larger of those widths plus both gutters. Intrinsic
text measurement keeps DirectWrite's logical advance.

Editing a suffix can switch a long unwrapped LTR paragraph back to native
layout. A hit test beyond the reported width finds the visual right edge,
including when the last logical character belongs to an RTL run. If the
probe lands inside the text, the distance doubles up to the logical width.
Both the scroll extent and the hit-test clamp include this edge.

An additional per-pass table handles changing printable ASCII runs of 8
to 128 units in dense paragraphs. It considers only complete level-zero
contexts that DirectWrite classifies as entirely simple. It requires one
monospaced face without legacy kerning pairs, and a matching format, size
and script. A character must have the same nonzero nominal glyph and an
advance already observed in a fully shaped run with one glyph per unit,
identity cluster mapping and zero offsets. Missing metrics use ordinary
shaping. Contradictory observations disable the table or reject the
optimized paragraph if any prior run relied on it. Full font fallback,
script and bidi analysis still precede this step.

An unstyled, unwrapped LTR row of at least 8 KiB containing only printable
ASCII and tabs can use the renderer's hit-test segments with default tab
expansion. Between 8 KiB and 64 KiB (exclusive upper bound), a row with a
tab goes directly to exact layout. Both preview validators reject tabs, so
deferring such rows would only add a blank frame and a second paint.
Each tab has its measured line-relative advance, even when the
queried segment starts at that tab. This avoids a DirectWrite hit test on
the full row for every tab. Controls, custom representations and paragraph
layouts retain the general path.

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
./scripts/Test.ps1 -Suite Integration -Group JsonlPerformance,LongLineRiskPerformance,ShortLinePerformance -Platform ARM64 -TimeoutSeconds 420
./scripts/Test.ps1 -Suite Integration -Group LongLinePerformance -Platform ARM64 -TimeoutSeconds 600
./scripts/Test.ps1 -Suite Integration -Group LongLinePerformance -Platform ARM64 -TimeoutSeconds 600 `
    -LongLineInputPath 'C:\path\chrys-feature-atlas.html'
```

`JsonlPerformance` generates a deterministic 300,000,000-byte canonical UTF-8
baseline with variable-length JSON records. It measures native loading, first
paint, rows containing text in that paint, and visible text readiness. The
drag advances 16 viewports and then returns over 15 of them, moving after
the first native paint and waiting for full geometry at each end. A separate
15-step sequence visits unseen CJK/emoji rows after the return. At each of
the three drag endpoints the first two rows are checked against synchronous
geometry. The sampled allMs value uses the latest text timestamps when
polled and can include a subsequent repaint. For the two dense bidirectional
viewports, firstTextMs and allTextMs also record the first observed text
timestamps for any row and for all rows. With 15 or 16 frames the nearest-rank
P95 of one traversal equals its maximum. Pool frames across runs separately.
A fresh unmounted control
then loads the same baseline through a forwarding stream. The probe records
the synchronous return and the one-byte EOF request after the last insertion.
The remaining time includes the EOF check, UTF-16 indexing, publication
and UI dispatch. Timing excludes file
selection, decoding, baseline creation, hardware input and compositor timing.

`LongLineRiskPerformance` covers minified JSON and source code, Base64, CSV,
TSV, wrapping, diff panes, search, horizontal movement and zoom.
Only opening reports load time. Search follows opening without waiting
for every background layout to finish. Wrapping reports the first paint
only. Diff requires a fresh text paint on the first line of both panes.
Settled times include the delay until the next 10 ms polling interval.
`ShortLinePerformance` measures loading, scrolling, insertion and repaint
on 1,000 and 2,000,000 short lines and verifies undo/redo. The original
`SHORT` fixture repeats 1,000 distinct rows. `SHORT-UNIQUE` repeats the
large-file traversal with a four-digit block number in the padding. Each
of its 2,000,000 records has a different text cache key, with the same
150-byte row size and scroll targets as the original. It records each
command, native paint, continuation and GC pause. After restoring the input
and waiting 500 ms, a second traversal traces native surface timings in
eight-frame batches. Report this instrumented replay separately.

`ShortLineTrace` and `JsonlTrace` additionally trace the initial requests.
Run them separately from timing comparisons. Each record reports the
update that delivered Painted, plus cumulative layout, paint and tile
timings for the entire request through continuation. Those scopes overlap.
Check the update count before attributing a cost to a single update.
The previews count includes drawing-only requests on return and counts
calls to take a ready preview, including those without a drawing surface. JsonlTrace
also moves between two unseen dense regions after a 230 ms delay. It
reports the last exit of paragraph tasks spanning that second request.
Samples without overlapping tasks cannot establish cancellation latency.
`reused` counts measured layout hits. `previews` counts ready one-shot
results taken, including results cached for later paints. `firstRows`
counts JSONL rows with text at the first accepted `Painted` callback.
That callback may cover only one tile. Neither it nor `firstMs` measures
the compositor presenting the whole viewport.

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
