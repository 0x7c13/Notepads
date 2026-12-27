// Scintilla source code edit control
/** @file CellBuffer.cxx
 ** Manages a buffer of cells.
 **/
// Copyright 1998-2001 by Neil Hodgson <neilh@scintilla.org>
// The License.txt file describes the conditions under which this software may be distributed.

// Modifications Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
// See LICENSE.txt in the project root for the Notepads modifications.

#include <cstddef>
#include <cstdlib>
#include <cstdint>
#include <cassert>
#include <cstring>
#include <cstdio>
#include <cstdarg>
#include <climits>

#include <stdexcept>
#include <string>
#include <string_view>
#include <vector>
#include <array>
#include <optional>
#include <algorithm>
#include <memory>
#include <type_traits>
#include <array>

#include "ScintillaTypes.h"

#include "Debugging.h"

#include "Position.h"
#include "SplitVector.h"
#include "Partitioning.h"
#include "RunStyles.h"
#include "SparseVector.h"
#include "ChangeHistory.h"
#include "CellBuffer.h"
#include "UndoHistory.h"
#include "UniConversion.h"

namespace Scintilla::Internal {

#if defined(_DEBUG) || defined(NOTEPADS_NATIVE_BIDI_TESTS) || defined(NOTEPADS_EDITOR_DIAGNOSTICS)
static thread_local int styleAllocationFailurePoint;
void FailStyleAllocationForTesting(int point) noexcept { styleAllocationFailurePoint = point; }
void CheckStyleAllocationForTesting(int point) {
	if (styleAllocationFailurePoint == point) {
		styleAllocationFailurePoint = 0;
		throw std::bad_alloc();
	}
}
#endif

struct CountWidths {
	// Measures the number of characters in a string divided into those
	// from the Base Multilingual Plane and those from other planes.
	Sci::Position countBasePlane;
	Sci::Position countOtherPlanes;
	explicit CountWidths(Sci::Position countBasePlane_=0, Sci::Position countOtherPlanes_=0) noexcept :
		countBasePlane(countBasePlane_),
		countOtherPlanes(countOtherPlanes_) {
	}
	CountWidths operator-() const noexcept {
		return CountWidths(-countBasePlane, -countOtherPlanes);
	}
	[[nodiscard]] Sci::Position WidthUTF32() const noexcept {
		// All code points take one code unit in UTF-32.
		return countBasePlane + countOtherPlanes;
	}
	[[nodiscard]] Sci::Position WidthUTF16() const noexcept {
		// UTF-16 takes 2 code units for other planes
		return countBasePlane + (2 * countOtherPlanes);
	}
	void CountChar(int lenChar) noexcept {
		if (lenChar == 4) {
			countOtherPlanes++;
		} else {
			countBasePlane++;
		}
	}
};

class ILineVector {
public:
	virtual void Init(Sci::Line extra = 0) = 0;
	virtual void SetPerLine(PerLine *pl) noexcept = 0;
	virtual void InsertText(Sci::Line line, Sci::Position delta) noexcept = 0;
	virtual void InsertLine(Sci::Line line, Sci::Position position, bool lineStart) = 0;
	virtual void InsertLines(Sci::Line line, const Sci::Position *positions, size_t lines, bool lineStart,
		Sci::Position originalBytes = -1) = 0;
	virtual void SetLineStart(Sci::Line line, Sci::Position position) noexcept = 0;
	virtual void RemoveLine(Sci::Line line) = 0;
	[[nodiscard]] virtual Sci::Line Lines() const noexcept = 0;
	virtual void AllocateLines(Sci::Line lines) = 0;
	virtual void ReserveLineInsertion(Sci::Position position, Sci::Line extra) = 0;
	[[nodiscard]] virtual Sci::Line LineFromPosition(Sci::Position pos) const noexcept = 0;
	[[nodiscard]] virtual Sci::Position LineStart(Sci::Line line) const noexcept = 0;
	virtual void InsertCharacters(Sci::Line line, CountWidths delta) noexcept = 0;
	virtual void SetLineCharactersWidth(Sci::Line line, CountWidths width) noexcept = 0;
	virtual void SetIndexBoundary(Sci::Line line, Sci::Line from, CountWidths delta) noexcept = 0;
	[[nodiscard]] virtual Scintilla::LineCharacterIndexType LineCharacterIndex() const noexcept = 0;
	[[nodiscard]] virtual int IndexReferences(Scintilla::LineCharacterIndexType index) const noexcept = 0;
	virtual void InheritIndexReferences(const ILineVector &source) noexcept = 0;
	virtual bool AllocateLineCharacterIndex(Scintilla::LineCharacterIndexType lineCharacterIndex, Sci::Line lines) = 0;
	virtual bool ReleaseLineCharacterIndex(Scintilla::LineCharacterIndexType lineCharacterIndex) = 0;
	[[nodiscard]] virtual Sci::Position IndexLineStart(Sci::Line line, Scintilla::LineCharacterIndexType lineCharacterIndex) const noexcept = 0;
	[[nodiscard]] virtual Sci::Line LineFromPositionIndex(Sci::Position pos, Scintilla::LineCharacterIndexType lineCharacterIndex) const noexcept = 0;
	virtual ~ILineVector() = default;
};

}

using namespace Scintilla;
using namespace Scintilla::Internal;

template <typename POS>
class LineStartIndex {
	// line_cast(): cast Sci::Line to either 32-bit or 64-bit value
	// This avoids warnings from Visual C++ Code Analysis and shortens code
	static constexpr POS line_cast(Sci::Line pos) noexcept {
		return static_cast<POS>(pos);
	}
public:
	int refCount = 0;
	// Minimal initial allocation
	Partitioning<POS> starts{4};

	bool Allocate(Sci::Line lines) {
		// An inactive table may be incomplete after failed growth or release.
		// Its partitions do not follow document deletions until it is active.
		if (!refCount && starts.Partitions() != 1) starts.DeleteAll();
		try {
			// The full line count is known when attaching a loaded document.
			// Avoid repeated growth and copies, leaving room for edits.
			if (!refCount && lines >= 4096 && lines < INT32_MAX - 256)
				starts.ReAllocate(lines + 256);
			Sci::Position length = starts.PositionFromPartition(starts.Partitions());
			for (Sci::Line line = starts.Partitions(); line < lines; line++) {
				// Produce an ascending sequence that will be filled in with correct widths later
				length++;
				starts.InsertPartition(line_cast(line), line_cast(length));
			}
		} catch (...) {
			// No reference has been acquired. Discard partial growth; a retry
			// also repairs the base if its sentinel allocation fails here.
			if (!refCount) { try { starts.DeleteAll(); } catch (...) {} }
			throw;
		}
		++refCount;
		return refCount == 1;
	}
	bool Release() noexcept {
		if (refCount <= 0) return false;
		--refCount;
		if (!refCount) {
			// Dropping an index request must succeed even if rebuilding the
			// empty table's two sentinel entries cannot allocate during rollback.
			try { starts.DeleteAll(); } catch (...) {}
		}
		return refCount == 0;
	}
	[[nodiscard]] bool Active() const noexcept {
		return refCount > 0;
	}
	[[nodiscard]] Sci::Position LineWidth(Sci::Line line) const noexcept {
		return starts.PositionFromPartition(line_cast(line) + 1) -
			starts.PositionFromPartition(line_cast(line));
	}
	void SetLineWidth(Sci::Line line, Sci::Position width) noexcept {
		const Sci::Position widthCurrent = LineWidth(line);
		starts.InsertText(line_cast(line), line_cast(width - widthCurrent));
	}
	void AllocateLines(Sci::Line lines) {
		if (lines > starts.Partitions()) {
			starts.ReAllocate(lines);
		}
	}
	void InsertLines(Sci::Line line, Sci::Line lines) {
		// Insert multiple lines with each temporarily 1 character wide.
		// The line widths will be fixed up by later measuring code.
		const POS lineAsPos = line_cast(line);
		const POS lineStart = starts.PositionFromPartition(lineAsPos - 1) + 1;
		for (POS l = 0; l < line_cast(lines); l++) {
			starts.InsertPartition(lineAsPos + l, lineStart + l);
		}
	}
};

template <typename POS>
class LineVector : public ILineVector {
	static constexpr size_t initialSize = 0x100;
	Partitioning<POS> starts{initialSize};
	PerLine *perLine {};
	LineStartIndex<POS> startsUTF16;
	LineStartIndex<POS> startsUTF32;
	LineCharacterIndexType activeIndices = LineCharacterIndexType::None;

	void SetActiveIndices() noexcept {
		activeIndices =
			  (startsUTF32.Active() ? LineCharacterIndexType::Utf32 : LineCharacterIndexType::None)
			| (startsUTF16.Active() ? LineCharacterIndexType::Utf16 : LineCharacterIndexType::None);
	}

	// pos_cast(): cast Sci::Line and Sci::Position to either 32-bit or 64-bit value
	// This avoids warnings from Visual C++ Code Analysis and shortens code
	static constexpr POS pos_cast(Sci::Position pos) noexcept {
		return static_cast<POS>(pos);
	}

	// line_from_pos_cast(): return 32-bit or 64-bit value as Sci::Line
	// This avoids warnings from Visual C++ Code Analysis and shortens code
	static constexpr Sci::Line line_from_pos_cast(POS line) noexcept {
		return static_cast<Sci::Line>(line);
	}
public:
	void Init(Sci::Line extra) override {
		starts.DeleteAll(extra);
		if (perLine) {
			perLine->Init();
		}
		startsUTF32.starts.DeleteAll(startsUTF32.Active() ? extra : 0);
		startsUTF16.starts.DeleteAll(startsUTF16.Active() ? extra : 0);
	}
	void CopyReplacementIndexes(const LineVector &source) {
		starts.CopyFrom(source.starts);
		startsUTF16.starts.CopyFrom(source.startsUTF16.starts);
		if (perLine && Lines() > 1)
			perLine->InsertLines(0, Lines() - 1);
	}
	void SetPerLine(PerLine *pl) noexcept override {
		perLine = pl;
	}
	void InsertText(Sci::Line line, Sci::Position delta) noexcept override {
		starts.InsertText(pos_cast(line), pos_cast(delta));
	}
	void InsertLine(Sci::Line line, Sci::Position position, bool lineStart) override {
		const POS lineAsPos = pos_cast(line);
		starts.InsertPartition(lineAsPos, pos_cast(position));
		if (activeIndices != LineCharacterIndexType::None) {
			if (FlagSet(activeIndices, LineCharacterIndexType::Utf32)) {
				startsUTF32.InsertLines(line, 1);
			}
			if (FlagSet(activeIndices, LineCharacterIndexType::Utf16)) {
				startsUTF16.InsertLines(line, 1);
			}
		}
		if (perLine) {
			if ((line > 0) && lineStart)
				line--;
			perLine->InsertLine(line);
		}
	}
	void InsertLines(Sci::Line line, const Sci::Position *positions, size_t lines, bool lineStart,
		Sci::Position originalBytes) override {
		const POS lineAsPos = pos_cast(line);
		if constexpr (std::is_convertible_v<Sci::Position *, POS *>) {
			starts.InsertPartitions(lineAsPos, positions, lines);
		} else {
			starts.InsertPartitionsWithCast(lineAsPos, positions, lines);
		}
		if (activeIndices != LineCharacterIndexType::None) {
			const auto insertIndex = [&](LineStartIndex<POS> &index) {
				if (!index.Active()) return;
				if (originalBytes < 0) {
					index.InsertLines(line, lines);
					return;
				}
				// The sentinel still holds the original character length
				// until BasicInsertString finishes all batches for this edit.
				const POS offset = index.starts.Length() - pos_cast(originalBytes);
				index.starts.InsertPartitionsWithCast(lineAsPos, positions, lines, offset);
			};
			insertIndex(startsUTF32);
			insertIndex(startsUTF16);
		}
		if (perLine) {
			if ((line > 0) && lineStart)
				line--;
			perLine->InsertLines(line, lines);
		}
	}
	void SetLineStart(Sci::Line line, Sci::Position position) noexcept override {
		starts.SetPartitionStartPosition(pos_cast(line), pos_cast(position));
	}
	void RemoveLine(Sci::Line line) override {
		starts.RemovePartition(pos_cast(line));
		if (FlagSet(activeIndices, LineCharacterIndexType::Utf32)) {
			startsUTF32.starts.RemovePartition(pos_cast(line));
		}
		if (FlagSet(activeIndices, LineCharacterIndexType::Utf16)) {
			startsUTF16.starts.RemovePartition(pos_cast(line));
		}
		if (perLine) {
			perLine->RemoveLine(line);
		}
	}
	[[nodiscard]] Sci::Line Lines() const noexcept override {
		return line_from_pos_cast(starts.Partitions());
	}
	void ReserveLineInsertion(Sci::Position position, Sci::Line extra) override {
		starts.ReserveInsertion(extra);
		if (startsUTF32.Active()) startsUTF32.starts.ReserveInsertion(extra);
		if (startsUTF16.Active()) startsUTF16.starts.ReserveInsertion(extra);
		if (perLine && position != Sci::invalidPosition)
			perLine->ReserveLines(LineFromPosition(position) + 1, extra);
	}
	void AllocateLines(Sci::Line lines) override {
		if (lines > Lines()) {
			starts.ReAllocate(lines);
			if (FlagSet(activeIndices, LineCharacterIndexType::Utf32)) {
				startsUTF32.AllocateLines(lines);
			}
			if (FlagSet(activeIndices, LineCharacterIndexType::Utf16)) {
				startsUTF16.AllocateLines(lines);
			}
		}
	}
	[[nodiscard]] Sci::Line LineFromPosition(Sci::Position pos) const noexcept override {
		return line_from_pos_cast(starts.PartitionFromPosition(pos_cast(pos)));
	}
	[[nodiscard]] Sci::Position LineStart(Sci::Line line) const noexcept override {
		return starts.PositionFromPartition(pos_cast(line));
	}
	void InsertCharacters(Sci::Line line, CountWidths delta) noexcept override {
		if (FlagSet(activeIndices, LineCharacterIndexType::Utf32)) {
			startsUTF32.starts.InsertText(pos_cast(line), pos_cast(delta.WidthUTF32()));
		}
		if (FlagSet(activeIndices, LineCharacterIndexType::Utf16)) {
			startsUTF16.starts.InsertText(pos_cast(line), pos_cast(delta.WidthUTF16()));
		}
	}
	void SetLineCharactersWidth(Sci::Line line, CountWidths width) noexcept override {
		if (FlagSet(activeIndices, LineCharacterIndexType::Utf32)) {
			assert(startsUTF32.starts.Partitions() == starts.Partitions());
			startsUTF32.SetLineWidth(line, width.WidthUTF32());
		}
		if (FlagSet(activeIndices, LineCharacterIndexType::Utf16)) {
			assert(startsUTF16.starts.Partitions() == starts.Partitions());
			startsUTF16.SetLineWidth(line, width.WidthUTF16());
		}
	}

	void SetIndexBoundary(Sci::Line line, Sci::Line from, CountWidths delta) noexcept override {
		const auto set = [=](LineStartIndex<POS> &index, Sci::Position distance) {
			if (index.Active()) {
				const auto origin = index.starts.PositionFromPartition(pos_cast(from));
				index.starts.SetPartitionStartPosition(pos_cast(line), pos_cast(origin + distance));
			}
		};
		set(startsUTF16, delta.WidthUTF16());
		set(startsUTF32, delta.WidthUTF32());
	}
	[[nodiscard]] LineCharacterIndexType LineCharacterIndex() const noexcept override {
		return activeIndices;
	}
	int IndexReferences(LineCharacterIndexType index) const noexcept override {
		return index == LineCharacterIndexType::Utf16 ? startsUTF16.refCount : startsUTF32.refCount;
	}
	void InheritIndexReferences(const ILineVector &source) noexcept override {
		if (startsUTF16.Active())
			startsUTF16.refCount = std::max(1, source.IndexReferences(LineCharacterIndexType::Utf16));
		if (startsUTF32.Active())
			startsUTF32.refCount = std::max(1, source.IndexReferences(LineCharacterIndexType::Utf32));
	}
	bool AllocateLineCharacterIndex(LineCharacterIndexType lineCharacterIndex, Sci::Line lines) override {
		const LineCharacterIndexType activeIndicesStart = activeIndices;
		bool added32 = false;
		try {
			if (FlagSet(lineCharacterIndex, LineCharacterIndexType::Utf32)) {
				startsUTF32.Allocate(lines);
				added32 = true;
				assert(startsUTF32.starts.Partitions() == starts.Partitions());
			}
			if (FlagSet(lineCharacterIndex, LineCharacterIndexType::Utf16)) {
				startsUTF16.Allocate(lines);
				assert(startsUTF16.starts.Partitions() == starts.Partitions());
			}
		} catch (...) {
			if (added32) startsUTF32.Release();
			SetActiveIndices();
			throw;
		}
		SetActiveIndices();
		return activeIndicesStart != activeIndices;
	}
	bool ReleaseLineCharacterIndex(LineCharacterIndexType lineCharacterIndex) override {
		const LineCharacterIndexType activeIndicesStart = activeIndices;
		// Destroying a peer may drop one reference during a leased read.
		// Only write the shared active mask on the last release.
		if (FlagSet(lineCharacterIndex, LineCharacterIndexType::Utf32) && startsUTF32.Release())
			SetActiveIndices();
		if (FlagSet(lineCharacterIndex, LineCharacterIndexType::Utf16) && startsUTF16.Release())
			SetActiveIndices();
		return activeIndicesStart != activeIndices;
	}
	[[nodiscard]] Sci::Position IndexLineStart(Sci::Line line, LineCharacterIndexType lineCharacterIndex) const noexcept override {
		if (lineCharacterIndex == LineCharacterIndexType::Utf32) {
			return startsUTF32.starts.PositionFromPartition(pos_cast(line));
		}
		return startsUTF16.starts.PositionFromPartition(pos_cast(line));
	}
	[[nodiscard]] Sci::Line LineFromPositionIndex(Sci::Position pos, LineCharacterIndexType lineCharacterIndex) const noexcept override {
		if (lineCharacterIndex == LineCharacterIndexType::Utf32) {
			return line_from_pos_cast(startsUTF32.starts.PartitionFromPosition(pos_cast(pos)));
		}
		return line_from_pos_cast(startsUTF16.starts.PartitionFromPosition(pos_cast(pos)));
	}
};

CellBuffer::CellBuffer(bool hasStyles_, bool largeDocument_) :
	hasStyles(hasStyles_), largeDocument(largeDocument_) {
	readOnly = false;
	utf8Substance = false;
	utf8LineEnds = LineEndType::Default;
	collectingUndo = true;
	uh = std::make_unique<UndoHistory>();
	if (largeDocument)
		plv = std::make_unique<LineVector<Sci::Position>>();
	else
		plv = std::make_unique<LineVector<int>>();
}

CellBuffer::~CellBuffer() noexcept = default;

void CellBuffer::CopyReplacementIndexes(const CellBuffer &source) {
	// Replacement bytes can change character eligibility even when every
	// line boundary and character width stays the same.
	plainPreviewLines.clear();
	// The constructor selects the same concrete table for both buffers.
	PLATFORM_ASSERT(largeDocument == source.largeDocument);
	if (largeDocument)
		static_cast<LineVector<Sci::Position> &>(*plv).CopyReplacementIndexes(
			static_cast<const LineVector<Sci::Position> &>(*source.plv));
	else
		static_cast<LineVector<int> &>(*plv).CopyReplacementIndexes(
			static_cast<const LineVector<int> &>(*source.plv));
}

size_t CellBuffer::UndoMemoryUsage(bool forAppend) const noexcept {
	return uh->MemoryUsage(forAppend && collectingUndo);
}

void ReplacementBounds::Add(Span span) {
	// Adjacent deletions at the same offset form one run for Undo.
	if (!spans.empty() && span.newStart == span.newEnd && spans.back().newStart == span.newStart) {
		spans.back().oldEnd = span.oldEnd;
		return;
	}
	// Leave the first and last matches distinct for caret placement. A
	// gap costs twice its length. Live transfer saves 24 bytes per action.
	if (spans.size() >= 3) {
		auto &previous = spans[spans.size() - 2];
		auto &last = spans.back();
		const uint32_t gap = last.oldStart - previous.oldEnd;
		const bool deletion = last.newStart == last.newEnd;
		const uint32_t saved = (previous.newStart != previous.newEnd) + !deletion;
		// Bound the table even on multi-million-match inputs. Only charge
		// extra for new gaps after exhausting the live action budget.
		const size_t budget = deletion ? 1000000 : 500000;
		const size_t extra = spans.size() > budget ? (spans.size() - budget) / 2 : 0;
		if (gap < saved * 12 + extra) {
			previous.oldEnd = last.oldEnd;
			previous.newEnd = last.newEnd;
			last = span;
			return;
		}
		// A run of pure deletions needs one new insert action for the
		// retained gaps. Amortize it over the run, not just the first pair.
		// Each profitable gap saves at least two bytes, so look back at
		// most twelve gaps. The first and newest matches remain separate.
		if (!saved && gap < 12) {
			uint32_t credit = 0;
			for (size_t i = spans.size() - 1; i > 1; --i) {
				auto &first = spans[i - 1];
				const auto distance = spans[i].oldStart - first.oldEnd;
				if (first.newStart != first.newEnd || distance >= 12) break;
				credit += 12 - distance;
				if (credit >= 12) {
					first.oldEnd = last.oldEnd;
					first.newEnd = last.newEnd;
					spans[i] = span;
					spans.resize(i + 1);
					return;
				}
			}
		}
	}
	spans.push_back(span);
}

void ReplacementBounds::LimitActions(size_t available) {
	// UTF-8 alignment can shorten a 64 KiB action by up to three bytes.
	// Include both long actions and the retained undo prefix in the budget.
	const auto actions = [](Span s) -> size_t {
		constexpr size_t block = 65536 - 3;
		return (s.oldEnd - s.oldStart + block - 1) / block +
			(s.newEnd - s.newStart + block - 1) / block;
	};
	size_t total = 0;
	for (const auto &s : spans) total += actions(s);
	// Only absorb as many cheap interior gaps as needed. A uniform file
	// just over the limit must not suddenly become one huge undo record.
	// Avoid copying distant gaps for a history already too large to move.
	for (uint32_t gap = 24; total > available && spans.size() > 3 && gap <= 3072; gap *= 2) {
		size_t out = 1;
		for (size_t i = 2; i + 1 < spans.size(); ++i) {
			auto &run = spans[out];
			const auto next = spans[i];
			if (total > available && next.oldStart - run.oldEnd <= gap) {
				auto cost = actions(run);
				bool absorbed = false;
				// Two deletes with a gap still need two actions. Try a
				// third, but never absorb bytes without reducing the count.
				for (size_t j = i; j <= i + 1 && j + 1 < spans.size(); ++j) {
					if (spans[j].oldStart - spans[j - 1].oldEnd > gap) break;
					const Span merged{run.oldStart, spans[j].oldEnd, run.newStart, spans[j].newEnd};
					cost += actions(spans[j]);
					if (actions(merged) >= cost) continue;
					total -= cost - actions(merged);
					run = merged;
					absorbed = true;
					i = j;
					break;
				}
				if (absorbed) continue;
			}
			spans[++out] = next;
		}
		spans[++out] = spans.back();
		spans.resize(out + 1);
	}
}

size_t ReplacementBounds::Payload() const noexcept {
	size_t payload = 0;
	for (const auto &span : spans) {
		payload += span.oldEnd - span.oldStart;
		payload += span.newEnd - span.newStart;
	}
	return payload;
}

void CellBuffer::PrepareWholeDocumentUndo(const CellBuffer &previous, const std::function<void()> &check, Sci::Position undoToken, const ReplacementBounds *bounds) {
	// The candidate has no lexer of its own. Keep the active line-end
	// interpretation of the live document across publication and replay.
	SetLineEndTypes(previous.GetLineEndTypes());
	for (const auto index : { LineCharacterIndexType::Utf16, LineCharacterIndexType::Utf32 }) {
		// A worker only needs to build each active index once. Attached
		// views own the references and may be released before publication.
		if (FlagSet(previous.plv->LineCharacterIndex(), index) && !plv->IndexReferences(index))
			AllocateLineCharacterIndex(index);
	}
	const auto previousLength = static_cast<size_t>(previous.Length());
	const auto finalLength = static_cast<size_t>(Length());
	if (finalLength > SIZE_MAX - previousLength) throw std::bad_alloc();
	if (bounds && !previous.collectingUndo) {
		uh = previous.uh->Clone(check, 0);
		collectingUndo = false;
		readOnly = previous.readOnly;
		return;
	}
	const auto payload = bounds ? bounds->Payload() : previousLength + finalLength;
	auto prepared = previous.uh->Clone(check, payload);
	prepared->BeginUndoAction();
	bool startSequence = false;
	const auto oldText = previous.AllView();
	const auto newText = AllView();
	// Split views avoid flattening either native gap buffer. Bounded actions
	// retain scalar boundaries, including a scalar crossing the physical gap.
	std::array<char, 65536> scratch;
	// The callback polls cancellation and process memory. Keep the same
	// 64 KiB bound for large copies and poll at least every 256 tiny actions.
	size_t remaining = 0;
	auto append = [&](SplitView text, ActionType type, size_t start, size_t end, size_t position) {
		for (size_t offset = start; offset < end;) {
			auto count = std::min(scratch.size(), end - offset);
			const auto charge = std::max<size_t>(256, count);
			if (charge > remaining) {
				if (check) check();
				remaining = scratch.size();
			}
			remaining -= charge;
			if (utf8Substance)
				while (offset + count < end && count && UTF8IsTrailByte(text.CharAt(offset + count))) --count;
			if (!count) count = std::min(scratch.size(), end - offset);
			const auto firstCount = offset < text.length1 ? std::min(count, text.length1 - offset) : 0;
			if (firstCount) memcpy(scratch.data(), text.segment1 + offset, firstCount);
			if (count > firstCount) memcpy(scratch.data() + firstCount, text.segment2 + offset + firstCount, count - firstCount);
			prepared->AppendAction(type, type == ActionType::remove ? position : offset, scratch.data(), count, startSequence);
			offset += count;
		}
	};
	if (bounds) {
		for (const auto &span : bounds->spans) {
			append(oldText, ActionType::remove, span.oldStart, span.oldEnd, span.newStart);
			append(newText, ActionType::insert, span.newStart, span.newEnd, span.newStart);
		}
	} else {
		append(oldText, ActionType::remove, 0, oldText.length, 0);
		append(newText, ActionType::insert, 0, newText.length, 0);
	}
	if (undoToken)
		prepared->AppendAction(ActionType::container, undoToken, nullptr, 0, startSequence);
	prepared->EndUndoAction();
	uh = std::move(prepared);
	collectingUndo = true;
	readOnly = previous.readOnly;
}

void CellBuffer::SwapContents(CellBuffer &other) noexcept {
	// The owner thread knows which views still hold index references.
	other.plv->InheritIndexReferences(*plv);
	using std::swap;
	swap(hasStyles, other.hasStyles);
	swap(optionalStyles, other.optionalStyles);
	swap(styleStorageFailed, other.styleStorageFailed);
	swap(largeDocument, other.largeDocument);
	swap(substance, other.substance);
	swap(style, other.style);
	swap(readOnly, other.readOnly);
	swap(utf8Substance, other.utf8Substance);
	swap(utf8LineEnds, other.utf8LineEnds);
	swap(collectingUndo, other.collectingUndo);
	swap(uh, other.uh);
	swap(changeHistory, other.changeHistory);
	swap(plv, other.plv);
	swap(plainPreviewLines, other.plainPreviewLines);
}

char CellBuffer::CharAt(Sci::Position position) const noexcept {
	return substance.ValueAt(position);
}

unsigned char CellBuffer::UCharAt(Sci::Position position) const noexcept {
	return substance.ValueAt(position);
}

void CellBuffer::GetCharRange(char *buffer, Sci::Position position, Sci::Position lengthRetrieve) const {
	if (lengthRetrieve <= 0)
		return;
	if (position < 0)
		return;
	if ((position + lengthRetrieve) > substance.Length()) {
		Platform::DebugPrintf("Bad GetCharRange %.0f for %.0f of %.0f\n",
				      static_cast<double>(position),
				      static_cast<double>(lengthRetrieve),
				      static_cast<double>(substance.Length()));
		return;
	}
	substance.GetRange(buffer, position, lengthRetrieve);
}

char CellBuffer::StyleAt(Sci::Position position) const noexcept {
	return hasStyles ? style.ValueAt(position) : '\0';
}

void CellBuffer::GetStyleRange(unsigned char *buffer, Sci::Position position, Sci::Position lengthRetrieve) const {
	if (lengthRetrieve < 0)
		return;
	if (position < 0)
		return;
	if (!hasStyles) {
		std::fill(buffer, buffer + lengthRetrieve, static_cast<unsigned char>(0));
		return;
	}
	if ((position + lengthRetrieve) > style.Length()) {
		Platform::DebugPrintf("Bad GetStyleRange %.0f for %.0f of %.0f\n",
				      static_cast<double>(position),
				      static_cast<double>(lengthRetrieve),
				      static_cast<double>(style.Length()));
		return;
	}
	style.GetRange(reinterpret_cast<char *>(buffer), position, lengthRetrieve);
}

bool CellBuffer::MatchesTextAndStyle(Sci::Position start, std::string_view text, const unsigned char *styles) const noexcept {
	if (start < 0 || start > substance.Length() || text.size() > static_cast<size_t>(substance.Length() - start))
		return false;
	if (text.empty()) return true;
	// Layout workers may read concurrently. Compare each side of each gap
	// in place; moving a gap would also invalidate outstanding text views.
	const auto matches = [&](const SplitVector<char> &buffer, const char *expected) {
		const auto length = static_cast<Sci::Position>(text.size());
		const auto first = std::clamp<Sci::Position>(buffer.GapPosition() - start, 0, length);
		return (!first || std::memcmp(buffer.ElementPointer(start), expected, first) == 0) &&
			(first == length || std::memcmp(buffer.ElementPointer(start + first), expected + first, length - first) == 0);
	};
	if (!matches(substance, text.data())) return false;
	return hasStyles ? matches(style, reinterpret_cast<const char *>(styles)) :
		styles[0] == 0 && std::memcmp(styles, styles + 1, text.size() - 1) == 0;
}

const char *CellBuffer::BufferPointer() {
	return substance.BufferPointer();
}

const char *CellBuffer::RangePointer(Sci::Position position, Sci::Position rangeLength) noexcept {
	return substance.RangePointer(position, rangeLength);
}

Sci::Position CellBuffer::GapPosition() const noexcept {
	return substance.GapPosition();
}

SplitView CellBuffer::AllView() const noexcept {
	const size_t length = substance.Length();
	size_t length1 = substance.GapPosition();
	if (length1 == 0) {
		// Assign segment2 to segment1 / length1 to avoid useless test against 0 length1
		length1 = length;
	}
	return SplitView {
		substance.ElementPointer(0),
		length1,
		substance.ElementPointer(length1) - length1,
		length
	};
}

// The char* returned is to an allocation owned by the undo history
const char *CellBuffer::InsertString(Sci::Position position, const char *s, Sci::Position insertLength, bool &startSequence,
		const std::shared_ptr<const JoinedLines> &join) {
	// InsertString and DeleteChars are the bottleneck though which all changes occur
	const char *data = s;
	if (!IsReadOnly()) {
		if (collectingUndo) {
			// Save into the undo/redo stack, but only the characters - not the formatting
			// This takes up about half load time
			data = uh->AppendAction(ActionType::insert, position, s, insertLength, startSequence, true, join);
		}

		BasicInsertString(position, s, insertLength);
		if (changeHistory) {
			changeHistory->Insert(position, insertLength, collectingUndo, uh->BeforeReachableSavePoint());
		}
	}
	return data;
}

namespace {

ChangedRange CopyBytes(char *p, const char *styles, Sci::Position length, Sci::Position offset) noexcept {
	for (Sci::Position start = 0; start < length; start++) {
		if (p[start] != styles[start]) {
			for (Sci::Position end = length - 1; end >= 0; end--) {
				if (p[end] != styles[end]) {
					memcpy(p+start, styles+start, end-start+1);
					return { start + offset, end + offset };
				}
			}
		}
	}
	return {};
}

ChangedRange SetBytes(char *p, char style, Sci::Position length, Sci::Position offset) noexcept {
	for (Sci::Position start = 0; start < length; start++) {
		if (p[start] != style) {
			for (Sci::Position end = length - 1; end >= 0; end--) {
				if (p[end] != style) {
					memset(p+start, style, end-start+1);
					return { start + offset, end + offset };
				}
			}
		}
	}
	return {};
}

struct Lengths {
	Sci::Position length1;
	Sci::Position length2;
};

Lengths SplitUpdate(const SplitVector<char> &style, Sci::Position position, Sci::Position length) noexcept {
	length = std::min(length, style.Length() - position);

	// Divide length into two parts if it overlaps the gap
	const Sci::Position part1Length = style.GapPosition();

	// If all after gap then place in length1 to avoid second call
	if (position >= part1Length) {
		return { length, 0 };
	}
	// If all before gap then place in length1
	const Sci::Position beforeGap = part1Length - position;
	if (length <= beforeGap) {
		return { length, 0 };
	}
	// Some before gap and some after gap so put portion in length1 and rest in length2
	return { beforeGap, length - beforeGap };
}

}

ChangedRange CellBuffer::SetStyles(Sci::Position position, const char *styles, Sci::Position length) noexcept {
	if (!hasStyles || (position < 0) || (length <= 0)) {
		return {};
	}

	const Lengths lengths = SplitUpdate(style, position, length);
	ChangedRange cr = CopyBytes(&style[position], styles, lengths.length1, position);
	if (lengths.length2) {
		const ChangedRange cr2 = CopyBytes(&style[position + lengths.length1], styles + lengths.length1,
			lengths.length2, position + lengths.length1);
		cr.Merge(cr2);
	}
	return cr;
}

ChangedRange CellBuffer::SetStyleFor(Sci::Position position, Sci::Position length, char value) noexcept {
	if (!hasStyles || (position < 0) || (length <= 0)) {
		return {};
	}

	const Lengths lengths = SplitUpdate(style, position, length);
	ChangedRange cr = SetBytes(&style[position], value, lengths.length1, position);
	if (lengths.length2) {
		const ChangedRange cr2 = SetBytes(&style[position + lengths.length1], value,
			lengths.length2, position + lengths.length1);
		cr.Merge(cr2);
	}
	return cr;
}

// The char* returned is to an allocation owned by the undo history
const char *CellBuffer::DeleteChars(Sci::Position position, Sci::Position deleteLength, bool &startSequence,
		const std::shared_ptr<const JoinedLines> &join, ReplacementSize replacement) {
	// InsertString and DeleteChars are the bottleneck though which all changes occur
	PLATFORM_ASSERT(deleteLength > 0);
	const char *data = nullptr;
	if (!IsReadOnly()) {
		if (collectingUndo) {
			// Save into the undo/redo stack, but only the characters - not the formatting
			// The gap would be moved to position anyway for the deletion so this doesn't cost extra
			data = join ? join->original.data() : substance.RangePointer(position, deleteLength);
			data = uh->AppendAction(ActionType::remove, position, data, deleteLength, startSequence, true, join);
		}

		if (changeHistory) {
			changeHistory->DeleteRangeSavingHistory(position, deleteLength,
				uh->BeforeReachableSavePoint(), uh->AfterOrAtDetachPoint());
		}

		BasicDeleteChars(position, deleteLength, replacement);
	}
	return data;
}

Sci::Position CellBuffer::Length() const noexcept {
	return substance.Length();
}

void CellBuffer::Allocate(Sci::Position newSize) {
	if (!largeDocument && (newSize > INT32_MAX)) {
		throw std::runtime_error("CellBuffer::Allocate: size of standard document limited to 2G.");
	}
	substance.ReAllocate(newSize);
	if (hasStyles) {
		try {
#if defined(_DEBUG) || defined(NOTEPADS_NATIVE_BIDI_TESTS)
			CheckStyleAllocationForTesting(2);
#endif
			style.ReAllocate(newSize);
		} catch (const std::bad_alloc &) {
			if (!optionalStyles) throw;
			DropOptionalStyles();
		}
	}
}

void CellBuffer::SetUTF8Substance(bool utf8Substance_) noexcept {
	if (utf8Substance != utf8Substance_) plainPreviewLines.clear();
	utf8Substance = utf8Substance_;
}

void CellBuffer::SetLineEndTypes(LineEndType utf8LineEnds_) {
	if (utf8LineEnds != utf8LineEnds_) {
		plainPreviewLines.clear();
		const LineCharacterIndexType indexes = plv->LineCharacterIndex();
		utf8LineEnds = utf8LineEnds_;
		ResetLineEnds();
		// ResetLineEnds preserves the existing references; rebuilding its
		// widths must not acquire another consumer reference.
		if (indexes != LineCharacterIndexType::None)
			RecalculateIndexLineStarts(0, Lines() - 1);
	}
}

bool CellBuffer::ContainsLineEnd(const char *s, Sci::Position length) const noexcept {
	unsigned char chBeforePrev = 0;
	unsigned char chPrev = 0;
	for (Sci::Position i = 0; i < length; i++) {
		const unsigned char ch = s[i];
		if ((ch == '\r') || (ch == '\n')) {
			return true;
		}
		if (utf8LineEnds == LineEndType::Unicode) {
			if (UTF8IsMultibyteLineEnd(chBeforePrev, chPrev, ch)) {
				return true;
			}
		}
		chBeforePrev = chPrev;
		chPrev = ch;
	}
	return false;
}

void CellBuffer::SetPerLine(PerLine *pl) noexcept {
	plv->SetPerLine(pl);
}

LineCharacterIndexType CellBuffer::LineCharacterIndex() const noexcept {
	return plv->LineCharacterIndex();
}

void CellBuffer::AllocateLineCharacterIndex(LineCharacterIndexType lineCharacterIndex) {
	// Requests must stay balanced while a consumer temporarily uses a legacy
	// code page. These internal tables always index the UTF-8 interpretation;
	// legacy ACP queries use Document's code-page-aware counting instead.
	if (plv->AllocateLineCharacterIndex(lineCharacterIndex, Lines())) {
		try {
			// The loader requests UTF-16 after replay, while the document
			// is still on the worker. Never rescan a line just for a preview.
			const bool indexPlainPreviews = !hasStyles && utf8Substance &&
				utf8LineEnds == LineEndType::Default && FlagSet(lineCharacterIndex, LineCharacterIndexType::Utf16);
			RecalculateIndexLineStarts(0, Lines() - 1, indexPlainPreviews);
		} catch (...) {
			plv->ReleaseLineCharacterIndex(lineCharacterIndex);
			throw;
		}
	}
}

void CellBuffer::ReleaseLineCharacterIndex(LineCharacterIndexType lineCharacterIndex) {
	plv->ReleaseLineCharacterIndex(lineCharacterIndex);
}

Sci::Line CellBuffer::Lines() const noexcept {
	return plv->Lines();
}

void CellBuffer::AllocateLines(Sci::Line lines) {
	plv->AllocateLines(lines);
}

Sci::Position CellBuffer::LineStart(Sci::Line line) const noexcept {
	if (line < 0)
		return 0;
	if (line >= Lines())
		return Length();
	return plv->LineStart(line);
}

Sci::Position CellBuffer::LineEnd(Sci::Line line) const noexcept {
	if (line < 0) {
		return -1;
	}
	if (line >= Lines() - 1) {
		return Length();
	}
	Sci::Position position = LineStart(line + 1);
	if (LineEndType::Unicode == GetLineEndTypes()) {
		const unsigned char bytes[] = {
			UCharAt(position - 3),
			UCharAt(position - 2),
			UCharAt(position - 1),
		};
		if (UTF8IsSeparator(bytes)) {
			return position - UTF8SeparatorLength;
		}
		if (UTF8IsNEL(bytes + 1)) {
			return position - UTF8NELLength;
		}
	}
	position--; // Back over CR or LF
	// When line terminator is CR+LF, may need to go back one more
	if ((position > LineStart(line)) && (CharAt(position - 1) == '\r')) {
		position--;
	}
	return position;
}

Sci::Line CellBuffer::LineFromPosition(Sci::Position pos) const noexcept {
	return plv->LineFromPosition(pos);
}

Sci::Position CellBuffer::IndexLineStart(Sci::Line line, LineCharacterIndexType lineCharacterIndex) const noexcept {
	return plv->IndexLineStart(line, lineCharacterIndex);
}

Sci::Line CellBuffer::LineFromPositionIndex(Sci::Position pos, LineCharacterIndexType lineCharacterIndex) const noexcept {
	return plv->LineFromPositionIndex(pos, lineCharacterIndex);
}

bool CellBuffer::IsReadOnly() const noexcept {
	return readOnly || IsReadLeaseActive();
}

void CellBuffer::SetReadOnly(bool set) noexcept {
	readOnly = set;
}

bool CellBuffer::IsLarge() const noexcept {
	return largeDocument;
}

bool CellBuffer::HasStyles() const noexcept {
	return hasStyles;
}

void CellBuffer::DropOptionalStyles() noexcept {
	SplitVector<char> empty;
	using std::swap;
	swap(style, empty);
	hasStyles = false;
	styleStorageFailed = true;
}

bool CellBuffer::SetStyleStorage(bool enabled, bool optional) {
	if (hasStyles == enabled) {
		optionalStyles = optional;
		styleStorageFailed = false;
		return false;
	}
	// Publish independent storage only after it is ready. Optional syntax
	// allocation cannot fail a text operation or interrupt its notifications.
	SplitVector<char> replacement;
	try {
#ifdef _DEBUG
		if (enabled) CheckStyleAllocationForTesting(1);
#endif
		if (enabled) {
			// Re-enabling optional syntax after a streamed swap must not
			// discard the gap reserved for the next small growing edit.
			const size_t length = static_cast<size_t>(Length());
			const size_t reserve = std::min(substance.Capacity(), length + 128 * 1024);
			if (inlineCapacity) replacement.ReAllocate(inlineCapacity);
			else if (reserve > length + replacement.GetGrowSize()) replacement.ReAllocate(reserve);
			replacement.InsertValue(0, Length(), 0);
		}
	} catch (const std::bad_alloc &) {
		if (!optional) throw;
		optionalStyles = true;
		DropOptionalStyles();
		return true;
	}
	using std::swap;
	swap(style, replacement);
	hasStyles = enabled;
	optionalStyles = optional;
	styleStorageFailed = false;
	return true;
}

void CellBuffer::SetSavePoint() {
	if (readLease) return;
	uh->SetSavePoint();
	if (changeHistory) {
		changeHistory->SetSavePoint();
	}
}

bool CellBuffer::IsSavePoint() const noexcept {
	return uh->IsSavePoint();
}

void CellBuffer::TentativeStart() noexcept {
	if (readLease) return;
	uh->TentativeStart();
}

void CellBuffer::TentativeCommit() noexcept {
	if (readLease) return;
	uh->TentativeCommit();
}

int CellBuffer::TentativeSteps() noexcept {
	return uh->TentativeSteps();
}

bool CellBuffer::TentativeActive() const noexcept {
	return uh->TentativeActive();
}

// Without undo

void CellBuffer::InsertLine(Sci::Line line, Sci::Position position, bool lineStart) {
	plainPreviewLines.clear();
	plv->InsertLine(line, position, lineStart);
}

void CellBuffer::RemoveLine(Sci::Line line) {
	plainPreviewLines.clear();
	plv->RemoveLine(line);
}

bool CellBuffer::UTF8LineEndOverlaps(Sci::Position position) const noexcept {
	const unsigned char bytes[] = {
		static_cast<unsigned char>(substance.ValueAt(position-2)),
		static_cast<unsigned char>(substance.ValueAt(position-1)),
		static_cast<unsigned char>(substance.ValueAt(position)),
		static_cast<unsigned char>(substance.ValueAt(position+1)),
	};
	return UTF8IsSeparator(bytes) || UTF8IsSeparator(bytes+1) || UTF8IsNEL(bytes+1);
}

bool CellBuffer::UTF8IsCharacterBoundary(Sci::Position position) const {
	assert(position >= 0 && position <= Length());
	if (position > 0) {
		std::string back;
		for (int i = 0; i < UTF8MaxBytes; i++) {
			const Sci::Position posBack = position - i;
			if (posBack < 0) {
				return false;
			}
			back.insert(0, 1, substance.ValueAt(posBack));
			if (!UTF8IsTrailByte(back.front())) {
				if (i > 0) {
					// Have reached a non-trail
					const int cla = UTF8Classify(back);
					if ((cla & UTF8MaskInvalid) || (cla != i)) {
						return false;
					}
				}
				break;
			}
		}
	}
	if (position < Length()) {
		const unsigned char fore = substance.ValueAt(position);
		if (UTF8IsTrailByte(fore)) {
			return false;
		}
	}
	return true;
}

void CellBuffer::ResetLineEnds() {
	// Reinitialize line data -- too much work to preserve
	const Sci::Line lines = plv->Lines();
	plv->Init();
	plv->AllocateLines(lines);

	constexpr Sci::Position position = 0;
	const Sci::Position length = Length();
	plv->InsertText(0, length);
	Sci::Line lineInsert = 1;
	constexpr bool atLineStart = true;
	unsigned char chBeforePrev = 0;
	unsigned char chPrev = 0;
	for (Sci::Position i = 0; i < length; i++) {
		const unsigned char ch = substance.ValueAt(position + i);
		if (ch == '\r') {
			InsertLine(lineInsert, (position + i) + 1, atLineStart);
			lineInsert++;
		} else if (ch == '\n') {
			if (chPrev == '\r') {
				// Patch up what was end of line
				plv->SetLineStart(lineInsert - 1, (position + i) + 1);
			} else {
				InsertLine(lineInsert, (position + i) + 1, atLineStart);
				lineInsert++;
			}
		} else if (utf8LineEnds == LineEndType::Unicode) {
			if (UTF8IsMultibyteLineEnd(chBeforePrev, chPrev, ch)) {
				InsertLine(lineInsert, (position + i) + 1, atLineStart);
				lineInsert++;
			}
		}
		chBeforePrev = chPrev;
		chPrev = ch;
	}
}

namespace {

CountWidths CountCharacterWidthsUTF8(std::string_view sv) noexcept {
	CountWidths cw;
	while (!sv.empty()) {
		if (UTF8IsAscii(sv.front())) {
			const auto ascii = ASCIIPrefixLength(sv);
			cw.countBasePlane += static_cast<Sci::Position>(ascii);
			sv.remove_prefix(ascii);
			if (sv.empty()) break;
		}
		const int lenChar = UTF8DrawBytes(sv.data(), sv.size());
		cw.CountChar(lenChar);
		sv.remove_prefix(lenChar);
	}
	return cw;
}

// Recount without moving the gap or allocating a line-sized copy after an edit.
CountWidths CountCharacterWidthsUTF8(const SplitView &source, size_t start, size_t end) noexcept {
	if (start == end) return CountWidths();
	if (const auto data = source.ContiguousData(start, end - start))
		return CountCharacterWidthsUTF8({data, end - start});

	size_t leftEnd = source.length1;
	size_t rightStart = leftEnd;
	CountWidths width;
	if (UTF8IsTrailByte(source.segment2[rightStart])) {
		// Byte edits may leave one scalar straddling the gap. Invalid bytes
		// still count individually, just as in the contiguous scan.
		size_t lead = leftEnd;
		while (lead > start && leftEnd - lead < UTF8MaxBytes - 1 && UTF8IsTrailByte(source.CharAt(lead)))
			--lead;
		char bytes[UTF8MaxBytes];
		const size_t count = std::min(sizeof(bytes), end - lead);
		for (size_t i = 0; i < count; ++i) bytes[i] = source.CharAt(lead + i);
		const int length = UTF8DrawBytes(bytes, count);
		if (lead + length > leftEnd) {
			width.CountChar(length);
			leftEnd = lead;
			rightStart = lead + length;
		}
	}
	const auto left = CountCharacterWidthsUTF8({source.segment1 + start, leftEnd - start});
	const auto right = CountCharacterWidthsUTF8({source.segment2 + rightStart, end - rightStart});
	width.countBasePlane += left.countBasePlane + right.countBasePlane;
	width.countOtherPlanes += left.countOtherPlanes + right.countOtherPlanes;
	return width;
}

// One pass for long, unstyled UTF-8 lines. Printable ASCII, U+4000..9FFF
// (CJK blocks) and U+1F300..1FAFF (pictographs) contain
// no RTL controls, RTL letters, Arabic numbers or default representations.
// Anything else, including a malformed sequence, needs the normal validator.
CountWidths CountPreviewWidthsUTF8(std::string_view text, bool &plain) noexcept {
	CountWidths cw;
	while (!text.empty()) {
		const auto lead = static_cast<unsigned char>(text.front());
		if (lead < 0x80 && text.size() >= 16) {
			// For each lane test 7-bit, >= space and < DEL.
			const auto outsidePrintable = [](uint64_t word) noexcept {
				constexpr uint64_t ones = 0x0101010101010101ULL;
				return (word | (word - ones * 0x20) | (word + ones)) & (ones * 0x80);
			};
			size_t bytes = 0;
			do {
				uint64_t words[2];
				std::memcpy(words, text.data() + bytes, sizeof(words));
				if (outsidePrintable(words[0])) break;
				bytes += 8;
				if (outsidePrintable(words[1])) break;
				bytes += 8;
			} while (text.size() - bytes >= 16);
			if (bytes) {
				cw.countBasePlane += static_cast<Sci::Position>(bytes);
				text.remove_prefix(bytes);
				continue;
			}
		}
		if (lead >= 0x20 && lead < 0x7f) {
			++cw.countBasePlane;
			text.remove_prefix(1);
			continue;
		}
		// In these two ranges the lead and restricted continuation bytes
		// already exclude overlong, surrogate and out-of-range scalars.
		if (lead >= 0xe4 && lead <= 0xe9 && text.size() >= 3 &&
			UTF8IsTrailByte(text[1]) && UTF8IsTrailByte(text[2])) {
			++cw.countBasePlane;
			text.remove_prefix(3);
			continue;
		}
		if (lead == 0xf0 && text.size() >= 4 && static_cast<unsigned char>(text[1]) == 0x9f &&
			static_cast<unsigned char>(text[2]) >= 0x8c && static_cast<unsigned char>(text[2]) <= 0xab &&
			UTF8IsTrailByte(text[3])) {
			++cw.countOtherPlanes;
			text.remove_prefix(4);
			continue;
		}
		const auto rest = CountCharacterWidthsUTF8(text);
		cw.countBasePlane += rest.countBasePlane;
		cw.countOtherPlanes += rest.countOtherPlanes;
		plain = false;
		return cw;
	}
	plain = true;
	return cw;
}

}

InlineEdits::InlineEdits() = default;
InlineEdits::~InlineEdits() = default;

namespace {
Sci::Line InsertionBreaks(const char *text, Sci::Position length, LineEndType endings) noexcept {
	Sci::Line breaks = std::count(text, text + length, '\n');
	if (!breaks) {
		breaks = std::count(text, text + length, '\r');
	} else {
		// Complete CRLF pairs consume one row, even during bulk insertion.
		for (Sci::Position i = 0; i + 1 < length; ++i)
			breaks += text[i] == '\r' && text[i + 1] != '\n';
		breaks += text[length - 1] == '\r';
	}
	if (endings == LineEndType::Unicode) {
		// A multibyte line end may span either edge of the insertion.
		breaks += 2 + std::count(text, text + length, '\xE2') + std::count(text, text + length, '\xC2');
	}
	return breaks;
}
}

CellBuffer::ReplacementSize CellBuffer::ReserveInsertion(Sci::Position position, const char *text, Sci::Position length, Sci::Position removed) {
#ifdef NOTEPADS_EDITOR_DIAGNOSTICS
	CheckStyleAllocationForTesting(9);
#endif
	ReserveInlineCapacity(std::max<Sci::Position>(0, length - removed));
	// BasicInsertString inserts line starts in batches after publishing text.
	// Reserve both the byte and active character indexes before the first batch.
	const auto end = position + removed;
	Sci::Line extra = substance.ValueAt(position - 1) == '\r' && substance.ValueAt(end) == '\n';
	extra += InsertionBreaks(text, length, utf8LineEnds);
	if (extra) {
		if (removed && removed == Length()) {
			plv->AllocateLines(extra + 1);
		} else {
			// Reuse the rows being removed. A CRLF split at the left edge
			// can leave its CR in place, so do not count that row as freed.
			Sci::Line freed = 0;
			if (removed && utf8LineEnds == LineEndType::Default) {
				freed = plv->LineFromPosition(end) - plv->LineFromPosition(position);
				if (substance.ValueAt(position - 1) == '\r' && substance.ValueAt(position) == '\n') --freed;
			}
			plv->ReserveLineInsertion(end, extra - freed);
		}
	}
	return {length, extra};
}

void CellBuffer::ReserveInlineCapacity(Sci::Position extra) {
	substance.ReserveInsertion(extra);
	if (hasStyles) {
		try {
#if defined(_DEBUG) || defined(NOTEPADS_NATIVE_BIDI_TESTS)
			CheckStyleAllocationForTesting(2);
#endif
			style.ReserveInsertion(extra);
		} catch (const std::bad_alloc &) {
			if (!optionalStyles) throw;
			DropOptionalStyles();
		}
	}
}

void CellBuffer::PrepareInlineHistory(InlineEdits &plan, const std::function<void()> &check) const {
	// Branches need an independent stack for rollback. Also prepare large
	// stack growth here, so publication never copies a large undo payload.
	if (InlineHistoryBytes(plan)) {
		size_t added = 0;
		for (const auto &edit : plan.edits) added += edit.removed.size() + plan.replacement.size();
		// Leave headroom for subsequent small edits after a large clone.
		plan.history = uh->Clone(check, added + (uh->MemoryUsage(true) > 256 * 1024 ? 128 * 1024 : 0));
		AppendInlineHistory(*plan.history, plan);
	}
	plan.prepared = true;
}

size_t CellBuffer::InlineHistoryBytes(const InlineEdits &plan) const noexcept {
	if (plan.edits.empty()) return 0;
	size_t total = 0, longest = plan.replacement.size();
	for (const auto &edit : plan.edits) {
		total += edit.removed.size() + plan.replacement.size();
		longest = std::max(longest, edit.removed.size());
	}
	const auto count = plan.edits.size() * (plan.replacement.empty() ? 1 : 2);
	if (!uh->PrepareAppendOffThread(total, count, plan.edits.back().position, longest)) return 0;
	// A branch at action zero also needs a private stack. Include room
	// for action vectors growing or widening while building the clone.
	return uh->MemoryUsage(true) + static_cast<size_t>(uh->Current()) * 12 + 1;
}

void CellBuffer::AppendInlineHistory(UndoHistory &history, const InlineEdits &plan) {
	history.BeginUndoAction();
	bool startSequence = false;
	for (const auto &edit : plan.edits) {
		history.AppendAction(ActionType::remove, edit.position, edit.removed.data(), edit.removed.size(), startSequence);
		if (!plan.replacement.empty())
			history.AppendAction(ActionType::insert, edit.position, plan.replacement.data(), plan.replacement.size(), startSequence);
	}
	history.EndUndoAction();
}

// Publication has reserved the maximum length (including rollback). These
// scalar-aligned edits cannot add/remove a line or join a CR/LF pair.
void CellBuffer::ApplyInlineBytes(Sci::Position position, std::string_view bytes, bool insert) noexcept {
	const auto length = static_cast<Sci::Position>(bytes.size());
	const auto line = plv->LineFromPosition(position);
	InvalidatePlainPreviewLine(line);
	if (insert) {
		substance.InsertFromArray(position, bytes.data(), 0, length);
		if (hasStyles) style.InsertValue(position, length, 0);
	} else {
		substance.DeleteRange(position, length, true);
		if (hasStyles) style.DeleteRange(position, length, true);
	}
	plv->InsertText(line, insert ? length : -length);
	if (MaintainingLineCharacterIndex()) {
		const auto widths = CountCharacterWidthsUTF8(bytes);
		plv->InsertCharacters(line, insert ? widths : -widths);
	}
}

bool CellBuffer::MaintainingLineCharacterIndex() const noexcept {
	return plv->LineCharacterIndex() != LineCharacterIndexType::None;
}

bool CellBuffer::IsPlainPreviewLine(Sci::Line line) const noexcept {
	const auto it = std::ranges::lower_bound(plainPreviewLines, line, {}, &PlainPreviewLine::line);
	return it != plainPreviewLines.end() && it->line == line && it->valid;
}

void CellBuffer::InvalidatePlainPreviewLine(Sci::Line line) noexcept {
	if (plainPreviewLines.empty()) return;
	const auto it = std::ranges::lower_bound(plainPreviewLines, line, {}, &PlainPreviewLine::line);
	if (it != plainPreviewLines.end() && it->line == line) it->valid = false;
}

void CellBuffer::RecalculateIndexLineStarts(Sci::Line lineFirst, Sci::Line lineLast, bool indexPlainPreviews) {
	if (indexPlainPreviews) plainPreviewLines.clear();
	std::string text;
	const auto source = AllView();
	Sci::Position posLineEnd = LineStart(lineFirst);
	for (Sci::Line line = lineFirst; line <= lineLast; line++) {
		// Find line start and end, retrieve text of line, count characters and update line width
		const Sci::Position posLineStart = posLineEnd;
		posLineEnd = LineStart(line+1);
		const Sci::Position width = posLineEnd - posLineStart;
		if (!indexPlainPreviews) {
			plv->SetLineCharactersWidth(line, CountCharacterWidthsUTF8(source, posLineStart, posLineEnd));
			continue;
		}
		std::string_view characters;
		if (width) {
			if (const char *data = source.ContiguousData(posLineStart, width)) {
				characters = { data, static_cast<size_t>(width) };
			} else {
				// A scalar can straddle the gap. Preserve its UTF-8 boundaries.
#ifdef NOTEPADS_NATIVE_BIDI_TESTS
				CheckStyleAllocationForTesting(4);
#endif
				text.resize(width);
				GetCharRange(text.data(), posLineStart, width);
				characters = text;
			}
		}
		constexpr Sci::Position minimumPreviewBytes = 8 * 1024;
		CountWidths cw;
		if (width >= minimumPreviewBytes) {
			// Only default line endings are indexed. Exclude CR/LF from the
			// proof but include their full width in both character indexes.
			const auto contentLength = LineEnd(line) - posLineStart;
			bool plain = false;
			cw = CountPreviewWidthsUTF8(characters.substr(0, contentLength), plain);
			cw.countBasePlane += width - contentLength;
			if (plain && contentLength >= minimumPreviewBytes) {
				try {
					plainPreviewLines.push_back({line, true});
					if (plainPreviewLines.size() >= 65536) indexPlainPreviews = false;
				} catch (const std::bad_alloc &) {
					// This optional table must never prevent opening a document.
					indexPlainPreviews = false;
				}
			}
		} else {
			cw = CountCharacterWidthsUTF8(characters);
		}
		plv->SetLineCharactersWidth(line, cw);
	}
}

void CellBuffer::BasicInsertString(Sci::Position position, const char *s, Sci::Position insertLength) {
	if (insertLength == 0)
		return;
	PLATFORM_ASSERT(insertLength > 0);

	const unsigned char chAfter = substance.ValueAt(position);
	bool breakingUTF8LineEnd = false;
	if (utf8LineEnds == LineEndType::Unicode && UTF8IsTrailByte(chAfter)) {
		breakingUTF8LineEnd = UTF8LineEndOverlaps(position);
	}

	const Sci::Line linePosition = plv->LineFromPosition(position);
	InvalidatePlainPreviewLine(linePosition);
	Sci::Line lineInsert = linePosition + 1;

	const bool maintainingIndex = MaintainingLineCharacterIndex();
	const bool atCharacterBoundary = maintainingIndex && UTF8IsCharacterBoundary(position);

	substance.InsertFromArray(position, s, 0, insertLength);
	if (hasStyles) {
		try {
#if defined(_DEBUG) || defined(NOTEPADS_NATIVE_BIDI_TESTS)
			CheckStyleAllocationForTesting(2);
#endif
			style.InsertValue(position, insertLength, 0);
		} catch (const std::bad_alloc &) {
			if (!optionalStyles) throw;
			DropOptionalStyles();
		}
	}

	const bool atLineStart = plv->LineStart(lineInsert-1) == position;
	// Point all the lines after the insertion point further along in the buffer
	plv->InsertText(lineInsert-1, insertLength);
	unsigned char chBeforePrev = substance.ValueAt(position - 2);
	unsigned char chPrev = substance.ValueAt(position - 1);
	if (chPrev == '\r' && chAfter == '\n') {
		// Splitting up a crlf pair at position
		InsertLine(lineInsert, position, false);
		lineInsert++;
	}
	if (breakingUTF8LineEnd) {
		RemoveLine(lineInsert);
	}

	constexpr size_t PositionBlockSize = 128;
	Sci::Position positions[PositionBlockSize]{};
	size_t nPositions = 0;
	Sci::Line firstChanged = linePosition;

	// s may not NULL-terminated, ensure *ptr == '\n' or *next == '\n' is valid.
	const char *const end = s + insertLength - 1;
	const char *ptr = s;
	unsigned char ch = 0;

	// ASCII appends have a known starting character offset. For a large
	// interior insertion (e.g. undo of a join), the byte offsets themselves
	// are exact when every active index has one unit per original byte.
	// Neither UTF-16 nor UTF-32 can exceed the UTF-8 length, so differences
	// cannot cancel. Keep CRLF boundary changes on the general path.
	const auto oldLength = Length() - insertLength;
	const auto byteAligned = [this, oldLength]() noexcept {
		const auto active = LineCharacterIndex();
		for (const auto type : { LineCharacterIndexType::Utf16, LineCharacterIndexType::Utf32 }) {
			if (FlagSet(active, type) && IndexLineStart(Lines(), type) != oldLength) return false;
		}
		return true;
	};
	const bool asciiInsert = atCharacterBoundary && insertLength >= 128 &&
		utf8LineEnds == LineEndType::Default &&
		(position == oldLength || (insertLength >= 4096 && chPrev != '\r' && chAfter != '\n' && byteAligned())) &&
		!(chPrev == '\r' && *ptr == '\n') &&
		ASCIIPrefixLength({s, static_cast<size_t>(insertLength)}) == static_cast<size_t>(insertLength);
	const auto flushLines = [&]() {
		plainPreviewLines.clear();
		plv->InsertLines(lineInsert, positions, nPositions, atLineStart, asciiInsert ? oldLength : -1);
		lineInsert += nPositions;
		nPositions = 0;
	};

	if (chPrev == '\r' && *ptr == '\n') {
		++ptr;
		// Patch up what was end of line
		plv->SetLineStart(lineInsert - 1, (position + ptr - s));
		firstChanged = lineInsert - 2;
	}

	if (ptr < end) {
		constexpr size_t byteTableSize = 0x100;
		std::array<uint8_t, byteTableSize> eolTable{};
		eolTable[static_cast<uint8_t>('\n')] = 1;
		eolTable[static_cast<uint8_t>('\r')] = 2;
		if (utf8LineEnds == LineEndType::Unicode) {
			// see UniConversion.h for LS, PS and NEL
			eolTable[lastNEL] = 4;
			eolTable[lastLS] = 3;
			eolTable[lastPS] = 3;
		}

		// Dense short rows can cost more to probe than to scan directly.
		// Sample one word per block. This only decides how to scan it.
		const bool scanWords = utf8LineEnds != LineEndType::Unicode && insertLength >= 16 &&
			!std::memchr(s, '\r', 8) && !std::memchr(s, '\n', 8);
		do {
			// skip to line end
			if (scanWords) {
				// Bulk loads and replacement candidates arrive in large blocks.
				// Skip words containing neither CR nor LF. Leave the last byte
				// to the existing CRLF boundary logic, including across blocks.
				constexpr uint64_t ones = 0x0101010101010101ULL;
				while (end - ptr >= 8) {
					uint64_t word;
					std::memcpy(&word, ptr, sizeof(word));
					const uint64_t cr = word ^ (ones * '\r');
					const uint64_t lf = word ^ (ones * '\n');
					if ((((cr - ones) & ~cr) | ((lf - ones) & ~lf)) & (ones * 0x80))
						break;
					ptr += 8;
				}
				if (ptr == end) break;
			}
			ch = *ptr++;
			uint8_t type;
			while ((type = eolTable[ch]) == 0 && ptr < end) {
				chBeforePrev = chPrev;
				chPrev = ch;
				ch = *ptr++;
			}
			switch (type) {
			case 2: // '\r'
				if (*ptr == '\n') {
					++ptr;
				}
				[[fallthrough]];
			case 1: // '\n'
				positions[nPositions++] = position + ptr - s;
				if (nPositions == PositionBlockSize) flushLines();
				break;
			case 3:
			case 4:
				// LS, PS and NEL
				if ((type == 3 && chPrev == midLSPS && chBeforePrev == firstLSPS) || (type == 4 && chPrev == firstNEL)) {
					positions[nPositions++] = position + ptr - s;
					if (nPositions == PositionBlockSize) flushLines();
				}
				break;
			default:
				break;
			}

			chBeforePrev = chPrev;
			chPrev = ch;
		} while (ptr < end);
	}

	if (asciiInsert) {
		if (ptr == end && (*end == '\r' || *end == '\n'))
			positions[nPositions++] = position + insertLength;
		if (nPositions) flushLines();
		plv->InsertCharacters(lineInsert - 1, CountWidths(insertLength));
		return;
	}
	if (nPositions) flushLines();

	ch = *end;
	if (ptr == end) {
		++ptr;
		if (ch == '\r' || ch == '\n') {
			InsertLine(lineInsert, (position + ptr - s), atLineStart);
			lineInsert++;
		} else if (utf8LineEnds == LineEndType::Unicode && !UTF8IsAscii(ch)) {
			if (UTF8IsMultibyteLineEnd(chBeforePrev, chPrev, ch)) {
				InsertLine(lineInsert, (position + ptr - s), atLineStart);
				lineInsert++;
			}
		}
	}

	// Joining two lines where last insertion is cr and following substance starts with lf
	if (chAfter == '\n') {
		if (ch == '\r') {
			// End of line already in buffer so drop the newly created one
			RemoveLine(--lineInsert);
		}
	} else if (utf8LineEnds == LineEndType::Unicode && !UTF8IsAscii(chAfter)) {
		chBeforePrev = chPrev;
		chPrev = ch;
		// May have end of UTF-8 line end in buffer and start in insertion
		for (int j = 0; j < UTF8SeparatorLength-1; j++) {
			const unsigned char chAt = substance.ValueAt(position + insertLength + j);
			const unsigned char back3[3] = {chBeforePrev, chPrev, chAt};
			if (UTF8IsSeparator(back3)) {
				InsertLine(lineInsert, (position + insertLength + j) + 1, atLineStart);
				lineInsert++;
			}
			if ((j == 0) && UTF8IsNEL(back3+1)) {
				InsertLine(lineInsert, (position + insertLength + j) + 1, atLineStart);
				lineInsert++;
			}
			chBeforePrev = chPrev;
			chPrev = chAt;
		}
	}
	if (maintainingIndex) {
		const Sci::Line last = lineInsert - 1;
		// A multiline append usually needs a recount anyway. Only validate
		// the insertion separately when we can update the index by delta.
		if (!atCharacterBoundary ||
			(last > firstChanged && LineStart(lineInsert) - LineStart(firstChanged) - insertLength <= insertLength) ||
			!UTF8IsValid(std::string_view(s, insertLength))) {
			RecalculateIndexLineStarts(firstChanged, last);
			return;
		}
		// Only the inserted characters change the total width. Set the
		// interior boundaries from the nearer end, so repeatedly splitting
		// a long line during Undo never recounts the growing remainder.
		plv->InsertCharacters(last, CountCharacterWidthsUTF8({s, static_cast<size_t>(insertLength)}));
		if (firstChanged == last) return;
		const auto source = AllView();
		const bool forward = position - LineStart(firstChanged) <= LineStart(lineInsert) - position - insertLength;
		for (Sci::Line i = 0; i < last - firstChanged; ++i) {
			const Sci::Line line = forward ? firstChanged + i : last - i;
			const size_t start = LineStart(line);
			const size_t endLine = LineStart(line + 1);
			const auto width = CountCharacterWidthsUTF8(source, start, endLine);
			if (forward) plv->SetIndexBoundary(line + 1, line, width);
			else plv->SetIndexBoundary(line, line + 1, -width);
		}
	}
}

void CellBuffer::BasicDeleteChars(Sci::Position position, Sci::Position deleteLength, ReplacementSize replacement) {
	if (deleteLength == 0)
		return;

	Sci::Line lineRecalculateStart = Sci::invalidPosition;
	Sci::Line lineRecalculateEnd = Sci::invalidPosition;

	if ((position == 0) && (deleteLength == substance.Length())) {
		plainPreviewLines.clear();
		// If whole buffer is being deleted, faster to reinitialise lines data
		// than to delete each line.
		plv->Init(replacement.lines);
		if (replacement.bytes) {
			substance.ClearWithRoomFor(replacement.bytes);
			if (hasStyles) style.ClearWithRoomFor(replacement.bytes);
			return;
		}
	} else {
		// Have to fix up line positions before doing deletion as looking at text in buffer
		// to work out which lines have been removed

		const Sci::Line linePosition = plv->LineFromPosition(position);
		InvalidatePlainPreviewLine(linePosition);
		Sci::Line lineRemove = linePosition + 1;

		const auto posEnd = position + deleteLength;
		const bool indexed = MaintainingLineCharacterIndex();
		// For large multi-line deletions it is cheaper to recount the short
		// joined line than validate and decode every discarded scalar. Measure
		// both surviving fragments before moving the line partitions.
		Sci::Line knownBreaks = Sci::invalidPosition;
		bool recount = false;
		if (indexed && deleteLength >= 4096 && utf8LineEnds == LineEndType::Default &&
			!(substance.ValueAt(position - 1) == '\r' &&
				(substance.ValueAt(position) == '\n' || substance.ValueAt(posEnd) == '\n'))) {
			const auto last = plv->LineFromPosition(posEnd);
			// The line index supplies the break count even when the surviving
			// fragments are long enough to favour subtracting character widths.
			knownBreaks = last - linePosition;
			recount = knownBreaks > 0 &&
				position - LineStart(linePosition) + (LineStart(last + 1) - posEnd) < deleteLength;
		}
		plv->InsertText(lineRemove-1, -deleteLength);
		const unsigned char chPrev = substance.ValueAt(position - 1);
		const unsigned char chBefore = chPrev;
		unsigned char chNext = substance.ValueAt(position);

		const bool splitCRLF = chPrev == '\r' && chNext == '\n';
		// Deleting the LF and part of the next line keeps the CR boundary,
		// so RemoveLine may never run even though the next row changed.
		if (splitCRLF) InvalidatePlainPreviewLine(linePosition + 1);
		if (indexed) {
			bool counted = false;
			if (!recount && UTF8IsCharacterBoundary(position) && UTF8IsCharacterBoundary(posEnd)) {
				// DeleteRange moves the gap here anyway. Count directly in the
				// soon-to-be-removed bytes, even for a very large suffix.
				const std::string_view text(substance.RangePointer(position, deleteLength),
					static_cast<size_t>(deleteLength));
				if (UTF8IsValid(text)) {
					// Removing interior partitions joins their widths. Subtract
					// only the deleted characters, even across many lines.
					auto cw = CountCharacterWidthsUTF8(text);
					if (splitCRLF) {
						// The CR keeps its boundary. Only LF belonged to its line.
						plv->InsertCharacters(linePosition, CountWidths(-1));
						--cw.countBasePlane;
					}
					plv->InsertCharacters(linePosition + splitCRLF, -cw);
					counted = true;
				}
			}
			if (!counted) {
				// A standalone CR before a recounted line stays untouched.
				lineRecalculateStart = linePosition - (!recount && chPrev == '\r' && !splitCRLF);
				lineRecalculateEnd = linePosition + splitCRLF;
			}
		}

		bool ignoreNL = false;
		if (splitCRLF) {
			// Move back one
			plv->SetLineStart(lineRemove, position);
			lineRemove++;
			ignoreNL = true; 	// First \n is not real deletion
		}
		if (utf8LineEnds == LineEndType::Unicode && UTF8IsTrailByte(chNext)) {
			if (UTF8LineEndOverlaps(position)) {
				RemoveLine(lineRemove);
			}
		}

		// For indexed large deletions the partitions already tell us exactly
		// how many complete CR, LF or CRLF endings were deleted. Preserve
		// each per-line callback without scanning the discarded bytes.
		for (Sci::Line i = 0; i < knownBreaks; ++i)
			RemoveLine(lineRemove);
		unsigned char ch = chNext;
		const auto scanLength = knownBreaks == Sci::invalidPosition ? deleteLength : 0;
		for (Sci::Position i = 0; i < scanLength; i++) {
			chNext = substance.ValueAt(position + i + 1);
			if (ch == '\r') {
				if (chNext != '\n') {
					RemoveLine(lineRemove);
				}
			} else if (ch == '\n') {
				if (ignoreNL) {
					ignoreNL = false; 	// Further \n are real deletions
				} else {
					RemoveLine(lineRemove);
				}
			} else if (utf8LineEnds == LineEndType::Unicode) {
				if (!UTF8IsAscii(ch)) {
					const unsigned char next3[3] = {ch, chNext,
						static_cast<unsigned char>(substance.ValueAt(position + i + 2))};
					if (UTF8IsSeparator(next3) || UTF8IsNEL(next3)) {
						RemoveLine(lineRemove);
					}
				}
			}

			ch = chNext;
		}
		// May have to fix up end if last deletion causes cr to be next to lf
		// or removes one of a crlf pair
		const char chAfter = substance.ValueAt(position + deleteLength);
		if (chBefore == '\r' && chAfter == '\n') {
			// Using lineRemove-1 as cr ended line before start of deletion
			RemoveLine(lineRemove - 1);
			plv->SetLineStart(lineRemove - 1, position + 1);
		}
	}
	substance.DeleteRange(position, deleteLength);
	if (lineRecalculateStart >= 0) {
		RecalculateIndexLineStarts(lineRecalculateStart, std::min(lineRecalculateEnd, Lines() - 1));
	}
	if (hasStyles) {
		style.DeleteRange(position, deleteLength);
	}
}

bool CellBuffer::SetUndoCollection(bool collectUndo) noexcept {
	if (readLease) return collectingUndo;
	collectingUndo = collectUndo;
	uh->DropUndoSequence();
	return collectingUndo;
}

bool CellBuffer::IsCollectingUndo() const noexcept {
	return collectingUndo;
}

void CellBuffer::BeginUndoAction(bool mayCoalesce) noexcept {
	if (readLease) return;
	uh->BeginUndoAction(mayCoalesce);
}

void CellBuffer::EndUndoAction() noexcept {
	if (readLease) return;
	uh->EndUndoAction();
}

int CellBuffer::UndoSequenceDepth() const noexcept {
	return uh->UndoSequenceDepth();
}

bool CellBuffer::AfterUndoSequenceStart() const noexcept {
	return uh->AfterUndoSequenceStart();
}

void CellBuffer::AddUndoAction(Sci::Position token, bool mayCoalesce) {
	if (readLease) return;
	bool startSequence = false;
	uh->AppendAction(ActionType::container, token, nullptr, 0, startSequence, mayCoalesce);
}

void CellBuffer::DeleteUndoHistory() noexcept {
	if (readLease) return;
	uh->DeleteUndoHistory();
}

bool CellBuffer::CanUndo() const noexcept {
	return uh->CanUndo();
}

int CellBuffer::StartUndo() noexcept {
	return uh->StartUndo();
}

Action CellBuffer::GetUndoStep() const noexcept {
	return uh->GetUndoStep();
}

// Reserve before the first notification, even when a replacement starts with
// a deletion. A whole-buffer deletion must retain room for the following steps.
CellBuffer::ReplayStorage CellBuffer::ReserveReplay(bool redo, int steps) {
	const auto inserting = redo ? ActionType::insert : ActionType::remove;
	ReplayStorage storage;
	auto bytes = Length();
	auto breaks = Lines() - 1;
	// Bytes outside the edited span still have their original values.
	// Track where the last edit ruled out a CRLF split.
	auto prefix = bytes, suffix = bytes;
	Sci::Position plainStart = 0, plainEnd = -1;
	bool resetMetadata = false;
	ptrdiff_t offset = 0;
	for (int step = 0; step < steps; ++step) {
		const auto action = uh->ReplayStep(redo, step, offset);
		if (action.at == ActionType::container || !action.lenData) continue;
		const auto pos = action.position;
		// Read the original neighbors before narrowing the untouched span.
		// Multi-caret edits and replacements can run in either direction.
		const auto mayBe = [&](Sci::Position at, char ch) {
			if (at < prefix) return substance.ValueAt(at) == ch;
			if (bytes - at <= suffix) return substance.ValueAt(Length() - (bytes - at)) == ch;
			return true;
		};
		const auto maySplit = [&](Sci::Position end) {
			return pos > 0 && end < bytes && mayBe(pos - 1, '\r') && mayBe(end, '\n');
		};
		if (action.at != inserting) {
			// A single replacement can use the line index directly,
			// without scanning the deleted text.
			if (step == 0 && steps == 2 && action.lenData < bytes) {
				auto lookahead = offset;
				const auto next = uh->ReplayStep(redo, 1, lookahead);
				if (next.at == inserting && next.position == pos && next.lenData) {
					ReserveInsertion(pos, next.data, next.lenData, action.lenData);
					return {};
				}
			}
			const auto end = pos + action.lenData;
			plainStart = pos;
			plainEnd = maySplit(end) ? -1 : pos;
			if (step + 1 < steps && breaks && action.lenData < bytes && utf8LineEnds == LineEndType::Default) {
				// Reuse deleted rows, excluding any CRLF halves that may
				// still have a line break on the other side of the deletion.
				auto freed = InsertionBreaks(action.data, action.lenData, utf8LineEnds);
				if (action.data[0] == '\n' && pos && mayBe(pos - 1, '\r')) --freed;
				if (action.data[action.lenData - 1] == '\r' && end < bytes && mayBe(end, '\n')) --freed;
				breaks -= freed;
			}
			prefix = std::min(prefix, pos);
			bytes -= action.lenData;
			suffix = std::min(suffix, bytes - pos);
			breaks = std::min(breaks, bytes);
			if (!bytes) {
				// Only the final clear can release the group's peak capacity.
				storage.lastClear = step;
				storage.tail = {};
				if (!storage.peak.lines) resetMetadata = true;
			}
			continue;
		}
		if (steps == 1) {
			ReserveInsertion(pos, action.data, action.lenData);
			return {};
		}
		const bool split = breaks && (pos < plainStart || pos > plainEnd) && maySplit(pos);
		prefix = std::min(prefix, pos);
		suffix = std::min(suffix, bytes - pos);
		const auto added = InsertionBreaks(action.data, action.lenData, utf8LineEnds);
		plainStart = pos;
		plainEnd = added ? -1 : pos + action.lenData;
		bytes += action.lenData;
		storage.peak.bytes = std::max(storage.peak.bytes, bytes);
		if (added || split) {
			breaks = std::min(breaks + added + split, bytes);
			storage.peak.lines = std::max(storage.peak.lines, breaks);
		}
		if (storage.lastClear >= 0) {
			storage.tail.bytes = std::max(storage.tail.bytes, bytes);
			storage.tail.lines = std::max(storage.tail.lines, breaks);
		}
	}
	if (storage.peak.bytes) {
		ReserveInlineCapacity(std::max<Sci::Position>(0, storage.peak.bytes - Length()));
		// Sparse metadata can grow even if the line table shrinks, but
		// untouched rows after the last edit need no new metadata.
		if (storage.peak.lines)
			plv->ReserveLineInsertion(resetMetadata ? Sci::invalidPosition : Length() - suffix,
				storage.peak.lines - (Lines() - 1));
	}
	return storage;
}

void CellBuffer::PerformUndoStep(ReplacementSize replacement) {
	if (readLease) return;
	const Action previousStep = uh->GetUndoStep();
	// PreviousBeforeSavePoint and AfterDetachPoint are called since acting on the previous action,
	// that is currentAction-1
	if (changeHistory && uh->PreviousBeforeSavePoint()) {
		changeHistory->StartReversion();
	}
	if (previousStep.at == ActionType::insert) {
		if (substance.Length() < previousStep.lenData) {
			throw std::runtime_error(
				"CellBuffer::PerformUndoStep: deletion must be less than document length.");
		}
		if (changeHistory) {
			changeHistory->DeleteRange(previousStep.position, previousStep.lenData,
				uh->PreviousBeforeSavePoint() && !uh->AfterDetachPoint());
		}
		BasicDeleteChars(previousStep.position, previousStep.lenData, replacement);
	} else if (previousStep.at == ActionType::remove) {
		BasicInsertString(previousStep.position, previousStep.data, previousStep.lenData);
		if (changeHistory) {
			changeHistory->UndoDeleteStep(previousStep.position, previousStep.lenData, uh->AfterDetachPoint());
		}
	}
	uh->CompletedUndoStep();
}

bool CellBuffer::CanRedo() const noexcept {
	return uh->CanRedo();
}

int CellBuffer::StartRedo() noexcept {
	return uh->StartRedo();
}

Action CellBuffer::GetRedoStep() const noexcept {
	return uh->GetRedoStep();
}

void CellBuffer::PerformRedoStep(ReplacementSize replacement) {
	if (readLease) return;
	const Action actionStep = uh->GetRedoStep();
	if (actionStep.at == ActionType::insert) {
		BasicInsertString(actionStep.position, actionStep.data, actionStep.lenData);
		if (changeHistory) {
			changeHistory->Insert(actionStep.position, actionStep.lenData, collectingUndo,
				uh->BeforeSavePoint() && !uh->AfterOrAtDetachPoint());
		}
	} else if (actionStep.at == ActionType::remove) {
		if (changeHistory) {
			changeHistory->DeleteRangeSavingHistory(actionStep.position, actionStep.lenData,
				uh->BeforeReachableSavePoint(), uh->AfterOrAtDetachPoint());
		}
		BasicDeleteChars(actionStep.position, actionStep.lenData, replacement);
	}
	if (changeHistory && uh->AfterSavePoint()) {
		changeHistory->EndReversion();
	}
	uh->CompletedRedoStep();
}

int CellBuffer::UndoActions() const noexcept {
	return uh->Actions();
}

void CellBuffer::SetUndoSavePoint(int action) noexcept {
	if (readLease) return;
	uh->SetSavePoint(action);
}

int CellBuffer::UndoSavePoint() const noexcept {
	return uh->SavePoint();
}

void CellBuffer::SetUndoDetach(int action) noexcept {
	if (readLease) return;
	uh->SetDetachPoint(action);
}

int CellBuffer::UndoDetach() const noexcept {
	return uh->DetachPoint();
}

void CellBuffer::SetUndoTentative(int action) noexcept {
	if (readLease) return;
	uh->SetTentative(action);
}

int CellBuffer::UndoTentative() const noexcept {
	return uh->TentativePoint();
}

namespace {

void RestoreChangeHistory(const UndoHistory *uh, ChangeHistory *changeHistory) {
	// Replay all undo actions into changeHistory
	const int savePoint = uh->SavePoint();
	const int detachPoint = uh->DetachPoint();
	const int currentPoint = uh->Current();
	for (int act = 0; act < uh->Actions(); act++) {
		const ActionType type = static_cast<ActionType>(uh->Type(act) & ~coalesceFlag);
		const Sci::Position position = uh->Position(act);
		const Sci::Position length = uh->Length(act);
		const bool beforeSave = act < savePoint || ((detachPoint >= 0) && (detachPoint > act));
		const bool afterDetach = (detachPoint >= 0) && (detachPoint < act);
		switch (type) {
		case ActionType::insert:
			changeHistory->Insert(position, length, true, beforeSave);
			break;
		case ActionType::remove:
			changeHistory->DeleteRangeSavingHistory(position, length, beforeSave, afterDetach);
			break;
		default:
			// Only insertions and deletions go into change history
			break;
		}
		changeHistory->Check();
	}
	// Undo back to currentPoint, updating change history
	for (int act = uh->Actions() - 1; act >= currentPoint; act--) {
		const ActionType type = static_cast<ActionType>(uh->Type(act) & ~coalesceFlag);
		const Sci::Position position = uh->Position(act);
		const Sci::Position length = uh->Length(act);
		const bool beforeSave = act < savePoint;
		const bool afterDetach = (detachPoint >= 0) && (detachPoint < act);
		if (beforeSave) {
			changeHistory->StartReversion();
		}
		switch (type) {
		case ActionType::insert:
			changeHistory->DeleteRange(position, length, beforeSave && !afterDetach);
			break;
		case ActionType::remove:
			changeHistory->UndoDeleteStep(position, length, afterDetach);
			break;
		default:
			// Only insertions and deletions go into change history
			break;
		}
		changeHistory->Check();
	}
}

}

void CellBuffer::SetUndoCurrent(int action) {
	if (readLease) return;
	uh->SetCurrent(action, Length());
	if (changeHistory) {
		if ((uh->DetachPoint() >= 0) && (uh->SavePoint() >= 0)) {
			// Can't have a valid save point and a valid detach point at same time
			uh->DeleteUndoHistory();
			changeHistory.reset();
			throw std::runtime_error("UndoHistory::SetCurrent: invalid undo history.");
		}
		const intptr_t sizeChange = uh->Delta(action);
		const intptr_t lengthOriginal = Length() - sizeChange;
		// Recreate empty change history
		changeHistory = std::make_unique<ChangeHistory>(lengthOriginal);
		RestoreChangeHistory(uh.get(), changeHistory.get());
		if (Length() != changeHistory->Length()) {
			uh->DeleteUndoHistory();
			changeHistory.reset();
			throw std::runtime_error("UndoHistory::SetCurrent: invalid undo history.");
		}
	}
}

int CellBuffer::UndoCurrent() const noexcept {
	return uh->Current();
}

bool CellBuffer::CanReplaceUndoHistory() const noexcept {
	return !readLease && !changeHistory && !uh->TentativeActive() && uh->UndoSequenceDepth() == 0;
}

void CellBuffer::ReplaceUndoHistory(std::unique_ptr<UndoHistory> history, bool collectUndo) {
	if (!history || !CanReplaceUndoHistory())
		throw std::runtime_error("Cannot replace active undo history.");
	// The caller validates a detached history against the current document first.
	// Publication itself cannot allocate or notify observers of a partial history.
	uh.swap(history);
	collectingUndo = collectUndo;
}

int CellBuffer::UndoActionType(int action) const noexcept {
	return uh->Type(action);
}

Sci::Position CellBuffer::UndoActionPosition(int action) const noexcept {
	return uh->Position(action);
}

std::string_view CellBuffer::UndoActionText(int action) const noexcept {
	return uh->Text(action);
}

void CellBuffer::PushUndoActionType(int type, Sci::Position position) {
	if (readLease) return;
	uh->PushUndoActionType(type, position);
}

void CellBuffer::ChangeLastUndoActionText(size_t length, const char *text) {
	if (readLease) return;
	uh->ChangeLastUndoActionText(length, text);
}

void CellBuffer::ChangeHistorySet(bool set) {
	if (set) {
		if (!changeHistory && !uh->CanUndo()) {
			changeHistory = std::make_unique<ChangeHistory>(Length());
		}
	} else {
		changeHistory.reset();
	}
}

int CellBuffer::EditionAt(Sci::Position pos) const noexcept {
	if (changeHistory) {
		return changeHistory->EditionAt(pos);
	}
	return 0;
}

Sci::Position CellBuffer::EditionEndRun(Sci::Position pos) const noexcept {
	if (changeHistory) {
		return changeHistory->EditionEndRun(pos);
	}
	return Length();
}

unsigned int CellBuffer::EditionDeletesAt(Sci::Position pos) const noexcept {
	if (changeHistory) {
		return changeHistory->EditionDeletesAt(pos);
	}
	return 0;
}

Sci::Position CellBuffer::EditionNextDelete(Sci::Position pos) const noexcept {
	if (changeHistory) {
		return changeHistory->EditionNextDelete(pos);
	}
	return Length() + 1;
}
