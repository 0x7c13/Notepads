// Scintilla source code edit control
/** @file Selection.h
 ** Classes maintaining the selection.
 **/
// Copyright 2009 by Neil Hodgson <neilh@scintilla.org>
// The License.txt file describes the conditions under which this software may be distributed.

// Modifications Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
// See LICENSE.txt in the project root for the Notepads modifications.

#ifndef SELECTION_H
#define SELECTION_H

namespace Scintilla::Internal {

class SelectionPosition {
	friend class Selection;
	Sci::Position position = Sci::invalidPosition;
	Sci::Position virtualSpace = 0;
	// Visual edge is independent of logical range equality and ordering.
	bool trailingEdge = false;
public:
	constexpr SelectionPosition() noexcept = default;
	constexpr explicit SelectionPosition(Sci::Position position_, Sci::Position virtualSpace_=0) noexcept : position(position_), virtualSpace(virtualSpace_) {
		PLATFORM_ASSERT(virtualSpace < 800000000);
		if (virtualSpace < 0)
			virtualSpace = 0;
	}
	explicit SelectionPosition(std::string_view &sv);
	void Reset() noexcept {
		position = 0;
		virtualSpace = 0;
		trailingEdge = false;
	}
	void MoveForInsertDelete(bool insertion, Sci::Position startChange, Sci::Position length, bool moveForEqual, const char *utf8 = nullptr) noexcept;
	[[nodiscard]] constexpr bool operator ==(const SelectionPosition &other) const noexcept {
		return (position == other.position) && (virtualSpace == other.virtualSpace);
	}
	[[nodiscard]] constexpr bool operator !=(const SelectionPosition &other) const noexcept {
		return (position != other.position) || (virtualSpace != other.virtualSpace);
	}
	[[nodiscard]] constexpr bool operator <(const SelectionPosition &other) const noexcept {
		if (position == other.position)
			return virtualSpace < other.virtualSpace;
		return position < other.position;
	}
	[[nodiscard]] bool operator >(const SelectionPosition &other) const noexcept;
	[[nodiscard]] bool operator <=(const SelectionPosition &other) const noexcept;
	[[nodiscard]] bool operator >=(const SelectionPosition &other) const noexcept;
	[[nodiscard]] Sci::Position Position() const noexcept {
		return position;
	}
	void SetPosition(Sci::Position position_) noexcept {
		position = position_;
		virtualSpace = 0;
		trailingEdge = false;
	}
	[[nodiscard]] bool TrailingEdge() const noexcept { return trailingEdge; }
	void SetTrailingEdge(bool value) noexcept { trailingEdge = value; }
	[[nodiscard]] Sci::Position VirtualSpace() const noexcept {
		return virtualSpace;
	}
	[[nodiscard]] double VirtualSpaceWidth(double spaceWidth) const noexcept;
	void SetVirtualSpace(Sci::Position virtualSpace_) noexcept {
		PLATFORM_ASSERT(virtualSpace_ < 800000000);
		if (virtualSpace_ >= 0)
			virtualSpace = virtualSpace_;
	}
	void Add(Sci::Position increment) noexcept {
		position = position + increment;
		trailingEdge = false;
	}
	void AddVirtualSpace(Sci::Position increment) noexcept {
		SetVirtualSpace(virtualSpace + increment);
	}
	[[nodiscard]] bool IsValid() const noexcept {
		return position >= 0;
	}
	[[nodiscard]] std::string ToString() const;
};

// Ordered range to make drawing simpler
struct SelectionSegment {
	SelectionPosition start;
	SelectionPosition end;
	constexpr SelectionSegment() noexcept = default;
	constexpr SelectionSegment(SelectionPosition a, SelectionPosition b) noexcept {
		if (a < b) {
			start = a;
			end = b;
		} else {
			start = b;
			end = a;
		}
	}
	constexpr SelectionSegment(Sci::Position a, Sci::Position b) :
		SelectionSegment(SelectionPosition(a), SelectionPosition(b)) {
	}
	[[nodiscard]] constexpr bool operator ==(const SelectionSegment &other) const noexcept {
		return (start == other.start) && (end == other.end);
	}
	[[nodiscard]] bool Empty() const noexcept {
		return start == end;
	}
	[[nodiscard]] Sci::Position Length() const noexcept {
		return end.Position() - start.Position();
	}
	void Extend(SelectionPosition p) noexcept {
		if (start > p)
			start = p;
		if (end < p)
			end = p;
	}
	[[nodiscard]] SelectionSegment Subtract(Sci::Position increment) const noexcept {
		SelectionSegment ret(start, end);
		ret.start.Add(-increment);
		ret.end.Add(-increment);
		return ret;
	}
};

struct SelectionRange {
	SelectionPosition caret;
	SelectionPosition anchor;

	constexpr SelectionRange() noexcept = default;
	constexpr explicit SelectionRange(SelectionPosition single) noexcept : caret(single), anchor(single) {
	}
	constexpr explicit SelectionRange(Sci::Position single) noexcept : caret(single), anchor(single) {
	}
	constexpr SelectionRange(SelectionPosition caret_, SelectionPosition anchor_) noexcept : caret(caret_), anchor(anchor_) {
	}
	constexpr SelectionRange(Sci::Position caret_, Sci::Position anchor_) noexcept : caret(caret_), anchor(anchor_) {
	}
	explicit SelectionRange(std::string_view &sv);
	[[nodiscard]] SelectionSegment AsSegment() const noexcept {
		return {caret, anchor};
	}
	[[nodiscard]] bool Empty() const noexcept {
		return anchor == caret;
	}
	[[nodiscard]] Sci::Position Length() const noexcept;
	// Sci::Position Width() const;	// Like Length but takes virtual space into account
	bool operator ==(const SelectionRange &other) const noexcept {
		return caret == other.caret && anchor == other.anchor;
	}
	bool operator <(const SelectionRange &other) const noexcept {
		return caret < other.caret || ((caret == other.caret) && (anchor < other.anchor));
	}
	void Reset() noexcept {
		anchor.Reset();
		caret.Reset();
	}
	void ClearVirtualSpace() noexcept {
		anchor.SetVirtualSpace(0);
		caret.SetVirtualSpace(0);
	}
	void MoveForInsertDelete(bool insertion, Sci::Position startChange, Sci::Position length, const char *utf8 = nullptr) noexcept;
	[[nodiscard]] bool Contains(Sci::Position pos) const noexcept;
	[[nodiscard]] bool Contains(SelectionPosition sp) const noexcept;
	[[nodiscard]] bool ContainsCharacter(Sci::Position posCharacter) const noexcept;
	[[nodiscard]] bool ContainsCharacter(SelectionPosition spCharacter) const noexcept;
	[[nodiscard]] SelectionSegment Intersect(SelectionSegment check) const noexcept;
	[[nodiscard]] SelectionPosition Start() const noexcept {
		return (anchor < caret) ? anchor : caret;
	}
	[[nodiscard]] SelectionPosition End() const noexcept {
		return (anchor < caret) ? caret : anchor;
	}
	void StartSet(SelectionPosition sp) noexcept;
	void EndSet(SelectionPosition sp) noexcept;
	void Swap() noexcept;
	bool Trim(SelectionRange range) noexcept;
	void Truncate(Sci::Position length) noexcept;
	// If range is all virtual collapse to start of virtual space
	void MinimizeVirtualSpace() noexcept;
	[[nodiscard]] std::string ToString() const;
};

// Deliberately an enum rather than an enum class to allow treating as bool
enum InSelection { inNone, inMain, inAdditional };

class Selection {
	using Ranges = std::vector<SelectionRange>;
	// During multi-step history, blocks strictly after an edit can share
	// one translation. Bounds include both endpoints, in either row order.
	static constexpr size_t blockSize = 96;
	struct HistoryBlock {
		Sci::Position low = 1, high = 0, shift = 0;
	};
	mutable Ranges ranges;
	mutable std::vector<HistoryBlock> historyBlocks;
	void ApplyShift(size_t block) const noexcept;
	void FlushHistory() const noexcept;
	void CoalesceRanges(bool caretsOnly) noexcept;
	static void MoveRange(SelectionRange &range, bool insertion, Sci::Position start, Sci::Position length, const char *utf8) noexcept;
	void MoveHistory(bool insertion, Sci::Position startChange, Sci::Position length, const char *utf8) noexcept;
	Ranges rangesSaved;
	SelectionRange rangeRectangular;
	size_t mainRange;
	bool moveExtends;
	bool tentativeMain;
public:
	enum class SelTypes { none, stream, rectangle, lines, thin };
	SelTypes selType;

	Selection();	// Allocates so may throw.
	explicit Selection(std::string_view sv, size_t *rectangularMain = nullptr);

	[[nodiscard]] bool IsRectangular() const noexcept;
	[[nodiscard]] Sci::Position MainCaret() const noexcept;
	// Rectangle painting/navigation follows its physical corner, which can be
	// inside a logical selection island. Logical range getters stay unchanged.
	[[nodiscard]] SelectionPosition CaretForDisplay() const noexcept;
	[[nodiscard]] Sci::Position MainAnchor() const noexcept;
	SelectionRange &Rectangular() noexcept;
	[[nodiscard]] SelectionRange RectangularCopy() const noexcept;
	[[nodiscard]] SelectionSegment Limits() const noexcept;
	// This is for when you want to move the caret in response to a
	// user direction command - for rectangular selections, use the range
	// that covers all selected text otherwise return the main selection.
	[[nodiscard]] SelectionSegment LimitsForRectangularElseMain() const noexcept;
	[[nodiscard]] size_t Count() const noexcept;
	[[nodiscard]] size_t Main() const noexcept;
	void SetMain(size_t r) noexcept;
	SelectionRange &Range(size_t r) noexcept;
	[[nodiscard]] const SelectionRange &Range(size_t r) const noexcept;
	SelectionRange &RangeMain() noexcept;
	[[nodiscard]] const SelectionRange &RangeMain() const noexcept;
	[[nodiscard]] SelectionPosition Start() const noexcept;
	[[nodiscard]] bool MoveExtends() const noexcept;
	void SetMoveExtends(bool moveExtends_) noexcept;
	[[nodiscard]] bool Empty() const noexcept;
	[[nodiscard]] bool PasteFits(Sci::Position documentLength, size_t bytes, bool each) const noexcept;
	[[nodiscard]] SelectionPosition Last() const noexcept;
	[[nodiscard]] Sci::Position Length() const noexcept;
	void MovePositions(bool insertion, Sci::Position startChange, Sci::Position length, bool multiStep = false, const char *utf8 = nullptr) noexcept;
	void TrimSelection(SelectionRange range) noexcept;
	void TrimOtherSelections(size_t r, SelectionRange range) noexcept;
	void SetSelection(SelectionRange range) noexcept;
	void ResetSelectionSlots(size_t count);
	void AddSelection(SelectionRange range);
	void AddSelectionWithoutTrim(SelectionRange range);
	void DropSelection(size_t r) noexcept;
	void DropAdditionalRanges() noexcept;
	void TentativeSelection(SelectionRange range);
	void CommitTentative() noexcept;
	[[nodiscard]] InSelection RangeType(size_t r) const noexcept;
	[[nodiscard]] InSelection CharacterInSelection(Sci::Position posCharacter) const noexcept;
	[[nodiscard]] InSelection InSelectionForEOL(Sci::Position pos) const noexcept;
	[[nodiscard]] Sci::Position VirtualSpaceFor(Sci::Position pos) const noexcept;
	void Clear() noexcept;
	void CoalesceRectangularRanges();
	void RemoveDuplicates() noexcept;
	void RotateMain() noexcept;
	[[nodiscard]] bool Tentative() const noexcept { return tentativeMain; }
	[[nodiscard]] Ranges RangesCopy() const {
		FlushHistory();
		return ranges;
	}
	void SetRanges(const Ranges &rangesToSet);
	void Truncate(Sci::Position length) noexcept;
	[[nodiscard]] std::string ToString() const;
};

// Maps a stable selection through disjoint replacements in source order.
// The selection and its ranges must outlive the mapper and stay in place.
class ReplacementSelection {
	struct Endpoint {
		SelectionPosition *point;
		SelectionPosition *other;
		Sci::Position original;
		Sci::Position opposite;
	};
	Selection &selection;
	std::vector<Endpoint> endpoints;
	size_t next = 0;
	size_t runFirst = 0;
	Sci::Position runStart = -1;
	Sci::Position oldEnd = -1;
	Sci::Position newEnd = -1;
	void FinishRun() noexcept;
	void ShiftBefore(Sci::Position limit) noexcept;
public:
	explicit ReplacementSelection(Selection &selection_, bool indexEndpoints = false);
	bool NeedsReplay(Sci::Position end) const noexcept {
		return next < endpoints.size() && endpoints[next].original <= end;
	}
	void Replace(Sci::Position start, Sci::Position length, Sci::Position inserted) noexcept;
	void Finish() noexcept;
};

}

#endif
