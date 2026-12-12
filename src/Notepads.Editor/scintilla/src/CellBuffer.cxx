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

#ifdef _DEBUG
static thread_local int styleAllocationFailurePoint;
void FailStyleAllocationForTesting(int point) noexcept { styleAllocationFailurePoint = point; }
static void CheckStyleAllocationForTesting(int point) {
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
	virtual void Init() = 0;
	virtual void SetPerLine(PerLine *pl) noexcept = 0;
	virtual void InsertText(Sci::Line line, Sci::Position delta) noexcept = 0;
	virtual void InsertLine(Sci::Line line, Sci::Position position, bool lineStart) = 0;
	virtual void InsertLines(Sci::Line line, const Sci::Position *positions, size_t lines, bool lineStart) = 0;
	virtual void SetLineStart(Sci::Line line, Sci::Position position) noexcept = 0;
	virtual void RemoveLine(Sci::Line line) = 0;
	[[nodiscard]] virtual Sci::Line Lines() const noexcept = 0;
	virtual void AllocateLines(Sci::Line lines) = 0;
	[[nodiscard]] virtual Sci::Line LineFromPosition(Sci::Position pos) const noexcept = 0;
	[[nodiscard]] virtual Sci::Position LineStart(Sci::Line line) const noexcept = 0;
	virtual void InsertCharacters(Sci::Line line, CountWidths delta) noexcept = 0;
	virtual void SetLineCharactersWidth(Sci::Line line, CountWidths width) noexcept = 0;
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
	void Init() override {
		starts.DeleteAll();
		if (perLine) {
			perLine->Init();
		}
		startsUTF32.starts.DeleteAll();
		startsUTF16.starts.DeleteAll();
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
	void InsertLines(Sci::Line line, const Sci::Position *positions, size_t lines, bool lineStart) override {
		const POS lineAsPos = pos_cast(line);
		if constexpr (std::is_convertible_v<Sci::Position *, POS *>) {
			starts.InsertPartitions(lineAsPos, positions, lines);
		} else {
			starts.InsertPartitionsWithCast(lineAsPos, positions, lines);
		}
		if (activeIndices != LineCharacterIndexType::None) {
			if (FlagSet(activeIndices, LineCharacterIndexType::Utf32)) {
				startsUTF32.InsertLines(line, lines);
			}
			if (FlagSet(activeIndices, LineCharacterIndexType::Utf16)) {
				startsUTF16.InsertLines(line, lines);
			}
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

size_t CellBuffer::UndoMemoryUsage(bool forAppend) const noexcept {
	return uh->MemoryUsage(forAppend && collectingUndo);
}

void ReplacementBounds::Add(Span span) {
	// Adjacent deletions at the same offset form one run for Undo.
	if (!spans.empty() && span.newStart == span.newEnd && spans.back().newStart == span.newStart) {
		spans.back().oldEnd = span.oldEnd;
		return;
	}
	// Leave first and last matches distinct for Undo/Redo caret placement.
	// An extra delete/insert pair costs two 56-byte journal headers.
	if (spans.size() >= 3) {
		auto &previous = spans[spans.size() - 2];
		auto &last = spans.back();
		// Keep sparse ranges while the index fits in 6 MiB. Beyond that
		// raise the gap cost for new ranges only. Two extra ranges pay
		// one more byte each, so even a 2 GiB source cannot reach 500k
		// ranges (a million remove/insert actions in live transfer).
		constexpr size_t budget = 6 * 1024 * 1024 / sizeof(Span);
		const size_t extra = spans.size() > budget ? (spans.size() - budget) / 2 : 0;
		if (last.oldStart - previous.oldEnd < 112 + extra) {
			previous.oldEnd = last.oldEnd;
			previous.newEnd = last.newEnd;
			last = span;
			return;
		}
	}
	spans.push_back(span);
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
	auto append = [&](SplitView text, ActionType type, size_t start, size_t end, size_t position) {
		for (size_t offset = start; offset < end;) {
			if (check) check();
			auto count = std::min(scratch.size(), end - offset);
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
const char *CellBuffer::InsertString(Sci::Position position, const char *s, Sci::Position insertLength, bool &startSequence) {
	// InsertString and DeleteChars are the bottleneck though which all changes occur
	const char *data = s;
	if (!IsReadOnly()) {
		if (collectingUndo) {
			// Save into the undo/redo stack, but only the characters - not the formatting
			// This takes up about half load time
			data = uh->AppendAction(ActionType::insert, position, s, insertLength, startSequence);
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
const char *CellBuffer::DeleteChars(Sci::Position position, Sci::Position deleteLength, bool &startSequence) {
	// InsertString and DeleteChars are the bottleneck though which all changes occur
	PLATFORM_ASSERT(deleteLength > 0);
	const char *data = nullptr;
	if (!IsReadOnly()) {
		if (collectingUndo) {
			// Save into the undo/redo stack, but only the characters - not the formatting
			// The gap would be moved to position anyway for the deletion so this doesn't cost extra
			data = substance.RangePointer(position, deleteLength);
			data = uh->AppendAction(ActionType::remove, position, data, deleteLength, startSequence);
		}

		if (changeHistory) {
			changeHistory->DeleteRangeSavingHistory(position, deleteLength,
				uh->BeforeReachableSavePoint(), uh->AfterOrAtDetachPoint());
		}

		BasicDeleteChars(position, deleteLength);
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
#ifdef _DEBUG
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
	utf8Substance = utf8Substance_;
}

void CellBuffer::SetLineEndTypes(LineEndType utf8LineEnds_) {
	if (utf8LineEnds != utf8LineEnds_) {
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
			RecalculateIndexLineStarts(0, Lines() - 1);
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
			if (inlineCapacity) replacement.ReAllocate(inlineCapacity);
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
	plv->InsertLine(line, position, lineStart);
}

void CellBuffer::RemoveLine(Sci::Line line) {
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

}

InlineEdits::InlineEdits() = default;
InlineEdits::~InlineEdits() = default;

void CellBuffer::ReserveInlineCapacity(Sci::Position extra) {
	substance.ReserveInsertion(extra);
	if (hasStyles) {
		try {
#ifdef _DEBUG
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
	// Only a branch edit can overwrite existing redo data. Keep the original
	// available in that case. Appends normally need no history copy at all.
	if (CanRedo()) {
		size_t added = 0;
		for (const auto &edit : plan.edits) added += edit.removed.size() + plan.replacement.size();
		plan.history = uh->Clone(check, added);
	}
	plan.prepared = true;
}

void CellBuffer::AppendInlineHistory(const InlineEdits &plan) {
	uh->BeginUndoAction();
	bool startSequence = false;
	for (const auto &edit : plan.edits) {
		uh->AppendAction(ActionType::remove, edit.position, edit.removed.data(), edit.removed.size(), startSequence);
		if (!plan.replacement.empty())
			uh->AppendAction(ActionType::insert, edit.position, plan.replacement.data(), plan.replacement.size(), startSequence);
	}
	uh->EndUndoAction();
}

// Publication has reserved the maximum length (including rollback). These
// scalar-aligned edits cannot add/remove a line or join a CR/LF pair.
void CellBuffer::ApplyInlineBytes(Sci::Position position, std::string_view bytes, bool insert) noexcept {
	const auto length = static_cast<Sci::Position>(bytes.size());
	const auto line = plv->LineFromPosition(position);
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

void CellBuffer::RecalculateIndexLineStarts(Sci::Line lineFirst, Sci::Line lineLast) {
	std::string text;
	const auto source = AllView();
	Sci::Position posLineEnd = LineStart(lineFirst);
	for (Sci::Line line = lineFirst; line <= lineLast; line++) {
		// Find line start and end, retrieve text of line, count characters and update line width
		const Sci::Position posLineStart = posLineEnd;
		posLineEnd = LineStart(line+1);
		const Sci::Position width = posLineEnd - posLineStart;
		std::string_view characters;
		if (width) {
			if (const char *data = source.ContiguousData(posLineStart, width)) {
				characters = { data, static_cast<size_t>(width) };
			} else {
				// A scalar can straddle the gap. Preserve its UTF-8 boundaries.
				text.resize(width);
				GetCharRange(text.data(), posLineStart, width);
				characters = text;
			}
		}
		const CountWidths cw = CountCharacterWidthsUTF8(characters);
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
	Sci::Line lineInsert = linePosition + 1;

	// A simple insertion is one that inserts valid text on a single line at a character boundary
	bool simpleInsertion = false;

	const bool maintainingIndex = MaintainingLineCharacterIndex();

	// Check for breaking apart a UTF-8 sequence and inserting invalid UTF-8
	if (maintainingIndex) {
		// Actually, don't need to check that whole insertion is valid just that there
		// are no potential fragments at ends.
		simpleInsertion = UTF8IsCharacterBoundary(position) &&
			UTF8IsValid(std::string_view(s, insertLength));
	}

	substance.InsertFromArray(position, s, 0, insertLength);
	if (hasStyles) {
		try {
#ifdef _DEBUG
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
	const Sci::Line lineStart = lineInsert;

	// s may not NULL-terminated, ensure *ptr == '\n' or *next == '\n' is valid.
	const char *const end = s + insertLength - 1;
	const char *ptr = s;
	unsigned char ch = 0;

	if (chPrev == '\r' && *ptr == '\n') {
		++ptr;
		// Patch up what was end of line
		plv->SetLineStart(lineInsert - 1, (position + ptr - s));
		simpleInsertion = false;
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

		do {
			// skip to line end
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
				if (nPositions == PositionBlockSize) {
					plv->InsertLines(lineInsert, positions, nPositions, atLineStart);
					lineInsert += nPositions;
					nPositions = 0;
				}
				break;
			case 3:
			case 4:
				// LS, PS and NEL
				if ((type == 3 && chPrev == midLSPS && chBeforePrev == firstLSPS) || (type == 4 && chPrev == firstNEL)) {
					positions[nPositions++] = position + ptr - s;
					if (nPositions == PositionBlockSize) {
						plv->InsertLines(lineInsert, positions, nPositions, atLineStart);
						lineInsert += nPositions;
						nPositions = 0;
					}
				}
				break;
			default:
				break;
			}

			chBeforePrev = chPrev;
			chPrev = ch;
		} while (ptr < end);
	}

	if (nPositions != 0) {
		plv->InsertLines(lineInsert, positions, nPositions, atLineStart);
		lineInsert += nPositions;
	}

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
			RemoveLine(lineInsert - 1);
			simpleInsertion = false;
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
		if (simpleInsertion && (lineInsert == lineStart)) {
			const CountWidths cw = CountCharacterWidthsUTF8(std::string_view(s, insertLength));
			plv->InsertCharacters(linePosition, cw);
		} else {
			RecalculateIndexLineStarts(linePosition, lineInsert - 1);
		}
	}
}

void CellBuffer::BasicDeleteChars(Sci::Position position, Sci::Position deleteLength) {
	if (deleteLength == 0)
		return;

	Sci::Line lineRecalculateStart = Sci::invalidPosition;

	if ((position == 0) && (deleteLength == substance.Length())) {
		// If whole buffer is being deleted, faster to reinitialise lines data
		// than to delete each line.
		plv->Init();
	} else {
		// Have to fix up line positions before doing deletion as looking at text in buffer
		// to work out which lines have been removed

		const Sci::Line linePosition = plv->LineFromPosition(position);
		Sci::Line lineRemove = linePosition + 1;

		plv->InsertText(lineRemove-1, -deleteLength);
		const unsigned char chPrev = substance.ValueAt(position - 1);
		const unsigned char chBefore = chPrev;
		unsigned char chNext = substance.ValueAt(position);

		// Check for breaking apart a UTF-8 sequence
		// Needs further checks that text is UTF-8 or that some other break apart is occurring
		if (MaintainingLineCharacterIndex()) {
			const Sci::Position posEnd = position + deleteLength;
			const Sci::Line lineEndRemove = plv->LineFromPosition(posEnd);
			const bool simpleDeletion =
				(linePosition == lineEndRemove) &&
				UTF8IsCharacterBoundary(position) && UTF8IsCharacterBoundary(posEnd);
			if (simpleDeletion) {
				std::string text(deleteLength, '\0');
				GetCharRange(text.data(), position, deleteLength);
				if (UTF8IsValid(text)) {
					// Everything is good
					const CountWidths cw = CountCharacterWidthsUTF8(text);
					plv->InsertCharacters(linePosition, -cw);
				} else {
					lineRecalculateStart = linePosition;
				}
			} else {
				lineRecalculateStart = linePosition;
			}
		}

		bool ignoreNL = false;
		if (chPrev == '\r' && chNext == '\n') {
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

		unsigned char ch = chNext;
		for (Sci::Position i = 0; i < deleteLength; i++) {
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
		RecalculateIndexLineStarts(lineRecalculateStart, lineRecalculateStart);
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

void CellBuffer::PerformUndoStep() {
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
		BasicDeleteChars(previousStep.position, previousStep.lenData);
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

void CellBuffer::PerformRedoStep() {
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
		BasicDeleteChars(actionStep.position, actionStep.lenData);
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
