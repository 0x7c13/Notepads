// Scintilla source code edit control
/** @file PositionCache.cxx
 ** Classes for caching layout information.
 **/
// Copyright 1998-2007 by Neil Hodgson <neilh@scintilla.org>
// The License.txt file describes the conditions under which this software may be distributed.

// Modifications Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
// See LICENSE.txt in the project root for the Notepads modifications.

#include <cstddef>
#include <cstdlib>
#include <cstdint>
#include <cstring>
#include <cmath>

#include <stdexcept>
#include <utility>
#include <string>
#include <string_view>
#include <vector>
#include <map>
#include <set>
#include <optional>
#include <algorithm>
#include <iterator>
#include <memory>
#include <new>
#include <mutex>
#include <limits>

#include "ScintillaTypes.h"
#include "ScintillaMessages.h"
#include "ILoader.h"
#include "ILexer.h"

#include "Debugging.h"
#include "Geometry.h"
#include "Platform.h"

#include "CharacterType.h"
#include "CharacterCategoryMap.h"
#include "Position.h"
#include "UniqueString.h"
#include "SplitVector.h"
#include "Partitioning.h"
#include "RunStyles.h"
#include "ContractionState.h"
#include "CellBuffer.h"
#include "KeyMap.h"
#include "Indicator.h"
#include "LineMarker.h"
#include "Style.h"
#include "ViewStyle.h"
#include "CharClassify.h"
#include "Decoration.h"
#include "CaseFolder.h"
#include "Document.h"
#include "UniConversion.h"
#include "DBCS.h"
#include "Selection.h"
#include "PositionCache.h"
#ifdef _WIN32
#include "../../WinUIEditor/RegexText.h"
#endif
#include "ParagraphLayout.h"
#include "../winui/NativeUiTrace.h"

using namespace Scintilla;
using namespace Scintilla::Internal;

void BidiData::Resize(size_t maxLineLength_) {
	widthReprs.resize(maxLineLength_ + 1);
}

void XPositions::SetSize(size_t size) {
	positions = std::make_unique<XWidth[]>(size);
	positionsCapacity = size;
}

void XPositions::ExchangeComputedPositions(BackgroundLineGeometry &geometry) noexcept {
	positions.swap(geometry.positions);
	std::swap(positionsCapacity, geometry.capacity);
	std::swap(characterWidthMean, geometry.mean);
}

void XPositions::Clear(size_t size) {
	PLATFORM_ASSERT(size <= positionsCapacity);
	std::fill(&positions[0], &positions[size], 0.0f);
}

void XPositions::SetWidthMean(XYPOSITION characterWidthMean_) noexcept {
	characterWidthMean = characterWidthMean_;
}

XWidth XPositions::GetValue(Sci::Position index) const noexcept {
	return positions[index];
}

void XPositions::SetPosition(int index, XYPOSITION position) noexcept {
	positions[index] = static_cast<XWidth>(position - (characterWidthMean * index));
}

void XPositions::SetValue(int index, XWidth width) const noexcept {
	positions[index] = width;
}

XWidth *XPositions::PositionsFor(int index) const noexcept {
	return &positions[index];
}

XYPOSITION XPositions::GetPosition(Sci::Position index) const noexcept {
	// The position calculation may produce a value that is close to but just below an integer.
	// Some text drawing APIs, like Win32 GDI will truncate which is a significant difference
	// so force the result to the nearest integer above if it is close.
	constexpr XYPOSITION epsilon = 0.00001;
	const XYPOSITION ret = positions[index] + (characterWidthMean * static_cast<XYPOSITION>(index));
	const XYPOSITION retAbove = std::ceil(ret);
	if (retAbove - ret < epsilon) {
		return retAbove;
	}
	return ret;
}

XYPOSITION XPositions::GetWidth(Sci::Position end, Sci::Position start) const noexcept {
	return GetPosition(end) - GetPosition(start);
}

Interval XPositions::Span(int start, int end) const noexcept {
	return { GetPosition(start), GetPosition(end) };
}

Interval XPositions::SpanByte(int index) const noexcept {
	return Span(index, index + 1);
}

LineLayout::LineLayout(Sci::Line lineNumber_, int maxLineLength_, bool deferStorage) :
	lineNumber(lineNumber_) {
	if (deferStorage) {
		// Only a background colour hint is needed until a verified preview is
		// published. maxLineLength remains the logical capacity of this row.
		chars = std::make_unique<char[]>(1);
		styles = std::make_unique<unsigned char[]>(1);
		SetSize(2);
		maxLineLength = maxLineLength_;
		storageDeferred = true;
	} else {
		Resize(maxLineLength_);
	}
}

LineLayout::~LineLayout() noexcept {
	if (storageRetirement && !storageDeferred && (paragraph || maxLineLength >= 64 * 1024)) {
		// Cached screen layouts can share the paragraph. Drop their references
		// before a worker can consume the retirement payload.
		ClearScreenLayouts();
		BackgroundLineGeometry retired;
		retired.chars = std::move(chars);
		retired.styles = std::move(styles);
		retired.paragraph = std::move(paragraph);
		ExchangeComputedPositions(retired);
		if (paintSegments[0]) retired.segments = std::move(paintSegments[0]->segments);
		storageRetirement->Retire(std::move(retired));
	}
}

void LineLayout::Resize(int maxLineLength_) {
	if (storageDeferred || maxLineLength_ > maxLineLength) {
		maxLineLength_ = std::max(maxLineLength_, maxLineLength);
		NOTEPADS_EDITOR_TRACE(storageTrace, LayoutStorageAllocate);
		ClearScreenLayouts();
		ClearPaintCaches();
		leadingLayout.reset();
		const size_t lineAllocation = maxLineLength_ + 1;
		chars = std::make_unique<char[]>(lineAllocation);
		styles = std::make_unique<unsigned char []>(lineAllocation);
		// Extra position allocated as sometimes the Windows
		// GetTextExtentExPoint API writes an extra element.
		SetSize(lineAllocation + 1);
		lineStarts.reset();
		bidiData.reset();
		ClearParagraph();
		lenLineStarts = 0;
		maxLineLength = maxLineLength_;
		storageDeferred = false;
	}
}

void LineLayout::EnsureStorage() {
	if (storageDeferred) Resize(maxLineLength);
}

void LineLayout::InstallStorage(BackgroundLineGeometry &geometry) {
	if (!geometry.chars || !geometry.styles || !geometry.positions || geometry.length < 0 ||
		geometry.capacity < static_cast<size_t>(geometry.length) + 2 ||
		geometry.capacity - 2 > static_cast<size_t>(std::numeric_limits<int>::max()))
		throw std::invalid_argument("Incomplete background line storage");
	const auto capacity = geometry.capacity;
	ClearScreenLayouts();
	ClearPaintCaches();
	bidiData.reset();
	ClearParagraph();
	chars.swap(geometry.chars);
	styles.swap(geometry.styles);
	ExchangeComputedPositions(geometry);
	maxLineLength = static_cast<int>(capacity - 2);
	storageDeferred = false;
	numCharsInLine = numCharsBeforeEOL = geometry.length;
	widthLine = wrapWidthInfinite;
	lines = 1;
	wrapIndent = 0;
	edgeColumn = -1;
	xHighlightGuide = 0;
	requiresParagraph = false;
	uniformParagraph = false;
}

void LineLayout::ReSet(Sci::Line lineNumber_, Sci::Position maxLineLength_) {
	lineNumber = lineNumber_;
	Resize(static_cast<int>(maxLineLength_));
	lines = 0;
	Invalidate(ValidLevel::invalid);
}

void LineLayout::EnsureBidiData(bool plainLtr) const {
	if (!bidiData) {
		auto data = std::make_unique<BidiData>();
		data->plainLtr = plainLtr;
		if (!plainLtr) data->Resize(maxLineLength);
		bidiData = std::move(data);
	}
}

void LineLayout::ClearPositions() {
	NOTEPADS_EDITOR_TRACE(clearTrace, PositionStorageClear);
	ClearScreenLayouts();
	ClearPaintCaches();
	leadingLayout.reset();
	bidiData.reset();
	if (!storageDeferred) Clear(maxLineLength + 2);
}

void LineLayout::ClearParagraph() noexcept {
	if (paragraph && storageRetirement && uniformParagraph) {
		BackgroundLineGeometry retired;
		retired.paragraph = std::move(paragraph);
		storageRetirement->Retire(std::move(retired));
	} else {
		paragraph.reset();
	}
	uniformParagraph = false;
}

void LineLayout::Invalidate(ValidLevel validity_) noexcept {
	if (validity_ < ValidLevel::lines)
		leadingLayout.reset();
	// A style-clock change asks LayoutLine to compare the cached bytes and
	// styles. Keep an already validated paragraph until that comparison finds
	// a real change; hard invalidation must still discard its geometry.
	const bool checkParagraph = validity_ == ValidLevel::checkTextAndStyle &&
		(validity == ValidLevel::lines || validity == ValidLevel::checkTextAndStyle);
	if (validity > validity_)
		validity = validity_;
	if (validity_ < ValidLevel::lines && !checkParagraph) {
		ClearScreenLayouts();
		ClearPaintCaches();
		ClearParagraph();
	}
}

void LineLayout::ClearScreenLayouts() const noexcept {
	for (auto &entry : screenLayouts) entry.layout.reset();
}

std::shared_ptr<IScreenLineLayout> LineLayout::CachedScreenLayout(const ScreenLineLayoutKey &key) const noexcept {
	if (!key.backend) return {};
	for (size_t index = 0; index < screenLayouts.size(); ++index) {
		if (screenLayouts[index].layout && screenLayouts[index].key == key) {
			if (index != 0) std::swap(screenLayouts[0], screenLayouts[index]);
			return screenLayouts[0].layout;
		}
	}
	return {};
}

void LineLayout::CacheScreenLayout(const ScreenLineLayoutKey &key, std::shared_ptr<IScreenLineLayout> layout) const noexcept {
	if (!key.backend || !layout || !layout->IsCacheable()) return;
	screenLayouts[1] = std::move(screenLayouts[0]);
	screenLayouts[0] = {key, std::move(layout)};
}

Sci::Line LineLayout::LineNumber() const noexcept {
	return lineNumber;
}

bool LineLayout::CanHold(Sci::Line lineDoc, int lineLength_) const noexcept {
	return (lineNumber == lineDoc) && (lineLength_ <= maxLineLength);
}

int LineLayout::LineStart(int line) const noexcept {
	if (line <= 0) {
		return 0;
	} else if ((line >= lines) || !lineStarts) {
		return numCharsInLine;
	} else {
		return lineStarts[line];
	}
}

int LineLayout::LineLength(int line) const noexcept {
	if (!lineStarts) {
		return numCharsInLine;
	} else if (line >= lines - 1) {
		return numCharsInLine - lineStarts[line];
	} else {
		return lineStarts[line + 1] - lineStarts[line];
	}
}

int LineLayout::LineLastVisible(int line, Scope scope) const noexcept {
	if (line < 0) {
		return 0;
	} else if ((line >= lines-1) || !lineStarts) {
		return scope == Scope::visibleOnly ? numCharsBeforeEOL : numCharsInLine;
	} else {
		return lineStarts[line+1];
	}
}

Range LineLayout::SubLineRange(int subLine, Scope scope) const noexcept {
	return Range(LineStart(subLine), LineLastVisible(subLine, scope));
}

bool LineLayout::InLine(int offset, int line) const noexcept {
	return ((offset >= LineStart(line)) && (offset < LineStart(line + 1))) ||
		((offset == numCharsInLine) && (line == (lines-1)));
}

int LineLayout::SubLineFromPosition(int posInLine, PointEnd pe) const noexcept {
	if (lines <= 1 || (posInLine >= numCharsBeforeEOL)) {
		return lines - 1;
	}

	// Return subline not start of next for PointEnd::subLineEnd
	posInLine -= FlagSet(pe, PointEnd::subLineEnd) ? 1 : 0;
	int line = 1;
	for (; line < lines; line++) {
		if (lineStarts[line] > posInLine) {
			break;
		}
	}

	return line - 1;
}

void LineLayout::AddLineStart(Sci::Position start) {
	lines++;
	if (lines >= lenLineStarts) {
		const int newMaxLines = (lines * 2) + 4;
		std::unique_ptr<int[]> newLineStarts = std::make_unique<int[]>(newMaxLines);
		if (lenLineStarts) {
			std::copy(lineStarts.get(), lineStarts.get() + lenLineStarts, newLineStarts.get());
		}
		lineStarts = std::move(newLineStarts);
		lenLineStarts = newMaxLines;
	}
	lineStarts[lines] = static_cast<int>(start);
}

void LineLayout::SetBracesHighlight(ForwardRange rangeLine, const Sci::Position braces[],
                                    char bracesMatchStyle, int xHighlight, bool ignoreStyle) {
	if (!ignoreStyle && (rangeLine.ContainsCharacter(braces[0]) || rangeLine.ContainsCharacter(braces[1])))
		ClearScreenLayouts();
	if (!ignoreStyle && rangeLine.ContainsCharacter(braces[0])) {
		const Sci::Position braceOffset = braces[0] - rangeLine.First();
		paintBraceOffsets[0] = static_cast<int>(braceOffset);
		bracePreviousStyles[0] = styles[braceOffset];
		styles[braceOffset] = bracesMatchStyle;
	}
	if (!ignoreStyle && rangeLine.ContainsCharacter(braces[1])) {
		const Sci::Position braceOffset = braces[1] - rangeLine.First();
		paintBraceOffsets[1] = static_cast<int>(braceOffset);
		bracePreviousStyles[1] = styles[braceOffset];
		styles[braceOffset] = bracesMatchStyle;
	}
	if (paintBraceOffsets[0] != -1 || paintBraceOffsets[1] != -1)
		paintBraceStyle = static_cast<unsigned char>(bracesMatchStyle);
	if ((braces[0] >= rangeLine.First() && braces[1] <= rangeLine.Last()) ||
	        (braces[1] >= rangeLine.First() && braces[0] <= rangeLine.Last())) {
		xHighlightGuide = xHighlight;
	}
}

void LineLayout::RestoreBracesHighlight(ForwardRange rangeLine, const Sci::Position braces[], bool ignoreStyle) {
	if (!ignoreStyle && (rangeLine.ContainsCharacter(braces[0]) || rangeLine.ContainsCharacter(braces[1])))
		ClearScreenLayouts();
	if (!ignoreStyle && rangeLine.ContainsCharacter(braces[0])) {
		const Sci::Position braceOffset = braces[0] - rangeLine.First();
		styles[braceOffset] = bracePreviousStyles[0];
	}
	if (!ignoreStyle && rangeLine.ContainsCharacter(braces[1])) {
		const Sci::Position braceOffset = braces[1] - rangeLine.First();
		styles[braceOffset] = bracePreviousStyles[1];
	}
	xHighlightGuide = 0;
	paintBraceOffsets = {-1, -1};
	paintBraceStyle = 0;
}

int LineLayout::FindBefore(XYPOSITION x, Range range) const noexcept {
	Sci::Position lower = range.start;
	Sci::Position upper = range.end;
	do {
		const Sci::Position middle = (upper + lower + 1) / 2; 	// Round high
		const XYPOSITION posMiddle = GetPosition(middle);
		if (x < posMiddle) {
			upper = middle - 1;
		} else {
			lower = middle;
		}
	} while (lower < upper);
	return static_cast<int>(lower);
}


int LineLayout::FindPositionFromX(XYPOSITION x, Range range, bool charPosition) const noexcept {
	int pos = FindBefore(x, range);
	while (pos < range.end) {
		if (charPosition) {
			if (x < (GetPosition(pos + 1))) {
				return pos;
			}
		} else {
			if (x < ((GetPosition(pos) + GetPosition(pos + 1)) / 2)) {
				return pos;
			}
		}
		pos++;
	}
	return static_cast<int>(range.end);
}

Point LineLayout::PointFromPosition(int posInLine, int lineHeight, PointEnd pe) const noexcept {
	Point pt;
	for (int subLine = 0; subLine < lines; subLine++) {
		const Range rangeSubLine = SubLineRange(subLine, Scope::visibleOnly);
		if (posInLine >= rangeSubLine.start) {
			pt.y = static_cast<XYPOSITION>(subLine*lineHeight);
			if (posInLine <= rangeSubLine.end) {
				pt.x = GetWidth(posInLine, rangeSubLine.start);
				if (rangeSubLine.start != 0)	// Wrapped lines may be indented
					pt.x += wrapIndent;
				if (FlagSet(pe, PointEnd::subLineEnd))	// Return end of first subline not start of next
					break;
			} else if (FlagSet(pe, PointEnd::lineEnd) && (subLine == (lines-1))) {
				pt.x = GetWidth(numCharsInLine, rangeSubLine.start);
				if (rangeSubLine.start != 0)	// Wrapped lines may be indented
					pt.x += wrapIndent;
			}
		} else {
			break;
		}
	}
	return pt;
}

XYPOSITION LineLayout::XInLine(Sci::Position index) const noexcept {
	// For positions inside line return value from positions
	// For positions after line return last position + 1.0
	if (index <= numCharsInLine) {
		return GetPosition(index);
	}
	return GetPosition(numCharsInLine) + 1.0;
}

int LineLayout::EndLineStyle() const noexcept {
	return styles[std::max(numCharsBeforeEOL - 1, 0)];
}

int LineLayout::LastStyle() const noexcept {
	return styles[numCharsInLine];
}

void LineLayout::WrapLine(const Document *pdoc, Sci::Position posLineStart, Wrap wrapState, XYPOSITION wrapWidth) {
	// Document wants document positions but simpler to work in line positions
	// so take care of adding and subtracting line start in a lambda.
	auto CharacterBoundary = [=](Sci::Position i, int moveDir) noexcept -> Sci::Position {
		return pdoc->NextPosition(i + posLineStart, moveDir) - posLineStart;
	};
	lines = 0;
#ifdef _WIN32
	// Keep one lazy iterator per physical line. A worker can wrap a different
	// line concurrently, and ordinary ASCII needs no ICU allocation.
	std::unique_ptr<UBreakIterator, decltype(&ubrk_close)> graphemes(nullptr, ubrk_close);
	UErrorCode status = U_ZERO_ERROR;
	const auto clusterBreak = [&](Sci::Position start, Sci::Position candidate) {
		if (candidate <= start || candidate >= numCharsInLine || U_FAILURE(status)) return candidate;
		if (UTF8IsAscii(chars[candidate - 1]) && UTF8IsAscii(chars[candidate])) {
			if (chars[candidate - 1] == '\r' && chars[candidate] == '\n')
				return candidate - 1 > start ? candidate - 1 : candidate + 1;
			return candidate;
		}
		// Two ordinary bases always break. Avoid setting up a break
		// iterator on every row of e.g. plain CJK or space-separated prose.
		const auto boundaryClass = [&](Sci::Position at) {
			const auto ch = UnicodeFromUTF8({chars.get() + at, static_cast<size_t>(numCharsInLine - at)});
			return u_getIntPropertyValue(ch, UCHAR_GRAPHEME_CLUSTER_BREAK);
		};
		const auto left = CharacterBoundary(candidate, -1);
		const auto beforeClass = boundaryClass(left);
		const auto afterClass = boundaryClass(candidate);
		if (beforeClass == U_GCB_OTHER && afterClass == U_GCB_OTHER) return candidate;
		if (beforeClass == U_GCB_REGIONAL_INDICATOR && afterClass == U_GCB_REGIONAL_INDICATOR) {
			// Count only the indicators on this row. With just one, ICU
			// also handles a preceding Prepend or an oversized first flag.
			auto first = left;
			// All regional indicators share the first three UTF-8 bytes.
			while (first - start >= 4 && std::memcmp(chars.get() + first - 4, chars.get() + left, 3) == 0) {
				const auto trail = static_cast<unsigned char>(chars[first - 1]);
				if (trail < 0xA6 || trail > 0xBF) break;
				first -= 4;
			}
			if (first < left) return (candidate - first) % 8 ? left : candidate;
		}
		if (!graphemes) graphemes.reset(ubrk_open(UBRK_CHARACTER, "root", nullptr, 0, &status));
		if (!graphemes || U_FAILURE(status)) return candidate;

		// Each row starts at a known boundary. Slicing there keeps regional
		// indicator lookbehind linear even for very long runs of flags.
		UText text = UTEXT_INITIALIZER;
		utext_openUTF8(&text, chars.get() + start, numCharsInLine - start, &status);
		if (U_SUCCESS(status)) ubrk_setUText(graphemes.get(), &text, &status);
		utext_close(&text);
		if (U_FAILURE(status) || ubrk_isBoundary(graphemes.get(), static_cast<int32_t>(candidate - start)))
			return candidate;
		// isBoundary leaves the iterator at the following boundary. A single
		// oversized cluster owns its row and must still make forward progress.
		const auto after = ubrk_current(graphemes.get());
		const auto before = ubrk_previous(graphemes.get());
		if (before < 0 || after <= before || after > numCharsInLine - start) return candidate;
		return start + (before ? before : after);
	};
#endif
	// Calculate line start positions based upon width.
	Sci::Position lastLineStart = 0;
	XYPOSITION startOffset = wrapWidth;
	Sci::Position p = 0;
	while (p < numCharsInLine) {
		while (p < numCharsInLine && GetPosition(p + 1) < startOffset) {
			p++;
		}
		if (p < numCharsInLine) {
			// backtrack to find lastGoodBreak
			Sci::Position lastGoodBreak = p;
			// Try moving to start of last character
			if (p > 0) {
				lastGoodBreak = pdoc->MovePositionOutsideChar(p + posLineStart, -1) - posLineStart;
			}
			bool foundBreak = false;
			if (wrapState != Wrap::Char) {
				Sci::Position pos = lastGoodBreak;
				while (pos > lastLineStart) {
					// style boundary and space
					if (wrapState != Wrap::WhiteSpace && (styles[pos - 1] != styles[pos])) {
						break;
					}
					if (IsBreakSpace(chars[pos - 1]) && !IsBreakSpace(chars[pos])) {
						break;
					}
					pos = CharacterBoundary(pos, -1);
				}
				if (pos > lastLineStart) {
					lastGoodBreak = pos;
					foundBreak = true;
				}
			}
			if (!foundBreak) {
				if (CpUtf8 == pdoc->dbcsCodePage) {
					// Go back before a base character, commonly a letter as modifiers are after the letter they modify
					const Sci::Position afterWrap = CharacterBoundary(lastGoodBreak, 1);
					std::string_view svWithoutLast(&chars[lastLineStart], afterWrap - lastLineStart);
					if (DiscardLastCombinedCharacter(svWithoutLast) && !svWithoutLast.empty()) {
						lastGoodBreak = lastLineStart + static_cast<Sci::Position>(svWithoutLast.length());
					}
				}
				if (lastGoodBreak == lastLineStart) {
					// Ensure at least one character on line.
					lastGoodBreak = CharacterBoundary(lastGoodBreak, 1);
				}
			}
#ifdef _WIN32
			if (pdoc->dbcsCodePage == CpUtf8)
				lastGoodBreak = clusterBreak(lastLineStart, lastGoodBreak);
#endif
			if (lastGoodBreak >= numCharsInLine) break;
			AddLineStart(lastGoodBreak);
			lastLineStart = lastGoodBreak;
			startOffset = GetPosition(lastLineStart);
			// take into account the space for start wrap mark and indent
			startOffset += wrapWidth - wrapIndent;
			p = lastLineStart + 1;
		}
	}
	lines++;
}

void LineLayout::SetParagraphLines(const IParagraphLayout &candidate) {
	const auto rows = candidate.Lines();
	const int lineCount = static_cast<int>(rows.size());
	// Reserve before changing either the existing row map or its count. Once
	// allocation succeeds, publishing the candidate and cache key cannot fail.
	if (lineCount > 1 && lineCount > lenLineStarts) {
		auto starts = std::make_unique<int[]>(lineCount);
		lineStarts = std::move(starts);
		lenLineStarts = lineCount;
	}
	for (int i = 1; i < lineCount; ++i)
		lineStarts[i] = static_cast<int>(rows[i].start);
	ClearScreenLayouts();
	lines = lineCount;
	wrapIndent = 0;
}

XWidth LineLayout::CalculatePositions(Sci::Line line, const TabStopProvider &tsp, const ViewStyle &vstyle, bool hasTabRepresentation) noexcept {
	// Compare measured advances, not the font's nominal pitch. Summing up to
	// 2^29 identical binary32 values is exact in binary64, so the mean is
	// the advance itself and every position has a zero residual.
	if (numCharsInLine == numCharsBeforeEOL && numCharsInLine >= 64 * 1024 && numCharsInLine <= (1 << 29) &&
		!vstyle.styles[styles[numCharsInLine - 1]].italic &&
		std::memcmp(PositionsFor(0), PositionsFor(1), (numCharsInLine - 1) * sizeof(XWidth)) == 0 &&
		(!hasTabRepresentation || !std::memchr(chars.get(), '\t', numCharsInLine))) {
		const XWidth advance = GetValue(0);
		SetWidthMean(advance);
		Clear(numCharsInLine + 1);
		return advance;
	}
	// Preserve the segment-measurement contract: hidden tabs, or tabs whose
	// representation was cleared, keep their measured width instead of expanding.
	const bool expandTabs = hasTabRepresentation && vstyle.tabDrawMode != TabDrawMode::ControlChar;
	XYPOSITION xPosition = 0;
	// Wrapped or styled lines may still have no tabs. Only scan long
	// lines here, and never rescan runs already classified as plain.
	if (!expandTabs || (numCharsInLine >= 64 * 1024 && !std::memchr(chars.get(), '\t', numCharsInLine))) {
		// A plain run needs only the advances. Keep both sums in byte order
		// without fetching text and testing for tabs on every iteration.
		XYPOSITION width = 0;
		for (int i = 0; i < numCharsInLine; ++i)
			width += GetValue(i);
		SetWidthMean(width / (numCharsInLine ? numCharsInLine : 1));
		for (int i = 0; i < numCharsInLine; ++i) {
			const XWidth widthChar = GetValue(i);
			SetPosition(i, xPosition);
			xPosition += widthChar;
		}
	} else {
		const int length = numCharsInLine;
		XYPOSITION widthAccurate = 0.0;
		// Calculate accurate width of whole line
		for (int i = 0; i < length; i++) {
			const XWidth widthChar = GetValue(i);
			widthAccurate += widthChar;
			if (chars[i] == '\t' && vstyle.styles[styles[i]].visible) {
				widthAccurate = tsp.NextTabstopPos(line, widthAccurate, vstyle.tabWidth);
			}
		}
		SetWidthMean(widthAccurate / (numCharsInLine ? numCharsInLine : 1));

		// Accumulate absolute positions from widths and expand tabs
		for (int i = 0; i < length; i++) {
			const XWidth widthChar = GetValue(i);
			SetPosition(i, xPosition);
			xPosition += widthChar;
			if (chars[i] == '\t' && vstyle.styles[styles[i]].visible) {
				xPosition = tsp.NextTabstopPos(line, xPosition, vstyle.tabWidth);
			}
		}
	}
	SetPosition(numCharsInLine, xPosition);

	const bool lastSegItalics = numCharsBeforeEOL > 0 && (chars[numCharsBeforeEOL - 1] != ' ') &&
		vstyle.styles[styles[numCharsBeforeEOL - 1]].italic;

	// Small hack to make lines that end with italics not cut off the edge of the last character
	if (lastSegItalics) {
		SetPosition(numCharsInLine, xPosition + vstyle.lastSegItalicsOffset);
	}
	return 0;
}

ScreenLine::ScreenLine(
	const LineLayout *ll_,
	int subLine,
	const ViewStyle &vs,
	XYPOSITION width_,
	int tabWidthMinimumPixels_) :
	ll(ll_),
	viewStyle(vs),
	start(subLine < 0 ? 0 : ll->LineStart(subLine)),
	len(subLine < 0 ? ll->numCharsBeforeEOL : ll->LineLength(subLine)),
	width(width_),
	height(static_cast<float>(vs.lineHeight)),
	baseline(vs.maxAscent),
	paragraphLine(subLine),
	ctrlCharPadding(vs.ctrlCharPadding),
	tabWidth(vs.tabWidth),
	tabWidthMinimumPixels(tabWidthMinimumPixels_) {
}

ScreenLine::~ScreenLine() = default;

std::shared_ptr<IScreenLineLayout> ScreenLine::Layout(Surface *surface) const {
	const ScreenLineLayoutKey key{surface->LayoutCacheIdentity(), &viewStyle, start, len,
		width, height, baseline, tabWidth, tabWidthMinimumPixels, ll->paragraph.get(), paragraphLine};
	if (auto cached = ll->CachedScreenLayout(key)) return cached;
	std::shared_ptr<IScreenLineLayout> candidate = surface->Layout(this);
	ll->CacheScreenLayout(key, candidate);
	return candidate;
}

std::string_view ScreenLine::Text() const {
	return std::string_view(&ll->chars[start], len);
}

size_t ScreenLine::Length() const {
	return len;
}

size_t ScreenLine::RepresentationCount() const {
	if (ll->bidiData->plainLtr) return 0;
	return std::count_if(&ll->bidiData->widthReprs[start],
		&ll->bidiData->widthReprs[start + len],
		[](XYPOSITION w) noexcept { return w > 0.0f; });
}

XYPOSITION ScreenLine::Width() const {
	return width;
}

XYPOSITION ScreenLine::Height() const {
	return height;
}

XYPOSITION ScreenLine::TabWidth() const {
	return tabWidth;
}

XYPOSITION ScreenLine::TabWidthMinimumPixels() const {
	return static_cast<XYPOSITION>(tabWidthMinimumPixels);
}

const Font *ScreenLine::FontOfPosition(size_t position) const {
	return viewStyle.styles[ll->styles[start + position]].font.get();
}

XYPOSITION ScreenLine::RepresentationWidth(size_t position) const {
	if (ll->bidiData->plainLtr) {
		// A standalone tab segment has a local origin of zero. Use its
		// measured line-relative advance instead of restarting the tab grid.
		const auto at = start + position;
		return ll->chars[at] == '\t' ? ll->GetWidth(at + 1, at) : 0;
	}
	return ll->bidiData->widthReprs[start + position];
}

XYPOSITION ScreenLine::TabPositionAfter(XYPOSITION xPosition) const {
	return (std::floor((xPosition + TabWidthMinimumPixels()) / TabWidth()) + 1) * TabWidth();
}

bool SignificantLines::LineMayCache(Sci::Line line) const noexcept {
	switch (level) {
	case LineCache::None:
		return false;
	case LineCache::Caret:
		return line == lineCaret;
	case LineCache::Page:
		return (std::abs(line - lineCaret) < linesOnScreen) ||
			((line >= lineTop) && (line <= (lineTop + linesOnScreen)));
	case LineCache::Document:
	default:
		return true;
	}
}

LineLayoutCache::LineLayoutCache() :
	level(LineCache::None),
	maxValidity(LineLayout::ValidLevel::invalid), styleClock(-1) {
}

LineLayoutCache::~LineLayoutCache() = default;

namespace {

constexpr size_t AlignUp(size_t value, size_t alignment) noexcept {
	return (((value - 1) / alignment) + 1) * alignment;
}

constexpr size_t alignmentLLC = 20;
constexpr uint64_t pageSourceCapacityBudget = 256 * 1024;

constexpr bool GraphicASCII(char ch) noexcept {
	return ch >= ' ' && ch <= '~';
}

bool AllGraphicASCII(std::string_view text) {
	return std::all_of(text.cbegin(), text.cend(), GraphicASCII);
}

}


size_t LineLayoutCache::EntryForLine(Sci::Line line) const noexcept {
	switch (level) {
	case LineCache::None:
	case LineCache::Caret:
		return 0;
	case LineCache::Page:
		return 1 + (line % (cache.size() - 1));
	case LineCache::Document:
		return line;
	}
	return 0;
}

void LineLayoutCache::AllocateForLevel(Sci::Line linesOnScreen, Sci::Line linesInDoc) {
	size_t lengthForLevel = 0;
	if (level == LineCache::Caret) {
		lengthForLevel = 1;
	} else if (level == LineCache::Page) {
		lengthForLevel = AlignUp(linesOnScreen + 1, alignmentLLC);
	} else if (level == LineCache::Document) {
		lengthForLevel = AlignUp(linesInDoc, alignmentLLC);
	}

	if (lengthForLevel != cache.size()) {
		maxValidity = LineLayout::ValidLevel::lines;
		cache.resize(lengthForLevel);
		// Cache::none -> no entries
		// Cache::caret -> 1 entry can take any line
		// Cache::document -> entry per line so each line in correct entry after resize
		if (level == LineCache::Page) {
			// Cache::page -> locates lines in particular entries which may be incorrect after
			// a resize so move them to correct entries.
			for (size_t i = 1; i < cache.size();) {
				size_t increment = 1;
				if (cache[i]) {
					const size_t posForLine = EntryForLine(cache[i]->LineNumber());
					if (posForLine != i) {
						if (cache[posForLine]) {
							if (EntryForLine(cache[posForLine]->LineNumber()) == posForLine) {
								// [posForLine] already holds line that is in correct place
								cache[i].reset();	// This line has nowhere to go so reset it.
							} else {
								std::swap(cache[i], cache[posForLine]);
								increment = 0;
								// Don't increment as newly swapped in value may have to move
							}
						} else {
							cache[posForLine] = std::move(cache[i]);
						}
					}
				}
				i += increment;
			}

#ifdef CHECK_LLC
			for (size_t i = 1; i < cache.size(); i++) {
				if (cache[i]) {
					PLATFORM_ASSERT(EntryForLine(cache[i]->LineNumber()) == i);
				}
			}
#endif
		}
	}
	PLATFORM_ASSERT(cache.size() == lengthForLevel);
}

void LineLayoutCache::Deallocate() noexcept {
	maxValidity = LineLayout::ValidLevel::invalid;
	cache.clear();
	ClearVisibleLines();
}

void LineLayoutCache::SetVisibleLines(std::span<const Sci::Line> lines) {
	if (level != LineCache::Page ||
		std::equal(visible.begin(), visible.end(), lines.begin(), lines.end(),
			[](const auto &entry, Sci::Line line) { return entry.first == line; }))
		return;

	// Claim incoming layouts before retaining outgoing ones. Their page slots
	// can collide, and the outgoing entries also compete for the page budget.
	for (Sci::Line line : lines) {
		auto [entry, inserted] = visible.try_emplace(line);
		if (!inserted || cache.empty())
			continue;
		const size_t slot = cache[0] && cache[0]->LineNumber() == line ? 0 : EntryForLine(line);
		if (cache[slot] && cache[slot]->LineNumber() == line)
			entry->second = std::move(cache[slot]);
	}
	std::erase_if(visible, [this, lines](const auto &entry) {
		const bool removed = !std::binary_search(lines.begin(), lines.end(), entry.first);
		if (removed && entry.second) {
			const auto &layout = entry.second;
			layout->leadingLayout.reset();
			const auto capacity = static_cast<uint64_t>(layout->maxLineLength) + 1;
			// Retain recent exact paragraphs in the existing page budget so
			// reversing a scroll need not reconstruct modest-sized rows.
			if (cache.size() > 1 && layout->uniformParagraph && layout->validity == LineLayout::ValidLevel::lines &&
				capacity <= pageSourceCapacityBudget) {
				const auto slot = EntryForLine(entry.first);
				const auto caretLine = cache[0] ? cache[0]->LineNumber() : -1;
				MakeRoomForPageLayout(slot, capacity, entry.first, caretLine);
				cache[slot] = layout;
			}
		}
		return removed;
	});
}

void LineLayoutCache::ClearVisibleLines() noexcept {
	NOTEPADS_EDITOR_TRACE(releaseTrace, LayoutRelease);
	for (const auto &entry : visible)
		if (entry.second) entry.second->leadingLayout.reset();
	visible.clear();
	leadingLayoutsDiscarded = false;
}

bool LineLayoutCache::TakeDiscardedLeadingLayouts() noexcept {
	return std::exchange(leadingLayoutsDiscarded, false);
}

void LineLayout::PrimePlainPaintSegments(std::vector<TextSegment> segments, XWidth uniformAdvance) {
	auto cache = std::make_unique<PaintSegmentCache>();
	cache->uniformAdvance = uniformAdvance;
	cache->breaks = {numCharsBeforeEOL};
	cache->braceOffsets = {-1, -1};
	cache->braceStyle = 0;
	cache->segments = std::move(segments);
	paintSegments[0] = std::move(cache);
}

void IPositionCache::MeasureTextSegment(Surface *surface, const ViewStyle &vs, unsigned int style,
	bool unicode, std::string_view text, XWidth *widths, XYPOSITION *scratch, bool needsLocking, bool reuseForPaint) {
	if (text == " ") {
		widths[0] = static_cast<XWidth>(vs.styles[style].spaceWidth);
		return;
	}
	// A complete short row and a visible prefix segment are both likely to
	// be drawn unchanged on this surface. Keep the freshly shaped layout
	// private to the paint thread. Respect the position cache for small runs.
	MeasuredRow *row = nullptr;
	if (reuseForPaint && !needsLocking && unicode && text.size() >= longSegmentStart &&
		ASCIIPrefixLength(text) < text.size()) {
		// Prefix jobs subdivide at 100 bytes. Keep them and worker requests
		// out of the UI cache, and verify both content and font on a hit.
		if (text.size() > BreakFinder::lengthEachSubdivision && text.size() <= lengthStartSubdivision &&
			vs.styles[style].font && GetSize()) {
			if (!measuredRows) measuredRows.reset(new (std::nothrow) MeasuredRow[rowSlots]);
			if (measuredRows) {
				row = &measuredRows[std::hash<std::string_view>{}(text) % rowSlots];
				if (row->length == text.size() && row->style == style &&
					std::memcmp(row->bytes.data(), text.data(), text.size()) == 0 && row->font.lock() == vs.styles[style].font) {
					std::copy_n(row->widths.data(), text.size(), widths);
					return;
				}
			}
		}
		surface->MeasurePrefixWidthsUTF8(vs.styles[style].font.get(), text, scratch);
	} else {
		MeasureWidths(surface, vs, style, unicode, text, scratch, needsLocking);
	}
	widths[0] = static_cast<XWidth>(scratch[0]);
	for (size_t i = 1; i < text.size(); ++i)
		widths[i] = static_cast<XWidth>(scratch[i] - scratch[i - 1]);
	if (row) {
		row->font = vs.styles[style].font;
		row->style = style;
		row->length = text.size();
		std::copy_n(widths, text.size(), row->widths.data());
		std::copy_n(text.data(), text.size(), row->bytes.data());
	}
}

// Only the foreground plain run has canonical, single-style measurement
// segments. Retain its exact accumulated positions if every advance agrees.
bool LineLayout::TryUpdatePlainTail(std::string_view tail, IPositionCache &cache, Surface *surface, const ViewStyle &vs) {
	constexpr size_t window = BreakFinder::lengthEachSubdivision;
	const size_t slot = paintSegments[0] && paintSegments[0]->uniformAdvance > 0 ? 0 : 1;
	const auto &plain = paintSegments[slot];
	if (!plain || plain->uniformAdvance <= 0 || tail.size() <= window ||
		tail.size() > static_cast<size_t>(numCharsInLine) || vs.styles[styles[0]].italic)
		return false;
	const int start = numCharsInLine - static_cast<int>(tail.size());
	// A previous segment may use any of its 100 lookahead bytes when
	// choosing a word break, including bytes beyond its actual end.
	if (std::memcmp(chars.get() + start, tail.data(), window) != 0 ||
		!std::all_of(tail.begin(), tail.end(), [](char ch) { return ch >= ' ' && ch <= '~'; }))
		return false;
	std::array<XWidth, window> advances;
	for (auto it = plain->segments.rbegin(); it != plain->segments.rend() && it->start >= start; ++it) {
		const auto remaining = tail.substr(it->start - start);
		const auto length = remaining.size() <= window ? remaining.size() : SafeSegmentUtf8(remaining.substr(0, window));
		if (length != static_cast<size_t>(it->length)) return false;
		const std::string_view original(chars.get() + it->start, length);
		const auto replacement = remaining.substr(0, length);
		if (original == replacement) continue;
		std::array<XYPOSITION, window> scratch{};
		cache.MeasureTextSegment(surface, vs, styles[0], true, replacement, advances.data(), scratch.data(), false);
		if (!std::all_of(advances.begin(), advances.begin() + length,
			[&](XWidth advance) { return advance == plain->uniformAdvance; })) return false;
	}
	ClearScreenLayouts();
	// A selection paint may have displaced the canonical run. Keep it
	// first so the next paint cache miss moves it to the second slot.
	if (slot) std::swap(paintSegments[0], paintSegments[1]);
	paintSegments[1].reset();
	std::memcpy(chars.get() + start, tail.data(), tail.size());
	return true;
}

void LineLayoutCache::Invalidate(LineLayout::ValidLevel validity_) noexcept {
	if (maxValidity > validity_) {
		// Capture before resetting legacy entries: they can share ownership
		// with visible rows whose deferred pixels still need repair.
		leadingLayoutsDiscarded |= std::any_of(visible.begin(), visible.end(),
			[](const auto &entry) { return entry.second && entry.second->leadingLayout; });
		maxValidity = validity_;
		for (const std::shared_ptr<LineLayout> &ll : cache) {
			if (ll) {
				ll->Invalidate(validity_);
			}
		}
		for (const auto &entry : visible) {
			if (entry.second)
				entry.second->Invalidate(validity_);
		}
	}
}

void LineLayoutCache::SetLevel(LineCache level_) noexcept {
	if (level != level_) {
		level = level_;
		Deallocate();
	}
}

void LineLayoutCache::InvalidateRange(Sci::Line first, Sci::Line last, std::optional<int> changedStyleClock) noexcept {
	if (changedStyleClock && *changedStyleClock != styleClock) {
		// Only an observed single ChangeStyle epoch can be acknowledged locally.
		// Storage resets in a shared document may advance its clock without a
		// range notification. Keep the full revalidation fallback for such gaps.
		if (static_cast<unsigned int>(*changedStyleClock) - static_cast<unsigned int>(styleClock) != 1U)
			Invalidate(LineLayout::ValidLevel::checkTextAndStyle);
		styleClock = *changedStyleClock;
	}
	const auto invalidate = [&](const std::shared_ptr<LineLayout> &layout) {
		if (layout && layout->LineNumber() >= first && layout->LineNumber() <= last) {
			leadingLayoutsDiscarded |= static_cast<bool>(layout->leadingLayout);
			layout->Invalidate(LineLayout::ValidLevel::checkTextAndStyle);
		}
	};
	// Most edits affect at most three physical lines. Use the same slots
	// as Retrieve, including the independent caret slot in page mode.
	first = std::max<Sci::Line>(0, first);
	if (last < first) return;
	if (level == LineCache::Document) {
		const auto end = std::min<Sci::Line>(last, static_cast<Sci::Line>(cache.size()) - 1);
		for (auto line = first; line <= end; ++line) invalidate(cache[line]);
	} else if (level == LineCache::Page && cache.size() > 1 &&
		static_cast<size_t>(last - first) < cache.size() - 1) {
		invalidate(cache[0]);
		for (auto line = first; ; ++line) {
			invalidate(cache[EntryForLine(line)]);
			if (line == last) break;
		}
	} else {
		for (const auto &layout : cache) invalidate(layout);
	}
	for (auto it = visible.lower_bound(first); it != visible.end() && it->first <= last; ++it)
		invalidate(it->second);
}

void LineLayoutCache::MakeRoomForPageLayout(size_t requestedSlot, uint64_t requestedCapacity,
	Sci::Line lineNumber, Sci::Line lineCaret) noexcept {
	// Budget the non-visible pool separately from the viewport.
	uint64_t retainedCapacity = requestedCapacity;
	for (size_t index = 0; index < cache.size(); ++index) {
		if (index != requestedSlot && cache[index])
			retainedCapacity += static_cast<uint64_t>(cache[index]->maxLineLength) + 1;
	}
	while (retainedCapacity > pageSourceCapacityBudget) {
		size_t victim = cache.size();
		Sci::Line farthest = -1;
		bool victimIsCaret = true;
		for (size_t index = 0; index < cache.size(); ++index) {
			if (index == requestedSlot || !cache[index]) continue;
			const Sci::Line candidateLine = cache[index]->LineNumber();
			const bool isCaret = candidateLine == lineCaret;
			const Sci::Line distance = candidateLine > lineNumber ? candidateLine - lineNumber : lineNumber - candidateLine;
			if (victim == cache.size() || (victimIsCaret && !isCaret) ||
				(victimIsCaret == isCaret && distance > farthest)) {
				victim = index;
				farthest = distance;
				victimIsCaret = isCaret;
			}
		}
		PLATFORM_ASSERT(victim < cache.size());
		if (victim == cache.size()) break;
		retainedCapacity -= static_cast<uint64_t>(cache[victim]->maxLineLength) + 1;
		// Release only the cache reference. An in-flight paint or wrap keeps
		// its shared layout alive until it has finished using that object.
		cache[victim].reset();
	}
}

std::shared_ptr<LineLayout> LineLayoutCache::Retrieve(Sci::Line lineNumber, Sci::Line lineCaret, int maxChars, int styleClock_,
                                      Sci::Line linesOnScreen, Sci::Line linesInDoc, bool deferStorage) {
	AllocateForLevel(linesOnScreen, linesInDoc);
	if (styleClock != styleClock_) {
		Invalidate(LineLayout::ValidLevel::checkTextAndStyle);
		styleClock = styleClock_;
	}
	maxValidity = LineLayout::ValidLevel::lines;
	size_t pos = 0;
	const uint64_t requestedCapacity = static_cast<uint64_t>(maxChars) + 1;
	if (level == LineCache::Page) {
		if (auto entry = visible.find(lineNumber); entry != visible.end()) {
			auto &layout = entry->second;
			if (!layout || !layout->CanHold(lineNumber, maxChars))
				layout = std::make_shared<LineLayout>(lineNumber, maxChars, deferStorage);
			return layout;
		}
		if (requestedCapacity > pageSourceCapacityBudget)
			return std::make_shared<LineLayout>(lineNumber, maxChars);
		// If first entry is this line then just reuse it.
		if (!(cache[0] && (cache[0]->LineNumber() == lineNumber))) {
			const size_t posForLine = EntryForLine(lineNumber);
			if (lineNumber == lineCaret) {
				// Use position 0 for caret line.
				if (cache[0]) {
					// Another line is currently in [0] so move it out to its normal position.
					// Since it was recently the caret line its likely to be needed soon.
					const size_t posNewForEntry0 = EntryForLine(cache[0]->LineNumber());
					if (posForLine == posNewForEntry0) {
						std::swap(cache[0], cache[posNewForEntry0]);
					} else {
						cache[posNewForEntry0] = std::move(cache[0]);
					}
				}
				if (cache[posForLine] && (cache[posForLine]->LineNumber() == lineNumber)) {
					// Caret line is currently somewhere else so move it to [0].
					cache[0] = std::move(cache[posForLine]);
				}
			} else {
				pos = posForLine;
			}
		}
	} else if (level == LineCache::Document) {
		pos = lineNumber;
	}

	if (pos < cache.size()) {
		if (cache[pos] && !cache[pos]->CanHold(lineNumber, maxChars)) {
			cache[pos].reset();
		}
		if (!cache[pos]) {
			if (level == LineCache::Page)
				MakeRoomForPageLayout(pos, requestedCapacity, lineNumber, lineCaret);
			cache[pos] = std::make_shared<LineLayout>(lineNumber, maxChars);
		}
#ifdef CHECK_LLC
		// Expensive check that there is only one entry for any line number
		std::vector<bool> linesInCache(linesInDoc);
		for (const auto &entry : cache) {
			if (entry) {
				PLATFORM_ASSERT(!linesInCache[entry->LineNumber()]);
				linesInCache[entry->LineNumber()] = true;
			}
		}
#endif
		return cache[pos];
	}

	// Only reach here for level == Cache::none
	return std::make_shared<LineLayout>(lineNumber, maxChars);
}

namespace {

// Simply pack the (maximum 4) character bytes into an int
constexpr unsigned int KeyFromString(std::string_view charBytes) noexcept {
	PLATFORM_ASSERT(charBytes.length() <= 4);
	constexpr int byteMultiplier = 0x100;
	unsigned int k=0;
	for (const unsigned char uc : charBytes) {
		k = (k * byteMultiplier) + uc;
	}
	return k;
}

constexpr unsigned int representationKeyCrLf = KeyFromString("\r\n");

const char *const repsC0[] = {
	"NUL", "SOH", "STX", "ETX", "EOT", "ENQ", "ACK", "BEL",
	"BS", "HT", "LF", "VT", "FF", "CR", "SO", "SI",
	"DLE", "DC1", "DC2", "DC3", "DC4", "NAK", "SYN", "ETB",
	"CAN", "EM", "SUB", "ESC", "FS", "GS", "RS", "US"
};

const char *const repsC1[] = {
	"PAD", "HOP", "BPH", "NBH", "IND", "NEL", "SSA", "ESA",
	"HTS", "HTJ", "VTS", "PLD", "PLU", "RI", "SS2", "SS3",
	"DCS", "PU1", "PU2", "STS", "CCH", "MW", "SPA", "EPA",
	"SOS", "SGCI", "SCI", "CSI", "ST", "OSC", "PM", "APC"
};

}

namespace Scintilla::Internal {

const char *ControlCharacterString(unsigned char ch) noexcept {
	if (ch < std::size(repsC0)) {
		return repsC0[ch];
	}
	return "BAD";
}


void Hexits(char *hexits, int ch) noexcept {
	constexpr int hexDivisor = 0x10;
	hexits[0] = 'x';
	hexits[1] = "0123456789ABCDEF"[ch / hexDivisor];
	hexits[2] = "0123456789ABCDEF"[ch % hexDivisor];
	hexits[3] = 0;
}

}

void SpecialRepresentations::SetRepresentation(std::string_view charBytes, std::string_view value) {
	if ((charBytes.length() <= 4) && (value.length() <= Representation::maxLength)) {
		const unsigned int key = KeyFromString(charBytes);
		const bool inserted = mapReprs.insert_or_assign(key, Representation(value)).second;
		if (inserted) {
			defaultUtf8 = false;
			// New entry so increment for first byte
			const unsigned char ucStart = charBytes.empty() ? 0 : charBytes[0];
			startByteHasReprs[ucStart]++;
			maxKey = std::max(key, maxKey);
			if (key == representationKeyCrLf) {
				crlf = true;
			}
		}
	}
}

std::shared_ptr<const std::vector<unsigned int>> SpecialRepresentations::SnapshotKeys() const {
	auto keys = std::make_shared<std::vector<unsigned int>>();
	keys->reserve(mapReprs.size());
	for (const auto &entry : mapReprs) keys->push_back(entry.first);
	return keys;
}

void SpecialRepresentations::SetRepresentationAppearance(std::string_view charBytes, RepresentationAppearance appearance) {
	if (charBytes.length() <= 4) {
		const unsigned int key = KeyFromString(charBytes);
		const MapRepresentation::iterator it = mapReprs.find(key);
		if (it == mapReprs.end()) {
			// Not present so fail
			return;
		}
		it->second.appearance = appearance;
	}
}

void SpecialRepresentations::SetRepresentationColour(std::string_view charBytes, ColourRGBA colour) {
	if (charBytes.length() <= 4) {
		const unsigned int key = KeyFromString(charBytes);
		const MapRepresentation::iterator it = mapReprs.find(key);
		if (it == mapReprs.end()) {
			// Not present so fail
			return;
		}
		it->second.appearance = it->second.appearance | RepresentationAppearance::Colour;
		it->second.colour = colour;
	}
}

void SpecialRepresentations::ClearRepresentation(std::string_view charBytes) {
	if (charBytes.length() <= 4) {
		const unsigned int key = KeyFromString(charBytes);
		const MapRepresentation::iterator it = mapReprs.find(key);
		if (it != mapReprs.end()) {
			mapReprs.erase(it);
			const unsigned char ucStart = charBytes.empty() ? 0 : charBytes[0];
			startByteHasReprs[ucStart]--;
			if (key == maxKey && startByteHasReprs[ucStart] == 0) {
				maxKey = mapReprs.empty() ? 0 : mapReprs.crbegin()->first;
			}
			if (key == representationKeyCrLf) {
				crlf = false;
			}
		}
	}
}

const Representation *SpecialRepresentations::GetRepresentation(std::string_view charBytes) const {
	const unsigned int key = KeyFromString(charBytes);
	if (key > maxKey) {
		return nullptr;
	}
	const MapRepresentation::const_iterator it = mapReprs.find(key);
	if (it != mapReprs.end()) {
		return &(it->second);
	}
	return nullptr;
}

const Representation *SpecialRepresentations::RepresentationFromCharacter(std::string_view charBytes) const {
	if (charBytes.length() <= 4) {
		const unsigned char ucStart = charBytes.empty() ? 0 : charBytes[0];
		if (!startByteHasReprs[ucStart])
			return nullptr;
		return GetRepresentation(charBytes);
	}
	return nullptr;
}

void SpecialRepresentations::Clear() {
	defaultUtf8 = false;
	mapReprs.clear();
	constexpr unsigned short none = 0;
	std::fill(startByteHasReprs, std::end(startByteHasReprs), none);
	maxKey = 0;
	crlf = false;
}

void SpecialRepresentations::SetDefaultRepresentations(int dbcsCodePage) {
	Clear();

	// C0 control set
	for (size_t j = 0; j < std::size(repsC0); j++) {
		const char c[2] = { static_cast<char>(j), 0 };
		SetRepresentation(std::string_view(c, 1), repsC0[j]);
	}
	SetRepresentation("\x7f", "DEL");

	// C1 control set
	// As well as Unicode mode, ISO-8859-1 should use these
	if (CpUtf8 == dbcsCodePage) {
		for (size_t j = 0; j < std::size(repsC1); j++) {
			const char c1[3] = { '\xc2',  static_cast<char>(0x80 + j), 0 };
			SetRepresentation(c1, repsC1[j]);
		}
		SetRepresentation("\xe2\x80\xa8", "LS");
		SetRepresentation("\xe2\x80\xa9", "PS");
	}

	// Invalid as single bytes in multi-byte encodings
	if (dbcsCodePage) {
		constexpr int dbcsMin = 0x80;
		constexpr int dbcsMax = 0xFF;
		for (int k = dbcsMin; k <= dbcsMax; k++) {
			if ((CpUtf8 == dbcsCodePage) || !IsDBCSValidSingleByte(dbcsCodePage, k)) {
				const char hiByte[2] = { static_cast<char>(k), 0 };
				char hexits[4];
				Hexits(hexits, k);
				SetRepresentation(hiByte, hexits);
			}
		}
	}
	// Removing a default key cannot introduce a new representation.
	defaultUtf8 = dbcsCodePage == CpUtf8;
}

void BreakFinder::Insert(Sci::Position val) {
	// A curses caret on another row must not change this row's cached
	// paint boundaries. Check before narrowing a document-sized offset.
	if (val <= nextBreak || val > lineRange.Last()) return;
	const int posInLine = static_cast<int>(val);
	const auto it = std::lower_bound(selAndEdge.begin(), selAndEdge.end(), posInLine);
	if (it == selAndEdge.end()) {
		selAndEdge.push_back(posInLine);
	} else if (*it != posInLine) {
		selAndEdge.insert(it, 1, posInLine);
	}
}

#ifdef _WIN32
// A selection endpoint may be an arbitrary byte offset. Only bypass the
// break iterator for two complete ordinary bases (e.g. adjacent Han text).
static bool OrdinaryBoundary(std::string_view text, size_t at) noexcept {
	if (!at || at >= text.size() || UTF8IsTrailByte(text[at])) return false;
	size_t left = at - 1;
	while (left && at - left < 4 && UTF8IsTrailByte(text[left])) --left;
	const auto before = text.substr(left, at - left);
	const auto after = text.substr(at);
	if (UTF8Classify(before) != static_cast<int>(before.size()) || (UTF8Classify(after) & UTF8MaskInvalid))
		return false;
	return u_getIntPropertyValue(UnicodeFromUTF8(before), UCHAR_GRAPHEME_CLUSTER_BREAK) == U_GCB_OTHER &&
		u_getIntPropertyValue(UnicodeFromUTF8(after), UCHAR_GRAPHEME_CLUSTER_BREAK) == U_GCB_OTHER;
}
#endif

BreakFinder::BreakFinder(const LineLayout *ll_, const Selection *psel, ForwardRange lineRange_, Sci::Position posLineStart,
	XYPOSITION xStart, BreakFor breakFor, const Document *pdoc_, const SpecialRepresentations *preprs_, const ViewStyle *pvsDraw,
	std::optional<Interval> paintClip) :
	ll(ll_),
	lineRange(lineRange_),
	nextBreak(static_cast<int>(lineRange_.First())),
	saeCurrentPos(0),
	saeNext(0),
	subBreak(-1),
	pdoc(pdoc_),
	encodingFamily(pdoc_->CodePageFamily()),
	preprs(preprs_) {

	// Only cache complete, unwrapped text rows. Wrapped rows already paint one
	// display line at a time and have different subdivision boundaries.
	const bool indexPaint = paintClip && ll->widthLine == LineLayout::wrapWidthInfinite &&
		lineRange.First() == 0 && lineRange.Last() == ll->numCharsBeforeEOL && UseSegmentIndex(ll);
	if (!indexPaint) {
		if (xStart > 0.0f)
			nextBreak = ll->FindBefore(xStart, Range(lineRange));
		while ((nextBreak > lineRange.First()) && (ll->styles[nextBreak] == ll->styles[nextBreak - 1])) {
			nextBreak--;
		}
	}

	if (FlagSet(breakFor, BreakFor::Selection)) {
		const SelectionSegment segmentLine(posLineStart, posLineStart + lineRange.Last());
		for (size_t r=0; r<psel->Count(); r++) {
			const SelectionSegment portion = psel->Range(r).Intersect(segmentLine);
			if (!portion.Empty()) {
				// Isolate the whole grapheme around a partial selection so
				// neither neighbouring run inherits its foreground colour.
				const auto insertBoundary = [&](Sci::Position position, [[maybe_unused]] size_t slot) {
					const auto at = position - posLineStart;
#ifdef _WIN32
					if (breakFor == BreakFor::ForegroundAndSelection && !ll->paragraph &&
						encodingFamily == EncodingFamily::unicode && at > lineRange.First() && at < lineRange.Last() &&
						(static_cast<unsigned char>(ll->chars[at]) >= 0x80 ||
						 static_cast<unsigned char>(ll->chars[at - 1]) >= 0x80)) {
						auto &edges = ll->selectionBoundaries[slot];
						// Distinct selections inside the same large grapheme
						// share both boundaries. Its endpoints are clean breaks.
						if (edges.at != at && !(edges.start < at && at < edges.end)) {
							const std::string_view text(ll->chars.get(), static_cast<size_t>(ll->numCharsBeforeEOL));
							const auto bounds = OrdinaryBoundary(text, static_cast<size_t>(at)) ?
								::WinUIEditor::GraphemeEdges{} :
								::WinUIEditor::GraphemeAt({ text, {} }, static_cast<int32_t>(at), 0, &ll->regionalRun);
							edges = {static_cast<int>(at), bounds.start, bounds.end};
						}
						if (edges.start >= lineRange.First() && edges.end <= lineRange.Last()) {
							Insert(edges.start);
							Insert(edges.end);
							return;
						}
					}
#endif
					Insert(at);
				};
				insertBoundary(portion.start.Position(), 0);
				insertBoundary(portion.end.Position(), 1);
			}
		}
		// On the curses platform, the terminal is drawing its own caret, so add breaks around the
		// caret in the main selection in order to help prevent the selection from being drawn in
		// the caret's cell.
		if (FlagSet(pvsDraw->caret.style, CaretStyle::Curses) && !psel->RangeMain().Empty()) {
			const Sci::Position caretPos = psel->RangeMain().caret.Position();
			const Sci::Position anchorPos = psel->RangeMain().anchor.Position();
			if (caretPos < anchorPos) {
				const Sci::Position nextPos = pdoc->MovePositionOutsideChar(caretPos + 1, 1);
				Insert(nextPos - posLineStart);
			} else if (caretPos > anchorPos && pvsDraw->DrawCaretInsideSelection(false, false)) {
				const Sci::Position prevPos = pdoc->MovePositionOutsideChar(caretPos - 1, -1);
				if (prevPos > anchorPos)
					Insert(prevPos - posLineStart);
			}
		}
	}
	if (FlagSet(breakFor, BreakFor::Foreground) && pvsDraw->indicatorsSetFore) {
		for (const IDecoration *deco : pdoc->decorations->View()) {
			if (pvsDraw->indicators[deco->Indicator()].OverridesTextFore()) {
				Sci::Position startPos = deco->EndRun(posLineStart);
				while (startPos < (posLineStart + lineRange.Last())) {
					Insert(startPos - posLineStart);
					startPos = deco->EndRun(startPos);
				}
			}
		}
	}
	Insert(ll->edgeColumn);
	Insert(lineRange.Last());
	saeNext = (!selAndEdge.empty()) ? selAndEdge[0] : -1;
	if (indexPaint)
		UsePaintSegments(*paintClip);
}

BreakFinder::~BreakFinder() noexcept = default;

std::span<const TextSegment> BreakFinder::CachedPaintSegments(const LineLayout *layout, std::span<const int> breaks) noexcept {
	auto &cache = layout->paintSegments;
	for (auto &entry : cache) {
		if (entry && entry->braceOffsets == layout->paintBraceOffsets && entry->braceStyle == layout->paintBraceStyle &&
			std::equal(entry->breaks.begin(), entry->breaks.end(), breaks.begin(), breaks.end())) {
			if (&entry != &cache[0]) std::swap(cache[0], entry);
			return cache[0]->segments;
		}
	}
	return {};
}

std::span<const TextSegment> BreakFinder::PaintSegments() {
	auto &cache = ll->paintSegments;
	if (CachedPaintSegments(ll, selAndEdge).empty()) {
		NOTEPADS_EDITOR_TRACE(indexTrace, PaintIndex);
		auto candidate = std::make_unique<LineLayout::PaintSegmentCache>();
		candidate->breaks = selAndEdge;
		candidate->braceOffsets = ll->paintBraceOffsets;
		candidate->braceStyle = ll->paintBraceStyle;
		while (More())
			candidate->segments.push_back(Next());
		// Short prefixes cannot reconstruct the canonical final segment
		// without the full row. Preserve it across changing selection splits.
		if (ll->numCharsBeforeEOL >= minimumIndexedLength || !cache[1] ||
			cache[1]->breaks.size() != 1 || cache[1]->breaks.front() != ll->numCharsBeforeEOL)
			cache[1] = std::move(cache[0]);
		cache[0] = std::move(candidate);
	}
	return cache[0]->segments;
}

TextSegment BreakFinder::SegmentAt(const LineLayout *layout, int position, const Document *document,
	const SpecialRepresentations *representations) {
	const int length = layout->numCharsBeforeEOL;
	PLATFORM_ASSERT(UseSegmentIndex(layout) && position >= 0 && position <= length);
	// A hit test has no selection breaks. Avoid constructing a vector on
	// a cache hit. Only a fresh, full-line iterator may rebuild an evicted
	// index: a paint iterator may already be clipped or exhausted.
	std::span<const TextSegment> segments;
	if (layout->edgeColumn <= 0)
		segments = CachedPaintSegments(layout, {&length, 1});
	if (segments.empty()) {
		BreakFinder whole(layout, nullptr, ForwardRange(0, length), 0, 0, BreakFor::Text,
			document, representations, nullptr);
		segments = whole.PaintSegments();
	}
	// A cluster can have many bytes at the same coordinate.
	PLATFORM_ASSERT(!segments.empty());
	const auto after = std::upper_bound(segments.begin(), segments.end(), position,
		[](int byte, const TextSegment &segment) { return byte < segment.start; });
	return *std::prev(after);
}

void BreakFinder::UsePaintSegments(Interval clip) {
	const auto segments = PaintSegments();
	const auto first = std::lower_bound(segments.begin(), segments.end(), clip.left,
		[this](const TextSegment &segment, XYPOSITION x) { return ll->GetPosition(segment.end()) < x; });
	const auto end = std::upper_bound(first, segments.end(), clip.right,
		[this](XYPOSITION x, const TextSegment &segment) { return x < ll->GetPosition(segment.start); });
	clippedSegments = segments.subspan(first - segments.begin(), end - first);
}

TextSegment BreakFinder::Next() {
	if (clippedSegments) {
		const TextSegment segment = clippedSegments->front();
		*clippedSegments = clippedSegments->subspan(1);
		return segment;
	}
	if (subBreak < 0) {
		const int prev = nextBreak;
		const Representation *repr = nullptr;
		while (nextBreak < lineRange.Last()) {
			int charWidth = 1;
			const char * const chars = &ll->chars[nextBreak];
			const unsigned char ch = chars[0];
			bool characterStyleConsistent = true;	// All bytes of character in same style?
			if (!UTF8IsAscii(ch) && encodingFamily != EncodingFamily::eightBit) {
				if (encodingFamily == EncodingFamily::unicode) {
					charWidth = UTF8DrawBytes(chars, lineRange.Last() - nextBreak);
				} else {
					charWidth = pdoc->DBCSDrawBytes(std::string_view(chars, lineRange.Last() - nextBreak));
				}
				for (int trail = 1; trail < charWidth; trail++) {
					if (ll->styles[nextBreak] != ll->styles[nextBreak + trail]) {
						characterStyleConsistent = false;
					}
				}
			}
			if (!characterStyleConsistent) {
				if (nextBreak == prev) {
					// Show first character representation bytes since it has inconsistent styles.
					charWidth = 1;
				} else {
					// Return segment before nextBreak but allow to be split up if too long
					// If not split up, next call will hit the above 'charWidth = 1;' and display bytes.
					break;
				}
			}
			repr = nullptr;
			if (preprs->MayContain(ch)) {
				// Special case \r\n line ends if there is a representation
				if (ch == '\r' && preprs->ContainsCrLf() && chars[1] == '\n') {
					charWidth = 2;
				}
				repr = preprs->GetRepresentation(std::string_view(chars, charWidth));
			}
			if (((nextBreak > 0) && (ll->styles[nextBreak] != ll->styles[nextBreak - 1])) ||
					repr ||
					(nextBreak == saeNext)) {
				while ((nextBreak >= saeNext) && (saeNext < lineRange.Last())) {
					saeCurrentPos++;
					saeNext = static_cast<int>((saeCurrentPos < selAndEdge.size()) ? selAndEdge[saeCurrentPos] : lineRange.Last());
				}
				if ((nextBreak > prev) || repr) {
					// Have a segment to report
					if (nextBreak == prev) {
						nextBreak += charWidth;
					} else {
						repr = nullptr;	// Optimize -> should remember repr
					}
					break;
				}
			}
			nextBreak += charWidth;
		}

		const int lengthSegment = nextBreak - prev;
		if (lengthSegment < lengthStartSubdivision) {
			return TextSegment(prev, lengthSegment, repr);
		}
		subBreak = prev;
	}

	// Splitting up a long run from prev to nextBreak in lots of approximately lengthEachSubdivision.
	const int startSegment = subBreak;
	const int remaining = nextBreak - startSegment;
	int lengthSegment = remaining;
	if (lengthSegment > lengthEachSubdivision) {
		lengthSegment = static_cast<int>(pdoc->SafeSegment(std::string_view(&ll->chars[startSegment], lengthEachSubdivision)));
	}
	if (lengthSegment < remaining) {
		subBreak += lengthSegment;
	} else {
		subBreak = -1;
	}
	return TextSegment(startSegment, lengthSegment);
}

bool BreakFinder::More() const noexcept {
	if (clippedSegments)
		return !clippedSegments->empty();
	return (subBreak >= 0) || (nextBreak < lineRange.Last());
}

// If next byte is a low-ASCII control character with representation, set its width to the cached
// value and return true so no segment is added to the vector.
bool BreakFinder::SetNextSingleByteWidth(const SingleByteWidths &singles) noexcept {
	const XWidth widthChar = singles[static_cast<unsigned char>(ll->chars[nextBreak])];
	if ((subBreak < 0) && (widthChar > 0)) {
		ll->SetValue(nextBreak, widthChar);
		nextBreak++;
		return true;
	}
	return false;
}

class PositionCacheEntry {
	uint16_t styleNumber = 0;
	uint16_t len = 0;
	uint16_t clock = 0;
	bool unicode = false;
	std::unique_ptr<XYPOSITION[]> positions;
public:
	PositionCacheEntry() noexcept;
	// Copy constructor not currently used, but needed for being element in std::vector.
	PositionCacheEntry(const PositionCacheEntry &);
	PositionCacheEntry(PositionCacheEntry &&) noexcept = default;
	// Deleted so PositionCacheEntry objects can not be assigned.
	void operator=(const PositionCacheEntry &) = delete;
	void operator=(PositionCacheEntry &&) = delete;
	~PositionCacheEntry();
	void Set(unsigned int styleNumber_, bool unicode_, std::string_view sv, const XYPOSITION *positions_, uint16_t clock_);
	void Clear() noexcept;
	bool Retrieve(unsigned int styleNumber_, bool unicode_, std::string_view sv, XYPOSITION *positions_) const noexcept;
	static size_t Hash(unsigned int styleNumber_, bool unicode_, std::string_view sv) noexcept;
	[[nodiscard]] bool NewerThan(const PositionCacheEntry &other) const noexcept;
	void ResetClock() noexcept;
};

class PositionCache : public IPositionCache {
	std::vector<PositionCacheEntry> pces{ positionCacheDefaultSize };
	std::mutex mutex;
	uint16_t clock = 1;
	bool allClear = true;
public:
	PositionCache();
	// Deleted so PositionCache objects can not be copied.
	PositionCache(const PositionCache &) = delete;
	PositionCache(PositionCache &&) = delete;
	void operator=(const PositionCache &) = delete;
	void operator=(PositionCache &&) = delete;
	~PositionCache() override = default;

	void Clear() noexcept override;
	void SetSize(size_t size_) override;
	[[nodiscard]] size_t GetSize() const noexcept override;
	void MeasureWidths(Surface *surface, const ViewStyle &vstyle, unsigned int styleNumber,
		bool unicode, std::string_view sv, XYPOSITION *positions, bool needsLocking) override;
};

PositionCacheEntry::PositionCacheEntry() noexcept = default;

// Copy constructor not currently used, but needed for being element in std::vector.
PositionCacheEntry::PositionCacheEntry(const PositionCacheEntry &other) :
	styleNumber(other.styleNumber), len(other.len), clock(other.clock), unicode(other.unicode) {
	if (other.positions) {
		const size_t lenData = len + (len / sizeof(XYPOSITION)) + 1;
		positions = std::make_unique<XYPOSITION[]>(lenData);
		memcpy(positions.get(), other.positions.get(), lenData * sizeof(XYPOSITION));
	}
}

void PositionCacheEntry::Set(unsigned int styleNumber_, bool unicode_, std::string_view sv,
	const XYPOSITION *positions_, uint16_t clock_) {
	Clear();
	styleNumber = static_cast<uint16_t>(styleNumber_);
	len = static_cast<uint16_t>(sv.length());
	clock = clock_;
	unicode = unicode_;
	if (sv.data() && positions_) {
		positions = std::make_unique<XYPOSITION[]>(len + (len / sizeof(XYPOSITION)) + 1);
		for (unsigned int i=0; i<len; i++) {
			positions[i] = positions_[i];
		}
		memcpy(&positions[len], sv.data(), sv.length());
	}
}

PositionCacheEntry::~PositionCacheEntry() {
	Clear();
}

void PositionCacheEntry::Clear() noexcept {
	positions.reset();
	styleNumber = 0;
	len = 0;
	clock = 0;
}

bool PositionCacheEntry::Retrieve(unsigned int styleNumber_, bool unicode_, std::string_view sv, XYPOSITION *positions_) const noexcept {
	if ((styleNumber == styleNumber_) && (unicode == unicode_) && (len == sv.length()) &&
		(memcmp(&positions[len], sv.data(), sv.length())== 0)) {
		for (unsigned int i=0; i<len; i++) {
			positions_[i] = positions[i];
		}
		return true;
	}
	return false;
}

size_t PositionCacheEntry::Hash(unsigned int styleNumber_, bool unicode_, std::string_view sv) noexcept {
	const size_t h1 = std::hash<std::string_view>{}(sv);
	const size_t h2 = std::hash<unsigned int>{}(styleNumber_);
	return h1 ^ (h2 << 1) ^ static_cast<size_t>(unicode_);
}

bool PositionCacheEntry::NewerThan(const PositionCacheEntry &other) const noexcept {
	return clock > other.clock;
}

void PositionCacheEntry::ResetClock() noexcept {
	if (clock > 0) {
		clock = 1;
	}
}

PositionCache::PositionCache() = default;

size_t CaretSegmentCache::RestorePrefix(unsigned char style, std::string_view text, XWidth *widths,
	std::vector<TextSegment> &segments) const {
	if (!prefix || style != prefix->style)
		return 0;

	const DensePrefix &saved = *prefix;
	const size_t limit = std::min(text.size(), saved.length);
	size_t matched = 0;
	while (matched + window <= limit &&
		std::memcmp(saved.bytes.get() + matched, text.data() + matched, window) == 0)
		matched += window;

	// Recompute the boundary window: a break depends on the entire lookahead.
	size_t offset = 0;
	// A short common prefix must not reserve the entire previous line.
	if (matched > window && matched + window > saved.length)
		segments.reserve(saved.segments + 16);
	for (size_t i = 0; i < saved.segments && offset + window < matched; ++i) {
		segments.emplace_back(static_cast<int>(offset), saved.breaks[i]);
		offset += saved.breaks[i];
	}
	if (saved.raw) {
		std::copy_n(saved.raw.get(), offset, widths);
	} else {
		for (size_t i = 0; i < offset; ++i)
			widths[i] = saved.values[saved.codes[i]];
	}
	return offset;
}

void CaretSegmentCache::StorePrefix(unsigned char style, std::string_view text, const XWidth *widths,
	const std::vector<TextSegment> &segments, size_t restoredBytes) noexcept {
	if (count) {
		pages = {};
		count = 0;
	}
	const size_t length = std::min(text.size(), maxBytes);
	// Retry packing after a style change or a large truncation, not on
	// each keystroke of an inherently high-entropy line.
	if (!prefix || prefix->capacity < length ||
		(prefix->raw && (prefix->style != style || length <= prefix->length / 2))) {
		prefix.reset();
		prefix.reset(new (std::nothrow) DensePrefix);
		if (!prefix) return;
		const size_t capacity = (length + blockSize - 1) / blockSize * blockSize;
		prefix->capacity = capacity;
		prefix->bytes.reset(new (std::nothrow) char[capacity]);
		prefix->codes.reset(new (std::nothrow) unsigned char[capacity]);
		if (!prefix->bytes || !prefix->codes) {
			prefix.reset();
			return;
		}
		restoredBytes = 0;
	}
	DensePrefix &saved = *prefix;
	// Only the unchanged range verified by RestorePrefix may be skipped.
	if (saved.style != style || restoredBytes > std::min(saved.length, length))
		restoredBytes = 0;
	saved.style = style;
	saved.length = length;
	std::memcpy(saved.bytes.get() + restoredBytes, text.data() + restoredBytes, length - restoredBytes);
	// Do not retain or reserve breaks beyond the cached byte prefix.
	saved.segments = std::min(maxBreaks, segments.size());
	if (text.size() > length) {
		const auto stop = std::upper_bound(segments.begin(), segments.begin() + saved.segments, length,
			[](size_t limit, const TextSegment &segment) { return limit < static_cast<size_t>(segment.end()); });
		saved.segments = static_cast<size_t>(stop - segments.begin());
	}
	for (size_t i = 0; i < saved.segments; ++i)
		saved.breaks[i] = static_cast<unsigned char>(segments[i].length);

	if (saved.raw) {
		std::copy(widths + restoredBytes, widths + length, saved.raw.get() + restoredBytes);
		return;
	}
	// A byte predicts a likely slot, never its width. Different clusters
	// and shaping contexts can assign different advances to the same byte.
	std::array<unsigned char, 256> hints{};
	if (!restoredBytes) saved.used = 0;
	// Bound palette searches on highly variable advances.
	size_t budget = 4 * length;
	for (size_t i = restoredBytes; i < length; ++i) {
		auto &code = hints[static_cast<unsigned char>(text[i])];
		if (!saved.used || saved.values[code] != widths[i]) {
			size_t slot = 0;
			while (budget && slot < saved.used && saved.values[slot] != widths[i]) {
				--budget;
				++slot;
			}
			if (!budget || slot == saved.values.size()) {
				// Entries from a deleted tail can exhaust the palette even
				// when the current line still fits. Retry once from scratch;
				// a full encode has restoredBytes == 0 and the same work cap.
				if (restoredBytes && slot == saved.values.size()) {
					StorePrefix(style, text, widths, segments, 0);
					return;
				}
				// Never round or drop an advance. Bound memory even on fallback.
				saved.codes.reset();
				saved.raw.reset(new (std::nothrow) XWidth[saved.capacity]);
				if (!saved.raw) {
					prefix.reset();
					return;
				}
				std::copy_n(widths, length, saved.raw.get());
				return;
			}
			if (slot == saved.used)
				saved.values[saved.used++] = widths[i];
			code = static_cast<unsigned char>(slot);
		}
		saved.codes[i] = code;
	}
}

void CaretSegmentCache::Prepare(size_t segments) noexcept {
	prefix.reset();
	// Bound each view to at most 8 MiB. Allocation failure leaves the
	// uncached suffix on the ordinary measurement path.
	while (count < segments && count < pageSize * maxPages) {
		auto page = std::unique_ptr<Entry[]>(new (std::nothrow) Entry[pageSize]);
		if (!page) break;
		pages[count / pageSize] = std::move(page);
		count += pageSize;
	}
}

bool CaretSegmentCache::Retrieve(size_t index, unsigned char style, std::string_view text, XWidth *widths) const noexcept {
	if (index >= count || text.empty()) return false;
	const auto &entry = pages[index / pageSize][index % pageSize];
	if (entry.length != text.size() || entry.style != style ||
		std::memcmp(entry.bytes.data(), text.data(), text.size()) != 0) return false;
	std::copy_n(entry.widths.data(), text.size(), widths);
	return true;
}

void CaretSegmentCache::Store(size_t index, unsigned char style, std::string_view text, const XWidth *widths) noexcept {
	if (index >= count || text.size() > window || text.empty()) return;
	auto &entry = pages[index / pageSize][index % pageSize];
	entry.length = static_cast<unsigned char>(text.size());
	entry.style = style;
	std::memcpy(entry.bytes.data(), text.data(), text.size());
	std::copy_n(widths, text.size(), entry.widths.data());
}

void PositionCache::Clear() noexcept {
	ClearLongLineCaches();
	if (!allClear) {
		for (PositionCacheEntry &pce : pces) {
			pce.Clear();
		}
	}
	clock = 1;
	allClear = true;
}

void PositionCache::SetSize(size_t size_) {
	Clear();
	pces.resize(size_);
}

size_t PositionCache::GetSize() const noexcept {
	return pces.size();
}

void PositionCache::MeasureWidths(Surface *surface, const ViewStyle &vstyle, unsigned int styleNumber,
	bool unicode, std::string_view sv, XYPOSITION *positions, bool needsLocking) {
	const Style &style = vstyle.styles[styleNumber];
	if (style.monospaceASCII) {
		if (AllGraphicASCII(sv)) {
			const XYPOSITION monospaceCharacterWidth = style.monospaceCharacterWidth;
			for (size_t i = 0; i < sv.length(); i++) {
				positions[i] = monospaceCharacterWidth * static_cast<XYPOSITION>(i+1);
			}
			return;
		}
	}

	size_t probe = pces.size();	// Out of bounds
	if ((!pces.empty()) && (sv.length() < longSegmentStart)) {
		// Only store short strings in the cache so it doesn't churn with
		// long comments with only a single comment.

		// Two way associative: try two probe positions.
		const size_t hashValue = PositionCacheEntry::Hash(styleNumber, unicode, sv);
		probe = hashValue % pces.size();
		std::unique_lock<std::mutex> guard(mutex, std::defer_lock);
		if (needsLocking) {
			guard.lock();
		}
		if (pces[probe].Retrieve(styleNumber, unicode, sv, positions)) {
			return;
		}
		const size_t probe2 = (hashValue * 37) % pces.size();
		if (pces[probe2].Retrieve(styleNumber, unicode, sv, positions)) {
			return;
		}
		// Not found. Choose the oldest of the two slots to replace
		if (pces[probe].NewerThan(pces[probe2])) {
			probe = probe2;
		}
	}

	const Font *fontStyle = style.font.get();
	if (unicode) {
		surface->MeasureWidthsUTF8(fontStyle, sv, positions);
	} else {
		surface->MeasureWidths(fontStyle, sv, positions);
	}
	if (probe < pces.size()) {
		// Store into cache
		std::unique_lock<std::mutex> guard(mutex, std::defer_lock);
		if (needsLocking) {
			guard.lock();
		}
		clock++;
		constexpr uint16_t clockMax = 60'000;
		if (clock > clockMax) {
			// Since there are only 16 bits for the clock, wrap it round and
			// reset all cache entries so none get stuck with a high clock.
			for (PositionCacheEntry &pce : pces) {
				pce.ResetClock();
			}
			clock = 2;
		}
		allClear = false;
		pces[probe].Set(styleNumber, unicode, sv, positions, clock);
	}
}

std::unique_ptr<IPositionCache> Scintilla::Internal::CreatePositionCache() {
	return std::make_unique<PositionCache>();
}
