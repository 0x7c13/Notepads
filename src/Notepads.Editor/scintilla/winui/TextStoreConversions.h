// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

#pragma once

#include <windows.h>
#include <textstor.h>
#include <algorithm>
#include <cmath>
#include <cstdint>
#include <limits>
#include <array>
#include <string>
#include <string_view>
#include <stdexcept>
#include <utility>
#include "UniConversion.h"
#include "DBCS.h"

namespace Scintilla::Internal::TextStoreConversions {

static_assert(sizeof(LONG) == sizeof(std::int32_t));
inline constexpr std::int64_t MaximumAcp = (std::numeric_limits<LONG>::max)();

// Match Document::NextPosition: every malformed byte is one character. A
// bulk Windows conversion may combine a truncated sequence into one replacement.
inline size_t CountUtf16Units(std::string_view text) noexcept {
	size_t units = 0;
	while (!text.empty()) {
		const auto width = UTF8DrawBytes(text.data(), text.size());
		units += width == 4 ? 2 : 1;
		text.remove_prefix(width);
	}
	return units;
}

// The caller supplies CountUtf16Units(text) writable code units.
inline void WriteUtf16(std::string_view text, wchar_t *result) noexcept {
	while (!text.empty()) {
		const auto status = UTF8Classify(text);
		if (status & UTF8MaskInvalid) {
			*result++ = static_cast<wchar_t>(unicodeReplacementChar);
			text.remove_prefix(1);
			continue;
		}
		const auto width = status & UTF8MaskWidth;
		unsigned int scalar = static_cast<unsigned char>(text[0]) & (width == 1 ? 0x7f : (0x7f >> width));
		for (int index = 1; index < width; ++index)
			scalar = (scalar << 6) | (static_cast<unsigned char>(text[index]) & 0x3f);
		wchar_t wide[2]{};
		const auto units = UTF16FromUTF32Character(scalar, wide);
		for (unsigned int index = 0; index < units; ++index) *result++ = wide[index];
		text.remove_prefix(width);
	}
}

inline void AppendUtf16(std::string_view text, std::wstring &result) {
	const auto start = result.size();
	const auto units = CountUtf16Units(text);
	if (units > result.max_size() - start) throw std::length_error("UTF-16 text exceeds the native string limit.");
	result.resize(start + units);
	WriteUtf16(text, result.data() + start);
}

inline size_t DocumentCharacterBytes(UINT codePage, std::string_view text) noexcept {
	if (codePage == CP_UTF8) return UTF8DrawBytes(text.data(), text.size());
	return text.size() > 1 && IsDBCSCodePage(codePage) && DBCSIsLeadByte(codePage, text[0]) &&
		DBCSIsTrailByte(codePage, text[1]) ? 2 : 1;
}

inline size_t CountDocumentUnits(UINT codePage, std::string_view text) noexcept {
	if (codePage == CP_UTF8) return CountUtf16Units(text);
	size_t units = 0;
	while (!text.empty()) { text.remove_prefix(DocumentCharacterBytes(codePage, text)); ++units; }
	return units;
}

// Preserve invalid DBCS lead bytes as separate document characters. Bulk
// Windows conversion otherwise consumes the following space or line ending.
inline bool WriteDocumentUtf16(UINT codePage, UINT characterCodePage, std::string_view text, wchar_t *result) noexcept {
	if (characterCodePage == CP_UTF8) { WriteUtf16(text, result); return true; }
	while (!text.empty()) {
		const auto bytes = DocumentCharacterBytes(characterCodePage, text);
		if (static_cast<unsigned char>(text[0]) < 0x80) *result = static_cast<unsigned char>(text[0]);
		else if (::MultiByteToWideChar(codePage, 0, text.data(), static_cast<int>(bytes), result, 1) != 1) return false;
		++result;
		text.remove_prefix(bytes);
	}
	return true;
}

inline bool WriteDocumentUtf16(UINT codePage, std::string_view text, wchar_t *result) noexcept {
	return WriteDocumentUtf16(codePage, codePage, text, result);
}

// ACPs count UTF-16 code units. Invalid positions must not become valid ones
// through truncation or saturation. Failed conversions leave outputs unchanged.
inline constexpr bool TryAcp(std::int64_t value, LONG &result) noexcept {
	if (value < 0 || value > MaximumAcp) return false;
	result = static_cast<LONG>(value);
	return true;
}

inline constexpr bool TryAcpAdd(LONG start, std::int64_t delta, LONG &result) noexcept {
	if (start < 0 || delta < -static_cast<std::int64_t>(start) || delta > MaximumAcp - start) return false;
	result = static_cast<LONG>(start + delta);
	return true;
}

inline constexpr bool ValidRange(LONG start, LONG end, std::int64_t length) noexcept {
	return length >= 0 && length <= MaximumAcp && start >= 0 && end >= start && end <= length;
}

inline constexpr bool TryAcpRange(std::int64_t start, std::int64_t end, LONG &first, LONG &last) noexcept {
	LONG checkedStart = 0, checkedEnd = 0;
	if (end < start || !TryAcp(start, checkedStart) || !TryAcp(end, checkedEnd)) return false;
	first = checkedStart;
	last = checkedEnd;
	return true;
}

inline constexpr bool TryTextNotification(std::int64_t start, std::int64_t units, bool inserted,
	TS_TEXTCHANGE &result) noexcept {
	TS_TEXTCHANGE change{};
	if (units < 0 || !TryAcp(start, change.acpStart) ||
		!TryAcpAdd(change.acpStart, inserted ? 0 : units, change.acpOldEnd) ||
		!TryAcpAdd(change.acpStart, inserted ? units : 0, change.acpNewEnd)) return false;
	result = change;
	return true;
}

// Compose edits expressed in successive document versions. Only the touched
// interval and its length change are retained; document text is never copied.
inline constexpr bool TryComposeTextChanges(const TS_TEXTCHANGE &first, const TS_TEXTCHANGE &next,
	TS_TEXTCHANGE &result) noexcept {
	if (first.acpStart < 0 || first.acpOldEnd < first.acpStart || first.acpNewEnd < first.acpStart ||
		next.acpStart < 0 || next.acpOldEnd < next.acpStart || next.acpNewEnd < next.acpStart) return false;
	const std::int64_t firstDelta = static_cast<std::int64_t>(first.acpNewEnd) - first.acpOldEnd;
	const std::int64_t nextDelta = static_cast<std::int64_t>(next.acpNewEnd) - next.acpOldEnd;
	TS_TEXTCHANGE combined{};
	combined.acpStart = (std::min)(first.acpStart, next.acpStart);
	if (!TryAcp((std::max)(static_cast<std::int64_t>(first.acpOldEnd), next.acpOldEnd - firstDelta), combined.acpOldEnd) ||
		!TryAcp((std::max)(static_cast<std::int64_t>(next.acpNewEnd), first.acpNewEnd + nextDelta), combined.acpNewEnd)) return false;
	result = combined;
	return true;
}

struct DocumentTextChange {
	TS_TEXTCHANGE change{};
	LONG editEnd{};
	bool valid{};
};

// A byte edit can complete or split a character across its endpoints. Retain a
// small old prefix and character counts, then find the nearest shared old/new
// boundaries. Ambiguous DBCS lead/trail runs extend only until they resynchronize.
struct DocumentTextChangeWindow {
	std::int64_t position{}, length{}, oldLength{}, left{}, floor{}, right{}, units{}, leftAcp{};
	UINT codePage{};
	std::array<char, UTF8MaxBytes * 2> prefix{};
	bool inserted{}, valid{};

	template <typename Document, typename MapAcp>
	static DocumentTextChangeWindow Capture(const Document &document, std::int64_t position, std::int64_t length,
		bool inserted, MapAcp mapAcp) {
		using Position = decltype(document.Length());
		DocumentTextChangeWindow window{};
		const auto total = document.Length();
		if (position < 0 || position > total || length < 0 || (!inserted && length > total - position)) return window;
		window.position = position;
		window.length = length;
		window.oldLength = total;
		window.inserted = inserted;
		window.codePage = static_cast<UINT>(document.dbcsCodePage);
		window.left = document.MovePositionOutsideChar(static_cast<Position>((std::max)(std::int64_t{0}, position - UTF8MaxBytes)), -1, false);
		window.floor = document.MovePositionOutsideChar(static_cast<Position>(position), -1, false);
		window.right = document.MovePositionOutsideChar(static_cast<Position>(position + (inserted ? 0 : length)), 1, false);
		const auto prefixBytes = position - window.left;
		if (prefixBytes < 0 || prefixBytes > static_cast<std::int64_t>(window.prefix.size())) return window;
		document.GetCharRange(window.prefix.data(), static_cast<Position>(window.left), static_cast<Position>(prefixBytes));
		window.units = document.CountUTF16(static_cast<Position>(window.left), static_cast<Position>(window.right));
		window.leftAcp = mapAcp(static_cast<Position>(window.left));
		window.valid = true;
		return window;
	}

	template <typename Document>
	DocumentTextChange Resolve(const Document &document, std::int64_t at, std::int64_t count, bool insertion) const {
		using Position = decltype(document.Length());
		DocumentTextChange result{};
		const auto total = document.Length();
		if (!valid || at != position || count != length || insertion != inserted || codePage != static_cast<UINT>(document.dbcsCodePage)) return result;
		const auto delta = inserted ? length : -length;
		if (static_cast<std::int64_t>(total) - oldLength != delta) return result;
		const auto editPosition = position + (inserted ? length : 0);
		const auto sharedLeft = (std::min)(floor, static_cast<std::int64_t>(document.MovePositionOutsideChar(static_cast<Position>(position), -1, false)));
		if (sharedLeft < left || sharedLeft > position) return result;
		const auto prefixUnits = CountDocumentUnits(codePage, {prefix.data(), static_cast<size_t>(sharedLeft - left)});
		auto oldBoundary = right + delta;
		auto newBoundary = static_cast<std::int64_t>(document.MovePositionOutsideChar(static_cast<Position>(editPosition), 1, false));
		if (oldBoundary < editPosition || oldBoundary > total || newBoundary < editPosition || newBoundary > total) return result;
		std::int64_t extraOldUnits = 0;
		while (oldBoundary != newBoundary) {
			if (oldBoundary < newBoundary) {
				std::array<char, UTF8MaxBytes> bytes{};
				const auto available = (std::min)(static_cast<std::int64_t>(UTF8MaxBytes), total - oldBoundary);
				if (available <= 0) return result;
				document.GetCharRange(bytes.data(), static_cast<Position>(oldBoundary), static_cast<Position>(available));
				const auto width = DocumentCharacterBytes(codePage, {bytes.data(), static_cast<size_t>(available)});
				oldBoundary += static_cast<std::int64_t>(width);
				extraOldUnits += width == 4 ? 2 : 1;
			} else {
				const auto following = document.NextPosition(static_cast<Position>(newBoundary), 1);
				if (following <= newBoundary) return result;
				newBoundary = following;
			}
		}
		const auto oldUnits = units - static_cast<std::int64_t>(prefixUnits) + extraOldUnits;
		const auto newUnits = document.CountUTF16(static_cast<Position>(sharedLeft), static_cast<Position>(newBoundary));
		const auto editUnits = editPosition == newBoundary ? newUnits :
			document.CountUTF16(static_cast<Position>(sharedLeft), static_cast<Position>(editPosition));
		LONG prefixAcp = 0;
		if (oldUnits < 0 || !TryAcp(leftAcp, prefixAcp) || !TryAcpAdd(prefixAcp, static_cast<std::int64_t>(prefixUnits), result.change.acpStart) ||
			!TryAcpAdd(result.change.acpStart, oldUnits, result.change.acpOldEnd) ||
			!TryAcpAdd(result.change.acpStart, newUnits, result.change.acpNewEnd) ||
			!TryAcpAdd(result.change.acpStart, editUnits, result.editEnd)) return result;
		result.valid = true;
		return result;
	}
};

// In CR documents the CR of a pair accounts for the line break. The
// position between CR and LF therefore maps to the same ACP as after LF.
inline std::wstring CanonicalInput(std::wstring_view input, LONG start, LONG *anchor = nullptr, LONG *caret = nullptr) {
	std::wstring result;
	result.reserve(input.size());
	const auto originalAnchor = anchor ? *anchor : 0;
	const auto originalCaret = caret ? *caret : 0;
	for (size_t i = 0; i < input.size(); ++i) {
		if (input[i] == L'\n' && i && input[i - 1] == L'\r') {
			const auto skipped = start + static_cast<std::int64_t>(i);
			if (anchor && originalAnchor > skipped) --*anchor;
			if (caret && originalCaret > skipped) --*caret;
		} else {
			result.push_back(input[i] == L'\n' ? L'\r' : input[i]);
		}
	}
	return result;
}

struct Replacement {
	LONG end;
	LONG length;
	// Additional deletion used by the overtype boundary fallback.
	LONG overwritten{};
};

inline constexpr bool TryReplacement(std::int64_t length, LONG start, LONG end,
	std::int64_t inserted, Replacement &result) noexcept {
	Replacement replacement{};
	if (!ValidRange(start, end, length) || inserted < 0 ||
		!TryAcpAdd(start, inserted, replacement.end) ||
		!TryAcpAdd(static_cast<LONG>(length - (end - start)), inserted, replacement.length)) return false;
	result = replacement;
	return true;
}

template <typename Document, typename Selection, typename MapAcp>
bool TryInputReplacement(Document &document, const Selection &selection, bool overtype,
	std::int64_t length, LONG start, LONG end, std::int64_t inserted, MapAcp mapAcp, Replacement &result) {
	if (TryReplacement(length, start, end, inserted, result)) return true;
	// Only resolve a character when ordinary replacement would overflow. The
	// common input path must not add another scan from the start of the line.
	// A single caret's deletion cannot justify admitting a multi-caret edit or
	// a virtual-space replacement, whose total growth may be larger.
	LONG newEnd = 0;
	if (!overtype || selection.Count() != 1 || selection.IsRectangular() ||
		!selection.RangeMain().Empty() || selection.RangeMain().caret.VirtualSpace() != 0 ||
		!ValidRange(start, end, length) || start != end || inserted <= 0 ||
		!TryAcpAdd(start, inserted, newEnd)) return false;
	bool withinSurrogatePair = false;
	const auto position = mapAcp(start, &withinSurrogatePair);
	if (withinSurrogatePair || position < 0 || position >= document.Length() ||
		document.IsPositionInLineEnd(position)) return false;
	// Match InsertCharacter/DelChar: overwrite one complete character, but
	// never a line ending. A non-BMP character removes two ACP code units.
	LONG overwritten = 0, overwrittenEnd = 0;
	const auto removed = document.CountUTF16(position, position + document.LenChar(position));
	Replacement replacement{};
	if (!TryAcp(removed, overwritten) || removed == 0 ||
		!TryAcpAdd(start, removed, overwrittenEnd) ||
		!TryReplacement(length, start, overwrittenEnd, inserted, replacement)) return false;
	replacement.overwritten = overwritten;
	result = replacement;
	return true;
}

struct TextChangeResult {
	TS_TEXTCHANGE change;
	LONG insertionStart;
	LONG insertionEnd{};
};

inline bool TryTextChange(std::int64_t oldLength, LONG oldEnd, std::int64_t actualEnd,
	std::int64_t removed, std::int64_t inserted, TextChangeResult &result) noexcept {
	LONG newEnd = 0;
	if (!ValidRange(0, oldEnd, oldLength) || removed < 0 || inserted < 0 || !TryAcp(actualEnd, newEnd)) return false;
	LONG start = 0, correctedOldEnd = 0;
	if (TryAcpAdd(newEnd, -inserted, start) && TryAcpAdd(start, removed, correctedOldEnd) && correctedOldEnd <= oldLength) {
		result = {{start, correctedOldEnd, newEnd}, start, newEnd};
	} else {
		// Other rectangle rows can move the main caret so far that the old
		// interval shifted by the same amount would no longer be a valid ACP.
		// Report the encompassing prefix, but keep the inserted range separate:
		// callers must not treat unchanged prefix text as part of the insertion.
		result = {{0, oldEnd, newEnd}, start, newEnd};
	}
	return true;
}

// CoreText collects bounded ACP reads. A successful reader must consume exactly
// the plain UTF-16 units it returns; reject stalled or malformed results.
template <typename Read>
bool ReadTextRange(LONG start, LONG end, std::wstring &text, Read &&read) {
	if (start < 0 || end < start) return false;
	std::wstring result;
	LONG next = start;
	while (next < end) {
		std::array<WCHAR, 128> plain{};
		std::array<TS_RUNINFO, 33> runs{};
		ULONG plainCount = 0, runCount = 0;
		const LONG previous = next;
		const auto hr = read(previous, end, plain.data(), static_cast<ULONG>(plain.size()), &plainCount,
			runs.data(), static_cast<ULONG>(runs.size()), &runCount, &next);
		if (FAILED(hr) || next <= previous || next > end || plainCount > plain.size() || runCount > runs.size() ||
			static_cast<ULONG>(next - previous) != plainCount) return false;
		result.append(plain.data(), plainCount);
	}
	text = std::move(result);
	return true;
}

inline bool EnclosingRect(double left, double top, double right, double bottom, RECT &result) noexcept {
	if (!std::isfinite(left) || !std::isfinite(top) || !std::isfinite(right) || !std::isfinite(bottom) ||
		left > right || top > bottom) return false;
	left = std::floor(left);
	top = std::floor(top);
	right = std::ceil(right);
	bottom = std::ceil(bottom);
	constexpr double minimum = (std::numeric_limits<LONG>::min)();
	constexpr double maximum = (std::numeric_limits<LONG>::max)();
	if (left < minimum || top < minimum || right > maximum || bottom > maximum) return false;
	result = {static_cast<LONG>(left), static_cast<LONG>(top), static_cast<LONG>(right), static_cast<LONG>(bottom)};
	return true;
}

}
