// Scintilla source code edit control
/** @file Document.cxx
 ** Text document that handles notifications, DBCS, styling, words and end of line.
 **/
// Copyright 1998-2011 by Neil Hodgson <neilh@scintilla.org>
// The License.txt file describes the conditions under which this software may be distributed.

// Modifications Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
// See LICENSE.txt in the project root for the Notepads modifications.

#include <cstddef>
#include <cstdlib>
#include <cstdint>
#include <cassert>
#include <cstring>
#include <cstdio>
#include <cmath>
#include <climits>

#include <stdexcept>
#include <new>
#include <utility>
#include <string>
#include <string_view>
#include <vector>
#include <array>
#include <map>
#include <forward_list>
#include <optional>
#include <algorithm>
#include <iterator>
#include <memory>
#include <chrono>

#if defined(_M_ARM64) && !defined(_M_ARM64EC)
#include <arm64_neon.h>
#endif

#ifndef NO_CXX11_REGEX
#include <regex>
#endif

#include "ScintillaTypes.h"
#include "ILoader.h"
#include "ILexer.h"

#include "Debugging.h"

#include "CharacterType.h"
#include "CharacterCategoryMap.h"
#include "Position.h"
#include "SplitVector.h"
#include "Partitioning.h"
#include "RunStyles.h"
#include "CellBuffer.h"
#include "UndoHistory.h"
#include "PerLine.h"
#include "CharClassify.h"
#include "Decoration.h"
#include "CaseFolder.h"
#include "CaseConvert.h"
#include "Document.h"
#include "RESearch.h"
#include "UniConversion.h"
#include "ElapsedPeriod.h"
#ifdef _WIN32
#include <icu.h>
#include "../../WinUIEditor/RegexText.h"
#endif

using namespace Scintilla;
using namespace Scintilla::Internal;

#if defined(__GNUC__) && !defined(__clang__)
// False warnings from g++ 14.1 for UTF-8 accumulation code where UTF8MaxBytes allocated.
#pragma GCC diagnostic ignored "-Wstringop-overflow"
#endif

LexInterface::LexInterface(Document *pdoc_) noexcept : pdoc(pdoc_), performingStyle(false) {
}

LexInterface::~LexInterface() noexcept = default;

void LexInterface::SetInstance(ILexer5 *instance_) noexcept {
	instance.reset(instance_);
}

void LexInterface::Colourise(Sci::Position start, Sci::Position end) {
	if (pdoc && instance && !performingStyle) {
		// Protect against reentrance, which may occur, for example, when
		// fold points are discovered while performing styling and the folding
		// code looks for child lines which may trigger styling.
		{
			struct StylingScope {
				bool &active;
				explicit StylingScope(bool &active_) noexcept : active(active_) { active = true; }
				~StylingScope() noexcept { active = false; }
			} stylingScope(performingStyle);

			const Sci::Position lengthDoc = pdoc->Length();
			if (end == -1)
				end = lengthDoc;
			const Sci::Position len = end - start;

			PLATFORM_ASSERT(len >= 0);
			PLATFORM_ASSERT(start + len <= lengthDoc);

			int styleStart = 0;
			if (start > 0)
				styleStart = pdoc->StyleAt(start - 1);

			if (len > 0) {
				instance->Lex(start, len, styleStart, pdoc);
				instance->Fold(start, len, styleStart, pdoc);
			}
		}
		// Every explicit, paint, idle and wrapping path finishes outside Lex/Fold.
		// A watcher may now retire an optional lexer that failed while styling.
		pdoc->NotifyStylingCompleted();
	}
}

LineEndType LexInterface::LineEndTypesSupported() {
	if (instance) {
		return static_cast<LineEndType>(instance->LineEndTypesSupported());
	}
	return LineEndType::Default;
}

bool LexInterface::UseContainerLexing() const noexcept {
	return !instance;
}

namespace {

// Expect to take around 1 microsecond to style one byte of text.
// Allow for systems 10 times faster or slower.

constexpr double styleOneByteExpected = 1.0 / 1'000'000;
constexpr double styleOneByteMinimum = styleOneByteExpected / 10;
constexpr double styleOneByteMaximum = styleOneByteExpected * 10;

}

ActionDuration::ActionDuration(double duration_, double minDuration_, double maxDuration_) noexcept :
	duration(duration_), minDuration(minDuration_), maxDuration(maxDuration_) {
}

void ActionDuration::AddSample(size_t numberActions, double durationOfActions) noexcept {
	// Only adjust for multiple actions to avoid instability
	constexpr size_t minActions = 8;
	if (numberActions < minActions)
		return;

	// Alpha value for exponential smoothing.
	// Most recent value contributes 25% to smoothed value.
	constexpr double alpha = 0.25;

	const double durationOne = durationOfActions / static_cast<double>(numberActions);
	duration = std::clamp((alpha * durationOne) + ((1.0 - alpha) * duration),
		minDuration, maxDuration);
}

double ActionDuration::Duration() const noexcept {
	return duration;
}

size_t ActionDuration::ActionsInAllowedTime(double secondsAllowed) const noexcept {
	return std::lround(secondsAllowed / Duration());
}

const CharacterExtracted characterEmpty(unicodeReplacementChar, 0);
const CharacterExtracted characterBadByte(unicodeReplacementChar, 1);

CharacterExtracted::CharacterExtracted(const unsigned char *charBytes, size_t widthCharBytes) noexcept {
	const int utf8status = UTF8Classify(charBytes, widthCharBytes);
	if (utf8status & UTF8MaskInvalid) {
		// Treat as invalid and use up just one byte
		character = unicodeReplacementChar;
		widthBytes = 1;
	} else {
		character = UnicodeFromUTF8(charBytes);
		widthBytes = utf8status & UTF8MaskWidth;
	}
}

Document::Document(DocumentOption options) :
	refCount(0),
	cb(!FlagSet(options, DocumentOption::StylesNone), FlagSet(options, DocumentOption::TextLarge)),
	endStyled(0),
	styleClock(0),
	enteredModification(0),
	enteredStyling(0),
	enteredReadOnlyCount(0),
	insertionSet(false),
#ifdef _WIN32
	eolMode(EndOfLine::CrLf),
#else
	eolMode(EndOfLine::Lf),
#endif
	dbcsCodePage(CpUtf8),
	lineEndBitSet(LineEndType::Default),
	tabInChars(standardTabSize),
	indentInChars(0),
	actualIndentInChars(standardTabSize),
	useTabs(true),
	tabIndents(true),
	backspaceUnindents(false),
	durationStyleOneByte(styleOneByteExpected, styleOneByteMinimum, styleOneByteMaximum) {

	perLineData[ldMarkers] = std::make_unique<LineMarkers>();
	perLineData[ldLevels] = std::make_unique<LineLevels>();
	perLineData[ldState] = std::make_unique<LineState>();
	perLineData[ldMargin] = std::make_unique<LineAnnotation>();
	perLineData[ldAnnotation] = std::make_unique<LineAnnotation>();
	perLineData[ldEOLAnnotation] = std::make_unique<LineAnnotation>();

	decorations = DecorationListCreate(IsLarge());

	cb.SetPerLine(this);
	cb.SetUTF8Substance(CpUtf8 == dbcsCodePage);
}

Document::~Document() {
	ForEachWatcher([&](WatcherWithUserData watcher) {
		watcher.watcher->NotifyDeleted(this, watcher.userData);
	});
}

// Increase reference count and return its previous value.
int SCI_METHOD Document::AddRef() noexcept {
	return refCount.fetch_add(1, std::memory_order_relaxed);
}

// Decrease reference count and return its remaining value.
// Delete the document if reference count reaches zero.
int SCI_METHOD Document::Release() {
	const int curRefCount = refCount.fetch_sub(1, std::memory_order_acq_rel) - 1;
	if (curRefCount == 0)
		delete this;
	return curRefCount;
}

void Document::Init() {
	for (const std::unique_ptr<PerLine> &pl : perLineData) {
		if (pl)
			pl->Init();
	}
}

void Document::AllocateForEditing(Sci::Position bytes) {
	// An exact-size large load otherwise needs a full second document for
	// even a one-byte growing replacement. Keep a small gap for editing.
	constexpr Sci::Position gap = 4096;
	Allocate(bytes >= 256 * 1024 && bytes <= INT32_MAX - gap ? bytes + gap : bytes);
}

void Document::PrepareWholeDocumentReplacement(Document &replacement, Sci::Position undoToken) const {
	if (cb.IsReadOnly() || enteredModification || cb.UndoSequenceDepth())
		throw Failure(Status::Failure);
	replacement.cb.PrepareWholeDocumentUndo(cb, {}, undoToken);
}

bool Document::PrepareInlineEdits(InlineEdits &plan, const std::function<void()> &check) const {
	if (enteredModification || cb.UndoSequenceDepth() || !cb.IsReadLeaseActive()) throw Failure(Status::Failure);
	if (dbcsCodePage != CpUtf8 || cb.utf8LineEnds != LineEndType::Default || cb.changeHistory || !cb.IsCollectingUndo() ||
		plan.replacement.find_first_of("\r\n") != std::string::npos || !UTF8IsValid(plan.replacement)) return false;
	// Match offsets were produced from the immutable leased bytes, in ascending order.
	Sci::Position delta = 0;
	plan.peakLength = LengthNoExcept();
	for (const auto &edit : plan.edits) {
		const auto start = edit.position - delta;
		const auto end = start + static_cast<Sci::Position>(edit.removed.size());
		if (edit.removed.find_first_of("\r\n") != std::string::npos || !UTF8IsValid(edit.removed) ||
			!cb.UTF8IsCharacterBoundary(start) || !cb.UTF8IsCharacterBoundary(end) ||
			cb.CharAt(end) == '\n') return false;
		delta += static_cast<Sci::Position>(plan.replacement.size()) - static_cast<Sci::Position>(edit.removed.size());
		plan.peakLength = std::max(plan.peakLength, LengthNoExcept() + delta);
	}
	plan.finalLength = LengthNoExcept() + delta;
	// A small insertion can exhaust the gap of a very large document.
	// Let the worker build the replacement instead of growing it on the UI.
	const auto capacity = std::min(plan.capacityLimit, cb.substance.Capacity());
	if (plan.peakLength > 256 * 1024 && static_cast<size_t>(plan.peakLength) > capacity) return false;
	cb.PrepareInlineHistory(plan, check);
	return true;
}

void Document::PublishInlineEdits(InlineEdits &plan, const DocWatcher *owner) {
	if (!plan.prepared || cb.ReadLeaseCount() != 1 || enteredModification || cb.UndoSequenceDepth() || cb.TentativeActive())
		throw Failure(Status::Failure);
	// All fallible storage growth precedes the first mutation. There is no
	// cancellation or dispatcher yield inside this bounded commit.
	const auto extra = plan.peakLength - LengthNoExcept();
	cb.ReserveInlineCapacity(extra);
	auto originalDecorations = decorations->Clone();
	// Optional lexer styles are regenerated by the view. Manual styles have
	// no such source, so reserve space for just the bytes we will remove.
	std::vector<char> removedStyles;
	size_t styleOffset = 0;
	const bool manualStyles = cb.HasStyles() && !cb.StyleStorageIsOptional();
	const auto originalEndStyled = endStyled;
	if (manualStyles) {
		size_t count = 0;
		for (const auto &edit : plan.edits) count += edit.removed.size();
		removedStyles.resize(count);
	}
	cb.inlineCapacity = plan.peakLength;
	struct ResetCapacity {
		Sci::Position &value;
		~ResetCapacity() { value = 0; }
	} reset{cb.inlineCapacity};
	const bool savePoint = IsSavePoint();
	const auto branch = cb.UndoCurrent();
	const bool truncate = cb.CanRedo();
	size_t removed = 0, inserted = 0;
	plan.prepared = false;
	std::optional<UndoHistory::AppendMark> mark;
	if (plan.history) cb.uh.swap(plan.history);
	else mark = cb.uh->MarkAppend();
	++enteredModification;
	publication = {branch, owner, nullptr, &plan};
	try {
		if (mark) cb.AppendInlineHistory(*cb.uh, plan);
		for (const auto &edit : plan.edits) {
			const auto position = edit.position;
			auto apply = [&](const std::string &text, bool insert) {
				const auto length = static_cast<Sci::Position>(text.size());
				NotifyModified(DocModification(ModificationFlags::User |
					(insert ? ModificationFlags::BeforeInsert : ModificationFlags::BeforeDelete),
					position, length, 0, text.data()));
				if (!insert && !removedStyles.empty()) {
					cb.GetStyleRange(reinterpret_cast<unsigned char *>(removedStyles.data() + styleOffset), position, length);
					styleOffset += text.size();
				}
				cb.ApplyInlineBytes(position, text, insert);
				if (insert) ++inserted;
				else ++removed;
				ModifiedAt(position && position == LengthNoExcept() ? NextPosition(position, -1) : position);
				NotifyModified(DocModification(ModificationFlags::User |
					(insert ? ModificationFlags::InsertText : ModificationFlags::DeleteText) |
					(!insert && removed == 1 ? ModificationFlags::StartAction : ModificationFlags::None),
					position, length, 0, text.data()));
			};
			apply(edit.removed, false);
			if (!plan.replacement.empty()) apply(plan.replacement, true);
		}
		if (savePoint != IsSavePoint()) NotifySavePoint(IsSavePoint());
		if (truncate) TruncateUndoComments(branch);
	} catch (...) {
		while (removed) {
			const auto &edit = plan.edits[--removed];
			if (inserted > removed) {
				cb.ApplyInlineBytes(edit.position, plan.replacement, false);
				--inserted;
			}
			cb.ApplyInlineBytes(edit.position, edit.removed, true);
			if (!removedStyles.empty()) {
				styleOffset -= edit.removed.size();
				cb.SetStyles(edit.position, removedStyles.data() + styleOffset, static_cast<Sci::Position>(edit.removed.size()));
			}
		}
		if (mark) cb.uh->RollBackAppend(*mark);
		else cb.uh.swap(plan.history);
		decorations.swap(originalDecorations);
		// An external lexer can also use mandatory storage. Let it
		// regenerate styles computed against the transient text.
		endStyled = manualStyles && (!pli || pli->UseContainerLexing()) ? originalEndStyled : 0;
		for (const auto &weak : snapshotObservers)
			if (const auto snapshot = weak.lock()) snapshot->Invalidate();
		NotifyTransactionAborted();
		publication = {};
		--enteredModification;
		throw;
	}
	publication = {};
	// Completing peer input notifications can synchronously call the host.
	// Keep the watcher list stable until every view has finished.
	NotifyGroupCompleted();
	--enteredModification;
}

// Only for an unpublished candidate whose exact ASCII substitutions preserve
// every newline and UTF-16 boundary. No source storage is shared. The caller
// must fill the complete output before preparing history or publishing it.
char *Document::AllocateIndexedReplacement(Document &replacement) const {
	const auto length = LengthNoExcept();
	if (!cb.IsReadLeaseActive() || dbcsCodePage != CpUtf8 || cb.GetLineEndTypes() != LineEndType::Default ||
		LineCharacterIndex() != LineCharacterIndexType::Utf16 || replacement.LineCharacterIndex() != LineCharacterIndexType::Utf16 ||
		replacement.IsLarge() != IsLarge() || replacement.LengthNoExcept() || replacement.cb.IsCollectingUndo() ||
		!length || static_cast<size_t>(length) > replacement.TextCapacity())
		return nullptr;
	replacement.cb.CopyReplacementIndexes(cb);
	replacement.decorations->InsertSpace(0, length);
	if (replacement.cb.hasStyles)
		replacement.cb.style.InsertValue(0, length, 0);
	return replacement.cb.substance.ClaimForOverwrite(length);
}

void Document::PrepareLeasedReplacement(Document &replacement, const std::function<void()> &check, const ReplacementBounds *bounds) const {
	// The caller owns an exclusive lease freezing text and undo metadata.
	// A change log can retain markers even after the undo stack was cleared.
	// Replaying the cloned stack cannot recover those markers. Reject batch
	// publication before the swap rather than silently disabling tracking.
	if (enteredModification || cb.UndoSequenceDepth() || cb.changeHistory) throw Failure(Status::Failure);
	replacement.cb.PrepareWholeDocumentUndo(cb, check, 0, bounds);
	replacement.cb.SetReadOnly(false);
}

void Document::SwapPreparedContents(Document &replacement) noexcept {
	cb.SwapContents(replacement.cb);
	cb.SetPerLine(this);
	replacement.cb.SetPerLine(&replacement);
	for (size_t i = 0; i < ldSize; ++i) perLineData[i].swap(replacement.perLineData[i]);
	decorations.swap(replacement.decorations);
	std::swap(endStyled, replacement.endStyled);
	std::swap(styleClock, replacement.styleClock);
}

void Document::SetStyleStorage(bool enabled, bool optional) {
	if (cb.SetStyleStorage(enabled, optional)) {
		endStyled = 0;
		++styleClock;
	}
}

void Document::ReplaceWithPreparedDocument(Document &replacement, const char *preparedPreviousText, const DocWatcher *owner,
	const ReplacementBounds *bounds) {
	const auto previousLength = LengthNoExcept();
	const auto previousLines = LinesTotal();
	const auto finalLength = replacement.LengthNoExcept();
	const auto finalLines = replacement.LinesTotal();
	const char *previousText = preparedPreviousText ? preparedPreviousText : cb.RangePointer(0, previousLength);
	const char *finalText = replacement.cb.RangePointer(0, finalLength);
	bool published = false;
	atomicReplacement = true;
	const int branch = cb.UndoCurrent();
	const bool truncate = cb.CanRedo() && replacement.cb.UndoCurrent() > branch;
	publication = {branch, owner, bounds};
	++enteredModification;
	try {
		if (previousLength)
			NotifyModified(DocModification(ModificationFlags::BeforeDelete | ModificationFlags::User,
				0, previousLength, 0, previousText));
		if (finalLength)
			NotifyModified(DocModification(ModificationFlags::BeforeInsert | ModificationFlags::User,
				0, finalLength, 0, finalText));
		SwapPreparedContents(replacement);
		published = true;
		// Existing watchers receive normal notifications with owned, counted
		// byte ranges, while the actual text publication is one no-throw swap.
		if (previousLength)
			NotifyModified(DocModification(ModificationFlags::DeleteText | ModificationFlags::User |
				ModificationFlags::StartAction, 0, previousLength, 1 - previousLines, previousText));
		if (finalLength)
			NotifyModified(DocModification(ModificationFlags::InsertText | ModificationFlags::User,
				0, finalLength, finalLines - 1, finalText));
		NotifySavePoint(IsSavePoint());
		// Detached views retain selection history but receive no group completion.
		// Keep their redo entries intact until all publication callbacks succeed.
		if (truncate) TruncateUndoComments(branch);
	} catch (...) {
		if (published) SwapPreparedContents(replacement);
		for (const auto &weak : snapshotObservers) {
			if (const auto snapshot = weak.lock()) snapshot->Invalidate();
		}
		NotifyTransactionAborted();
		publication = {};
		atomicReplacement = false;
		--enteredModification;
		throw;
	}
	publication = {};
	atomicReplacement = false;
	// Completing peer input notifications can synchronously call the host.
	// Keep the watcher list stable until every view has finished.
	NotifyGroupCompleted();
	--enteredModification;
}

void Document::ReserveLines(Sci::Line line, Sci::Line lines) {
	for (const auto &pl : perLineData) {
		if (pl) pl->ReserveLines(line, lines);
	}
}

void Document::InsertLine(Sci::Line line) {
	for (const std::unique_ptr<PerLine> &pl : perLineData) {
		if (pl)
			pl->InsertLine(line);
	}
}

void Document::InsertLines(Sci::Line line, Sci::Line lines) {
	for (const auto &pl : perLineData) {
		if (pl)
			pl->InsertLines(line, lines);
	}
}

void Document::RemoveLine(Sci::Line line) {
	for (const std::unique_ptr<PerLine> &pl : perLineData) {
		if (pl)
			pl->RemoveLine(line);
	}
}

LineMarkers *Document::Markers() const noexcept {
	return static_cast<LineMarkers *>(perLineData[ldMarkers].get());
}

LineLevels *Document::Levels() const noexcept {
	return static_cast<LineLevels *>(perLineData[ldLevels].get());
}

LineState *Document::States() const noexcept {
	return static_cast<LineState *>(perLineData[ldState].get());
}

LineAnnotation *Document::Margins() const noexcept {
	return static_cast<LineAnnotation *>(perLineData[ldMargin].get());
}

LineAnnotation *Document::Annotations() const noexcept {
	return static_cast<LineAnnotation *>(perLineData[ldAnnotation].get());
}

LineAnnotation *Document::EOLAnnotations() const noexcept {
	return static_cast<LineAnnotation *>(perLineData[ldEOLAnnotation].get());
}

LineEndType Document::LineEndTypesSupported() const {
	if ((CpUtf8 == dbcsCodePage) && pli)
		return pli->LineEndTypesSupported();
	return LineEndType::Default;
}

bool Document::SetDBCSCodePage(int dbcsCodePage_) {
	if (cb.IsReadLeaseActive()) return false;
	if (dbcsCodePage != dbcsCodePage_) {
		dbcsCodePage = dbcsCodePage_;
		SetCaseFolder(nullptr);
		cb.SetLineEndTypes(lineEndBitSet & LineEndTypesSupported());
		cb.SetUTF8Substance(CpUtf8 == dbcsCodePage);
		ModifiedAt(0);	// Need to restyle whole document
		return true;
	}
	return false;
}

bool Document::SetLineEndTypesAllowed(LineEndType lineEndBitSet_) {
	if (cb.IsReadLeaseActive()) return false;
	if (lineEndBitSet != lineEndBitSet_) {
		lineEndBitSet = lineEndBitSet_;
		const LineEndType lineEndBitSetActive = lineEndBitSet & LineEndTypesSupported();
		if (lineEndBitSetActive != cb.GetLineEndTypes()) {
			ModifiedAt(0);
			cb.SetLineEndTypes(lineEndBitSetActive);
			return true;
		}
	}
	return false;
}

void Document::SetSavePoint() {
	if (cb.IsReadLeaseActive()) return;
	cb.SetSavePoint();
	NotifySavePoint(true);
}

namespace {
struct ModificationScope {
	int &depth;
	explicit ModificationScope(int &depth_) noexcept : depth(depth_) { ++depth; }
	~ModificationScope() noexcept { --depth; }
};
}

void Document::TentativeUndo() {
	if (cb.IsReadLeaseActive()) return;
	if (!TentativeActive())
		return;
	CheckReadOnly();
	if (enteredModification == 0) {
		ModificationScope modifying(enteredModification);
		if (!cb.IsReadOnly()) {
			const bool startSavePoint = cb.IsSavePoint();
			bool multiLine = false;
			const int steps = cb.TentativeSteps();
			// CoreText has already retired the composition. If rollback
			// fails, keep its edits undoable without blocking read leases.
			struct EndTentative {
				CellBuffer &buffer;
				int initialSteps;
				~EndTentative() noexcept {
					// Even a partial rollback must discard the cancelled redo tail.
					if (!initialSteps || buffer.TentativeSteps() < initialSteps) buffer.TentativeCommit();
					else buffer.SetUndoTentative(-1);
				}
			} endTentative{cb, steps};
			const auto storage = cb.ReserveReplay(false, steps);
			//Platform::DebugPrintf("Steps=%d\n", steps);
			for (int step = 0; step < steps; step++) {
				const Sci::Line prevLinesTotal = LinesTotal();
				const Action action = cb.GetUndoStep();
				if (action.at == ActionType::remove) {
					NotifyModified(DocModification(
									ModificationFlags::BeforeInsert | ModificationFlags::Undo, action));
				} else if (action.at == ActionType::container) {
					DocModification dm(ModificationFlags::Container | ModificationFlags::Undo);
					dm.token = action.position;
					NotifyModified(dm);
				} else {
					NotifyModified(DocModification(
									ModificationFlags::BeforeDelete | ModificationFlags::Undo, action));
				}
				cb.PerformUndoStep(storage.ForStep(step));
				if (action.at != ActionType::container) {
					ModifiedAt(action.position);
				}

				ModificationFlags modFlags = ModificationFlags::Undo;
				// With undo, an insertion action becomes a deletion notification
				if (action.at == ActionType::remove) {
					modFlags |= ModificationFlags::InsertText;
				} else if (action.at == ActionType::insert) {
					modFlags |= ModificationFlags::DeleteText;
				}
				if (steps > 1)
					modFlags |= ModificationFlags::MultiStepUndoRedo;
				const Sci::Line linesAdded = LinesTotal() - prevLinesTotal;
				if (linesAdded != 0)
					multiLine = true;
				if (step == steps - 1) {
					modFlags |= ModificationFlags::LastStepInUndoRedo;
					if (multiLine)
						modFlags |= ModificationFlags::MultilineUndoRedo;
				}
				NotifyModified(DocModification(modFlags, action.position, action.lenData,
											   linesAdded, action.data));
			}

			const bool endSavePoint = cb.IsSavePoint();
			if (startSavePoint != endSavePoint)
				NotifySavePoint(endSavePoint);
		}
	}
}

int Document::UndoActions() const noexcept {
	return cb.UndoActions();
}

void Document::SetUndoSavePoint(int action) noexcept {
	cb.SetUndoSavePoint(action);
}

int Document::UndoSavePoint() const noexcept {
	return cb.UndoSavePoint();
}

void Document::SetUndoDetach(int action) noexcept {
	cb.SetUndoDetach(action);
}

int Document::UndoDetach() const noexcept {
	return cb.UndoDetach();
}

void Document::SetUndoTentative(int action) noexcept {
	cb.SetUndoTentative(action);
}

int Document::UndoTentative() const noexcept {
	return cb.UndoTentative();
}

void Document::SetUndoCurrent(int action) {
	cb.SetUndoCurrent(action);
}

int Document::UndoCurrent() const noexcept {
	return cb.UndoCurrent();
}

void Document::ReplaceUndoHistory(std::unique_ptr<UndoHistory> history, bool collectUndo) {
	cb.ReplaceUndoHistory(std::move(history), collectUndo);
}

int Document::UndoActionType(int action) const noexcept {
	return cb.UndoActionType(action);
}

Sci::Position Document::UndoActionPosition(int action) const noexcept {
	return cb.UndoActionPosition(action);
}

size_t Document::UndoActionLength(int action) const noexcept {
	return static_cast<size_t>(cb.uh->Length(action));
}

const JoinedLines *Document::UndoJoinPair(int action) const noexcept {
	const auto &batch = cb.uh->JoinAt(action);
	if (!batch || batch->breaks.empty() || cb.uh->JoinAt(action + 1) != batch ||
		UndoActionPosition(action) != UndoActionPosition(action + 1) ||
		UndoActionType(action) != (static_cast<int>(ActionType::remove) | 0x100) ||
		(UndoActionType(action + 1) & ~0x100) != static_cast<int>(ActionType::insert))
		return nullptr;
	return batch.get();
}

std::string_view Document::UndoActionText(int action) const noexcept {
	return cb.UndoActionText(action);
}

void Document::PushUndoActionType(int type, Sci::Position position) {
	cb.PushUndoActionType(type, position);
}

void Document::ChangeLastUndoActionText(size_t length, const char *text) {
	cb.ChangeLastUndoActionText(length, text);
}

int Document::GetMark(Sci::Line line, bool includeChangeHistory) const {
	int marksHistory = 0;
	if (includeChangeHistory && (line < LinesTotal())) {
		int marksEdition = 0;

		const Sci::Position start = LineStart(line);
		const Sci::Position lineNext = LineStart(line + 1);
		for (Sci::Position position = start; position < lineNext;) {
			const int edition = EditionAt(position);
			if (edition) {
				marksEdition |= 1 << (edition-1);
			}
			position = EditionEndRun(position);
		}
		const Sci::Position lineEnd = LineEnd(line);
		for (Sci::Position position = start; position <= lineEnd;) {
			marksEdition |= EditionDeletesAt(position);
			position = EditionNextDelete(position);
		}

		/* Bits: RevertedToOrigin, Saved, Modified, RevertedToModified */
		constexpr unsigned int editionShift = static_cast<unsigned int>(MarkerOutline::HistoryRevertedToOrigin);
		marksHistory = marksEdition << editionShift;
	}

	return marksHistory | Markers()->MarkValue(line);
}

Sci::Line Document::MarkerNext(Sci::Line lineStart, int mask) const noexcept {
	return Markers()->MarkerNext(lineStart, mask);
}

int Document::AddMark(Sci::Line line, int markerNum) {
	if (line >= 0 && line < LinesTotal()) {
		const int prev = Markers()->AddMark(line, markerNum, LinesTotal());
		const DocModification mh(ModificationFlags::ChangeMarker, LineStart(line), 0, 0, nullptr, line);
		NotifyModified(mh);
		return prev;
	}
	return -1;
}

void Document::AddMarkSet(Sci::Line line, int valueSet) {
	if (line < 0 || line >= LinesTotal()) {
		return;
	}
	unsigned int m = valueSet;
	for (int i = 0; m; i++, m >>= 1) {
		if (m & 1)
			Markers()->AddMark(line, i, LinesTotal());
	}
	const DocModification mh(ModificationFlags::ChangeMarker, LineStart(line), 0, 0, nullptr, line);
	NotifyModified(mh);
}

void Document::DeleteMark(Sci::Line line, int markerNum) {
	Markers()->DeleteMark(line, markerNum, false);
	const DocModification mh(ModificationFlags::ChangeMarker, LineStart(line), 0, 0, nullptr, line);
	NotifyModified(mh);
}

void Document::DeleteMarkFromHandle(int markerHandle) {
	Markers()->DeleteMarkFromHandle(markerHandle);
	DocModification mh(ModificationFlags::ChangeMarker);
	mh.line = -1;
	NotifyModified(mh);
}

void Document::DeleteAllMarks(int markerNum) {
	bool someChanges = false;
	for (Sci::Line line = 0; line < LinesTotal(); line++) {
		if (Markers()->DeleteMark(line, markerNum, true))
			someChanges = true;
	}
	if (someChanges) {
		DocModification mh(ModificationFlags::ChangeMarker);
		mh.line = -1;
		NotifyModified(mh);
	}
}

Sci::Line Document::LineFromHandle(int markerHandle) const noexcept {
	return Markers()->LineFromHandle(markerHandle);
}

int Document::MarkerNumberFromLine(Sci::Line line, int which) const noexcept {
	return Markers()->NumberFromLine(line, which);
}

int Document::MarkerHandleFromLine(Sci::Line line, int which) const noexcept {
	return Markers()->HandleFromLine(line, which);
}

Sci_Position SCI_METHOD Document::LineStart(Sci_Position line) const {
	return cb.LineStart(line);
}

Sci::Position Document::LineLength(Sci::Line line) const noexcept {
	return cb.LineStart(line + 1) - cb.LineStart(line);
}

bool Document::IsLineStartPosition(Sci::Position position) const noexcept {
	return LineStartPosition(position) == position;
}

Sci_Position SCI_METHOD Document::LineEnd(Sci_Position line) const {
	return cb.LineEnd(line);
}

int SCI_METHOD Document::DEVersion() const noexcept {
	return deRelease0;
}

void SCI_METHOD Document::SetErrorStatus(int status) {
	// Tell the watchers an error has occurred.
	ForEachWatcher([&](WatcherWithUserData watcher) {
		watcher.watcher->NotifyErrorOccurred(this, watcher.userData, static_cast<Status>(status));
	});
}

void Document::CheckPosition(Sci::Position pos) const {
	PLATFORM_ASSERT((pos >= 0) && (pos <= LengthNoExcept()));
	if ((pos < 0) || (pos > LengthNoExcept())) {
		throw Failure(Status::OutsideDocument);
	}
}

Sci_Position SCI_METHOD Document::LineFromPosition(Sci_Position pos) const {
	return cb.LineFromPosition(pos);
}

Sci::Line Document::SciLineFromPosition(Sci::Position pos) const noexcept {
	// Avoids casting in callers for this very common function
	return cb.LineFromPosition(pos);
}

Sci::Position Document::LineStartPosition(Sci::Position position) const noexcept {
	return cb.LineStart(cb.LineFromPosition(position));
}

Sci::Position Document::LineEndPosition(Sci::Position position) const noexcept {
	return cb.LineEnd(cb.LineFromPosition(position));
}

bool Document::IsLineEndPosition(Sci::Position position) const noexcept {
	return LineEndPosition(position) == position;
}

bool Document::IsPositionInLineEnd(Sci::Position position) const noexcept {
	return position >= LineEndPosition(position);
}

Sci::Position Document::VCHomePosition(Sci::Position position) const {
	const Sci::Line line = SciLineFromPosition(position);
	const Sci::Position startPosition = LineStart(line);
	const Sci::Position endLine = LineEnd(line);
	Sci::Position startText = startPosition;
	while (startText < endLine && IsSpaceOrTab(cb.CharAt(startText)))
		startText++;
	if (position == startText)
		return startPosition;
	return startText;
}

Sci::Position Document::IndexLineStart(Sci::Line line, LineCharacterIndexType lineCharacterIndex) const noexcept {
	return cb.IndexLineStart(line, lineCharacterIndex);
}

Sci::Line Document::LineFromPositionIndex(Sci::Position pos, LineCharacterIndexType lineCharacterIndex) const noexcept {
	return cb.LineFromPositionIndex(pos, lineCharacterIndex);
}

Sci::Line Document::LineFromPositionAfter(Sci::Line line, Sci::Position length) const noexcept {
	const Sci::Position posAfter = cb.LineStart(line) + length;
	if (posAfter >= LengthNoExcept()) {
		return LinesTotal();
	}
	const Sci::Line lineAfter = SciLineFromPosition(posAfter);
	if (lineAfter > line) {
		return lineAfter;
	}
	// Want to make some progress so return next line
	return lineAfter + 1;
}

int SCI_METHOD Document::SetLevel(Sci_Position line, int level) {
	const int prev = Levels()->SetLevel(line, level, LinesTotal());
	if (prev != level) {
		DocModification mh(ModificationFlags::ChangeFold | ModificationFlags::ChangeMarker,
		                   LineStart(line), 0, 0, nullptr, line);
		mh.foldLevelNow = static_cast<FoldLevel>(level);
		mh.foldLevelPrev = static_cast<FoldLevel>(prev);
		NotifyModified(mh);
	}
	return prev;
}

int SCI_METHOD Document::GetLevel(Sci_Position line) const {
	return Levels()->GetLevel(line);
}

FoldLevel Document::GetFoldLevel(Sci_Position line) const noexcept {
	return Levels()->GetFoldLevel(line);
}

void Document::ClearLevels() {
	Levels()->ClearLevels();
}

namespace {

constexpr bool IsSubordinate(FoldLevel levelStart, FoldLevel levelTry) noexcept {
	if (LevelIsWhitespace(levelTry))
		return true;
	return LevelNumber(levelStart) < LevelNumber(levelTry);
}

using CharBytes = std::array<unsigned char, UTF8MaxBytes>;

}

Sci::Line Document::GetLastChild(Sci::Line lineParent, std::optional<FoldLevel> level, Sci::Line lastLine) {
	const FoldLevel levelStart = LevelNumberPart(level ? *level : GetFoldLevel(lineParent));
	const Sci::Line maxLine = LinesTotal() - 1;
	const Sci::Line lookLastLine = (lastLine != -1) ? std::min(maxLine, lastLine) : maxLine;
	Sci::Line lineMaxSubord = lineParent;

	// A fold start is commonly closely followed by its last child, but it could be a long distance,
	// perhaps the end of the file. This may be caused by an unbalanced fold start.
	// To reduce lexer/folder overhead use progressively larger blocks of lines.
	// First 10 grow by 1 then geometric 1.2x growth.
	Sci::Line linesToStyle = 1;
	constexpr Sci::Line growthFraction = 5;

	while (lineMaxSubord < maxLine) {
		const Sci::Position posNeedStyle = LineStart(lineMaxSubord + 2);
		if (posNeedStyle > GetEndStyled()) {
			EnsureStyledTo(LineStart(lineMaxSubord + linesToStyle + 1));
			linesToStyle += std::max<Sci::Line>(1, linesToStyle / growthFraction);
		}
		if (!IsSubordinate(levelStart, GetFoldLevel(lineMaxSubord + 1)))
			break;
		if ((lineMaxSubord >= lookLastLine) && !LevelIsWhitespace(GetFoldLevel(lineMaxSubord)))
			break;
		lineMaxSubord++;
	}
	if (lineMaxSubord > lineParent) {
		if (levelStart > LevelNumberPart(GetFoldLevel(lineMaxSubord + 1))) {
			// Have chewed up some whitespace that belongs to a parent so seek back
			if (LevelIsWhitespace(GetFoldLevel(lineMaxSubord))) {
				lineMaxSubord--;
			}
		}
	}
	return lineMaxSubord;
}

Sci::Line Document::GetFoldParent(Sci::Line line) const noexcept {
	return Levels()->GetFoldParent(line);
}

void Document::GetHighlightDelimiters(HighlightDelimiter &highlightDelimiter, Sci::Line line, Sci::Line lastLine) {
	const FoldLevel level = GetFoldLevel(line);
	const Sci::Line lookLastLine = std::max(line, lastLine) + 1;

	Sci::Line lookLine = line;
	FoldLevel lookLineLevel = level;
	FoldLevel lookLineLevelNum = LevelNumberPart(lookLineLevel);
	while ((lookLine > 0) && (LevelIsWhitespace(lookLineLevel) ||
		(LevelIsHeader(lookLineLevel) && (lookLineLevelNum >= LevelNumberPart(GetFoldLevel(lookLine + 1)))))) {
		lookLineLevel = GetFoldLevel(--lookLine);
		lookLineLevelNum = LevelNumberPart(lookLineLevel);
	}

	Sci::Line beginFoldBlock = LevelIsHeader(lookLineLevel) ? lookLine : GetFoldParent(lookLine);
	if (beginFoldBlock == -1) {
		highlightDelimiter.Clear();
		return;
	}

	Sci::Line endFoldBlock = GetLastChild(beginFoldBlock, {}, lookLastLine);
	Sci::Line firstChangeableLineBefore = -1;
	if (endFoldBlock < line) {
		lookLine = beginFoldBlock - 1;
		lookLineLevel = GetFoldLevel(lookLine);
		lookLineLevelNum = LevelNumberPart(lookLineLevel);
		while ((lookLine >= 0) && (lookLineLevelNum >= FoldLevel::Base)) {
			if (LevelIsHeader(lookLineLevel)) {
				if (GetLastChild(lookLine, {}, lookLastLine) == line) {
					beginFoldBlock = lookLine;
					endFoldBlock = line;
					firstChangeableLineBefore = line - 1;
				}
			}
			if ((lookLine > 0) && (lookLineLevelNum == FoldLevel::Base) && (LevelNumberPart(GetFoldLevel(lookLine - 1)) > lookLineLevelNum))
				break;
			lookLineLevel = GetFoldLevel(--lookLine);
			lookLineLevelNum = LevelNumberPart(lookLineLevel);
		}
	}
	if (firstChangeableLineBefore == -1) {
		for (lookLine = line - 1, lookLineLevel = GetFoldLevel(lookLine), lookLineLevelNum = LevelNumberPart(lookLineLevel);
			lookLine >= beginFoldBlock;
			lookLineLevel = GetFoldLevel(--lookLine), lookLineLevelNum = LevelNumberPart(lookLineLevel)) {
			if (LevelIsWhitespace(lookLineLevel) || (lookLineLevelNum > LevelNumberPart(level))) {
				firstChangeableLineBefore = lookLine;
				break;
			}
		}
	}
	if (firstChangeableLineBefore == -1)
		firstChangeableLineBefore = beginFoldBlock - 1;

	Sci::Line firstChangeableLineAfter = -1;
	for (lookLine = line + 1, lookLineLevel = GetFoldLevel(lookLine), lookLineLevelNum = LevelNumberPart(lookLineLevel);
		lookLine <= endFoldBlock;
		lookLineLevel = GetFoldLevel(++lookLine), lookLineLevelNum = LevelNumberPart(lookLineLevel)) {
		if (LevelIsHeader(lookLineLevel) && (lookLineLevelNum < LevelNumberPart(GetFoldLevel(lookLine + 1)))) {
			firstChangeableLineAfter = lookLine;
			break;
		}
	}
	if (firstChangeableLineAfter == -1)
		firstChangeableLineAfter = endFoldBlock + 1;

	highlightDelimiter.Set(beginFoldBlock, endFoldBlock, firstChangeableLineBefore, firstChangeableLineAfter);
}

Sci::Position Document::ClampPositionIntoDocument(Sci::Position pos) const noexcept {
	return std::clamp<Sci::Position>(pos, 0, LengthNoExcept());
}

bool Document::IsCrLf(Sci::Position pos) const noexcept {
	if (pos < 0)
		return false;
	if (pos >= (LengthNoExcept() - 1))
		return false;
	return (cb.CharAt(pos) == '\r') && (cb.CharAt(pos + 1) == '\n');
}

int Document::LenChar(Sci::Position pos) const noexcept {
	if (pos < 0 || pos >= LengthNoExcept()) {
		// Returning 1 instead of 0 to defend against hanging with a loop that goes (or starts) out of bounds.
		return 1;
	}
	if (IsCrLf(pos)) {
		return 2;
	}

	const unsigned char leadByte = cb.UCharAt(pos);
	if (!dbcsCodePage || UTF8IsAscii(leadByte)) {
		// Common case: ASCII character
		return 1;
	}
	if (CpUtf8 == dbcsCodePage) {
		const int widthCharBytes = UTF8BytesOfLead[leadByte];
		CharBytes charBytes { leadByte };
		for (int b = 1; b < widthCharBytes; b++) {
			charBytes[b] = cb.UCharAt(pos + b);
		}
		const int utf8status = UTF8Classify(charBytes.data(), widthCharBytes);
		if (utf8status & UTF8MaskInvalid) {
			// Treat as invalid and use up just one byte
			return 1;
		}
		return utf8status & UTF8MaskWidth;
	}
	if (IsDBCSLeadByteNoExcept(leadByte) && IsDBCSTrailByteNoExcept(cb.CharAt(pos + 1))) {
		return 2;
	}
	return 1;
}

bool Document::InGoodUTF8(Sci::Position pos, Sci::Position &start, Sci::Position &end) const noexcept {
	Sci::Position trail = pos;
	while ((trail>0) && (pos-trail < UTF8MaxBytes) && UTF8IsTrailByte(cb.UCharAt(trail-1)))
		trail--;
	start = (trail > 0) ? trail-1 : trail;

	const unsigned char leadByte = cb.UCharAt(start);
	const int widthCharBytes = UTF8BytesOfLead[leadByte];
	if (widthCharBytes == 1) {
		return false;
	}
	const int trailBytes = widthCharBytes - 1;
	const Sci::Position len = pos - start;
	if (len > trailBytes)
		// pos too far from lead
		return false;
	CharBytes charBytes { leadByte };
	for (Sci::Position b=1; b<widthCharBytes && ((start+b) < cb.Length()); b++)
		charBytes[b] = cb.CharAt(start+b);
	const int utf8status = UTF8Classify(charBytes.data(), widthCharBytes);
	if (utf8status & UTF8MaskInvalid)
		return false;
	end = start + widthCharBytes;
	return true;
}

// Normalise a position so that it is not part way through a multi-byte character.
// This can occur in two situations -
// When lines are terminated with \r\n pairs which should be treated as one character.
// When displaying DBCS text such as Japanese.
// If moving, move the position in the indicated direction.
Sci::Position Document::MovePositionOutsideChar(Sci::Position pos, Sci::Position moveDir, bool checkLineEnd) const noexcept {
	//Platform::DebugPrintf("NoCRLF %d %d\n", pos, moveDir);
	// If out of range, just return minimum/maximum value.
	if (pos <= 0)
		return 0;
	if (pos >= LengthNoExcept())
		return LengthNoExcept();

	// PLATFORM_ASSERT(pos > 0 && pos < LengthNoExcept());
	if (checkLineEnd && IsCrLf(pos - 1)) {
		if (moveDir > 0)
			return pos + 1;
		return pos - 1;
	}

	if (dbcsCodePage) {
		if (CpUtf8 == dbcsCodePage) {
			const unsigned char ch = cb.UCharAt(pos);
			// If ch is not a trail byte then pos is valid intercharacter position
			if (UTF8IsTrailByte(ch)) {
				Sci::Position startUTF = pos;
				Sci::Position endUTF = pos;
				if (InGoodUTF8(pos, startUTF, endUTF)) {
					// ch is a trail byte within a UTF-8 character
					if (moveDir > 0)
						pos = endUTF;
					else
						pos = startUTF;
				}
				// Else invalid UTF-8 so return position of isolated trail byte
			}
		} else {
			// Step back until a non-lead-byte is found.
			Sci::Position posCheck = pos;
			while ((posCheck > 0) && IsDBCSLeadByteNoExcept(cb.CharAt(posCheck-1)))
				posCheck--;

			// Check from known start of character.
			while (posCheck < pos) {
				const int mbsize = IsDBCSDualByteAt(posCheck) ? 2 : 1;
				if (posCheck + mbsize == pos) {
					return pos;
				}
				if (posCheck + mbsize > pos) {
					if (moveDir > 0) {
						return posCheck + mbsize;
					}
					return posCheck;
				}
				posCheck += mbsize;
			}
		}
	}

	return pos;
}

// NextPosition moves between valid positions - it can not handle a position in the middle of a
// multi-byte character. It is used to iterate through text more efficiently than MovePositionOutsideChar.
// A \r\n pair is treated as two characters.
Sci::Position Document::NextPosition(Sci::Position pos, int moveDir) const noexcept {
	// If out of range, just return minimum/maximum value.
	const int increment = (moveDir > 0) ? 1 : -1;
	if (pos + increment <= 0)
		return 0;
	const Sci::Position length = LengthNoExcept();
	if (pos + increment >= length)
		return length;

	if (dbcsCodePage) {
		if (CpUtf8 == dbcsCodePage) {
			if (increment == 1) {
				// Simple forward movement case so can avoid some checks
				const unsigned char leadByte = cb.UCharAt(pos);
				if (UTF8IsAscii(leadByte)) {
					// Single byte character or invalid
					pos++;
				} else {
					const int widthCharBytes = UTF8BytesOfLead[leadByte];
					CharBytes charBytes { leadByte };
					for (int b=1; b<widthCharBytes; b++)
						charBytes[b] = cb.CharAt(pos+b);
					const int utf8status = UTF8Classify(charBytes.data(), widthCharBytes);
					if (utf8status & UTF8MaskInvalid)
						pos++;
					else
						pos += utf8status & UTF8MaskWidth;
				}
			} else {
				// Examine byte before position
				pos--;
				const unsigned char ch = cb.UCharAt(pos);
				// If ch is not a trail byte then pos is valid intercharacter position
				if (UTF8IsTrailByte(ch)) {
					// If ch is a trail byte in a valid UTF-8 character then return start of character
					Sci::Position startUTF = pos;
					Sci::Position endUTF = pos;
					if (InGoodUTF8(pos, startUTF, endUTF)) {
						pos = startUTF;
					}
					// Else invalid UTF-8 so return position of isolated trail byte
				}
			}
		} else {
			if (moveDir > 0) {
				const int mbsize = IsDBCSDualByteAt(pos) ? 2 : 1;
				pos = std::min(pos + mbsize, length);
			} else {
				// Reuse the forward partition of the ambiguous lead-byte run.
				// Parity alone fails when a lead (Big5 0x81..0xA0) cannot be a trail.
				return MovePositionOutsideChar(pos - 1, -1, false);
			}
		}
	} else {
		pos += increment;
	}

	return pos;
}

bool Document::NextCharacter(Sci::Position &pos, int moveDir) const noexcept {
	// Returns true if pos changed
	Sci::Position posNext = NextPosition(pos, moveDir);
	if (posNext == pos) {
		return false;
	}
	pos = posNext;
	return true;
}

CharacterExtracted Document::CharacterAfter(Sci::Position position) const noexcept {
	if (position >= LengthNoExcept()) {
		return characterEmpty;
	}
	const unsigned char leadByte = cb.UCharAt(position);
	if (!dbcsCodePage || UTF8IsAscii(leadByte)) {
		// Common case: ASCII character
		return CharacterExtracted(leadByte, 1);
	}
	if (CpUtf8 == dbcsCodePage) {
		const int widthCharBytes = UTF8BytesOfLead[leadByte];
		CharBytes charBytes { leadByte };
		for (int b = 1; b<widthCharBytes; b++)
			charBytes[b] = cb.UCharAt(position + b);
		return CharacterExtracted(charBytes.data(), widthCharBytes);
	}
	if (IsDBCSLeadByteNoExcept(leadByte)) {
		const unsigned char trailByte = cb.UCharAt(position + 1);
		if (IsDBCSTrailByteNoExcept(trailByte)) {
			return CharacterExtracted::DBCS(leadByte, trailByte);
		}
	}
	return CharacterExtracted(leadByte, 1);
}

CharacterExtracted Document::CharacterBefore(Sci::Position position) const noexcept {
	if (position <= 0) {
		return characterEmpty;
	}
	const unsigned char previousByte = cb.UCharAt(position - 1);
	if (0 == dbcsCodePage) {
		return CharacterExtracted(previousByte, 1);
	}
	if (CpUtf8 == dbcsCodePage) {
		if (UTF8IsAscii(previousByte)) {
			return CharacterExtracted(previousByte, 1);
		}
		position--;
		// If previousByte is not a trail byte then its invalid
		if (UTF8IsTrailByte(previousByte)) {
			// If previousByte is a trail byte in a valid UTF-8 character then find start of character
			Sci::Position startUTF = position;
			Sci::Position endUTF = position;
			if (InGoodUTF8(position, startUTF, endUTF)) {
				const Sci::Position widthCharBytes = endUTF - startUTF;
				CharBytes charBytes {};
				for (Sci::Position b = 0; b<widthCharBytes; b++)
					charBytes[b] = cb.UCharAt(startUTF + b);
				return CharacterExtracted(charBytes.data(), widthCharBytes);
			}
			// Else invalid UTF-8 so return position of isolated trail byte
		}
		return characterBadByte;
	}
	// Moving backwards in DBCS is complex so use NextPosition
	const Sci::Position posStartCharacter = NextPosition(position, -1);
	return CharacterAfter(posStartCharacter);
}

// Return -1  on out-of-bounds
Sci_Position SCI_METHOD Document::GetRelativePosition(Sci_Position positionStart, Sci_Position characterOffset) const {
	Sci::Position pos = positionStart;
	if (dbcsCodePage) {
		const int increment = (characterOffset > 0) ? 1 : -1;
		while (characterOffset != 0) {
			const Sci::Position posNext = NextPosition(pos, increment);
			if (posNext == pos)
				return Sci::invalidPosition;
			pos = posNext;
			characterOffset -= increment;
		}
	} else {
		pos = positionStart + characterOffset;
		if ((pos < 0) || (pos > Length()))
			return Sci::invalidPosition;
	}
	return pos;
}

Sci::Position Document::GetRelativePositionUTF16(Sci::Position positionStart, Sci::Position characterOffset) const noexcept {
	Sci::Position pos = positionStart;
	if (dbcsCodePage) {
		const int increment = (characterOffset > 0) ? 1 : -1;
		if (characterOffset && dbcsCodePage == CpUtf8 && pos > 0 && pos < LengthNoExcept()) {
			Sci::Position scalarStart = pos, scalarEnd = pos;
			if (InGoodUTF8(pos, scalarStart, scalarEnd) && scalarEnd - scalarStart == 4 && pos == scalarStart + 2) {
				// Consume the remaining unit of a midpoint returned by this API
				// before using scalar-only NextPosition.
				pos = increment > 0 ? scalarEnd : scalarStart;
				characterOffset -= increment;
			}
		}
		while (characterOffset != 0) {
			const Sci::Position posNext = NextPosition(pos, increment);
			if (posNext == pos)
				return Sci::invalidPosition;
			if (std::abs(pos-posNext) > 3) { // 4 byte character = 2*UTF16.
				if (characterOffset == increment)
					return pos + 2 * increment;
				characterOffset -= increment;
			}
			pos = posNext;
			characterOffset -= increment;
		}
	} else {
		pos = positionStart + characterOffset;
		if ((pos < 0) || (pos > LengthNoExcept()))
			return Sci::invalidPosition;
	}
	return pos;
}

int SCI_METHOD Document::GetCharacterAndWidth(Sci_Position position, Sci_Position *pWidth) const {
	int bytesInCharacter = 1;
	const unsigned char leadByte = cb.UCharAt(position);
	int character = leadByte;
	if (dbcsCodePage && !UTF8IsAscii(leadByte)) {
		if (CpUtf8 == dbcsCodePage) {
			const int widthCharBytes = UTF8BytesOfLead[leadByte];
			CharBytes charBytes { leadByte };
			for (int b=1; b<widthCharBytes; b++)
				charBytes[b] = cb.UCharAt(position+b);
			const int utf8status = UTF8Classify(charBytes.data(), widthCharBytes);
			if (utf8status & UTF8MaskInvalid) {
				// Report as singleton surrogate values which are invalid Unicode
				constexpr int singletonInvalidStart = 0xDC80;
				character = singletonInvalidStart + leadByte;
			} else {
				bytesInCharacter = utf8status & UTF8MaskWidth;
				character = UnicodeFromUTF8(charBytes.data());
			}
		} else {
			if (IsDBCSLeadByteNoExcept(leadByte)) {
				const unsigned char trailByte = cb.UCharAt(position + 1);
				if (IsDBCSTrailByteNoExcept(trailByte)) {
					bytesInCharacter = 2;
					character = (leadByte << CHAR_BIT) | trailByte;
				}
			}
		}
	}
	if (pWidth) {
		*pWidth = bytesInCharacter;
	}
	return character;
}

int SCI_METHOD Document::CodePage() const {
	return dbcsCodePage;
}

bool SCI_METHOD Document::IsDBCSLeadByte(char ch) const {
	// Used by lexers so must match IDocument method exactly
	return IsDBCSLeadByteNoExcept(ch);
}

// Silence 'magic' number use since the set of DBCS lead and trail bytes differ
// between encodings and would require many constant declarations that would just
// obscure the behaviour.

// NOLINTBEGIN(*-magic-numbers)

bool Document::IsDBCSLeadByteNoExcept(char ch) const noexcept {
	// Used inside core Scintilla
	// Byte ranges found in Wikipedia articles with relevant search strings in each case
	const unsigned char uch = ch;
	switch (dbcsCodePage) {
		case 932:
			// Shift_jis
			return ((uch >= 0x81) && (uch <= 0x9F)) ||
				((uch >= 0xE0) && (uch <= 0xFC));
				// Lead bytes F0 to FC may be a Microsoft addition.
		case 936:
			// GBK
			return (uch >= 0x81) && (uch <= 0xFE);
		case 949:
			// Korean Wansung KS C-5601-1987
			return (uch >= 0x81) && (uch <= 0xFE);
		case 950:
			// Big5
			return (uch >= 0x81) && (uch <= 0xFE);
		case 1361:
			// Korean Johab KS C-5601-1992
			return
				((uch >= 0x84) && (uch <= 0xD3)) ||
				((uch >= 0xD8) && (uch <= 0xDE)) ||
				((uch >= 0xE0) && (uch <= 0xF9));
		default:
			break;
	}
	return false;
}

bool Document::IsDBCSTrailByteNoExcept(char ch) const noexcept {
	const unsigned char trail = ch;
	switch (dbcsCodePage) {
	case 932:
		// Shift_jis
		return (trail != 0x7F) &&
			((trail >= 0x40) && (trail <= 0xFC));
	case 936:
		// GBK
		return (trail != 0x7F) &&
			((trail >= 0x40) && (trail <= 0xFE));
	case 949:
		// Korean Wansung KS C-5601-1987
		return
			((trail >= 0x41) && (trail <= 0x5A)) ||
			((trail >= 0x61) && (trail <= 0x7A)) ||
			((trail >= 0x81) && (trail <= 0xFE));
	case 950:
		// Big5
		return
			((trail >= 0x40) && (trail <= 0x7E)) ||
			((trail >= 0xA1) && (trail <= 0xFE));
	case 1361:
		// Korean Johab KS C-5601-1992
		return
			((trail >= 0x31) && (trail <= 0x7E)) ||
			((trail >= 0x81) && (trail <= 0xFE));
	default:
		break;
	}
	return false;
}

unsigned char Document::DBCSMinTrailByte() const noexcept {
	switch (dbcsCodePage) {
	case 932:
		// Shift_jis
		return 0x40;
	case 936:
		// GBK
		return 0x40;
	case 949:
		// Korean Wansung KS C-5601-1987
		return 0x41;
	case 950:
		// Big5
		return 0x40;
	case 1361:
		// Korean Johab KS C-5601-1992
		return 0x31;
	default:
		// UTF-8 or single byte, should not occur as not DBCS
		return 0;
	}
}

// NOLINTEND(*-magic-numbers)

int Document::DBCSDrawBytes(std::string_view text) const noexcept {
	if (text.length() <= 1) {
		return static_cast<int>(text.length());
	}
	if (IsDBCSLeadByteNoExcept(text[0])) {
		return IsDBCSTrailByteNoExcept(text[1]) ? 2 : 1;
	}
	return 1;
}

bool Document::IsDBCSDualByteAt(Sci::Position pos) const noexcept {
	return IsDBCSLeadByteNoExcept(cb.CharAt(pos))
		&& IsDBCSTrailByteNoExcept(cb.CharAt(pos + 1));
}

namespace {

// Remove any extra bytes after the last valid character.
void DiscardEndFragment(std::string_view &text) noexcept {
	if (!text.empty()) {
		if (UTF8IsFirstByte(text.back())) {
			// Ending with start of character byte is invalid
			text.remove_suffix(1);
		} else if (UTF8IsTrailByte(text.back())) {
			// go back to the start of last character.
			// Only an incomplete UTF-8 scalar can be carried into the
			// next window. A malformed run of trail bytes may fill
			// the whole window, and must still make forward progress.
			const size_t maxTrail = std::min<size_t>(UTF8MaxBytes, text.length());
			size_t trail = 1;
			while (trail < maxTrail && UTF8IsTrailByte(text[text.length() - trail])) {
				trail++;
			}
			const std::string_view endPortion = text.substr(text.length() - trail);
			if (UTF8IsFirstByte(endPortion.front()) && UTF8BytesOfLead[static_cast<unsigned char>(endPortion.front())] > trail) {
				text.remove_suffix(trail);
			}
		}
	}
}

constexpr bool IsBaseOfGrapheme(CharacterCategory cc) {
	switch (cc) {
		// \p{L}\p{N}\p{P}\p{Sm}\p{Sc}\p{So}\p{Zs}
	case ccLu:
	case ccLl:
	case ccLt:
	case ccLm:
	case ccLo:
	case ccNd:
	case ccNl:
	case ccNo:
	case ccPc:
	case ccPd:
	case ccPs:
	case ccPe:
	case ccPi:
	case ccPf:
	case ccPo:
	case ccSm:
	case ccSc:
	case ccSo:
	case ccZs:
		// Control
	case ccCc:
	case ccCs:
	case ccCo:
		return true;
	default:
		// ccMn, ccMc, ccMe,
		// ccSk,
		// ccZl, ccZp,
		// ccCf, ccCn
		return false;
	}
}

CharacterExtracted LastCharacter(std::string_view text) noexcept {
	if (text.empty())
		return characterEmpty;
	const size_t length = text.length();
	size_t trail = length;
	while ((trail > 0) && (length - trail < UTF8MaxBytes) && UTF8IsTrailByte(text[trail - 1]))
		trail--;
	const size_t start = (trail > 0) ? trail - 1 : trail;
	const int utf8status = UTF8Classify(text.substr(start));
	// UTF8Classify checks the first scalar. A stray trailing byte after
	// that scalar must be consumed separately when walking backwards.
	if ((utf8status & UTF8MaskInvalid) || static_cast<size_t>(utf8status & UTF8MaskWidth) != length - start) {
		return characterBadByte;
	}
	return { static_cast<unsigned int>(UnicodeFromUTF8(text.substr(start))),
		static_cast<unsigned int>(utf8status & UTF8MaskWidth) };
}

constexpr Sci::Position NextTab(Sci::Position pos, Sci::Position tabSize) noexcept {
	return ((pos / tabSize) + 1) * tabSize;
}

std::string CreateIndentation(Sci::Position indent, int tabSize, bool insertSpaces) {
	std::string indentation;
	if (!insertSpaces) {
		while (indent >= tabSize) {
			indentation += '\t';
			indent -= tabSize;
		}
	}
	while (indent > 0) {
		indentation += ' ';
		indent--;
	}
	return indentation;
}

}

bool Scintilla::Internal::DiscardLastCombinedCharacter(std::string_view &text) noexcept {
	// Handle the simple common case where a base character may be followed by
	// accents and similar marks by discarding until start of base character.
	//
	// From Grapheme_Cluster_Boundaries
	// combining character sequence = ccs-base? ccs-extend+
	// ccs-base := [\p{L}\p{N}\p{P}\p{S}\p{Zs}]
	// ccs-extend := [\p{M}\p{Join_Control}]
	// Only emoji skin tones in Sk extend the preceding base. Spacing
	// symbols such as U+00A8 may start a new wrapped row.
	// May break before and after Control which is defined as most of ccC? but not some of ccCf and ccCn
	// so treat ccCc, ccCs, ccCo as base for now.

	std::string_view truncated = text;
	while (!truncated.empty()) {
		// A base near the beginning may own marks filling the entire
		// window. Stop only if removing it would leave no progress.
		const CharacterExtracted ce = LastCharacter(truncated);
		if (!ce.widthBytes || ce.widthBytes >= truncated.size()) return false;
		const CharacterCategory cc = CategoriseCharacter(static_cast<int>(ce.character));
		truncated.remove_suffix(ce.widthBytes);
		// Thai/Lao SARA AM and halfwidth voiced marks are letters in
		// General_Category, but continue a grapheme (SpacingMark or Extend).
		const bool emojiModifier = ce.character >= 0x1F3FB && ce.character <= 0x1F3FF;
		if ((IsBaseOfGrapheme(cc) || (cc == CharacterCategory::ccSk && !emojiModifier)) &&
			ce.character != 0x0E33 && ce.character != 0x0EB3 &&
			ce.character != 0xFF9E && ce.character != 0xFF9F) {
			text = truncated;
			return true;
		}
	}
	// No base character found so just leave as is
	return false;
}

// Short recurring fields can exhaust the 128-segment leading preview
// before it covers the viewport. Keep compact records on normal breaks.
constexpr size_t minimumFieldPeriod = 32;

// All field keys have exactly eight bytes. Read unaligned keys without
// aliasing and compare within the bounded lookahead.
constexpr size_t fieldContext = sizeof(uint64_t);
static size_t FindFieldKey(std::string_view text, size_t key, size_t start) noexcept {
	const auto read = [](const char *ptr) noexcept {
		uint64_t word;
		std::memcpy(&word, ptr, sizeof(word));
		return word;
	};
	if (key > text.size() || text.size() - key < fieldContext) return std::string_view::npos;
	const auto data = text.data();
	const auto target = read(data + key);
	for (size_t j = start; j <= text.size() - sizeof(target); ++j)
		if (read(data + j) == target) return j;
	return std::string_view::npos;
}

static bool FieldDelimiter(char ch) noexcept {
	return ch == ',' || ch == '"' || ch == '}' || ch == ']';
}

// Several counters can each meet the minimum period while collectively
// exhausting the preview budget. Only subdivide records with at most one
// other eligible field between two occurrences, including hexadecimal IDs.
static bool SparseFields(std::string_view text, size_t from, size_t to, bool requireOther) noexcept {
	bool found = false;
	for (size_t j = from + 4; j < to; ++j) {
		if (!FieldDelimiter(text[j]) || !IsADigit(text[j-1], 16) ||
			!IsADigit(text[j-2], 16) || !IsADigit(text[j-3], 16)) continue;
		// Even two fields can dominate a short record. Bound their
		// combined payload, counting the corresponding next field
		// because the current window may begin inside a digit run.
		if (found) return false;
		const auto digitsBefore = [text](size_t end) noexcept {
			size_t start = end;
			while (start && end - start < 8 && IsADigit(text[start-1], 16)) --start;
			return end - start;
		};
		if (to - from <= 64 && 4 * (digitsBefore(j) + digitsBefore(to)) >= to - from) return false;
		found = true;
	}
	return found || !requireOther;
}

// A compact record may instead contain unrelated decimal or hexadecimal
// values. Split them only if the following field repeats nearby and the
// intervening text contains another numeric field. Keep ordinary text,
// isolated pairs and decorated digits on the grapheme-aware path.
static size_t RepeatedFieldBreak(std::string_view text) noexcept {
	constexpr size_t context = fieldContext;
	for (size_t i = 0; i + context < text.size();) {
		if (!IsADigit(text[i], 16)) {
			++i;
			continue;
		}
		const size_t start = i;
		bool decimal = false;
		do {
			decimal |= IsADigit(text[i]);
			++i;
		} while (i < text.size() && IsADigit(text[i], 16));
		// Limit the pair cache optimization to short identifiers. A
		// timestamp or a long decimal value would otherwise create up to
		// eight TextSegments per field, replicated in each paint index.
		if (i + context > text.size() || !FieldDelimiter(text[i]) || i - start > 8 ||
			(start && (i - start < 3 || !decimal)))
			continue;
		if (start && text[start - 1] != ':' && text[start - 1] != '"') {
			// A numeric suffix following a Han ideograph is also common.
			// Do not separate joiners, prepends, or letters from their run.
			const auto previous = LastCharacter(text.substr(0, start)).character;
			if (previous < 0x4E00 || previous > 0x9FFF)
				continue;
		}
		const size_t next = FindFieldKey(text, i, i + context);
		// Constant records already hit the ordinary segment cache. Splitting
		// their fields into digit pairs bloats the paint index and can
		// exhaust the preview's segment budget before filling the viewport.
		const size_t digits = i - start;
		if (next == std::string_view::npos || next - i < minimumFieldPeriod ||
			text.substr(next - digits, digits) == text.substr(start, digits))
			continue;
		if (SparseFields(text, i, next, true))
			return start ? start : std::min<size_t>(2, i);
	}
	return 0;
}

// In compact records with incrementing counters, even a two-digit
// change defeats exact width caching of an entire mixed-script window.
// Only separate a suffix when a nearby field counts up or down by one.
// Both measurement and drawing still shape the exact same byte strings.
static size_t NumericFieldBreak(std::string_view text) noexcept {
	size_t colon = text.find(':', 1);
	while (colon != std::string_view::npos && text[colon - 1] != '"')
		colon = text.find(':', colon + 1);
	if (colon == std::string_view::npos) return 0;

	constexpr size_t context = fieldContext;
	bool hasDigits = false;
	for (size_t i = 0; i < text.size();) {
		if (!IsADigit(text[i])) {
			++i;
			continue;
		}
		hasDigits = true;
		const size_t start = i;
		do {
			++i;
		} while (i < text.size() && IsADigit(text[i]));
		// Require a complete run, never a digit carrying a mark or keycap.
		if (i == text.size() || !FieldDelimiter(text[i]))
			continue;
		// At the start of the next window only the suffix remains.
		// Check its right context instead of blindly splitting any two
		// leading digits in otherwise unrelated data.
		const bool suffix = i == 2 && !start;
		if (!suffix && (i - start < 3 || i < context + 2))
			continue;
		const size_t key = suffix ? i : i - 2 - context;
		const size_t match = FindFieldKey(text, key, i + 2);
		if (match == std::string_view::npos || match - key < minimumFieldPeriod)
			continue;
		const size_t next = suffix ? match - 2 : match + context;
		if (next + 2 >= text.size() || text[next + 2] != text[i] ||
			!IsADigit(text[next]) || !IsADigit(text[next + 1]))
			continue;
		const int delta = 10 * (text[next] - text[i - 2]) + text[next + 1] - text[i - 1];
		// Only opening a new split needs the density check. Closing a
		// leading pair cannot introduce further splits in a dense row.
		if ((delta == 1 || delta == -1) && (suffix || SparseFields(text, i, next + 2, false)))
			return suffix ? i : i - 2;
	}
	// Avoid a second scan of mixed records containing only names or prose.
	return hasDigits ? RepeatedFieldBreak(text) : 0;
}

// GB9b applies before ordinary spaces and regional indicators too.
static bool EndsWithPrepend(std::string_view prefix) noexcept {
	if (prefix.empty() || UTF8IsAscii(prefix.back())) return false;
#ifdef _WIN32
	return u_getIntPropertyValue(LastCharacter(prefix).character, UCHAR_GRAPHEME_CLUSTER_BREAK) == U_GCB_PREPEND;
#else
	return prefix.size() >= 2 && static_cast<unsigned char>(prefix[prefix.size()-2]) == 0xD8 &&
		static_cast<unsigned char>(prefix.back()) >= 0x80 && static_cast<unsigned char>(prefix.back()) <= 0x85;
#endif
}

// Need to break text into segments near end but taking into account the
// encoding to not break inside a UTF-8 or DBCS character and also trying
// to avoid breaking inside a pair of combining characters, or inside
// ligatures.
// TODO: implement grapheme cluster boundaries,
// see https://www.unicode.org/reports/tr29/#Grapheme_Cluster_Boundaries.
//
// The segment length must always be long enough (more than 4 bytes)
// so that there will be at least one whole character to make a segment.
// For UTF-8, text must consist only of valid whole characters.
// In preference order from best to worst:
//   1) Break before or after spaces or controls
//   2) Break at word and punctuation boundary for better kerning and ligature support
//   3) Break before letter in UTF-8 to avoid breaking combining characters
//   4) Break after whole character, this may break combining characters

size_t Scintilla::Internal::SafeSegmentUtf8(std::string_view text) noexcept {
	if (text.size() < 2) return text.size();
	// Short subdivisions can otherwise scan the same lookahead many times.
	// Adding 95 sets bit 7 for ASCII bytes above space without carrying
	// between lanes. Non-ASCII bytes already have that bit set.
	constexpr uint64_t high = 0x8080808080808080ULL;
	size_t scanEnd = text.size();
	uint64_t byteMask = 0;
	while (scanEnd > sizeof(uint64_t)) {
		uint64_t word;
		std::memcpy(&word, text.data() + scanEnd - sizeof(word), sizeof(word));
		if (((word | ((word & ~high) + 0x5F5F5F5F5F5F5F5FULL)) & high) != high)
			break;
		byteMask |= word;
		scanEnd -= sizeof(word);
	}
	while (scanEnd > 1) {
		--scanEnd;
		if (IsBreakSpace(text[scanEnd]) && (text[scanEnd] != ' ' || !EndsWithPrepend(text.substr(0, scanEnd))))
			return scanEnd;
		byteMask |= static_cast<unsigned char>(text[scanEnd]);
	}
	if ((byteMask | static_cast<unsigned char>(text.front())) & high) {
		if (const size_t split = NumericFieldBreak(text)) return split;
	}
	const size_t inputLength = text.size();
	DiscardEndFragment(text);
	if (text.size() < 2) return text.empty() ? inputLength : text.size();
	// Both painting and local hit testing shape each window independently.
	// Keep a joined sequence and paired regional indicators in one window
	// when possible, without scanning beyond this bounded lookahead.
	auto prefix = text;
	if (DiscardLastCombinedCharacter(prefix)) {
		// Hangul composition (GB6-8) and Indic conjuncts can cross a
		// boundary between two bases. Only inspect possible lead bytes.
		const auto joined = [&]() noexcept {
			if (prefix.ends_with("\xE2\x80\x8D")) return true; // ZWJ
			const auto lead = static_cast<unsigned char>(text[prefix.size()]);
			if (EndsWithPrepend(prefix)) return true;
			if ((lead == 0xE0 || lead == 0xE1 || lead == 0xEA || lead == 0xF0) && !UTF8IsAscii(prefix.back())) {
				// A combining mark may follow the virama. Scan back
				// only through marks in this bounded measurement window.
				auto before = prefix;
				while (!before.empty()) {
					const auto previous = LastCharacter(before);
					switch (previous.character) {
					case 0x1039: case 0x17D2: case 0x1B44: // Myanmar, Khmer, Balinese
					case 0x1A60: case 0x1BAB: case 0xA9C0: case 0xAAF6:
					case 0x10A3F: case 0x11133: case 0x113D0: case 0x1193E:
					case 0x11A47: case 0x11A99: case 0x11F42:
					case 0x0D4E: // Malayalam dot reph (Prepend)
					case 0x094D: case 0x09CD: case 0x0A4D: case 0x0ACD:
					case 0x0B4D: case 0x0BCD: case 0x0C4D: case 0x0CCD: case 0x0D4D:
						return true;
					}
					// Extend marks need not be in the same block as the
					// consonants, e.g. an acute accent after a virama.
					const auto category = CategoriseCharacter(previous.character);
					if (previous.character != 0x200D && category != ccMn && category != ccMc && category != ccMe)
						break;
					before.remove_suffix(previous.widthBytes);
				}
				if (lead == 0xE0) return false;
			}
			if (lead != 0xE1 && lead != 0xEA && (lead < 0xEB || lead > 0xED))
				return false;
			const auto right = UnicodeFromUTF8(text.substr(prefix.size()));
			const auto left = LastCharacter(prefix).character;
			const auto l = [](int c) { return (c >= 0x1100 && c <= 0x115F) || (c >= 0xA960 && c <= 0xA97C); };
			const auto v = [](int c) { return (c >= 0x1160 && c <= 0x11A7) || (c >= 0xD7B0 && c <= 0xD7C6); };
			const auto t = [](int c) { return (c >= 0x11A8 && c <= 0x11FF) || (c >= 0xD7CB && c <= 0xD7FB); };
			const auto syllable = [](int c) { return c >= 0xAC00 && c <= 0xD7A3; };
			return (l(left) && (l(right) || v(right) || syllable(right))) ||
				((v(left) || (syllable(left) && (left - 0xAC00) % 28 == 0)) && v(right)) ||
				((v(left) || t(left) || syllable(left)) && t(right));
		};
		while (joined()) {
			if (!DiscardLastCombinedCharacter(prefix)) {
#ifdef _WIN32
				// The conservative joiner checks can run past every
				// real break (for example, Latin letters followed by
				// ZWJ). Keep the final base with its unseen continuation.
				const auto edge = ::WinUIEditor::GraphemeAt({text, {}}, static_cast<int32_t>(text.size()), -1);
				if (edge.start > 0) return static_cast<size_t>(edge.start);
#endif
				return text.size();
			}
		}
		const auto regionalIndicator = [](int ch) noexcept {
			return ch >= 0x1F1E6 && ch <= 0x1F1FF;
		};
		if (static_cast<unsigned char>(text[prefix.size()]) == 0xF0 &&
			regionalIndicator(UnicodeFromUTF8(text.substr(prefix.size())))) {
			constexpr size_t bytes = 4;
			size_t preceding = 0;
			for (size_t end = prefix.size(); end >= bytes &&
				regionalIndicator(UnicodeFromUTF8(prefix.substr(end - bytes, bytes))); end -= bytes)
				++preceding;
			if (preceding & 1) {
				prefix.remove_suffix(bytes);
				// Recheck the new boundary before the pair, not just
				// the original boundary between its two indicators.
				while (EndsWithPrepend(prefix))
					prefix.remove_suffix(LastCharacter(prefix).widthBytes);
				if (prefix.empty()) return text.size();
			}
		}
		return prefix.size();
	}
	// No earlier base remains. DiscardEndFragment already removed
	// any partial scalar. Backing off one more scalar here can split
	// the only complete cluster in the window.
	return text.size();
}

size_t Document::SafeSegment(std::string_view text) const noexcept {
	if (dbcsCodePage == CpUtf8) return SafeSegmentUtf8(text);
	// check space first as most written language use spaces.
	for (std::string_view::iterator it = text.end() - 1; it != text.begin(); --it) {
		if (IsBreakSpace(*it)) {
			return it - text.begin();
		}
	}

	if (!dbcsCodePage) {
		// backward iterate for UTF-8 and single byte encoding to find word and punctuation boundary.
		std::string_view::iterator it = text.end() - 1;
		const bool punctuation = IsPunctuation(*it);
		do {
			--it;
			if (punctuation != IsPunctuation(*it)) {
				return it - text.begin() + 1;
			}
		} while (it != text.begin());

		return text.length() - 1;
	}

	{
		// forward iterate for DBCS to find word and punctuation boundary.
		size_t lastPunctuationBreak = 0;
		size_t lastEncodingAllowedBreak = 0;
		CharacterClass ccPrev = CharacterClass::space;
		for (size_t j = 0; j < text.length();) {
			const unsigned char ch = text[j];
			lastEncodingAllowedBreak = j++;

			CharacterClass cc = CharacterClass::word;
			if (UTF8IsAscii(ch)) {
				if (IsPunctuation(ch)) {
					cc = CharacterClass::punctuation;
				}
			} else {
				j += IsDBCSLeadByteNoExcept(ch);
			}
			if (cc != ccPrev) {
				ccPrev = cc;
				lastPunctuationBreak = lastEncodingAllowedBreak;
			}
		}
		return lastPunctuationBreak ? lastPunctuationBreak : lastEncodingAllowedBreak;
	}
}

EncodingFamily Document::CodePageFamily() const noexcept {
	if (CpUtf8 == dbcsCodePage)
		return EncodingFamily::unicode;
	if (dbcsCodePage)
		return EncodingFamily::dbcs;
	return EncodingFamily::eightBit;
}

void Document::ModifiedAt(Sci::Position pos) noexcept {
	if (endStyled > pos)
		endStyled = pos;
}

void Document::CheckReadOnly() {
	if (cb.IsReadOnly() && enteredReadOnlyCount == 0) {
		enteredReadOnlyCount++;
		NotifyModifyAttempt();
		enteredReadOnlyCount--;
	}
}

void Document::TrimReplacement(std::string_view &text, Range &range) const noexcept {
	while (!text.empty() && !range.Empty() && (text.front() == CharAt(range.start))) {
		text.remove_prefix(1);
		range.start++;
	}
	while (!text.empty() && !range.Empty() && (text.back() == CharAt(range.end-1))) {
		text.remove_suffix(1);
		range.end--;
	}
}

// Document only modified by gateways DeleteChars, InsertString, Undo, Redo, and SetStyleAt.
// SetStyleAt does not change the persistent state of a document

Sci::Position Document::ApplyJoin(Sci::Position position, Sci::Position removed, std::string_view text,
	std::unique_ptr<JoinedLines> batch) {
	if (enteredModification || joining || cb.IsReadOnly() || position < 0 ||
		removed <= 0 || position > LengthNoExcept() - removed) return -1;
	if (batch && cb.IsCollectingUndo() && (batch->breaks.empty() || batch->Covers(static_cast<size_t>(removed), text.size()))) {
		// Reserve the batch before modifying the document. The original
		// bytes are also the stable source of any concurrent save reader.
		cb.uh->ReserveJoin(static_cast<size_t>(position), static_cast<size_t>(removed), text.size(), !batch->breaks.empty());
		if (batch->breaks.empty()) batch->replacement.assign(text);
		batch->original.resize(static_cast<size_t>(removed));
		GetCharRange(batch->original.data(), position, removed);
		joining = std::move(batch);
	}
	struct ResetJoin {
		std::shared_ptr<const JoinedLines> &active;
		~ResetJoin() { active.reset(); }
	} reset {joining};
	if (!DeleteChars(position, removed, text)) return -1;
	// InsertCheck enabled by DeleteText must never rewrite retained rows.
	return InsertString(position, text.data(), static_cast<Sci::Position>(text.size()), false);
}

std::shared_ptr<const JoinedLines> Document::DeletingJoin(const DocModification &change) noexcept {
	if (joining) return joining;
	const bool undo = FlagSet(change.modificationType, ModificationFlags::Undo);
	if (!undo && !FlagSet(change.modificationType, ModificationFlags::Redo)) return {};
	const auto &batch = cb.uh->JoinAt(UndoCurrent() - (undo ? 1 : 0));
	// History can have been repositioned or collection temporarily disabled.
	// Borrow it only if it still describes the actual bytes being deleted.
	if (batch && change.text && change.position >= 0 && change.length >= 0 &&
		change.position <= LengthNoExcept() - change.length &&
		std::memcmp(cb.RangePointer(change.position, change.length), change.text, static_cast<size_t>(change.length)) == 0)
		return batch;
	return {};
}

void Document::NotifyCommittedEdit(bool startSavePoint, const DocModification &change) {
	const auto publish = [&] {
		const auto pos = change.position;
		ModifiedAt(pos == 0 || pos < LengthNoExcept() ? pos : NextPosition(pos, -1));
		NotifyModified(change);
	};
	if (startSavePoint && cb.IsCollectingUndo()) {
		try {
			NotifySavePoint(false);
		} catch (...) {
			// The bytes have changed. Update borrowed snapshot offsets and
			// notify journals before the modification guard allows reads again.
			publish();
			throw;
		}
	}
	publish();
}

bool Document::DeleteChars(Sci::Position pos, Sci::Position len, std::string_view replacement) {
	if (cb.IsReadLeaseActive()) return false;
	if (pos < 0)
		return false;
	if (len <= 0)
		return false;
	if (pos > LengthNoExcept() || len > LengthNoExcept() - pos)
		return false;
	CheckReadOnly();
	if (enteredModification != 0) {
		return false;
	}
	// Reserve both steps before losing the selection or the redo branch.
	// InsertString still checks the final payload after InsertCheck callbacks.
	CellBuffer::ReplacementSize next{};
	if (!replacement.empty() && !cb.IsReadOnly()) {
		if (!cb.IsLarge() && replacement.size() > static_cast<size_t>(INT32_MAX - (LengthNoExcept() - len)))
			throw std::bad_alloc();
		next = cb.ReserveInsertion(pos, replacement.data(), static_cast<Sci::Position>(replacement.size()), len);
	}
	if (!joining && cb.IsCollectingUndo() && !cb.IsReadOnly())
		cb.uh->ReserveReplacement(static_cast<size_t>(pos), static_cast<size_t>(len), replacement.size());
	ModificationScope modifying(enteredModification);
	if (!cb.IsReadOnly()) {
		if (cb.IsCollectingUndo() && cb.CanRedo()) {
			// Abandoning some undo actions so truncate any later selections
			TruncateUndoComments(cb.UndoCurrent());
		}
		NotifyModified(
			DocModification(
			    ModificationFlags::BeforeDelete | ModificationFlags::User,
			    pos, len,
			0, nullptr));
		const Sci::Line prevLinesTotal = LinesTotal();
		const bool startSavePoint = cb.IsSavePoint();
		bool startSequence = false;
		const char *text = cb.DeleteChars(pos, len, startSequence, joining, next);
		NotifyCommittedEdit(startSavePoint,
			DocModification(
			    ModificationFlags::DeleteText | ModificationFlags::User |
				(startSequence?ModificationFlags::StartAction:ModificationFlags::None),
			    pos, len,
			    LinesTotal() - prevLinesTotal, text));
	}
	return !cb.IsReadOnly();
}

/**
 * Insert a string with a length.
 */
Sci::Position Document::InsertString(Sci::Position position, const char *s, Sci::Position insertLength, bool checkInsertion, Sci::Position leadingSpaces) {
	if (cb.IsReadLeaseActive()) return 0;
	if (insertLength <= 0) {
		return 0;
	}
	CheckPosition(position);
	CheckReadOnly();	// Application may change read only state here
	if (cb.IsReadOnly()) {
		return 0;
	}
	if (enteredModification != 0) {
		return 0;
	}
	enteredModification++;
	struct EndInsertion {
		Document &doc;
		~EndInsertion() {
			if (doc.insertionSet) std::string().swap(doc.insertion);
			--doc.enteredModification;
		}
	} endInsertion{*this};
	insertionSet = false;
	insertion.clear();
	if (checkInsertion) {
		NotifyModified(
			DocModification(
				ModificationFlags::InsertCheck,
				position, insertLength,
				0, s));
	}
	if (insertionSet && insertion.empty()) return 0;
	// Virtual drops must be atomic. Check only the payload, then publish
	// padding and accepted bytes together so all views see the same columns.
	if (leadingSpaces > 0) {
		if (!insertionSet) insertion.assign(s, static_cast<size_t>(insertLength));
		insertionSet = true;
		insertion.insert(0, static_cast<size_t>(leadingSpaces), ' ');
	}
	if (insertionSet) {
		s = insertion.c_str();
		insertLength = insertion.length();
	}
	if (!cb.IsLarge() && insertLength > INT32_MAX - LengthNoExcept())
		throw std::bad_alloc();
	// Grow text and line data before notifying observers or discarding redo.
	// ApplyJoin already reserved its replacement. Detached, undo-free loaders
	// discard failed builds and need no extra pass over each input block.
	if (!joining && (cb.IsCollectingUndo() || !watchers.empty())) {
		cb.ReserveInsertion(position, s, insertLength);
		if (cb.IsCollectingUndo())
			cb.uh->ReserveReplacement(static_cast<size_t>(position), 0, static_cast<size_t>(insertLength));
	}
	if (cb.IsCollectingUndo() && cb.CanRedo()) {
		// Abandoning some undo actions so truncate any later selections
		TruncateUndoComments(cb.UndoCurrent());
	}
	NotifyModified(
		DocModification(
			ModificationFlags::BeforeInsert | ModificationFlags::User,
			position, insertLength,
			0, s));
	const Sci::Line prevLinesTotal = LinesTotal();
	const bool startSavePoint = cb.IsSavePoint();
	bool startSequence = false;
	const char *text = cb.InsertString(position, s, insertLength, startSequence, joining);
	NotifyCommittedEdit(startSavePoint,
		DocModification(
			ModificationFlags::InsertText | ModificationFlags::User |
			(startSequence?ModificationFlags::StartAction:ModificationFlags::None),
			position, insertLength,
			LinesTotal() - prevLinesTotal, text));
	return insertLength;
}

Sci::Position Document::InsertString(Sci::Position position, std::string_view sv) {
	return InsertString(position, sv.data(), sv.length());
}

void Document::ChangeInsertion(const char *s, Sci::Position length) {
	if (length < 0 || (!s && length != 0)) return;
	insertion.assign(s ? s : "", static_cast<size_t>(length));
	insertionSet = true;
}

int SCI_METHOD Document::AddData(const char *data, Sci_Position length) {
	try {
		const Sci::Position position = Length();
		InsertString(position, data, length);
	} catch (std::bad_alloc &) {
		return static_cast<int>(Status::BadAlloc);
	} catch (...) {
		return static_cast<int>(Status::Failure);
	}
	return static_cast<int>(Status::Ok);
}

IDocumentEditable *Document::AsDocumentEditable() noexcept {
	return static_cast<IDocumentEditable *>(this);
}

void *SCI_METHOD Document::ConvertToDocument() {
	return AsDocumentEditable();
}

Sci::Position Document::Undo() {
	if (cb.IsReadLeaseActive()) return -1;
	Sci::Position newPos = -1;
	bool newPosAtInsertionEnd = false;
	CheckReadOnly();
	if ((enteredModification == 0) && (cb.IsCollectingUndo())) {
		ModificationScope modifying(enteredModification);
		if (!cb.IsReadOnly()) {
			const bool startSavePoint = cb.IsSavePoint();
			bool multiLine = false;
			const int steps = cb.StartUndo();
			const auto storage = cb.ReserveReplay(false, steps);
			//Platform::DebugPrintf("Steps=%d\n", steps);
			Range coalescedRemove;	// Default is empty at 0
			for (int step = 0; step < steps; step++) {
				const Sci::Line prevLinesTotal = LinesTotal();
				const Action action = cb.GetUndoStep();
				if (action.at == ActionType::remove) {
					NotifyModified(DocModification(
									ModificationFlags::BeforeInsert | ModificationFlags::Undo, action));
				} else if (action.at == ActionType::container) {
					DocModification dm(ModificationFlags::Container | ModificationFlags::Undo);
					dm.token = action.position;
					NotifyModified(dm);
				} else {
					NotifyModified(DocModification(
									ModificationFlags::BeforeDelete | ModificationFlags::Undo, action));
				}
				cb.PerformUndoStep(storage.ForStep(step));
				if (action.at != ActionType::container) {
					if ((action.at == ActionType::insert) && (action.position >= LengthNoExcept()) && (action.position > 0))
						ModifiedAt(NextPosition(action.position, -1));
					else
						ModifiedAt(action.position);
					newPos = action.position;
					newPosAtInsertionEnd = action.at == ActionType::remove;
				}

				ModificationFlags modFlags = ModificationFlags::Undo;
				// With undo, an insertion action becomes a deletion notification
				if (action.at == ActionType::remove) {
					newPos += action.lenData;
					modFlags |= ModificationFlags::InsertText;
					if (coalescedRemove.Contains(action.position)) {
						coalescedRemove.end += action.lenData;
						newPos = coalescedRemove.end;
					} else {
						coalescedRemove = Range(action.position, action.position + action.lenData);
					}
				} else if (action.at == ActionType::insert) {
					modFlags |= ModificationFlags::DeleteText;
					coalescedRemove = Range();
				}
				if (steps > 1)
					modFlags |= ModificationFlags::MultiStepUndoRedo;
				const Sci::Line linesAdded = LinesTotal() - prevLinesTotal;
				if (linesAdded != 0)
					multiLine = true;
				if (step == steps - 1) {
					modFlags |= ModificationFlags::LastStepInUndoRedo;
					if (multiLine)
						modFlags |= ModificationFlags::MultilineUndoRedo;
				}
				NotifyModified(DocModification(modFlags, action.position, action.lenData,
										   linesAdded, action.data, 0, newPos, newPosAtInsertionEnd));
			}

			const bool endSavePoint = cb.IsSavePoint();
			if (startSavePoint != endSavePoint)
				NotifySavePoint(endSavePoint);
		}
	}
	return newPos;
}

Sci::Position Document::Redo() {
	if (cb.IsReadLeaseActive()) return -1;
	Sci::Position newPos = -1;
	bool newPosAtInsertionEnd = false;
	CheckReadOnly();
	if ((enteredModification == 0) && (cb.IsCollectingUndo())) {
		ModificationScope modifying(enteredModification);
		if (!cb.IsReadOnly()) {
			const bool startSavePoint = cb.IsSavePoint();
			bool multiLine = false;
			const int steps = cb.StartRedo();
			const auto storage = cb.ReserveReplay(true, steps);
			for (int step = 0; step < steps; step++) {
				const Sci::Line prevLinesTotal = LinesTotal();
				const Action action = cb.GetRedoStep();
				if (action.at == ActionType::insert) {
					NotifyModified(DocModification(
									ModificationFlags::BeforeInsert | ModificationFlags::Redo, action));
				} else if (action.at == ActionType::container) {
					DocModification dm(ModificationFlags::Container | ModificationFlags::Redo);
					dm.token = action.position;
					NotifyModified(dm);
				} else {
					NotifyModified(DocModification(
									ModificationFlags::BeforeDelete | ModificationFlags::Redo, action));
				}
				cb.PerformRedoStep(storage.ForStep(step));
				if (action.at != ActionType::container) {
					ModifiedAt(action.position);
					newPos = action.position;
					newPosAtInsertionEnd = action.at == ActionType::insert;
				}

				ModificationFlags modFlags = ModificationFlags::Redo;
				if (action.at == ActionType::insert) {
					newPos += action.lenData;
					modFlags |= ModificationFlags::InsertText;
				} else if (action.at == ActionType::remove) {
					modFlags |= ModificationFlags::DeleteText;
				}
				if (steps > 1)
					modFlags |= ModificationFlags::MultiStepUndoRedo;
				const Sci::Line linesAdded = LinesTotal() - prevLinesTotal;
				if (linesAdded != 0)
					multiLine = true;
				if (step == steps - 1) {
					modFlags |= ModificationFlags::LastStepInUndoRedo;
					if (multiLine)
						modFlags |= ModificationFlags::MultilineUndoRedo;
				}
				NotifyModified(
					DocModification(modFlags, action.position, action.lenData,
									linesAdded, action.data, 0, newPos, newPosAtInsertionEnd));
			}

			const bool endSavePoint = cb.IsSavePoint();
			if (startSavePoint != endSavePoint)
				NotifySavePoint(endSavePoint);
		}
	}
	return newPos;
}

void Document::EndUndoAction() noexcept {
	cb.EndUndoAction();
	if (UndoSequenceDepth() == 0) {
		// Broadcast notification to views to allow end of group processing.
		// NotifyGroupCompleted may throw (for memory exhaustion) but this method
		// may not as it is called in UndoGroup destructor so ignore exception.
		try {
			NotifyGroupCompleted();
		} catch (...) {
			// Ignore any exception
		}
	}
}

int Document::UndoSequenceDepth() const noexcept {
	return cb.UndoSequenceDepth();
}

void Document::DelChar(Sci::Position pos) {
	DeleteChars(pos, LenChar(pos));
}

void Document::DelCharBack(Sci::Position pos) {
	if (pos <= 0) {
		return;
	}
	if (IsCrLf(pos - 2)) {
		DeleteChars(pos - 2, 2);
	} else if (dbcsCodePage) {
		const Sci::Position startChar = NextPosition(pos, -1);
		DeleteChars(startChar, pos - startChar);
	} else {
		DeleteChars(pos - 1, 1);
	}
}

int SCI_METHOD Document::GetLineIndentation(Sci_Position line) {
	int indent = 0;
	if ((line >= 0) && (line < LinesTotal())) {
		const Sci::Position lineStart = LineStart(line);
		const Sci::Position length = Length();
		for (Sci::Position i = lineStart; i < length; i++) {
			const char ch = cb.CharAt(i);
			if (ch == ' ')
				indent++;
			else if (ch == '\t')
				indent = static_cast<int>(NextTab(indent, tabInChars));
			else
				return indent;
		}
	}
	return indent;
}

Sci::Position Document::SetLineIndentation(Sci::Line line, Sci::Position indent, Sci::Position limit) {
	// A simultaneous backspace can expose spaces which were not part of
	// the indentation. Only rewrite the surviving original prefix.
	const auto indentOfLine = limit == Sci::invalidPosition ? GetLineIndentation(line) : GetColumn(limit);
	indent = std::max<Sci::Position>(indent, 0);
	if (indent != indentOfLine) {
		const std::string linebuf = CreateIndentation(indent, tabInChars, !useTabs);
		const Sci::Position thisLineStart = LineStart(line);
		const Sci::Position indentPos = limit == Sci::invalidPosition ? GetLineIndentPosition(line) : limit;
		UndoGroup ug(this);
		DeleteChars(thisLineStart, indentPos - thisLineStart);
		return thisLineStart + InsertString(thisLineStart, linebuf);
	}
	return limit == Sci::invalidPosition ? GetLineIndentPosition(line) : limit;
}

Sci::Position Document::GetLineIndentPosition(Sci::Line line) const noexcept {
	if (line < 0)
		return 0;
	Sci::Position pos = cb.LineStart(line);
	const Sci::Position length = LengthNoExcept();
	while ((pos < length) && IsSpaceOrTab(cb.CharAt(pos))) {
		pos++;
	}
	return pos;
}

Sci::Position Document::GetColumn(Sci::Position pos) const noexcept {
	Sci::Position column = 0;
	const Sci::Line line = SciLineFromPosition(pos);
	const Sci::Position length = LengthNoExcept();
	pos = std::min(pos, length);
	for (Sci::Position i = cb.LineStart(line); i < pos;) {
		const char ch = cb.CharAt(i);
		if (ch == '\t') {
			column = NextTab(column, tabInChars);
			i++;
		} else if (ch == '\n' || ch == '\r') {
			return column;
		} else if (UTF8IsAscii(ch)) {
			column++;
			i++;
		} else {
			i = NextPosition(i, 1);
			if (i > pos) {
				// For pos inside multibyte character report column before
				return column;
			}
			column++;
		}
	}

	return column;
}

Sci::Position Document::CountCharacters(Sci::Position startPos, Sci::Position endPos) const noexcept {
	startPos = MovePositionOutsideChar(startPos, 1, false);
	endPos = MovePositionOutsideChar(endPos, -1, false);
	Sci::Position count = 0;
	Sci::Position i = startPos;
	while (i < endPos) {
		count++;
		i = NextPosition(i, 1);
	}
	return count;
}

Sci::Position Document::CountUTF16(Sci::Position startPos, Sci::Position endPos) const noexcept {
	startPos = MovePositionOutsideChar(startPos, 1, false);
	endPos = MovePositionOutsideChar(endPos, -1, false);
	if (endPos - startPos >= 4096 && dbcsCodePage == CpUtf8 &&
		FlagSet(LineCharacterIndex(), LineCharacterIndexType::Utf16)) {
		// UTF-8 scalars consume at least as many bytes as UTF-16 units.
		// Equal totals therefore imply one unit per byte throughout the range.
		const auto first = SciLineFromPosition(startPos);
		const auto after = SciLineFromPosition(endPos - 1) + 1;
		const auto firstByte = LineStart(first);
		const auto afterByte = LineStart(after);
		const auto units = IndexLineStart(after, LineCharacterIndexType::Utf16) -
			IndexLineStart(first, LineCharacterIndexType::Utf16);
		if (afterByte - firstByte == units) return endPos - startPos;
		// A single non-ASCII character defeats the equal-length shortcut.
		// For a caret near the end of a long line subtract the short suffix
		// from the indexed total. The suffix is below the index threshold,
		// so this calls only the scalar loop, including on malformed UTF-8.
		if (startPos == firstByte && afterByte - endPos < 4096)
			return units - CountUTF16(endPos, afterByte);
	}
	Sci::Position count = 0;
	Sci::Position i = startPos;
	while (i < endPos) {
		count++;
		const Sci::Position next = NextPosition(i, 1);
		if ((next - i) > 3)
			count++;
		i = next;
	}
	return count;
}

Sci::Position Document::FindColumn(Sci::Line line, Sci::Position column) const noexcept {
	Sci::Position position = cb.LineStart(line);
	const Sci::Position endPos = cb.LineEnd(line);
	Sci::Position columnCurrent = 0;
	while ((columnCurrent < column) && (position < endPos)) {
		const char ch = cb.CharAt(position);
		if (ch == '\t') {
			columnCurrent = NextTab(columnCurrent, tabInChars);
			if (columnCurrent > column)
				return position;
			position++;
		} else if (UTF8IsAscii(ch)) {
			columnCurrent++;
			position++;
		} else {
			columnCurrent++;
			position = NextPosition(position, 1);
		}
	}
	return position;
}

void Document::Indent(bool forwards, Sci::Line lineBottom, Sci::Line lineTop) {
	// Dedent - suck white space off the front of the line to dedent by equivalent of a tab
	for (Sci::Line line = lineBottom; line >= lineTop; line--) {
		const Sci::Position indentOfLine = GetLineIndentation(line);
		if (forwards) {
			if (LineStart(line) < LineEnd(line)) {
				SetLineIndentation(line, indentOfLine + IndentSize());
			}
		} else {
			SetLineIndentation(line, indentOfLine - IndentSize());
		}
	}
}

namespace {

constexpr std::string_view EOLForMode(EndOfLine eolMode) noexcept {
	switch (eolMode) {
	case EndOfLine::CrLf:
		return "\r\n";
	case EndOfLine::Cr:
		return "\r";
	default:
		return "\n";
	}
}

}

// Convert line endings for a piece of text to a particular mode.
// Preserve every byte in the counted view, including embedded NUL.
std::string Document::TransformLineEnds(std::string_view s, EndOfLine eolModeWanted) {
	std::string dest;
	const std::string_view eol = EOLForMode(eolModeWanted);
	for (size_t i = 0; i < s.length(); i++) {
		if (s[i] == '\n' || s[i] == '\r') {
			dest.append(eol);
			if ((s[i] == '\r') && (i+1 < s.length()) && (s[i+1] == '\n')) {
				i++;
			}
		} else {
			dest.push_back(s[i]);
		}
	}
	return dest;
}

std::string Document::TransformLineEnds(const char *s, size_t len, EndOfLine eolModeWanted) {
	return TransformLineEnds(std::string_view(s, len), eolModeWanted);
}

void Document::ConvertLineEnds(EndOfLine eolModeSet) {
	UndoGroup ug(this);

	for (Sci::Position pos = 0; pos < LengthNoExcept(); pos++) {
		const char ch = cb.CharAt(pos);
		if (ch == '\r') {
			if (cb.CharAt(pos + 1) == '\n') {
				// CRLF
				if (eolModeSet == EndOfLine::Cr) {
					DeleteChars(pos + 1, 1); // Delete the LF
				} else if (eolModeSet == EndOfLine::Lf) {
					DeleteChars(pos, 1); // Delete the CR
				} else {
					pos++;
				}
			} else {
				// CR
				if (eolModeSet == EndOfLine::CrLf) {
					pos += InsertString(pos + 1, "\n", 1); // Insert LF
				} else if (eolModeSet == EndOfLine::Lf) {
					pos += InsertString(pos, "\n", 1); // Insert LF
					DeleteChars(pos, 1); // Delete CR
					pos--;
				}
			}
		} else if (ch == '\n') {
			// LF
			if (eolModeSet == EndOfLine::CrLf) {
				pos += InsertString(pos, "\r", 1); // Insert CR
			} else if (eolModeSet == EndOfLine::Cr) {
				pos += InsertString(pos, "\r", 1); // Insert CR
				DeleteChars(pos, 1); // Delete LF
				pos--;
			}
		}
	}

}

std::string_view Document::EOLString() const noexcept {
	return EOLForMode(eolMode);
}

DocumentOption Document::Options() const noexcept {
	return (IsLarge() ? DocumentOption::TextLarge : DocumentOption::Default) |
		(cb.HasStyles() ? DocumentOption::Default : DocumentOption::StylesNone);
}

bool Document::IsWhiteLine(Sci::Line line) const {
	Sci::Position currentChar = LineStart(line);
	const Sci::Position endLine = LineEnd(line);
	while (currentChar < endLine) {
		if (!IsSpaceOrTab(cb.CharAt(currentChar))) {
			return false;
		}
		++currentChar;
	}
	return true;
}

Sci::Position Document::ParaUp(Sci::Position pos) const {
	Sci::Line line = SciLineFromPosition(pos);
	const Sci::Position start = LineStart(line);
	if (pos == start) {
		line--;
	}
	while (line >= 0 && IsWhiteLine(line)) { // skip empty lines
		line--;
	}
	while (line >= 0 && !IsWhiteLine(line)) { // skip non-empty lines
		line--;
	}
	line++;
	return LineStart(line);
}

Sci::Position Document::ParaDown(Sci::Position pos) const {
	Sci::Line line = SciLineFromPosition(pos);
	while (line < LinesTotal() && !IsWhiteLine(line)) { // skip non-empty lines
		line++;
	}
	while (line < LinesTotal() && IsWhiteLine(line)) { // skip empty lines
		line++;
	}
	if (line < LinesTotal())
		return LineStart(line);
	// end of a document
	return LineEnd(line-1);
}

CharacterClass Document::WordCharacterClass(unsigned int ch) const {
	if (dbcsCodePage && (ch >= firstNonASCII)) {
		if (CpUtf8 == dbcsCodePage) {
			// Use hard coded Unicode class
			const CharacterCategory cc = charMap.CategoryFor(ch);
			switch (cc) {

				// Separator, Line/Paragraph
			case ccZl:
			case ccZp:
				return CharacterClass::newLine;

				// Separator, Space
			case ccZs:
				// Other
			case ccCc:
			case ccCf:
			case ccCs:
			case ccCo:
			case ccCn:
				return CharacterClass::space;

				// Letter
			case ccLu:
			case ccLl:
			case ccLt:
			case ccLm:
			case ccLo:
				// Number
			case ccNd:
			case ccNl:
			case ccNo:
				// Mark - includes combining diacritics
			case ccMn:
			case ccMc:
			case ccMe:
				return CharacterClass::word;

				// Punctuation
			case ccPc:
			case ccPd:
			case ccPs:
			case ccPe:
			case ccPi:
			case ccPf:
			case ccPo:
				// Symbol
			case ccSm:
			case ccSc:
			case ccSk:
			case ccSo:
				return CharacterClass::punctuation;

			}
		} else {
			// Asian DBCS
			return CharacterClass::word;
		}
	}
	return charClass.GetClass(static_cast<unsigned char>(ch));
}

/**
 * Used by commands that want to select whole words.
 * Finds the start of word at pos when delta < 0 or the end of the word when delta >= 0.
 */
Sci::Position Document::ExtendWordSelect(Sci::Position pos, int delta, bool onlyWordCharacters,
	Sci::Position byteLimit) const {
	CharacterClass ccStart = CharacterClass::word;
	// Include the first scalar over the limit so the caller can distinguish
	// an oversized word from one that fits exactly.
	const auto origin = pos;
	if (delta < 0) {
		if (!onlyWordCharacters) {
			const CharacterExtracted ce = CharacterBefore(pos);
			ccStart = WordCharacterClass(ce.character);
		}
		const auto lower = byteLimit < 0 ? 0 : std::max<Sci::Position>(0, origin - byteLimit - 1);
		while (pos > lower) {
			const CharacterExtracted ce = CharacterBefore(pos);
			if (WordCharacterClass(ce.character) != ccStart)
				break;
			pos -= ce.widthBytes;
		}
	} else {
		if (!onlyWordCharacters && pos < LengthNoExcept()) {
			const CharacterExtracted ce = CharacterAfter(pos);
			ccStart = WordCharacterClass(ce.character);
		}
		const auto upper = byteLimit < 0 || byteLimit >= LengthNoExcept() - origin ?
			LengthNoExcept() : origin + byteLimit + 1;
		while (pos < upper) {
			const CharacterExtracted ce = CharacterAfter(pos);
			if (WordCharacterClass(ce.character) != ccStart)
				break;
			pos += ce.widthBytes;
		}
	}
	return MovePositionOutsideChar(pos, delta, true);
}

/**
 * Find the start of the next word in either a forward (delta >= 0) or backwards direction
 * (delta < 0).
 * This is looking for a transition between character classes although there is also some
 * additional movement to transit white space.
 * Used by cursor movement by word commands.
 */
Sci::Position Document::NextWordStart(Sci::Position pos, int delta) const {
	if (delta < 0) {
		while (pos > 0) {
			const CharacterExtracted ce = CharacterBefore(pos);
			if (WordCharacterClass(ce.character) != CharacterClass::space)
				break;
			pos -= ce.widthBytes;
		}
		if (pos > 0) {
			CharacterExtracted ce = CharacterBefore(pos);
			const CharacterClass ccStart = WordCharacterClass(ce.character);
			while (pos > 0) {
				ce = CharacterBefore(pos);
				if (WordCharacterClass(ce.character) != ccStart)
					break;
				pos -= ce.widthBytes;
			}
		}
	} else {
		CharacterExtracted ce = CharacterAfter(pos);
		const CharacterClass ccStart = WordCharacterClass(ce.character);
		while (pos < LengthNoExcept()) {
			ce = CharacterAfter(pos);
			if (WordCharacterClass(ce.character) != ccStart)
				break;
			pos += ce.widthBytes;
		}
		while (pos < LengthNoExcept()) {
			ce = CharacterAfter(pos);
			if (WordCharacterClass(ce.character) != CharacterClass::space)
				break;
			pos += ce.widthBytes;
		}
	}
	return pos;
}

/**
 * Find the end of the next word in either a forward (delta >= 0) or backwards direction
 * (delta < 0).
 * This is looking for a transition between character classes although there is also some
 * additional movement to transit white space.
 * Used by cursor movement by word commands.
 */
Sci::Position Document::NextWordEnd(Sci::Position pos, int delta) const {
	if (delta < 0) {
		if (pos > 0) {
			CharacterExtracted ce = CharacterBefore(pos);
			const CharacterClass ccStart = WordCharacterClass(ce.character);
			if (ccStart != CharacterClass::space) {
				while (pos > 0) {
					ce = CharacterBefore(pos);
					if (WordCharacterClass(ce.character) != ccStart)
						break;
					pos -= ce.widthBytes;
				}
			}
			while (pos > 0) {
				ce = CharacterBefore(pos);
				if (WordCharacterClass(ce.character) != CharacterClass::space)
					break;
				pos -= ce.widthBytes;
			}
		}
	} else {
		while (pos < LengthNoExcept()) {
			const CharacterExtracted ce = CharacterAfter(pos);
			if (WordCharacterClass(ce.character) != CharacterClass::space)
				break;
			pos += ce.widthBytes;
		}
		if (pos < LengthNoExcept()) {
			CharacterExtracted ce = CharacterAfter(pos);
			const CharacterClass ccStart = WordCharacterClass(ce.character);
			while (pos < LengthNoExcept()) {
				ce = CharacterAfter(pos);
				if (WordCharacterClass(ce.character) != ccStart)
					break;
				pos += ce.widthBytes;
			}
		}
	}
	return pos;
}

namespace {

constexpr bool IsWordEdge(CharacterClass cc, CharacterClass ccNext) noexcept {
	return (cc != ccNext) &&
		(cc == CharacterClass::word || cc == CharacterClass::punctuation);
}

}

/**
 * Check that the character at the given position is a word or punctuation character and that
 * the previous character is of a different character class.
 */
bool Document::IsWordStartAt(Sci::Position pos) const {
	if (pos >= LengthNoExcept())
		return false;
	if (pos >= 0) {
		const CharacterExtracted cePos = CharacterAfter(pos);
		// At start of document, treat as if space before so can be word start
		const CharacterExtracted cePrev = (pos > 0) ?
			CharacterBefore(pos) : CharacterExtracted(' ', 1);
		return IsWordEdge(WordCharacterClass(cePos.character), WordCharacterClass(cePrev.character));
	}
	return true;
}

/**
 * Check that the character before the given position is a word or punctuation character and that
 * the next character is of a different character class.
 */
bool Document::IsWordEndAt(Sci::Position pos) const {
	if (pos <= 0)
		return false;
	if (pos <= LengthNoExcept()) {
		// At end of document, treat as if space after so can be word end
		const CharacterExtracted cePos = (pos < LengthNoExcept()) ?
			CharacterAfter(pos) : CharacterExtracted(' ', 1);
		const CharacterExtracted cePrev = CharacterBefore(pos);
		return IsWordEdge(WordCharacterClass(cePrev.character), WordCharacterClass(cePos.character));
	}
	return true;
}

/**
 * Check that the given range is has transitions between character classes at both
 * ends and where the characters on the inside are word or punctuation characters.
 */
bool Document::IsWordAt(Sci::Position start, Sci::Position end) const {
	return (start < end) && IsWordStartAt(start) && IsWordEndAt(end);
}

bool Document::MatchesWordOptions(bool word, bool wordStart, Sci::Position pos, Sci::Position length) const {
	return (!word && !wordStart) ||
			(word && IsWordAt(pos, pos + length)) ||
			(wordStart && IsWordStartAt(pos));
}

bool Document::HasCaseFolder() const noexcept {
	return pcf != nullptr;
}

void Document::SetCaseFolder(std::unique_ptr<CaseFolder> pcf_) noexcept {
	pcf = std::move(pcf_);
}

CharacterExtracted Document::ExtractCharacter(Sci::Position position) const noexcept {
	const unsigned char leadByte = cb.UCharAt(position);
	if (UTF8IsAscii(leadByte)) {
		// Common case: ASCII character
		return CharacterExtracted(leadByte, 1);
	}
	const int widthCharBytes = UTF8BytesOfLead[leadByte];
	CharBytes charBytes { leadByte };
	for (int b=1; b<widthCharBytes; b++)
		charBytes[b] = cb.UCharAt(position + b);
	return CharacterExtracted(charBytes.data(), widthCharBytes);
}

namespace {

// Equivalent of memchr over the split view
ptrdiff_t SplitFindChar(const SplitView &view, size_t start, size_t length, int ch) noexcept {
	size_t range1Length = 0;
	if (start < view.length1) {
		range1Length = std::min(length, view.length1 - start);
		const char *match = static_cast<const char *>(memchr(view.segment1 + start, ch, range1Length));
		if (match) {
			return match - view.segment1;
		}
		if (range1Length == length) return -1;
		start += range1Length;
	}
	const char *match2 = static_cast<const char *>(memchr(view.segment2 + start, ch, length - range1Length));
	if (match2) {
		return match2 - view.segment2;
	}
	return -1;
}

// Skip only complete ASCII words that cannot start a folded match.
// At the gap or any high byte, defer to scalar folding (including U+00DF -> ss).
Sci::Position SkipFoldedMisses(const SplitView &view, Sci::Position pos, Sci::Position available,
	unsigned char first, bool forward) noexcept {
	constexpr uint64_t ones = 0x0101010101010101ULL;
	constexpr uint64_t highBits = ones * 0x80;
	const auto caseBit = first >= 'a' && first <= 'z' ? ones * 0x20 : 0;
	const uint64_t needle = ones * first;
	if (available < 8) return 0;
	const size_t at = static_cast<size_t>(pos);
	const bool beforeGap = at < view.length1;
	const size_t contiguous = forward ? (beforeGap ? view.length1 : view.length) - at :
		at + 1 - (beforeGap ? 0 : view.length1);
	const size_t count = std::min(static_cast<size_t>(available), contiguous);
	if (count < 8) return 0;
	const char *data = view.ContiguousData(forward ? at : at + 1 - count, count);
	const auto candidates = [=](const char *p) noexcept {
		uint64_t word;
		std::memcpy(&word, p, sizeof(word));
		const uint64_t diff = (word | caseBit) ^ needle;
		return word | ((diff - ones) & ~diff);
	};
	// Test four independent words per branch. Recheck a suspect group
	// one word at a time in search order before returning to scalar folding.
	size_t skipped = 0;
#if defined(_M_ARM64) && !defined(_M_ARM64EC)
	// A block can be skipped only when every byte is ASCII and none
	// could begin the match. Recheck suspect blocks in search order below.
	if (count >= 64) {
		const auto mask = vdupq_n_u8(static_cast<uint8_t>(caseBit));
		const auto key = vdupq_n_u8(first);
		const auto possible = [=](const char *p) noexcept {
			const auto bytes = vld1q_u8(reinterpret_cast<const uint8_t *>(p));
			return vorrq_u8(bytes, vceqq_u8(vorrq_u8(bytes, mask), key));
		};
		while (count - skipped >= 64) {
			const char *p = data + (forward ? skipped : count - skipped - 64);
			const auto low = vorrq_u8(possible(p), possible(p + 16));
			const auto high = vorrq_u8(possible(p + 32), possible(p + 48));
			if (vmaxvq_u8(vorrq_u8(low, high)) >= 0x80) break;
			skipped += 64;
		}
	}
#endif
	while (count - skipped >= 32) {
		const char *p = data + (forward ? skipped : count - skipped - 32);
		if ((candidates(p) | candidates(p + 8) | candidates(p + 16) | candidates(p + 24)) & highBits) break;
		skipped += 32;
	}
	while (count - skipped >= 8) {
		const char *p = data + (forward ? skipped : count - skipped - 8);
		if (candidates(p) & highBits) break;
		skipped += 8;
	}
	return static_cast<Sci::Position>(skipped);
}

// Equivalent of memcmp over the split view
// This does not call memcmp as search texts are commonly too short to overcome the
// call overhead.
bool SplitMatch(const SplitView &view, size_t start, std::string_view text, size_t &compared) noexcept {
	for (size_t i = 0; i < text.length(); i++) {
		if (view.CharAt(i + start) != text[i]) {
			compared += i + 1;
			return false;
		}
	}
	compared += text.size();
	return true;
}

}

/**
 * Find text in document, supporting both forward and backward
 * searches (just pass minPos > maxPos to do a backward search)
 * Has not been tested with backwards DBCS searches yet.
 */
Sci::Position Document::FindText(Sci::Position minPos, Sci::Position maxPos, const char *search,
                        FindOption flags, Sci::Position *length, Sci::Position candidateEnd) {
	if (*length <= 0)
		return minPos;
	const bool caseSensitive = FlagSet(flags, FindOption::MatchCase);
	const bool word = FlagSet(flags, FindOption::WholeWord);
	const bool wordStart = FlagSet(flags, FindOption::WordStart);
	const bool regExp = FlagSet(flags, FindOption::RegExp);
	if (regExp) {
		if (!regex)
			regex = std::unique_ptr<RegexSearchBase>(CreateRegexSearch(&charClass));
		return regex->FindText(this, minPos, maxPos, search, caseSensitive, word, wordStart, flags, length);
	}

	return FindLiteral(minPos, maxPos, search, flags, length, candidateEnd, pcf.get());
}

LiteralPattern::LiteralPattern(std::string text, FindOption options, CaseFolder &folder, bool streaming) :
	bytes(std::move(text)), flags(options) {
	if (!FlagSet(flags, FindOption::MatchCase) && !bytes.empty()) {
		if (bytes.size() > (folded.max_size() - 1) / maxExpansionCaseConversion) throw std::bad_alloc();
		folded.resize(bytes.size() * maxExpansionCaseConversion + 1);
		const auto count = folder.Fold(folded.data(), folded.size(), bytes.data(), bytes.size());
		if (!count) throw Failure(Status::Failure);
		folded.resize(count);
		if (count > 4096) folded.shrink_to_fit();
	}
	const std::string_view key = folded.empty() ? bytes : folded;
	// Long streaming queries already have a failure table. For the legacy
	// stateless API, detect the shortest period of a bounded prefix, then
	// probe where it breaks. Checking only the first repeated bytes misses
	// rotated runs and periods containing shorter internal repeats.
	if (streaming && key.size() >= 16) return;
	if (key.size() > 64) {
		const size_t sample = std::min<size_t>(key.size() / 2, 32768);
		std::vector<uint16_t> borders(sample);
		for (size_t i = 1, k = 0; i < sample; ++i) {
			while (k && key[i] != key[k]) k = borders[k - 1];
			if (key[i] == key[k]) ++k;
			borders[i] = static_cast<uint16_t>(k);
		}
		// The break can itself be inside the sample. Retain the longest
		// prefix containing at least two periods, not just its final border.
		size_t repeated = sample;
		while (repeated >= 32 && repeated - borders[repeated - 1] > repeated / 2) --repeated;
		if (repeated >= 32) {
			const size_t period = repeated - borders[repeated - 1];
			size_t i = repeated;
			while (i < key.size() && key[i] == key[i - period]) ++i;
			if (i < key.size()) probe = i;
		}
	}
	if (!probe && key.size() >= 8 && key[0] == key[1]) {
		const auto different = key.find_first_not_of(key.front());
		if (different != std::string_view::npos) probe = different;
	}
}

LiteralSearch::LiteralSearch(std::string text, FindOption options, CaseFolder &folder, bool previous_) :
	previous(previous_), pattern(std::move(text), options, folder, true) {
	const std::string_view key = pattern.folded.empty() ? pattern.bytes : pattern.folded;
	// Short needles have a fixed comparison bound and need no extra storage.
	if (key.size() < 16) return;
	if (key.size() > UINT32_MAX) throw std::bad_alloc();
	prefix.resize(key.size());
	if (!pattern.folded.empty()) widths.resize(key.size());
	const auto at = [&](size_t i) { return key[previous ? key.size() - 1 - i : i]; };
	for (size_t i = 1, k = 0; i < key.size(); ++i) {
		while (k && at(i) != at(k)) k = prefix[k - 1];
		if (at(i) == at(k)) ++k;
		prefix[i] = static_cast<uint32_t>(k);
	}
	// On a mismatch, a border expecting the very same byte will fail
	// too. Skip these chains (e.g. a million 'a's followed by 'b').
	// The last entry is used after a full match and must stay intact.
	for (size_t i = 1; i < key.size(); ++i) {
		const auto k = prefix[i - 1];
		if (k && at(i) == at(k)) prefix[i - 1] = prefix[k - 1];
	}
	if (!pattern.folded.empty()) {
		asciiShift.fill(static_cast<uint8_t>(std::min<size_t>(255, key.size())));
		for (size_t i = std::min<size_t>(255, key.size() - 1); i; --i) {
			const auto ch = static_cast<unsigned char>(at(key.size() - 1 - i));
			if (ch < asciiShift.size()) asciiShift[ch] = static_cast<uint8_t>(i);
		}
	} else {
		// Only used for a bulk skip, never to drive a per-candidate loop.
		std::array<uint32_t, 256> counts{};
		for (const unsigned char ch : key) ++counts[ch];
		for (size_t i = 1; i < key.size(); ++i) {
			if (counts[static_cast<unsigned char>(key[i])] < counts[static_cast<unsigned char>(key[filter])])
				filter = i;
		}
	}
}

std::pair<Sci::Position, Sci::Position> LiteralSearch::Next(const Document &document, Sci::Position cursor,
	Sci::Position origin, Sci::Position &length, CaseFolder &folder) {
	if (prefix.empty()) return document.FindLiteralSlice(cursor, origin, pattern, length, folder, previous);
	const auto view = document.AllView();
	const auto end = previous ? 0 : document.LengthNoExcept();
	// Compare before aligning: a seek into a multi-byte scalar may
	// round to the continuation even though it starts a new search.
	const bool continuing = cursor == continuation;
	if (!continuing) matched = slot = filled = sourceBytes = 0;
	continuation = -1;
	cursor = document.MovePositionOutsideChar(cursor, previous ? -1 : 1, false);
	if (cursor == end) return {-1, end};
	constexpr Sci::Position span = 32 * 1024;
	const auto limit = previous ? document.MovePositionOutsideChar(cursor - std::min(span, cursor), 1, false) :
		document.MovePositionOutsideChar(cursor + std::min(span, end - cursor), -1, false);
	const bool word = FlagSet(pattern.flags, FindOption::WholeWord);
	const bool wordStart = FlagSet(pattern.flags, FindOption::WordStart);
	const std::string_view key = pattern.folded.empty() ? pattern.bytes : pattern.folded;
	const auto at = [&](size_t i) { return key[previous ? key.size() - 1 - i : i]; };
	// KMP failure links retain overlapping candidates even when a full
	// match fails a word boundary or starts/ends inside a case expansion.
	const auto advance = [&](char ch) {
		while (matched && ch != at(matched)) matched = prefix[matched - 1];
		if (ch == at(matched)) ++matched;
		if (matched != key.size()) return false;
		matched = prefix.back();
		return true;
	};
	if (pattern.folded.empty()) {
		length = static_cast<Sci::Position>(key.size());
		// A nearby reverse hit should not pay for probing an entire block.
		// If no match can end in the last cache line, a first block can
		// use the same rare-byte test as a continuation.
		constexpr Sci::Position lookBehind = 64;
		if (previous && length <= (cursor - limit) / 2 &&
			(continuing || (cursor - limit >= lookBehind &&
				SplitFindChar(view, cursor - lookBehind, lookBehind, static_cast<unsigned char>(key.back())) < 0))) {
			// A reverse match must still consume its first byte. Without
			// a partial match, any rare byte of the key is a valid probe.
			const auto probe = matched ? size_t{0} : filter;
			if (SplitFindChar(view, limit, cursor - limit, static_cast<unsigned char>(key[probe])) < 0) {
				// No match can finish in this slice. Only the final bytes
				// before the next slice can form a new partial match.
				matched = 0;
				cursor = limit + static_cast<Sci::Position>(key.size() - 1 - probe);
			}
		}
		if (!previous && !matched) {
			// Both probes must occur for a match. Search at most once per
			// block for each, then switch to streaming even on dense hits.
			for (const auto offset : {size_t{0}, filter}) {
				const auto candidates = std::min(limit - cursor, end - cursor - length + 1);
				if (candidates <= 0) return {-1, end};
				const auto hit = SplitFindChar(view, cursor + offset, candidates, static_cast<unsigned char>(key[offset]));
				if (hit < 0) return {-1, limit};
				cursor = hit - static_cast<Sci::Position>(offset);
				if (!filter) break;
			}
			// Sparse starts favour memchr. Charge both candidate visits and
			// suffix comparisons against bytes skipped, then fall back to KMP
			// before dense prefixes can amplify the work. Never read a suffix
			// beyond this block here: KMP handles every cross-block candidate.
			const auto base = cursor;
			size_t cost = 0;
			while (limit - cursor >= length && cost <= static_cast<size_t>(cursor - base) + 128) {
				const auto hit = SplitFindChar(view, cursor, limit - cursor, static_cast<unsigned char>(key.front()));
				if (hit < 0) return {-1, limit};
				cursor = hit;
				if (limit - cursor < length) break;
				cost += 8;
				if (view.CharAt(cursor + length - 1) == key.back() &&
					SplitMatch(view, cursor + 1, key.substr(1), cost) &&
					document.MatchesWordOptions(word, wordStart, cursor, length))
					return {cursor, limit};
				++cursor;
			}
		}
		while (cursor != limit) {
			const auto ch = view.CharAt(previous ? --cursor : cursor++);
			if (advance(ch)) {
				const auto start = previous ? cursor : cursor - length;
				if (document.MatchesWordOptions(word, wordStart, start, length)) return {start, limit};
			}
		}
	} else {
		// Only probe after a full block. Re-scanning an entire ASCII run
		// after each hit would penalise dense Find All / Replace All.
		const auto block = static_cast<size_t>(previous ? cursor - limit : limit - cursor);
		if (continuing && key.size() <= block / 2) {
			const auto data = view.ContiguousData(std::min(cursor, limit), block);
			if (data && ASCIIPrefixLength({data, block}) == block) {
				const auto absent = [&](char ch) {
					const auto upper = MakeUpperCase(ch);
					return !std::memchr(data, ch, block) && (upper == ch || !std::memchr(data, upper, block));
				};
				if (!matched && absent(at(0))) {
					continuation = limit;
					return {-1, limit};
				}
				if (absent(at(key.size() - 1))) {
					// No hit can end here. Only the last m-1 bytes can
					// participate in a match crossing the next boundary.
					matched = slot = filled = sourceBytes = 0;
					const auto tail = static_cast<Sci::Position>(key.size() - 1);
					cursor = previous ? limit + tail : limit - tail;
				} else if (!matched && !filled) {
					// Skip impossible starts using the last byte, then resume
					// KMP at the first plausible one. Leave the trailing partial
					// candidate to KMP so matches can still cross the slice.
					const auto last = static_cast<unsigned char>(at(key.size() - 1));
					size_t skipped = 0;
					while (block - skipped >= key.size()) {
						const auto offset = previous ? block - skipped - key.size() : skipped + key.size() - 1;
						const auto ch = static_cast<unsigned char>(MakeLowerCase(data[offset]));
						if (ch == last && MakeLowerCase(data[previous ? block - 1 - skipped : skipped]) == at(0))
							break;
						skipped += asciiShift[ch];
					}
					cursor += previous ? -static_cast<Sci::Position>(skipped) : static_cast<Sci::Position>(skipped);
				}
			}
		}
		// Fold a source scalar once, reversing both scalar order and folded
		// byte order for Find Previous. The rolling window maps a full key
		// back to source bytes without re-folding a potentially huge prefix.
		while (previous ? cursor > limit : cursor < limit) {
			auto start = previous ? cursor - 1 : cursor;
			if (previous && UTF8IsTrailByte(view.CharAt(start))) start = document.NextPosition(cursor, -1);
			const auto lead = static_cast<unsigned char>(view.CharAt(start));
			char folded[UTF8MaxBytes * 4 + 1];
			size_t count = 1;
			int width = 1;
			if (UTF8IsAscii(lead)) {
				folded[0] = MakeLowerCase(lead);
				if (!filled) {
					// ASCII source offsets are exact until the first non-ASCII
					// scalar. Avoid ring traffic on plain text.
					cursor = previous ? start : start + 1;
					if (advance(folded[0])) {
						length = static_cast<Sci::Position>(key.size());
						const auto position = previous ? cursor : cursor - length;
						if (document.MatchesWordOptions(word, wordStart, position, length)) return {position, limit};
					}
					continue;
				}
			} else {
				if (!filled && matched) {
					std::fill_n(widths.begin(), matched, uint8_t{1});
					filled = slot = sourceBytes = matched;
				}
				char bytes[UTF8MaxBytes]{static_cast<char>(lead)};
				const int expected = static_cast<int>(std::min<Sci::Position>(UTF8BytesOfLead[lead], (previous ? cursor : limit) - start));
				for (int b = 1; b < expected; ++b) bytes[b] = view.CharAt(start + b);
				width = UTF8Classify(bytes, expected) & UTF8MaskWidth;
				count = folder.Fold(folded, sizeof(folded), bytes, width);
			}
			cursor = previous ? start : start + width;
			// A match can only begin at a scalar boundary. If no match
			// is in flight, a mismatching expansion needs no offset entries.
			if (!matched && !filled && count && folded[previous ? count - 1 : 0] != at(0)) continue;
			for (size_t i = 0; i < count; ++i) {
				const auto ch = folded[previous ? count - 1 - i : i];
				if (filled == key.size()) sourceBytes -= widths[slot];
				else ++filled;
				widths[slot] = static_cast<uint8_t>(i ? 0 : width);
				if (!i) sourceBytes += width;
				if (++slot == key.size()) slot = 0;
				if (advance(ch) && i + 1 == count && widths[slot]) {
					length = static_cast<Sci::Position>(sourceBytes);
					const auto position = previous ? cursor : cursor - length;
					if (document.MatchesWordOptions(word, wordStart, position, length)) return {position, limit};
				}
			}
			// Once all candidates fail, no offsets from this scalar can
			// contribute to a future hit. Re-enable the ASCII path.
			if (!matched) filled = slot = sourceBytes = 0;
		}
	}
	continuation = limit;
	return {-1, limit};
}

std::pair<Sci::Position, Sci::Position> Document::FindLiteralSlice(Sci::Position cursor, Sci::Position origin,
	const LiteralPattern &pattern, Sci::Position &length, CaseFolder &folder, bool previous) const {
	const Sci::Position end = previous ? 0 : LengthNoExcept();
	cursor = MovePositionOutsideChar(cursor, previous ? -1 : 1, false);
	if (cursor == end || pattern.bytes.empty()) return {-1, end};
	// Bound scanned bytes independently from actual comparison work. A
	// long pattern with no common prefix should still advance a full slice.
	constexpr Sci::Position span = 32 * 1024;
	auto next = previous ? MovePositionOutsideChar(cursor - std::min(span, cursor), 1, false) :
		MovePositionOutsideChar(cursor + std::min(span, end - cursor), -1, false);
	length = static_cast<Sci::Position>(pattern.bytes.size());
	const auto found = FindLiteral(cursor, previous ? next : end, pattern.bytes.data(), pattern.flags, &length, next, &folder,
		previous ? MovePositionOutsideChar(origin, -1, false) : -1, &next, &pattern);
	return {found, next};
}

Sci::Position Document::FindLiteral(Sci::Position minPos, Sci::Position maxPos, const char *search, FindOption flags,
	Sci::Position *length, Sci::Position candidateEnd, CaseFolder *folder, Sci::Position reverseLimit, Sci::Position *resume, const LiteralPattern *prepared) const {
	// Finish the current comparison before yielding. A reverse continuation
	// starts just before the failed candidate but keeps its original match limit.
	constexpr size_t comparisonBudget = 64 * 1024;
	size_t compared = 0;
	const bool caseSensitive = FlagSet(flags, FindOption::MatchCase);
	const bool word = FlagSet(flags, FindOption::WholeWord);
	const bool wordStart = FlagSet(flags, FindOption::WordStart);
	const bool forward = minPos <= maxPos;
	const int increment = forward ? 1 : -1;

	// Range endpoints should not be inside DBCS characters, but just in case, move them.
	const Sci::Position startPos = MovePositionOutsideChar(minPos, increment, false);
	const Sci::Position endPos = MovePositionOutsideChar(maxPos, increment, false);
	// An entire requested interval may lie inside one UTF-8 scalar.
	if (startPos == endPos) return -1;
	// A cooperative caller may stop before the last candidate without truncating
	// matches or Unicode case-fold/whole-word lookahead across that boundary.
	const Sci::Position candidateLimit = forward && candidateEnd >= 0 ?
		std::clamp(candidateEnd, startPos, endPos) : endPos;

	// Compute actual search ranges needed
	const Sci::Position lengthFind = *length;
	// For long repetitive patterns inside a single word the comparison
	// budget can expire on every candidate before boundary rejection.
	const bool checkStart = prepared && (word || wordStart) && lengthFind >= 64;

	//Platform::DebugPrintf("Find %d %d %s %d\n", startPos, endPos, ft->lpstrText, lengthFind);
	const Sci::Position limitPos = reverseLimit >= 0 ? reverseLimit : std::max(startPos, endPos);
	Sci::Position pos = startPos;
	if (!forward) {
		// Back all of a character
		pos = NextPosition(pos, increment);
	}
	const SplitView cbView = cb.AllView();
	if (caseSensitive) {
		const Sci::Position endSearch = forward ? std::min(endPos - lengthFind + 1, candidateLimit) : endPos;
		const unsigned char charStartSearch =  search[0];
		if (forward && ((0 == dbcsCodePage) || (CpUtf8 == dbcsCodePage && !UTF8IsTrailByte(charStartSearch)))) {
			// This is a fast case where there is no need to test byte values to iterate
			// so becomes the equivalent of a memchr+memcmp loop.
			// UTF-8 search will not be self-synchronizing when starts with trail byte
			const std::string_view suffix(search + 1, lengthFind - 1);
			auto probe = prepared ? prepared->probe : 0;
			while (pos < endSearch) {
				// Every candidate must leave room for the entire match. Scanning
				// to limitPos could match beyond the range, including zero past EOF.
				const auto hit = SplitFindChar(cbView, pos + probe, endSearch - pos, static_cast<unsigned char>(search[probe]));
				if (hit < 0) break;
				pos = hit - static_cast<Sci::Position>(probe);
				if ((!probe || cbView.CharAt(pos) == search[0]) && (lengthFind < 8 || cbView.CharAt(pos + lengthFind - 1) == search[lengthFind - 1]) &&
					(!checkStart || IsWordStartAt(pos)) && SplitMatch(cbView, pos + 1, suffix, compared) && MatchesWordOptions(word, wordStart, pos, lengthFind)) {
					return pos;
				}
				// Repeated first bytes can turn memchr into a call per byte.
				// Switch once when the nearby candidates all fail.
				if (prepared && !probe && lengthFind > 1 && lengthFind < 8 && compared >= 8 && pos - startPos < 16)
					probe = static_cast<size_t>(lengthFind - 1);
				pos++;
				if (resume && compared >= comparisonBudget) {
					*resume = pos;
					return -1;
				}
			}
		} else {
			int untilProbe = 8;
			while (forward ? (pos < endSearch) : (pos >= endSearch)) {
				// Probe from the right in bounded blocks. Synchronous FindText
				// can cover the entire document even when the next hit is close.
				if (!forward && (prepared || dbcsCodePage == CpUtf8) && --untilProbe == 0 && pos - endSearch >= 64) {
					const auto last = std::min(pos, std::min(limitPos, LengthNoExcept()) - lengthFind);
					if (last < endSearch) break;
					const auto first = std::max(endSearch, last - 8191);
					const auto starts = last - first + 1;
					const auto offset = lengthFind - 1;
					if (SplitFindChar(cbView, first, starts, charStartSearch) < 0 ||
						(offset > 0 && offset < 15 && SplitFindChar(cbView, first + offset, starts,
							static_cast<unsigned char>(search[offset])) < 0)) {
						if (first == endSearch) break;
						pos = NextPosition(first, -1);
						untilProbe = 1;
						continue;
					}
					// A possible hit needs scalar comparisons, nearest first.
					untilProbe = 1024;
				}
				const unsigned char leadByte = cbView.CharAt(pos);
				if (leadByte == charStartSearch) {
					bool found = lengthFind <= limitPos - pos && (!checkStart || IsWordStartAt(pos)) &&
						(!prepared || !prepared->probe || cbView.CharAt(pos + prepared->probe) == search[prepared->probe]) &&
						(lengthFind < 8 || cbView.CharAt(pos + lengthFind - 1) == search[lengthFind - 1]);
					// SplitMatch could be called here but it is slower with g++ -O2
					for (int indexSearch = 1; (indexSearch < lengthFind) && found; indexSearch++) {
						++compared;
						found = cbView.CharAt(pos + indexSearch) == search[indexSearch];
					}
					if (found && MatchesWordOptions(word, wordStart, pos, lengthFind)) {
						return pos;
					}
				}
				if (resume && !forward && compared >= comparisonBudget) {
					*resume = pos;
					return -1;
				}
				if (forward && UTF8IsAscii(leadByte)) {
					pos++;
				} else if (!forward && dbcsCodePage == CpUtf8 && pos > 0 && pos > endSearch && UTF8IsAscii(cbView.CharAt(pos - 1))) {
					--pos;
				} else {
					if (dbcsCodePage) {
						if (!NextCharacter(pos, increment)) {
							break;
						}
					} else {
						pos += increment;
					}
				}
			}
		}
	} else if (CpUtf8 == dbcsCodePage) {
		constexpr size_t maxFoldingExpansion = 4;
		std::vector<char> storage;
		if (!prepared) storage.resize(((lengthFind+1) * UTF8MaxBytes * maxFoldingExpansion) + 1);
		const size_t lenSearch = prepared ? prepared->folded.size() :
			folder->Fold(storage.data(), storage.size(), search, lengthFind);
		const std::string_view searchThing(prepared ? prepared->folded.data() : storage.data(), lenSearch);
		Sci::Position asciiEnd = -1;
		const bool shortKey = lenSearch && lenSearch < 16;
		int untilProbe = 8;
		while (forward ? (pos < candidateLimit) : (pos >= endPos)) {
			// On repetitive input, reject mismatches by the final byte only
			// inside a verified ASCII run. Other UTF-8 folds can change width.
			// If a single comparison can exhaust the slice, set up the
			// filter immediately instead of restarting at every byte.
			// Reverse candidates extend the known run one ASCII byte
			// at a time. Crossing a Unicode character ends it in either
			// direction, without disabling the filter for the next run.
			if (asciiEnd >= 0 && !UTF8IsAscii(cbView.CharAt(pos))) asciiEnd = -1;
			if (prepared && lenSearch >= 16 && asciiEnd < 0 && (compared >= 32 || lenSearch >= comparisonBudget)
				&& UTF8IsAscii(cbView.CharAt(pos))) {
				const auto base = pos;
				const auto span = forward ? candidateLimit - pos : 0;
				const auto bytes = std::min(static_cast<size_t>(limitPos - base), static_cast<size_t>(span) + lenSearch);
				const auto start = static_cast<size_t>(base);
				const auto left = start < cbView.length1 ? std::min(bytes, cbView.length1 - start) : 0;
				size_t run = left ? ASCIIPrefixLength({cbView.segment1 + start, left}) : 0;
				if (run == left && left < bytes)
					run += ASCIIPrefixLength({cbView.segment2 + start + left, bytes - left});
				asciiEnd = base + static_cast<Sci::Position>(run);
			}
			if ((asciiEnd > pos && (lenSearch <= static_cast<size_t>(asciiEnd - pos) ?
				(searchThing.back() != MakeLowerCase(cbView.CharAt(pos + lenSearch - 1)) ||
				 (prepared->probe && searchThing[prepared->probe] != MakeLowerCase(cbView.CharAt(pos + prepared->probe)))) :
				asciiEnd == limitPos)) || (checkStart && !IsWordStartAt(pos))) {
				if (forward && UTF8IsAscii(cbView.CharAt(pos))) ++pos;
				else if (forward) pos = NextPosition(pos, 1);
				else if (!NextCharacter(pos, -1)) break;
				continue;
			}
			int widthFirstCharacter = 1;
			Sci::Position posIndexDocument = pos;
			size_t indexSearch = 0;
			bool characterMatches = true;
			while (indexSearch < lenSearch) {
				const unsigned char leadByte = cbView.CharAt(posIndexDocument);
				int widthChar = 1;
				size_t lenFlat = 1;
				if (UTF8IsAscii(leadByte)) {
					if ((posIndexDocument + 1) > limitPos) {
						break;
					}
					characterMatches = searchThing[indexSearch] == MakeLowerCase(leadByte);
				} else {
					char bytes[UTF8MaxBytes]{ static_cast<char>(leadByte) };
					const int widthCharBytes = UTF8BytesOfLead[leadByte];
					for (int b = 1; b < widthCharBytes; b++) {
						bytes[b] = cbView.CharAt(posIndexDocument + b);
					}
					widthChar = UTF8Classify(bytes, widthCharBytes) & UTF8MaskWidth;
					if (!indexSearch) {	// First character
						widthFirstCharacter = widthChar;
					}
					if ((posIndexDocument + widthChar) > limitPos) {
						break;
					}
					char folded[(UTF8MaxBytes * maxFoldingExpansion) + 1];
					lenFlat = folder->Fold(folded, sizeof(folded), bytes, widthChar);
					characterMatches = lenFlat <= lenSearch - indexSearch &&
						0 == memcmp(folded, searchThing.data() + indexSearch, lenFlat);
				}
				if (!characterMatches) {
					break;
				}
				posIndexDocument += widthChar;
				indexSearch += lenFlat;
			}
			if (characterMatches && (indexSearch == lenSearch)) {
				if (MatchesWordOptions(word, wordStart, pos, posIndexDocument - pos)) {
					*length = posIndexDocument - pos;
					return pos;
				}
			}
			compared += indexSearch;
			if (resume && compared >= comparisonBudget) {
				*resume = forward ? pos + widthFirstCharacter : pos;
				return -1;
			}
			if (forward) {
				pos += widthFirstCharacter;
			} else {
				if (!NextCharacter(pos, increment)) {
					break;
				}
			}
			// Avoid probing for dense hits. After a failed word probe, try
			// at least eight more candidates before looking ahead again.
			if (shortKey && --untilProbe == 0) {
				untilProbe = 8;
				const auto available = forward ? candidateLimit - pos : pos - endPos + 1;
				auto skipped = SkipFoldedMisses(cbView, pos, available, searchThing.front(), forward);
				if (!skipped && available >= 32 && searchThing.front() != searchThing.back()) {
					// A frequent first byte (e.g. "aaaa" searched for "az")
					// defeats the prefix probe. The last folded byte is a safe
					// filter only for candidates wholly inside this ASCII run.
					const auto tail = static_cast<Sci::Position>(lenSearch - 1);
					if (forward || limitPos - pos > tail) {
						const auto run = SkipFoldedMisses(cbView, forward ? pos : pos + tail, available, searchThing.back(), forward);
						skipped = std::max<Sci::Position>(0, run - tail);
					}
				}
				if (forward) {
					pos += skipped;
				} else if (skipped) {
					// The scalar preceding the ASCII run may occupy several bytes.
					pos -= skipped - 1;
					if (!NextCharacter(pos, -1)) break;
				}
			}
		}
	} else if (dbcsCodePage) {
		constexpr size_t maxBytesCharacter = 2;
		constexpr size_t maxFoldingExpansion = 4;
		std::vector<char> searchThing(((lengthFind+1) * maxBytesCharacter * maxFoldingExpansion) + 1);
		const size_t lenSearch = folder->Fold(searchThing.data(), searchThing.size(), search, lengthFind);
		while (forward ? (pos < candidateLimit) : (pos >= endPos)) {
			int widthFirstCharacter = 0;
			Sci::Position indexDocument = 0;
			size_t indexSearch = 0;
			bool characterMatches = true;
			while (((pos + indexDocument) < limitPos) &&
				(indexSearch < lenSearch)) {
				const unsigned char leadByte = cbView.CharAt(pos + indexDocument);
				const int widthChar = (!UTF8IsAscii(leadByte) && IsDBCSLeadByteNoExcept(leadByte)) ? 2 : 1;
				if (!widthFirstCharacter) {
					widthFirstCharacter = widthChar;
				}
				if ((pos + indexDocument + widthChar) > limitPos) {
					break;
				}
				size_t lenFlat = 1;
				if (widthChar == 1) {
					characterMatches = searchThing[indexSearch] == MakeLowerCase(leadByte);
				} else {
					const char bytes[maxBytesCharacter + 1] {
						static_cast<char>(leadByte),
						cbView.CharAt(pos + indexDocument + 1)
					};
					char folded[(maxBytesCharacter * maxFoldingExpansion) + 1];
					lenFlat = folder->Fold(folded, sizeof(folded), bytes, widthChar);
					// memcmp may examine lenFlat bytes in both arguments so assert it doesn't read past end of searchThing
					assert((indexSearch + lenFlat) <= searchThing.size());
					// Does folded match the buffer
					characterMatches = 0 == memcmp(folded, searchThing.data() + indexSearch, lenFlat);
				}
				if (!characterMatches) {
					break;
				}
				indexDocument += widthChar;
				indexSearch += lenFlat;
			}
			if (characterMatches && (indexSearch == lenSearch)) {
				if (MatchesWordOptions(word, wordStart, pos, indexDocument)) {
					*length = indexDocument;
					return pos;
				}
			}
			if (forward) {
				pos += widthFirstCharacter;
			} else {
				if (!NextCharacter(pos, increment)) {
					break;
				}
			}
		}
	} else {
		const Sci::Position endSearch = forward ? std::min(endPos - lengthFind + 1, candidateLimit) : endPos;
		std::vector<char> searchThing(lengthFind + 1);
		folder->Fold(searchThing.data(), searchThing.size(), search, lengthFind);
		while (forward ? (pos < endSearch) : (pos >= endSearch)) {
			bool found = lengthFind <= limitPos - pos;
			for (int indexSearch = 0; (indexSearch < lengthFind) && found; indexSearch++) {
				const char ch = cbView.CharAt(pos + indexSearch);
				const char chTest = searchThing[indexSearch];
				if (UTF8IsAscii(ch)) {
					found = chTest == MakeLowerCase(ch);
				} else {
					char folded[2];
					folder->Fold(folded, sizeof(folded), &ch, 1);
					found = folded[0] == chTest;
				}
			}
			if (found && MatchesWordOptions(word, wordStart, pos, lengthFind)) {
				return pos;
			}
			pos += increment;
		}
	}
	//Platform::DebugPrintf("Not found\n");
	return -1;
}

const char *Document::SubstituteByPosition(const char *text, Sci::Position *length) {
	if (regex) {
		return regex->SubstituteByPosition(this, text, length);
	}
	return nullptr;
}

LineCharacterIndexType Document::LineCharacterIndex() const noexcept {
	return cb.LineCharacterIndex();
}

void Document::AllocateLineCharacterIndex(LineCharacterIndexType lineCharacterIndex) {
	cb.AllocateLineCharacterIndex(lineCharacterIndex);
}

void Document::ReleaseLineCharacterIndex(LineCharacterIndexType lineCharacterIndex) {
	cb.ReleaseLineCharacterIndex(lineCharacterIndex);
}

Sci::Line Document::LinesTotal() const noexcept {
	return cb.Lines();
}

void Document::AllocateLines(Sci::Line lines) {
	cb.AllocateLines(lines);
}

void Document::SetDefaultCharClasses(bool includeWordClass) {
	charClass.SetDefaultCharClasses(includeWordClass);
}

void Document::SetCharClasses(const unsigned char *chars, CharacterClass newCharClass) {
	charClass.SetCharClasses(chars, newCharClass);
}

int Document::GetCharsOfClass(CharacterClass characterClass, unsigned char *buffer) const {
	return charClass.GetCharsOfClass(characterClass, buffer);
}

void Document::SetCharacterCategoryOptimization(int countCharacters) {
	charMap.Optimize(countCharacters);
}

int Document::CharacterCategoryOptimization() const noexcept {
	return charMap.Size();
}

void SCI_METHOD Document::StartStyling(Sci_Position position) {
	endStyled = position;
}

bool SCI_METHOD Document::SetStyleFor(Sci_Position length, char style) {
	if (length < 0) return false;
	if (enteredStyling != 0) {
		return false;
	}
	enteredStyling++;
	const ChangedRange cr = cb.SetStyleFor(endStyled, length, style);
	if (!cr.Empty()) {
		const DocModification mh(ModificationFlags::ChangeStyle | ModificationFlags::User,
			                cr.start, cr.end - cr.start + 1);
		NotifyModified(mh);
	}
	endStyled += length;
	enteredStyling--;
	return true;
}

bool SCI_METHOD Document::SetStyles(Sci_Position length, const char *styles) {
	if (length < 0 || (!styles && length != 0)) return false;
	if (enteredStyling != 0) {
		return false;
	}
	enteredStyling++;
	const ChangedRange cr = cb.SetStyles(endStyled, styles, length);
	endStyled += length;
	if (!cr.Empty()) {
		const DocModification mh(ModificationFlags::ChangeStyle | ModificationFlags::User,
			                cr.start, cr.end - cr.start + 1);
		NotifyModified(mh);
	}
	enteredStyling--;
	return true;
}

void Document::EnsureStyledTo(Sci::Position pos) {
	if ((enteredStyling == 0) && (pos > GetEndStyled())) {
		if (pli && !pli->UseContainerLexing()) {
			const Sci::Position endStyledTo = LineStartPosition(GetEndStyled());
			pli->Colourise(endStyledTo, pos);
		} else {
			// Ask the watchers to style, and stop as soon as one responds.
			ForEachWatcher([&](WatcherWithUserData watcher) {
				if (pos > GetEndStyled())
					watcher.watcher->NotifyStyleNeeded(this, watcher.userData, pos);
			});
		}
	}
}

void Document::NotifyStylingCompleted() {
	ForEachWatcher([&](WatcherWithUserData watcher) {
		watcher.watcher->NotifyStylingCompleted(this, watcher.userData);
	});
}

bool Document::EnsureStyledToWithinLimit(Sci::Position pos, Sci::Position maximumBytes) {
	if (pos <= GetEndStyled()) return true;
	// Native lexing restarts the partially styled line, including bytes that
	// already have styles. Bound that complete range, not just its suffix.
	const auto stylingStart = LineStartPosition(GetEndStyled());
	if (maximumBytes < 0 || pos - stylingStart > maximumBytes) return false;
	EnsureStyledTo(pos);
	return GetEndStyled() >= pos;
}

void Document::StyleToAdjustingLineDuration(Sci::Position pos) {
	const Sci::Position stylingStart = GetEndStyled();
	ElapsedPeriod epStyling;
	EnsureStyledTo(pos);
	durationStyleOneByte.AddSample(pos - stylingStart, epStyling.Duration());
}

LexInterface *Document::GetLexInterface() const noexcept {
	return pli.get();
}

void Document::SetLexInterface(std::unique_ptr<LexInterface> pLexInterface) noexcept {
	pli = std::move(pLexInterface);
}

void Document::SetViewState(void *view, ViewStateShared pVSS) {
	if (pVSS) {
		viewData[view] = std::move(pVSS);
	} else {
		viewData.erase(view);
	}
}

ViewStateShared Document::GetViewState(void *view) const noexcept {
	try {
		const std::map<void *, ViewStateShared>::const_iterator it = viewData.find(view);

		if (it != viewData.end()) {
			return it->second;
		}
	} catch (...) {
	}
	return {};
}

void Document::TruncateUndoComments(int action) {
	for (auto &[key, value] : viewData) {
		value->TruncateUndo(action);
	}
}

int SCI_METHOD Document::SetLineState(Sci_Position line, int state) {
	const int statePrevious = States()->SetLineState(line, state, LinesTotal());
	if (state != statePrevious) {
		const DocModification mh(ModificationFlags::ChangeLineState, LineStart(line), 0, 0, nullptr,
			static_cast<Sci::Line>(line));
		NotifyModified(mh);
	}
	return statePrevious;
}

int SCI_METHOD Document::GetLineState(Sci_Position line) const {
	return States()->GetLineState(line);
}

Sci::Line Document::GetMaxLineState() const noexcept {
	return States()->GetMaxLineState();
}

void SCI_METHOD Document::ChangeLexerState(Sci_Position start, Sci_Position end) {
	const DocModification mh(ModificationFlags::LexerState, start,
		end-start, 0, nullptr, 0);
	NotifyModified(mh);
}

StyledText Document::MarginStyledText(Sci::Line line) const noexcept {
	const LineAnnotation *pla = Margins();
	return StyledText(pla->Length(line), pla->Text(line),
		pla->MultipleStyles(line), pla->Style(line), pla->Styles(line));
}

void Document::MarginSetText(Sci::Line line, const char *text) {
	Margins()->SetText(line, text);
	const DocModification mh(ModificationFlags::ChangeMargin, LineStart(line),
		0, 0, nullptr, line);
	NotifyModified(mh);
}

void Document::MarginSetStyle(Sci::Line line, int style) {
	Margins()->SetStyle(line, style);
	NotifyModified(DocModification(ModificationFlags::ChangeMargin, LineStart(line),
		0, 0, nullptr, line));
}

void Document::MarginSetStyles(Sci::Line line, const unsigned char *styles) {
	Margins()->SetStyles(line, styles);
	NotifyModified(DocModification(ModificationFlags::ChangeMargin, LineStart(line),
		0, 0, nullptr, line));
}

void Document::MarginClearAll() {
	const Sci::Line maxEditorLine = LinesTotal();
	for (Sci::Line l=0; l<maxEditorLine; l++)
		MarginSetText(l, nullptr);
	// Free remaining data
	Margins()->ClearAll();
}

StyledText Document::AnnotationStyledText(Sci::Line line) const noexcept {
	const LineAnnotation *pla = Annotations();
	return StyledText(pla->Length(line), pla->Text(line),
		pla->MultipleStyles(line), pla->Style(line), pla->Styles(line));
}

void Document::AnnotationSetText(Sci::Line line, const char *text) {
	if (line >= 0 && line < LinesTotal()) {
		const Sci::Line linesBefore = AnnotationLines(line);
		Annotations()->SetText(line, text);
		const int linesAfter = AnnotationLines(line);
		DocModification mh(ModificationFlags::ChangeAnnotation, LineStart(line),
			0, 0, nullptr, line);
		mh.annotationLinesAdded = linesAfter - linesBefore;
		NotifyModified(mh);
	}
}

void Document::AnnotationSetStyle(Sci::Line line, int style) {
	if (line >= 0 && line < LinesTotal()) {
		Annotations()->SetStyle(line, style);
		const DocModification mh(ModificationFlags::ChangeAnnotation, LineStart(line),
			0, 0, nullptr, line);
		NotifyModified(mh);
	}
}

void Document::AnnotationSetStyles(Sci::Line line, const unsigned char *styles) {
	if (line >= 0 && line < LinesTotal()) {
		Annotations()->SetStyles(line, styles);
	}
}

int Document::AnnotationLines(Sci::Line line) const noexcept {
	return Annotations()->Lines(line);
}

void Document::AnnotationClearAll() {
	if (Annotations()->Empty()) {
		return;
	}
	const Sci::Line maxEditorLine = LinesTotal();
	for (Sci::Line l=0; l<maxEditorLine; l++)
		AnnotationSetText(l, nullptr);
	// Free remaining data
	Annotations()->ClearAll();
}

StyledText Document::EOLAnnotationStyledText(Sci::Line line) const noexcept {
	const LineAnnotation *pla = EOLAnnotations();
	return StyledText(pla->Length(line), pla->Text(line),
		pla->MultipleStyles(line), pla->Style(line), pla->Styles(line));
}

void Document::EOLAnnotationSetText(Sci::Line line, const char *text) {
	if (line >= 0 && line < LinesTotal()) {
		EOLAnnotations()->SetText(line, text);
		const DocModification mh(ModificationFlags::ChangeEOLAnnotation, LineStart(line),
			0, 0, nullptr, line);
		NotifyModified(mh);
	}
}

void Document::EOLAnnotationSetStyle(Sci::Line line, int style) {
	if (line >= 0 && line < LinesTotal()) {
		EOLAnnotations()->SetStyle(line, style);
		const DocModification mh(ModificationFlags::ChangeEOLAnnotation, LineStart(line),
			0, 0, nullptr, line);
		NotifyModified(mh);
	}
}

void Document::EOLAnnotationClearAll() {
	if (EOLAnnotations()->Empty()) {
		return;
	}
	const Sci::Line maxEditorLine = LinesTotal();
	for (Sci::Line l=0; l<maxEditorLine; l++)
		EOLAnnotationSetText(l, nullptr);
	// Free remaining data
	EOLAnnotations()->ClearAll();
}

void Document::IncrementStyleClock() noexcept {
	// Cyclic increment to detect changes to styles
	constexpr Sci::Position styleClockMax = 0x100000;
	styleClock = (styleClock + 1) % styleClockMax;
}

void SCI_METHOD Document::DecorationSetCurrentIndicator(int indicator) {
	decorations->SetCurrentIndicator(indicator);
}

void SCI_METHOD Document::DecorationFillRange(Sci_Position position, int value, Sci_Position fillLength) {
	const FillResult<Sci::Position> fr = decorations->FillRange(
		position, value, fillLength);
	if (fr.changed) {
		const DocModification mh(ModificationFlags::ChangeIndicator | ModificationFlags::User,
							fr.position, fr.fillLength);
		NotifyModified(mh);
	}
}

void Document::ObserveSnapshot(const std::shared_ptr<SnapshotObserver> &observer) {
	std::erase_if(snapshotObservers, [](const auto &weak) { return weak.expired(); });
	snapshotObservers.emplace_back(observer);
}

bool Document::HasOtherView(const DocWatcher *view) const noexcept {
	return std::any_of(watchers.begin(), watchers.end(), [view](const WatcherWithUserData &entry) {
		return !entry.beforeViews && entry.watcher != view;
	});
}

bool Document::AddWatcher(DocWatcher *watcher, void *userData, bool beforeViews) {
	WatcherWithUserData wwud(watcher, userData);
	wwud.beforeViews = beforeViews;
	const std::vector<WatcherWithUserData>::iterator it =
		std::find(watchers.begin(), watchers.end(), wwud);
	if (it != watchers.end())
		return false;
	if (beforeViews) {
		watchers.insert(watchers.begin(), wwud);
		// New registrations only participate in subsequent notifications.
		for (auto *cursor = activeCursor; cursor; cursor = cursor->previous) {
			++cursor->next;
			++cursor->end;
		}
	} else {
		watchers.push_back(wwud);
	}
	return true;
}

bool Document::RemoveWatcher(DocWatcher *watcher, void *userData) noexcept {
	try {
		// This can never fail as WatcherWithUserData constructor and == are noexcept
		// but std::find is not noexcept.
		const std::vector<WatcherWithUserData>::iterator it =
			std::find(watchers.begin(), watchers.end(), WatcherWithUserData(watcher, userData));
		if (it != watchers.end()) {
			const size_t index = it - watchers.begin();
			for (auto *cursor = activeCursor; cursor; cursor = cursor->previous) {
				if (index < cursor->next) --cursor->next;
				if (index < cursor->end) --cursor->end;
			}
			watchers.erase(it);
			return true;
		}
	} catch (...) {
		// Ignore any exception
	}
	return false;
}

void Document::NotifyModifyAttempt() {
	ForEachWatcher([&](WatcherWithUserData watcher) {
		watcher.watcher->NotifyModifyAttempt(this, watcher.userData);
	});
}

void Document::NotifySavePoint(bool atSavePoint) {
	ForEachWatcher([&](WatcherWithUserData watcher) {
		watcher.watcher->NotifySavePoint(this, watcher.userData, atSavePoint);
	});
}

void Document::NotifyTransactionAborted() noexcept {
	ForEachWatcher([&](WatcherWithUserData watcher) {
		watcher.watcher->NotifyTransactionAborted(this, watcher.userData);
	});
}

void Document::NotifyGroupCompleted() noexcept {
	ForEachWatcher([&](WatcherWithUserData watcher) {
		watcher.watcher->NotifyGroupCompleted(this, watcher.userData);
	});
}

void Document::NotifyModified(DocModification mh) {
	// The epoch belongs to actual style data, independent of the number of
	// attached editors. A container styling request may make no changes.
	if (FlagSet(mh.modificationType, ModificationFlags::ChangeStyle))
		IncrementStyleClock();
	if (!snapshotObservers.empty() && FlagSet(mh.modificationType,
		ModificationFlags::BeforeDelete | ModificationFlags::DeleteText | ModificationFlags::InsertText)) {
		std::erase_if(snapshotObservers, [&](const auto &weak) {
			const auto snapshot = weak.lock();
			if (!snapshot) return true;
			snapshot->Observe(mh);
			return false;
		});
	}
	// Atomic publication already swapped in the replacement's decorations.
	// Its synthetic notifications update watchers, not those final-sized runs.
	if (!atomicReplacement) {
		try {
			if (FlagSet(mh.modificationType, ModificationFlags::InsertText)) {
				decorations->InsertSpace(mh.position, mh.length);
			} else if (FlagSet(mh.modificationType, ModificationFlags::DeleteText)) {
				decorations->DeleteRange(mh.position, mh.length);
			}
		} catch (const std::bad_alloc &) {
			// Inline replacements can roll back. Other edits have committed:
			// discard partial highlights so journals and views still see the edit.
			if (publication.edits) throw;
			decorations->Reset(LengthNoExcept());
		}
	}
	ForEachWatcher([&](WatcherWithUserData watcher) {
		watcher.watcher->NotifyModified(this, mh, watcher.userData);
	});
}

bool Document::IsWordPartSeparator(unsigned int ch) const {
	return (WordCharacterClass(ch) == CharacterClass::word) && IsPunctuation(ch);
}

Sci::Position Document::WordPartLeft(Sci::Position pos) const {
	if (pos > 0) {
		pos -= CharacterBefore(pos).widthBytes;
		CharacterExtracted ceStart = CharacterAfter(pos);
		if (IsWordPartSeparator(ceStart.character)) {
			while (pos > 0 && IsWordPartSeparator(CharacterAfter(pos).character)) {
				pos -= CharacterBefore(pos).widthBytes;
			}
		}
		if (pos > 0) {
			ceStart = CharacterAfter(pos);
			pos -= CharacterBefore(pos).widthBytes;
			if (IsLowerCase(ceStart.character)) {
				while (pos > 0 && IsLowerCase(CharacterAfter(pos).character))
					pos -= CharacterBefore(pos).widthBytes;
				if (!IsUpperCase(CharacterAfter(pos).character) && !IsLowerCase(CharacterAfter(pos).character))
					pos += CharacterAfter(pos).widthBytes;
			} else if (IsUpperCase(ceStart.character)) {
				while (pos > 0 && IsUpperCase(CharacterAfter(pos).character))
					pos -= CharacterBefore(pos).widthBytes;
				if (!IsUpperCase(CharacterAfter(pos).character))
					pos += CharacterAfter(pos).widthBytes;
			} else if (IsADigit(ceStart.character)) {
				while (pos > 0 && IsADigit(CharacterAfter(pos).character))
					pos -= CharacterBefore(pos).widthBytes;
				if (!IsADigit(CharacterAfter(pos).character))
					pos += CharacterAfter(pos).widthBytes;
			} else if (IsPunctuation(ceStart.character)) {
				while (pos > 0 && IsPunctuation(CharacterAfter(pos).character))
					pos -= CharacterBefore(pos).widthBytes;
				if (!IsPunctuation(CharacterAfter(pos).character))
					pos += CharacterAfter(pos).widthBytes;
			} else if (IsASpace(ceStart.character)) {
				while (pos > 0 && IsASpace(CharacterAfter(pos).character))
					pos -= CharacterBefore(pos).widthBytes;
				if (!IsASpace(CharacterAfter(pos).character))
					pos += CharacterAfter(pos).widthBytes;
			} else if (!IsASCII(ceStart.character)) {
				while (pos > 0 && !IsASCII(CharacterAfter(pos).character))
					pos -= CharacterBefore(pos).widthBytes;
				if (IsASCII(CharacterAfter(pos).character))
					pos += CharacterAfter(pos).widthBytes;
			} else {
				pos += CharacterAfter(pos).widthBytes;
			}
		}
	}
	return pos;
}

Sci::Position Document::WordPartRight(Sci::Position pos) const {
	CharacterExtracted ceStart = CharacterAfter(pos);
	const Sci::Position length = LengthNoExcept();
	if (IsWordPartSeparator(ceStart.character)) {
		while (pos < length && IsWordPartSeparator(CharacterAfter(pos).character))
			pos += CharacterAfter(pos).widthBytes;
		ceStart = CharacterAfter(pos);
	}
	if (!IsASCII(ceStart.character)) {
		while (pos < length && !IsASCII(CharacterAfter(pos).character))
			pos += CharacterAfter(pos).widthBytes;
	} else if (IsLowerCase(ceStart.character)) {
		while (pos < length && IsLowerCase(CharacterAfter(pos).character))
			pos += CharacterAfter(pos).widthBytes;
	} else if (IsUpperCase(ceStart.character)) {
		if (IsLowerCase(CharacterAfter(pos + ceStart.widthBytes).character)) {
			pos += CharacterAfter(pos).widthBytes;
			while (pos < length && IsLowerCase(CharacterAfter(pos).character))
				pos += CharacterAfter(pos).widthBytes;
		} else {
			while (pos < length && IsUpperCase(CharacterAfter(pos).character))
				pos += CharacterAfter(pos).widthBytes;
		}
		if (IsLowerCase(CharacterAfter(pos).character) && IsUpperCase(CharacterBefore(pos).character))
			pos -= CharacterBefore(pos).widthBytes;
	} else if (IsADigit(ceStart.character)) {
		while (pos < length && IsADigit(CharacterAfter(pos).character))
			pos += CharacterAfter(pos).widthBytes;
	} else if (IsPunctuation(ceStart.character)) {
		while (pos < length && IsPunctuation(CharacterAfter(pos).character))
			pos += CharacterAfter(pos).widthBytes;
	} else if (IsASpace(ceStart.character)) {
		while (pos < length && IsASpace(CharacterAfter(pos).character))
			pos += CharacterAfter(pos).widthBytes;
	} else {
		pos += CharacterAfter(pos).widthBytes;
	}
	return pos;
}

Sci::Position Document::ExtendStyleRange(Sci::Position pos, int delta, bool singleLine) noexcept {
	const char sStart = cb.StyleAt(pos);
	if (delta < 0) {
		while (pos > 0 && (cb.StyleAt(pos) == sStart) && (!singleLine || !IsEOLCharacter(cb.CharAt(pos))))
			pos--;
		pos++;
	} else {
		while (pos < (LengthNoExcept()) && (cb.StyleAt(pos) == sStart) && (!singleLine || !IsEOLCharacter(cb.CharAt(pos))))
			pos++;
	}
	return pos;
}

namespace {

constexpr char BraceOpposite(char ch) noexcept {
	switch (ch) {
	case '(':
		return ')';
	case ')':
		return '(';
	case '[':
		return ']';
	case ']':
		return '[';
	case '{':
		return '}';
	case '}':
		return '{';
	case '<':
		return '>';
	case '>':
		return '<';
	default:
		return '\0';
	}
}

}

// TODO: should be able to extend styled region to find matching brace
Sci::Position Document::BraceMatch(Sci::Position position, Sci::Position /*maxReStyle*/, Sci::Position startPos, bool useStartPos) noexcept {
	const unsigned char chBrace = CharAt(position);
	const unsigned char chSeek = BraceOpposite(chBrace);
	if (chSeek == '\0')
		return -1;
	const Sci::Position styleBoundary = GetEndStyled();
	const bool originStyled = position < styleBoundary;
	const int styBrace = StyleIndexAt(position);
	int direction = -1;
	if (AnyOf(chBrace, '(', '[', '{', '<'))
		direction = 1;
	int depth = 1;
	position = useStartPos ? startPos : position + direction;

	// Avoid using MovePositionOutsideChar to check DBCS trail byte
	unsigned char maxSafeChar = UCHAR_MAX;
	if (dbcsCodePage != 0 && dbcsCodePage != CpUtf8) {
		maxSafeChar = std::max<unsigned char>(DBCSMinTrailByte(), 1) - 1;
	}

	while ((position >= 0) && (position < LengthNoExcept())) {
		const unsigned char chAtPos = CharAt(position);
		if (AnyOf(chAtPos, chBrace, chSeek)) {
			if ((!originStyled || (position >= styleBoundary) || (StyleIndexAt(position) == styBrace)) &&
				(chAtPos <= maxSafeChar || position == MovePositionOutsideChar(position, direction, false))) {
				depth += (chAtPos == chBrace) ? 1 : -1;
				if (depth == 0)
					return position;
			}
		}
		position += direction;
	}
	return -1;
}

/**
 * Implementation of RegexSearchBase for the default built-in regular expression engine
 */
class BuiltinRegex : public RegexSearchBase {
public:
	explicit BuiltinRegex(CharClassify *charClassTable) : search(charClassTable) {}

	Sci::Position FindText(Document *doc, Sci::Position minPos, Sci::Position maxPos, const char *s,
                        bool caseSensitive, bool word, bool wordStart, FindOption flags,
                        Sci::Position *length) override;

	const char *SubstituteByPosition(Document *doc, const char *text, Sci::Position *length) override;

private:
	RESearch search;
	std::string substituted;
};

namespace {

/**
* RESearchRange keeps track of search range.
*/
class RESearchRange {
public:
	int increment;
	Sci::Position startPos;
	Sci::Position endPos;
	Sci::Line lineRangeStart;
	Sci::Line lineRangeEnd;
	Sci::Line lineRangeBreak;
	RESearchRange(const Document *doc, Sci::Position minPos, Sci::Position maxPos) noexcept {
		increment = (minPos <= maxPos) ? 1 : -1;

		// Range endpoints should not be inside DBCS characters or between a CR and LF,
		// but just in case, move them.
		startPos = doc->MovePositionOutsideChar(minPos, 1, true);
		endPos = doc->MovePositionOutsideChar(maxPos, 1, true);

		lineRangeStart = doc->SciLineFromPosition(startPos);
		lineRangeEnd = doc->SciLineFromPosition(endPos);
		lineRangeBreak = lineRangeEnd + increment;
	}
	[[nodiscard]] Range LineRange(Sci::Line line, Sci::Position lineStartPos, Sci::Position lineEndPos) const noexcept {
		Range range(lineStartPos, lineEndPos);
		if (increment == 1) {
			if (line == lineRangeStart)
				range.start = startPos;
			if (line == lineRangeEnd)
				range.end = endPos;
		} else {
			if (line == lineRangeEnd)
				range.start = endPos;
			if (line == lineRangeStart)
				range.end = startPos;
		}
		return range;
	}
};

// Define a way for the Regular Expression code to access the document
class DocumentIndexer final : public CharacterIndexer {
	Document *pdoc;
	Sci::Position end;
public:
	DocumentIndexer(Document *pdoc_, Sci::Position end_) noexcept :
		pdoc(pdoc_), end(end_) {
	}

	[[nodiscard]] char CharAt(Sci::Position index) const noexcept override {
		if (index < 0 || index >= end) {
			return 0;
		}
		return pdoc->CharAt(index);
	}
	[[nodiscard]] Sci::Position MovePositionOutsideChar(Sci::Position pos, Sci::Position moveDir) const noexcept override {
		return pdoc->MovePositionOutsideChar(pos, moveDir, false);
	}
};

#ifndef NO_CXX11_REGEX

class ByteIterator {
public:
	using iterator_category = std::bidirectional_iterator_tag;
	using value_type = char;
	using difference_type = ptrdiff_t;
	using pointer = char*;
	using reference = char&;

	const Document *doc;
	Sci::Position position;

	ByteIterator() noexcept :
		ByteIterator(nullptr) {}
	explicit ByteIterator(const Document *doc_, Sci::Position position_=0) noexcept :
		doc(doc_), position(position_) {
	}
	char operator*() const noexcept {
		return doc->CharAt(position);
	}
	ByteIterator &operator++() noexcept {
		position++;
		return *this;
	}
	ByteIterator operator++(int) noexcept {
		ByteIterator retVal(*this);
		position++;
		return retVal;
	}
	ByteIterator &operator--() noexcept {
		position--;
		return *this;
	}
	bool operator==(const ByteIterator &other) const noexcept {
		return doc == other.doc && position == other.position;
	}
	bool operator!=(const ByteIterator &other) const noexcept {
		return doc != other.doc || position != other.position;
	}
	[[nodiscard]] Sci::Position Pos() const noexcept {
		return position;
	}
	[[nodiscard]] Sci::Position PosRoundUp() const noexcept {
		return position;
	}
};

// On Windows, wchar_t is 16 bits wide and on Unix it is 32 bits wide.
// Would be better to use sizeof(wchar_t) or similar to differentiate
// but easier for now to hard-code platforms.
// C++11 has char16_t and char32_t but neither Clang nor Visual C++
// appear to allow specializing basic_regex over these.

#ifdef _WIN32
#define WCHAR_T_IS_16 1
#else
#define WCHAR_T_IS_16 0
#endif

#if WCHAR_T_IS_16

// On Windows, report non-BMP characters as 2 separate surrogates as that
// matches wregex since it is based on wchar_t.
class UTF8Iterator {
	// These 3 fields determine the iterator position and are used for comparisons
	const Document *doc;
	Sci::Position position;
	size_t characterIndex = 0;
	// Remaining fields are derived from the determining fields so are excluded in comparisons
	unsigned int lenBytes = 0;
	size_t lenCharacters = 0;
	wchar_t buffered[2]{};
public:
	using iterator_category = std::bidirectional_iterator_tag;
	using value_type = wchar_t;
	using difference_type = ptrdiff_t;
	using pointer = wchar_t*;
	using reference = wchar_t&;

	UTF8Iterator() noexcept :
		UTF8Iterator(nullptr) {}
	explicit UTF8Iterator(const Document *doc_, Sci::Position position_=0) noexcept :
		doc(doc_), position(position_) {
		if (doc) {
			ReadCharacter();
		}
	}
	wchar_t operator*() const noexcept {
		assert(lenCharacters != 0);
		return buffered[characterIndex];
	}
	UTF8Iterator &operator++() noexcept {
		if ((characterIndex + 1) < (lenCharacters)) {
			characterIndex++;
		} else {
			position += lenBytes;
			ReadCharacter();
			characterIndex = 0;
		}
		return *this;
	}
	UTF8Iterator operator++(int) noexcept {
		UTF8Iterator retVal(*this);
		if ((characterIndex + 1) < (lenCharacters)) {
			characterIndex++;
		} else {
			position += lenBytes;
			ReadCharacter();
			characterIndex = 0;
		}
		return retVal;
	}
	UTF8Iterator &operator--() noexcept {
		if (characterIndex) {
			characterIndex--;
		} else {
			position = doc->NextPosition(position, -1);
			ReadCharacter();
			characterIndex = lenCharacters - 1;
		}
		return *this;
	}
	bool operator==(const UTF8Iterator &other) const noexcept {
		// Only test the determining fields, not the character widths and values derived from this
		return doc == other.doc &&
			position == other.position &&
			characterIndex == other.characterIndex;
	}
	bool operator!=(const UTF8Iterator &other) const noexcept {
		// Only test the determining fields, not the character widths and values derived from this
		return doc != other.doc ||
			position != other.position ||
			characterIndex != other.characterIndex;
	}
	[[nodiscard]] Sci::Position Pos() const noexcept {
		return position;
	}
	[[nodiscard]] Sci::Position PosRoundUp() const noexcept {
		if (characterIndex)
			return position + lenBytes;	// Force to end of character
		return position;
	}
private:
	void ReadCharacter() noexcept {
		const CharacterExtracted charExtracted = doc->ExtractCharacter(position);
		lenBytes = charExtracted.widthBytes;
		if (charExtracted.character == unicodeReplacementChar) {
			lenCharacters = 1;
			buffered[0] = static_cast<wchar_t>(charExtracted.character);
		} else {
			lenCharacters = UTF16FromUTF32Character(charExtracted.character, buffered);
		}
	}
};

#else

// On Unix, report non-BMP characters as single characters

class UTF8Iterator {
	const Document *doc;
	Sci::Position position;
public:
	using iterator_category = std::bidirectional_iterator_tag;
	using value_type = wchar_t;
	using difference_type = ptrdiff_t;
	using pointer = wchar_t*;
	using reference = wchar_t&;

	UTF8Iterator() noexcept :
		UTF8Iterator(nullptr) {}
	explicit UTF8Iterator(const Document *doc_, Sci::Position position_=0) noexcept :
		doc(doc_), position(position_) {
	}
	wchar_t operator*() const noexcept {
		const CharacterExtracted charExtracted = doc->ExtractCharacter(position);
		return charExtracted.character;
	}
	UTF8Iterator &operator++() noexcept {
		position = doc->NextPosition(position, 1);
		return *this;
	}
	UTF8Iterator operator++(int) noexcept {
		UTF8Iterator retVal(*this);
		position = doc->NextPosition(position, 1);
		return retVal;
	}
	UTF8Iterator &operator--() noexcept {
		position = doc->NextPosition(position, -1);
		return *this;
	}
	bool operator==(const UTF8Iterator &other) const noexcept {
		return doc == other.doc && position == other.position;
	}
	bool operator!=(const UTF8Iterator &other) const noexcept {
		return doc != other.doc || position != other.position;
	}
	Sci::Position Pos() const noexcept {
		return position;
	}
	Sci::Position PosRoundUp() const noexcept {
		return position;
	}
};

#endif

std::regex_constants::match_flag_type MatchFlags(const Document *doc, Sci::Position startPos, Sci::Position endPos, Sci::Position lineStartPos, Sci::Position lineEndPos) {
	std::regex_constants::match_flag_type flagsMatch = std::regex_constants::match_default;
	if (startPos != lineStartPos) {
#ifdef _LIBCPP_VERSION
		flagsMatch |= std::regex_constants::match_not_bol;
		if (!doc->IsWordStartAt(startPos)) {
			flagsMatch |= std::regex_constants::match_not_bow;
		}
#else
		flagsMatch |= std::regex_constants::match_prev_avail;
#endif
	}
	if (endPos != lineEndPos) {
		flagsMatch |= std::regex_constants::match_not_eol;
		if (!doc->IsWordEndAt(endPos)) {
			flagsMatch |= std::regex_constants::match_not_eow;
		}
	}
	return flagsMatch;
}

template<typename Iterator, typename Regex>
bool MatchOnLines(const Document *doc, const Regex &regexp, const RESearchRange &resr, RESearch &search) {
	std::match_results<Iterator> match;

	// MSVC and libc++ have problems with ^ and $ matching line ends inside a range.
	// CRLF line ends are also a problem as ^ and $ only treat LF as a line end.
	// The std::regex::multiline option was added to C++17 to improve behaviour but
	// has not been implemented by compiler runtimes with MSVC always in multiline
	// mode and libc++ and libstdc++ always in single-line mode.
	// If multiline regex worked well then the line by line iteration could be removed
	// for the forwards case and replaced with the following:
#ifdef REGEX_MULTILINE
	const Sci::Position lineStartPos = doc->LineStart(resr.lineRangeStart);
	const Sci::Position lineEndPos = doc->LineEnd(resr.lineRangeEnd);
	Iterator itStart(doc, resr.startPos);
	Iterator itEnd(doc, resr.endPos);
	const std::regex_constants::match_flag_type flagsMatch = MatchFlags(doc, resr.startPos, resr.endPos, lineStartPos, lineEndPos);
	const bool matched = std::regex_search(itStart, itEnd, match, regexp, flagsMatch);
#else
	// Line by line.
	bool matched = false;
	for (Sci::Line line = resr.lineRangeStart; line != resr.lineRangeBreak; line += resr.increment) {
		const Sci::Position lineStartPos = doc->LineStart(line);
		const Sci::Position lineEndPos = doc->LineEnd(line);
		const Range lineRange = resr.LineRange(line, lineStartPos, lineEndPos);
		const Iterator itStart(doc, lineRange.start);
		const Iterator itEnd(doc, lineRange.end);
		const std::regex_constants::match_flag_type flagsMatch = MatchFlags(doc, lineRange.start, lineRange.end, lineStartPos, lineEndPos);
		std::regex_iterator<Iterator> it(itStart, itEnd, regexp, flagsMatch);
		for (const std::regex_iterator<Iterator> last; it != last; ++it) {
			match = *it;
			matched = true;
			if (resr.increment > 0) {
				break;
			}
		}
		if (matched) {
			break;
		}
	}
#endif
	if (matched) {
		for (size_t co = 0; co < match.size() && co < RESearch::MAXTAG; co++) {
			search.bopat[co] = match[co].first.Pos();
			search.eopat[co] = match[co].second.PosRoundUp();
		}
	}
	return matched;
}

Sci::Position Cxx11RegexFindText(const Document *doc, Sci::Position minPos, Sci::Position maxPos, const char *s,
	bool caseSensitive, Sci::Position *length, RESearch &search) {
	const RESearchRange resr(doc, minPos, maxPos);
	try {
		//ElapsedPeriod ep;
		std::regex::flag_type flagsRe = std::regex::ECMAScript;
		// Flags that appear to have no effect:
		// | std::regex::collate | std::regex::extended;
		if (!caseSensitive)
			flagsRe = flagsRe | std::regex::icase;

#if defined(REGEX_MULTILINE) && !defined(_MSC_VER)
		flagsRe = flagsRe | std::regex::multiline;
#endif

		// Clear the RESearch so can fill in matches
		search.Clear();

		bool matched = false;
		if (CpUtf8 == doc->dbcsCodePage) {
			const std::wstring ws = WStringFromUTF8(s);
			std::wregex regexp;
			regexp.assign(ws, flagsRe);
			matched = MatchOnLines<UTF8Iterator>(doc, regexp, resr, search);
		} else {
			std::regex regexp;
			regexp.assign(s, flagsRe);
			matched = MatchOnLines<ByteIterator>(doc, regexp, resr, search);
		}

		Sci::Position posMatch = -1;
		if (matched) {
			posMatch = search.bopat[0];
			*length = search.eopat[0] - search.bopat[0];
		}
		// Example - search in doc/ScintillaHistory.html for
		// [[:upper:]]eta[[:space:]]
		// On MacBook, normally around 1 second but with locale imbued -> 14 seconds.
		//const double durSearch = ep.Duration(true);
		//Platform::DebugPrintf("Search:%9.6g \n", durSearch);
		return posMatch;
	} catch (std::regex_error &) {
		// Failed to create regular expression
		throw RegexError();
	} catch (...) {
		// Failed in some other way
		return -1;
	}
}

#endif

}

Sci::Position BuiltinRegex::FindText(Document *doc, Sci::Position minPos, Sci::Position maxPos, const char *s,
                        bool caseSensitive, bool, bool, FindOption flags,
                        Sci::Position *length) {

#ifndef NO_CXX11_REGEX
	if (FlagSet(flags, FindOption::Cxx11RegEx)) {
			return Cxx11RegexFindText(doc, minPos, maxPos, s,
			caseSensitive, length, search);
	}
#endif

	const RESearchRange resr(doc, minPos, maxPos);

	const bool posix = FlagSet(flags, FindOption::Posix);

	const char *errmsg = search.Compile(s, *length, caseSensitive, posix);
	if (errmsg) {
		return -1;
	}
	// Find a variable in a property file: \$(\([A-Za-z0-9_.]+\))
	// Replace first '.' with '-' in each property file variable reference:
	//     Search: \$(\([A-Za-z0-9_-]+\)\.\([A-Za-z0-9_.]+\))
	//     Replace: $(\1-\2)
	Sci::Position pos = -1;
	Sci::Position lenRet = 0;
	const bool searchforLineStart = s[0] == '^';
	const char searchEnd = s[*length - 1];
	const char searchEndPrev = (*length > 1) ? s[*length - 2] : '\0';
	const bool searchforLineEnd = (searchEnd == '$') && (searchEndPrev != '\\');
	for (Sci::Line line = resr.lineRangeStart; line != resr.lineRangeBreak; line += resr.increment) {
		const Sci::Position lineStartPos = doc->LineStart(line);
		const Sci::Position lineEndPos = doc->LineEnd(line);
		Sci::Position startOfLine = lineStartPos;
		Sci::Position endOfLine = lineEndPos;
		if (resr.increment == 1) {
			if (line == resr.lineRangeStart) {
				if ((resr.startPos != startOfLine) && searchforLineStart)
					continue;	// Can't match start of line if start position after start of line
				startOfLine = resr.startPos;
			}
			if (line == resr.lineRangeEnd) {
				if ((resr.endPos != endOfLine) && searchforLineEnd)
					continue;	// Can't match end of line if end position before end of line
				endOfLine = resr.endPos;
			}
		} else {
			if (line == resr.lineRangeEnd) {
				if ((resr.endPos != startOfLine) && searchforLineStart)
					continue;	// Can't match start of line if end position after start of line
				startOfLine = resr.endPos;
			}
			if (line == resr.lineRangeStart) {
				if ((resr.startPos != endOfLine) && searchforLineEnd)
					continue;	// Can't match end of line if start position before end of line
				endOfLine = resr.startPos;
			}
		}

		const DocumentIndexer di(doc, endOfLine);
		search.SetLineRange(lineStartPos, lineEndPos);
		int success = search.Execute(di, startOfLine, endOfLine);
		if (success) {
			Sci::Position endPos = search.eopat[0];
			// There can be only one start of a line, so no need to look for last match in line
			if ((resr.increment == -1) && !searchforLineStart) {
				// Check for the last match on this line.
				while (success && (endPos < endOfLine)) {
					const RESearch::MatchPositions bopat = search.bopat;
					const RESearch::MatchPositions eopat = search.eopat;
					pos = endPos;
					if (pos == bopat[0]) {
						// empty match
						pos = doc->NextPosition(pos, 1);
					}
					success = search.Execute(di, pos, endOfLine);
					if (success) {
						endPos = search.eopat[0];
					} else {
						search.bopat = bopat;
						search.eopat = eopat;
					}
				}
			}
			pos = search.bopat[0];
			lenRet = endPos - pos;
			break;
		}
	}
	*length = lenRet;
	return pos;
}

const char *BuiltinRegex::SubstituteByPosition(Document *doc, const char *text, Sci::Position *length) {
	substituted.clear();
	for (Sci::Position j = 0; j < *length; j++) {
		if (text[j] == '\\') {
			const char chNext = text[++j];
			if (chNext >= '0' && chNext <= '9') {
				const unsigned int patNum = chNext - '0';
				const Sci::Position startPos = search.bopat[patNum];
				const Sci::Position len = search.eopat[patNum] - startPos;
				if (len > 0) {	// Will be null if try for a match that did not occur
					const size_t size = substituted.length();
					substituted.resize(size + len);
					doc->GetCharRange(substituted.data() + size, startPos, len);
				}
			} else {
				switch (chNext) {
				case 'a':
					substituted.push_back('\a');
					break;
				case 'b':
					substituted.push_back('\b');
					break;
				case 'f':
					substituted.push_back('\f');
					break;
				case 'n':
					substituted.push_back('\n');
					break;
				case 'r':
					substituted.push_back('\r');
					break;
				case 't':
					substituted.push_back('\t');
					break;
				case 'v':
					substituted.push_back('\v');
					break;
				case '\\':
					substituted.push_back('\\');
					break;
				default:
					substituted.push_back('\\');
					j--;
				}
			}
		} else {
			substituted.push_back(text[j]);
		}
	}
	*length = substituted.length();
	return substituted.c_str();
}

#ifndef SCI_OWNREGEX

RegexSearchBase *Scintilla::Internal::CreateRegexSearch(CharClassify *charClassTable) {
	return new BuiltinRegex(charClassTable);
}

#endif
