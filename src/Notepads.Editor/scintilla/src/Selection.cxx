// Scintilla source code edit control
/** @file Selection.cxx
 ** Classes maintaining the selection.
 **/
// Copyright 2009 by Neil Hodgson <neilh@scintilla.org>
// The License.txt file describes the conditions under which this software may be distributed.

// Modifications Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
// See LICENSE.txt in the project root for the Notepads modifications.

#include <cstddef>
#include <cstdlib>

#include <stdexcept>
#include <system_error>
#include <utility>
#include <string>
#include <string_view>
#include <vector>
#include <set>
#include <optional>
#include <algorithm>
#include <memory>
#include <charconv>

#include "Debugging.h"

#include "Position.h"
#include "Selection.h"
#include "UniConversion.h"

using namespace Scintilla::Internal;

namespace {

// Generically convert a string to a integer value throwing if the conversion failed.
// Failures include values that are out of range for the destination variable.
template <typename T>
void ValueFromString(std::string_view &sv, T &value) {
	const std::from_chars_result res = std::from_chars(sv.data(), sv.data() + sv.size(), value);
	if (res.ec != std::errc{}) {
		if (res.ec == std::errc::result_out_of_range)
			throw std::runtime_error("from_chars out of range.");
		throw std::runtime_error("from_chars failed.");
	}
	sv.remove_prefix(res.ptr - sv.data());
}

}

SelectionPosition::SelectionPosition(std::string_view &sv) : position(0) {
	ValueFromString(sv, position);
	if (!sv.empty() && sv.front() == 'v') {
		sv.remove_prefix(1);
		ValueFromString(sv, virtualSpace);
	}
	if (position < 0 || virtualSpace < 0 || virtualSpace >= 800000000)
		throw std::runtime_error("Invalid selection position.");
}

void SelectionPosition::MoveForInsertDelete(bool insertion, Sci::Position startChange, Sci::Position length, bool moveForEqual, const char *utf8) noexcept {
	if (position < startChange) return;
	if (!insertion) {
		if (position > startChange + length)
			position -= length;
		else
			SetPosition(startChange);
		return;
	}
	if (position > startChange) {
		position += length;
		return;
	}

	// An edit at the endpoint invalidates the previous visual affinity.
	trailingEdge = false;
	const auto consumed = std::min(length, virtualSpace);
	virtualSpace -= consumed;
	position += moveForEqual ? length : consumed;
	// Only a virtual endpoint can land inside inserted UTF-8 bytes.
	if (consumed && !moveForEqual && utf8) {
		for (Sci::Position i = consumed; i < length && i - consumed < UTF8MaxBytes - 1 &&
			UTF8IsTrailByte(utf8[i]); ++i)
			++position;
	}
}

bool SelectionPosition::operator >(const SelectionPosition &other) const noexcept {
	if (position == other.position)
		return virtualSpace > other.virtualSpace;
	return position > other.position;
}

bool SelectionPosition::operator <=(const SelectionPosition &other) const noexcept {
	if (position == other.position) {
		return virtualSpace <= other.virtualSpace;
	}
	return position <= other.position;
}

bool SelectionPosition::operator >=(const SelectionPosition &other) const noexcept {
	if (position == other.position) {
		return virtualSpace >= other.virtualSpace;
	}
	return position >= other.position;
}

double SelectionPosition::VirtualSpaceWidth(double spaceWidth) const noexcept {
	return static_cast<double>(virtualSpace) * spaceWidth;
}

std::string SelectionPosition::ToString() const {
	std::string result = std::to_string(position);
	if (virtualSpace) {
		result += 'v';
		result += std::to_string(virtualSpace);
	}
	return result;
}

SelectionRange::SelectionRange(std::string_view &sv) {
	anchor = SelectionPosition(sv);
	if (sv.empty() || sv.front() != '-') {
		caret = anchor;
	} else {
		sv.remove_prefix(1);
		caret = SelectionPosition(sv);
	}
}

Sci::Position SelectionRange::Length() const noexcept {
	return std::abs(anchor.Position() - caret.Position());
}

void SelectionRange::MoveForInsertDelete(bool insertion, Sci::Position startChange, Sci::Position length, const char *utf8) noexcept {
	// For insertions that occur at the start of the selection move both the start
	// and end of the selection to preserve the selected length.
	// The end will automatically move since it is after the insertion, so determine
	// which position is the start and pass this into
	// SelectionPosition::MoveForInsertDelete.
	// There isn't any reason to move an empty selection so don't move it.
	const bool caretStart = caret.Position() < anchor.Position();
	const bool anchorStart = anchor.Position() < caret.Position();

	caret.MoveForInsertDelete(insertion, startChange, length, caretStart, utf8);
	anchor.MoveForInsertDelete(insertion, startChange, length, anchorStart, utf8);
}

bool SelectionRange::Contains(Sci::Position pos) const noexcept {
	if (anchor.Position() > caret.Position())
		return (pos >= caret.Position()) && (pos <= anchor.Position());
	return (pos >= anchor.Position()) && (pos <= caret.Position());
}

bool SelectionRange::Contains(SelectionPosition sp) const noexcept {
	if (anchor > caret)
		return (sp >= caret) && (sp <= anchor);
	return (sp >= anchor) && (sp <= caret);
}

bool SelectionRange::ContainsCharacter(Sci::Position posCharacter) const noexcept {
	if (anchor.Position() > caret.Position())
		return (posCharacter >= caret.Position()) && (posCharacter < anchor.Position());
	return (posCharacter >= anchor.Position()) && (posCharacter < caret.Position());
}

bool SelectionRange::ContainsCharacter(SelectionPosition spCharacter) const noexcept {
	if (anchor > caret)
		return (spCharacter >= caret) && (spCharacter < anchor);
	return (spCharacter >= anchor) && (spCharacter < caret);
}

SelectionSegment SelectionRange::Intersect(SelectionSegment check) const noexcept {
	const SelectionSegment inOrder = AsSegment();
	if ((inOrder.start > check.end) || (inOrder.end < check.start)) {
		// Nothing in common, not even touching so return empty *invalid* segment
		return {};
	}
	return {
		std::max(check.start, inOrder.start),
		std::min(check.end, inOrder.end)
	};
}

void SelectionRange::StartSet(SelectionPosition sp) noexcept {
	if (anchor <= caret) {
		anchor = sp;
		if (caret < anchor) {
			caret = anchor;
		}
	} else {
		caret = sp;
		if (anchor < caret) {
			anchor = caret;
		}
	}
}

void SelectionRange::EndSet(SelectionPosition sp) noexcept {
	if (caret >= anchor) {
		caret = sp;
		if (anchor > caret) {
			anchor = caret;
		}
	} else {
		anchor = sp;
		if (caret > anchor) {
			caret = anchor;
		}
	}
}

void SelectionRange::Swap() noexcept {
	std::swap(caret, anchor);
}

bool SelectionRange::Trim(SelectionRange range) noexcept {
	const SelectionPosition startRange = range.Start();
	const SelectionPosition endRange = range.End();
	SelectionPosition start = Start();
	SelectionPosition end = End();
	PLATFORM_ASSERT(start <= end);
	PLATFORM_ASSERT(startRange <= endRange);
	if ((startRange <= end) && (endRange >= start)) {
		if ((start > startRange) && (end < endRange)) {
			// Completely covered by range -> empty at start
			end = start;
		} else if ((start < startRange) && (end > endRange)) {
			// Completely covers range -> empty at start
			end = start;
		} else if (start <= startRange) {
			// Trim end
			end = startRange;
		} else { //
			PLATFORM_ASSERT(end >= endRange);
			// Trim start
			start = endRange;
		}
		if (anchor > caret) {
			caret = start;
			anchor = end;
		} else {
			anchor = start;
			caret = end;
		}
		return Empty();
	}
	return false;
}

void SelectionRange::Truncate(Sci::Position length) noexcept {
	if (anchor.Position() > length)
		anchor.SetPosition(length);
	if (caret.Position() > length)
		caret.SetPosition(length);
}

// If range is all virtual collapse to start of virtual space
void SelectionRange::MinimizeVirtualSpace() noexcept {
	if (caret.Position() == anchor.Position()) {
		const Sci::Position virtualSpace = std::min(caret.VirtualSpace(), anchor.VirtualSpace());
		caret.SetVirtualSpace(virtualSpace);
		anchor.SetVirtualSpace(virtualSpace);
	}
}

std::string SelectionRange::ToString() const {
	std::string result = anchor.ToString();
	if (!(caret == anchor)) {
		result += '-';
		result += caret.ToString();
	}
	return result;
}

Selection::Selection() : mainRange(0), moveExtends(false), tentativeMain(false), selType(SelTypes::stream) {
	AddSelection(SelectionRange(SelectionPosition(0)));
}

Selection::Selection(std::string_view sv, size_t *rectangularMain) : Selection() {
	if (sv.empty()) {
		return;
	}
	try {
		// Decode initial letter prefix if any
		switch (sv.front()) {
		case 'R':
			selType = SelTypes::rectangle;
			break;
		case 'L':
			selType = SelTypes::lines;
			break;
		case 'T':
			selType = SelTypes::thin;
			break;
		default:
			break;
		}
		if (selType != SelTypes::stream) {
			sv.remove_prefix(1);
		}

		// Non-zero main index at start after '#'
		if (!sv.empty() && sv.front() == '#') {
			sv.remove_prefix(1);
			ValueFromString(sv, mainRange);
			if (!sv.empty() && sv.front() == ',') {
				sv.remove_prefix(1);
			}
		}

		// Remainder is list of ranges
		if (selType == SelTypes::rectangle || selType == SelTypes::thin) {
			rangeRectangular = SelectionRange(sv);
			if (!sv.empty()) throw std::runtime_error("Unexpected rectangular selection suffix.");
			if (rectangularMain) *rectangularMain = mainRange;
			// SetRectangularRange rebuilds the rows from the endpoints.
			// A serialized main index is not a count of rows to allocate.
			mainRange = 0;
		} else {
			// Keep the default range alive even if parsing the first
			// position fails. Clear() and Truncate() require a main range.
			ranges.front() = SelectionRange(sv);
			while (!sv.empty()) {
				if (sv.front() == ',') {
					sv.remove_prefix(1);
				}
				ranges.emplace_back(sv);
			}
			if (mainRange >= ranges.size()) {
				mainRange = ranges.size() - 1;
			}
		}
	} catch (std::runtime_error &) {
		// On failure, produce an empty selection.
		Clear();
	}
}

bool Selection::IsRectangular() const noexcept {
	return (selType == SelTypes::rectangle) || (selType == SelTypes::thin);
}

Sci::Position Selection::MainCaret() const noexcept {
	return RangeMain().caret.Position();
}

Sci::Position Selection::MainAnchor() const noexcept {
	return RangeMain().anchor.Position();
}

SelectionRange &Selection::Rectangular() noexcept {
	return rangeRectangular;
}

SelectionRange Selection::RectangularCopy() const noexcept {
	return rangeRectangular;
}

SelectionSegment Selection::Limits() const noexcept {
	FlushHistory();
	PLATFORM_ASSERT(!ranges.empty());
	SelectionSegment sr = ranges[0].AsSegment();
	for (size_t i=1; i<ranges.size(); i++) {
		sr.Extend(ranges[i].anchor);
		sr.Extend(ranges[i].caret);
	}
	return sr;
}

SelectionSegment Selection::LimitsForRectangularElseMain() const noexcept {
	if (IsRectangular()) {
		return Limits();
	}
	return RangeMain().AsSegment();
}

size_t Selection::Count() const noexcept {
	return ranges.size();
}

size_t Selection::Main() const noexcept {
	return mainRange;
}

void Selection::SetMain(size_t r) noexcept {
	PLATFORM_ASSERT(r < ranges.size());
	mainRange = r;
}

SelectionRange &Selection::Range(size_t r) noexcept {
	if (!historyBlocks.empty()) {
		ApplyShift(r / blockSize);
		// A notification handler may write either endpoint.
		historyBlocks[r / blockSize] = {};
	}
	return ranges[r];
}

const SelectionRange &Selection::Range(size_t r) const noexcept {
	if (!historyBlocks.empty()) ApplyShift(r / blockSize);
	return ranges[r];
}

SelectionRange &Selection::RangeMain() noexcept {
	return Range(mainRange);
}

const SelectionRange &Selection::RangeMain() const noexcept {
	return Range(mainRange);
}

SelectionPosition Selection::CaretForDisplay() const noexcept {
	return selType == SelTypes::rectangle ? rangeRectangular.caret : RangeMain().caret;
}

SelectionPosition Selection::Start() const noexcept {
	if (IsRectangular()) {
		return rangeRectangular.Start();
	}
	return RangeMain().Start();
}

bool Selection::MoveExtends() const noexcept {
	return moveExtends;
}

void Selection::SetMoveExtends(bool moveExtends_) noexcept {
	moveExtends = moveExtends_;
}

bool Selection::Empty() const noexcept {
	for (const SelectionRange &range : ranges) {
		if (!range.Empty())
			return false;
	}
	return true;
}

SelectionPosition Selection::Last() const noexcept {
	FlushHistory();
	SelectionPosition lastPosition;
	for (const SelectionRange &range : ranges) {
		if (lastPosition < range.caret)
			lastPosition = range.caret;
		if (lastPosition < range.anchor)
			lastPosition = range.anchor;
	}
	return lastPosition;
}

bool Selection::PasteFits(Sci::Position documentLength, size_t bytes, bool each) const noexcept {
	// Bound growth before clearing or padding any selection. Multiple ranges
	// may overlap, coalesce or be deleted one at a time, so don't spend space
	// from later deletions. A single replacement can use its own freed bytes.
	int64_t room = INT32_MAX - static_cast<int64_t>(documentLength);
	if (Count() == 1) room += RangeMain().Length();
	for (size_t i = 0; i < Count(); ++i) {
		room -= Range(i).Start().VirtualSpace();
		if (room < 0) return false;
		if (each || !i) {
			if (bytes > static_cast<size_t>(room)) return false;
			room -= static_cast<int64_t>(bytes);
		}
	}
	return true;
}

Sci::Position Selection::Length() const noexcept {
	Sci::Position len = 0;
	for (const SelectionRange &range : ranges) {
		len += range.Length();
	}
	return len;
}

void Selection::ApplyShift(size_t block) const noexcept {
	auto &shift = historyBlocks[block].shift;
	if (!shift) return;
	const size_t end = std::min(ranges.size(), (block + 1) * blockSize);
	for (size_t i = block * blockSize; i < end; ++i) {
		// Unlike an edit at an endpoint, translation preserves virtual
		// space and the visual edge of a bidirectional caret.
		ranges[i].anchor.position += shift;
		ranges[i].caret.position += shift;
	}
	shift = 0;
}

void Selection::FlushHistory() const noexcept {
	if (historyBlocks.empty()) return;
	for (size_t b = 0; b < historyBlocks.size(); ++b) ApplyShift(b);
	historyBlocks.clear();
}

// Keep the common translations out of the per-endpoint UTF-8 and virtual
// space path. Equality at either boundary normally needs affinity handling.
inline void Selection::MoveRange(SelectionRange &range, bool insertion, Sci::Position start, Sci::Position length, const char *utf8) noexcept {
	auto &caret = range.caret;
	auto &anchor = range.anchor;
	if (caret.position < start && anchor.position < start) return;
	const auto end = insertion ? start : start + length;
	if (caret.position > end && anchor.position > end) {
		const auto delta = insertion ? length : -length;
		caret.position += delta;
		anchor.position += delta;
	} else if (caret.position == start && anchor.position == start &&
		!caret.virtualSpace && !anchor.virtualSpace) {
		caret.trailingEdge = anchor.trailingEdge = false;
	} else {
		range.MoveForInsertDelete(insertion, start, length, utf8);
	}
}

void Selection::MoveHistory(bool insertion, Sci::Position startChange, Sci::Position length, const char *utf8) noexcept {
	const auto endChange = insertion ? startChange : startChange + length;
	const auto delta = insertion ? length : -length;
	for (size_t b = 0; b < historyBlocks.size(); ++b) {
		auto &block = historyBlocks[b];
		if (block.low <= block.high) {
			if (block.high < startChange) continue;
			if (block.low > endChange) {
				block.low += delta;
				block.high += delta;
				block.shift += delta;
				continue;
			}
		}
		// First use, mutable access, or contact with either edit boundary.
		// Keep the ordinary rules for collapse and insertion affinity.
		ApplyShift(b);
		const size_t first = b * blockSize;
		const size_t end = std::min(ranges.size(), first + blockSize);
		for (size_t i = first; i < end; ++i) {
			auto &range = ranges[i];
			MoveRange(range, insertion, startChange, length, utf8);
			const auto low = range.Start().Position();
			const auto high = range.End().Position();
			block.low = i == first ? low : std::min(block.low, low);
			block.high = i == first ? high : std::max(block.high, high);
		}
	}
}

void Selection::MovePositions(bool insertion, Sci::Position startChange, Sci::Position length, bool multiStep, const char *utf8) noexcept {
	if (multiStep && ranges.size() >= 2 * blockSize) {
		if (historyBlocks.empty()) {
			try {
				historyBlocks.resize((ranges.size() + blockSize - 1) / blockSize);
			} catch (const std::bad_alloc &) {
				// History has already modified the document. Fall back to the linear pass.
			}
		}
	} else if (!historyBlocks.empty()) {
		FlushHistory();
	}
	if (!historyBlocks.empty()) {
		MoveHistory(insertion, startChange, length, utf8);
	} else {
		for (SelectionRange &range : ranges)
			MoveRange(range, insertion, startChange, length, utf8);
	}
	// A peer edit has no local paste/delete completion to refresh corners.
	// Track thin rectangles here too, including at a UTF-8 boundary.
	if (selType == SelTypes::thin && insertion && rangeRectangular.Start().Position() == startChange && Empty()) {
		// The two corners describe independent empty row carets. A peer
		// inserting at the first one must not move it past the new text.
		rangeRectangular.anchor.MoveForInsertDelete(true, startChange, length, false, utf8);
		rangeRectangular.caret.MoveForInsertDelete(true, startChange, length, false, utf8);
	} else if (IsRectangular()) {
		rangeRectangular.MoveForInsertDelete(insertion, startChange, length, utf8);
	}
}

ReplacementSelection::ReplacementSelection(Selection &selection_, bool indexEndpoints) : selection(selection_) {
	// Keep ordinary searches allocation-free. For many ranges, visit
	// each endpoint once instead of visiting every range at every hit.
	// Indexed replacement maps corners too, even with only a few rows.
	if (!indexEndpoints && selection.Count() <= 8 && selection.selType != Selection::SelTypes::thin) return;
	endpoints.reserve(2 * (selection.Count() + selection.IsRectangular()));
	const auto add = [this](SelectionRange &range) {
		endpoints.push_back({&range.caret, &range.anchor, range.caret.Position(), range.anchor.Position()});
		endpoints.push_back({&range.anchor, &range.caret, range.anchor.Position(), range.caret.Position()});
	};
	for (size_t i = 0; i < selection.Count(); ++i) add(selection.Range(i));
	if (selection.selType == Selection::SelTypes::thin && selection.Empty()) {
		// Keep the same empty-caret affinity in the indexed Replace All path.
		auto &corners = selection.Rectangular();
		for (auto *point : {&corners.caret, &corners.anchor})
			endpoints.push_back({point, point, point->Position(), point->Position()});
	} else if (selection.IsRectangular()) {
		add(selection.Rectangular());
	}
	std::sort(endpoints.begin(), endpoints.end(), [](const Endpoint &a, const Endpoint &b) {
		return a.original < b.original;
	});
}

void ReplacementSelection::FinishRun() noexcept {
	// The start of a nonempty selection follows adjacent insertions
	// until the opposite end is reached or a gap interrupts the run.
	for (; runFirst < next; ++runFirst) {
		const auto &edge = endpoints[runFirst];
		if (edge.opposite > oldEnd) edge.point->SetPosition(newEnd);
	}
}

void ReplacementSelection::ShiftBefore(Sci::Position limit) noexcept {
	while (next < endpoints.size() && (limit < 0 || endpoints[next].original < limit)) {
		auto &point = *endpoints[next++].point;
		const bool trailing = point.TrailingEdge();
		point.Add(newEnd - oldEnd);
		point.SetTrailingEdge(trailing);
	}
	runFirst = next;
}

void ReplacementSelection::Replace(Sci::Position start, Sci::Position length, Sci::Position inserted) noexcept {
	const auto position = start + (newEnd - oldEnd);
	if (endpoints.empty()) {
		selection.MovePositions(false, position, length);
		if (inserted) selection.MovePositions(true, position, inserted);
	} else if (start != oldEnd) {
		FinishRun();
		ShiftBefore(start);
		runStart = start;
	}
	oldEnd = start + length;
	newEnd = position + inserted;
	while (next < endpoints.size() && endpoints[next].original <= oldEnd) {
		const auto &edge = endpoints[next++];
		edge.point->SetPosition(position);
		// Deletion collapses both ends before insertion when the
		// entire selection falls within this contiguous run of hits.
		if (edge.opposite >= runStart && edge.opposite <= oldEnd)
			edge.other->SetPosition(position);
	}
}

void ReplacementSelection::Finish() noexcept {
	FinishRun();
	ShiftBefore(-1); // Include even the largest representable EOF.
}

void Selection::TrimSelection(SelectionRange range) noexcept {
	FlushHistory();
	for (size_t i=0; i<ranges.size();) {
		if ((i != mainRange) && (ranges[i].Trim(range))) {
			// Trimmed to empty so remove
			for (size_t j=i; j<ranges.size()-1; j++) {
				ranges[j] = ranges[j+1];
				if (j == mainRange-1)
					mainRange--;
			}
			ranges.pop_back();
		} else {
			i++;
		}
	}
}

void Selection::TrimOtherSelections(size_t r, SelectionRange range) noexcept {
	FlushHistory();
	for (size_t i = 0; i<ranges.size(); ++i) {
		if (i != r) {
			ranges[i].Trim(range);
		}
	}
}

void Selection::SetSelection(SelectionRange range) noexcept {
	historyBlocks.clear();
	if (ranges.size() > 1) {
		ranges.erase(ranges.begin() + 1, ranges.end());
	}
	ranges[0] = range;
	mainRange = 0;
}

void Selection::ResetSelectionSlots(size_t count) {
	ranges.assign(count, SelectionRange(0));
	historyBlocks.clear();
	mainRange = 0;
}

void Selection::AddSelection(SelectionRange range) {
	TrimSelection(range);
	ranges.push_back(range);
	mainRange = ranges.size() - 1;
}

void Selection::AddSelectionWithoutTrim(SelectionRange range) {
	FlushHistory();
	ranges.push_back(range);
	mainRange = ranges.size() - 1;
}

void Selection::DropSelection(size_t r) noexcept {
	FlushHistory();
	if ((ranges.size() > 1) && (r < ranges.size())) {
		size_t mainNew = mainRange;
		if (mainNew >= r) {
			if (mainNew == 0) {
				mainNew = ranges.size() - 2;
			} else {
				mainNew--;
			}
		}
		ranges.erase(ranges.begin() + r);
		mainRange = mainNew;
	}
}

void Selection::DropAdditionalRanges() noexcept {
	SetSelection(RangeMain());
}

void Selection::TentativeSelection(SelectionRange range) {
	FlushHistory();
	if (!tentativeMain) {
		rangesSaved = ranges;
	}
	ranges = rangesSaved;
	AddSelection(range);
	TrimSelection(ranges[mainRange]);
	tentativeMain = true;
}

void Selection::CommitTentative() noexcept {
	rangesSaved.clear();
	tentativeMain = false;
}

InSelection Selection::RangeType(size_t r) const noexcept {
	return r == Main() ? InSelection::inMain : InSelection::inAdditional;
}

InSelection Selection::CharacterInSelection(Sci::Position posCharacter) const noexcept {
	FlushHistory();
	for (size_t i=0; i<ranges.size(); i++) {
		if (ranges[i].ContainsCharacter(posCharacter))
			return RangeType(i);
	}
	return InSelection::inNone;
}

InSelection Selection::InSelectionForEOL(Sci::Position pos) const noexcept {
	FlushHistory();
	for (size_t i=0; i<ranges.size(); i++) {
		if (!ranges[i].Empty() && (pos > ranges[i].Start().Position()) && (pos <= ranges[i].End().Position()))
			return RangeType(i);
	}
	return InSelection::inNone;
}

Sci::Position Selection::VirtualSpaceFor(Sci::Position pos) const noexcept {
	FlushHistory();
	Sci::Position virtualSpace = 0;
	for (const SelectionRange &range : ranges) {
		if ((range.caret.Position() == pos) && (virtualSpace < range.caret.VirtualSpace()))
			virtualSpace = range.caret.VirtualSpace();
		if ((range.anchor.Position() == pos) && (virtualSpace < range.anchor.VirtualSpace()))
			virtualSpace = range.anchor.VirtualSpace();
	}
	return virtualSpace;
}

void Selection::Clear() noexcept {
	historyBlocks.clear();
	if (ranges.size() > 1) {
		ranges.erase(ranges.begin() + 1, ranges.end());
	}
	ranges[0].Reset();
	rangesSaved.clear();
	rangeRectangular.Reset();
	mainRange = 0;
	moveExtends = false;
	tentativeMain = false;
	selType = SelTypes::stream;
}

void Selection::CoalesceRanges(bool caretsOnly) noexcept {
	if (ranges.size() < 2) return;
	FlushHistory();
	const auto merge = [caretsOnly](const SelectionRange &range) noexcept {
		return !caretsOnly || range.Empty();
	};
	const bool ordered = std::is_sorted(ranges.begin(), ranges.end()) || std::is_sorted(ranges.rbegin(), ranges.rend());
	if (ordered && (!caretsOnly || Empty())) {
		const auto main = ranges[mainRange];
		const auto end = std::unique(ranges.begin(), ranges.end());
		if (end == ranges.end()) return;
		ranges.erase(end, ranges.end());
		mainRange = static_cast<size_t>(std::find(ranges.begin(), ranges.end(), main) - ranges.begin());
		ranges[mainRange] = main;
		return;
	}
	if (!ordered && ranges.size() >= 16) {
		// Bidi islands need not follow the drag direction. Keep visual
		// order and leave the original ranges intact if allocation fails.
		try {
			std::set<SelectionRange> seen;
			Ranges distinct;
			distinct.reserve(ranges.size());
			size_t main = 0;
			for (size_t i = 0; i < ranges.size(); ++i) {
				const auto &range = ranges[i];
				if (!merge(range) || seen.insert(range).second) {
					if (i == mainRange) main = distinct.size();
					distinct.push_back(range);
				} else if (i == mainRange) {
					const auto it = std::find(distinct.begin(), distinct.end(), range);
					main = static_cast<size_t>(it - distinct.begin());
					*it = range; // Preserve the main caret's visual affinity.
				}
			}
			if (distinct.size() != ranges.size()) {
				ranges.swap(distinct);
				mainRange = main;
			}
			return;
		} catch (const std::bad_alloc &) {
			// Fall back to an in-place scan.
		}
	}

	// In either sorted direction, only the preceding survivor can be
	// equal. Keep duplicate non-empty stream selections independent.
	size_t kept = 1;
	for (size_t i = 1; i < ranges.size(); ++i) {
		const auto &range = ranges[i];
		if (merge(range)) {
			const auto end = ranges.begin() + kept;
			const auto duplicate = std::find(ordered ? end - 1 : ranges.begin(), end, range);
			if (duplicate != end) {
				if (i == mainRange) {
					*duplicate = range;
					mainRange = static_cast<size_t>(duplicate - ranges.begin());
				}
				continue;
			}
		}
		if (i == mainRange) mainRange = kept;
		if (kept != i) ranges[kept] = range;
		++kept;
	}
	ranges.erase(ranges.begin() + kept, ranges.end());
}

void Selection::CoalesceRectangularRanges() {
	CoalesceRanges(false);
}

void Selection::RemoveDuplicates() noexcept {
	CoalesceRanges(true);
}

void Selection::RotateMain() noexcept {
	mainRange = (mainRange + 1) % ranges.size();
}

void Selection::SetRanges(const Ranges &rangesToSet) {
	ranges = rangesToSet;
	historyBlocks.clear();
}

void Selection::Truncate(Sci::Position length) noexcept {
	FlushHistory();
	// This may be needed when applying a persisted selection onto a document that has been shortened.
	for (SelectionRange &range : ranges) {
		range.Truncate(length);
	}
	// Above may have made some non-unique empty ranges.
	RemoveDuplicates();
	rangeRectangular.Truncate(length);
}

std::string Selection::ToString() const {
	FlushHistory();
	std::string result;
	switch (selType) {
	case SelTypes::rectangle:
		result += 'R';
		break;
	case SelTypes::lines:
		result += 'L';
		break;
	case SelTypes::thin:
		result += 'T';
		break;
	default:
		// No handling of none as not a real value of enumeration, just used for empty arguments
		// No prefix.
		break;
	}
	if (mainRange > 0) {
		result += '#';
		result += std::to_string(mainRange);
		result += ',';
	}
	if (selType == SelTypes::rectangle || selType == SelTypes::thin) {
		result += rangeRectangular.ToString();
	} else {
		for (size_t r = 0; r < ranges.size(); r++) {
			if (r > 0) {
				result += ',';
			}
			result += ranges[r].ToString();
		}
	}

	return result;
}
