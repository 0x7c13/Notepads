// Scintilla source code edit control
/** @file EditView.cxx
 ** Defines the appearance of the main text area of the editor window.
 **/
// Copyright 1998-2014 by Neil Hodgson <neilh@scintilla.org>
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
#include <limits>

#include <stdexcept>
#include <utility>
#include <string>
#include <string_view>
#include <vector>
#include <array>
#include <map>
#include <set>
#include <forward_list>
#include <optional>
#include <algorithm>
#include <iterator>
#include <memory>
#include <new>
#include <chrono>
#include <atomic>
#include <thread>
#include <future>

#include "ScintillaTypes.h"
#include "ScintillaMessages.h"
#include "ScintillaStructures.h"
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
#include "PerLine.h"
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
#include "Selection.h"
#include "PositionCache.h"
#include "EditModel.h"
#include "MarginView.h"
#include "EditView.h"
#include "ElapsedPeriod.h"
#include "ParagraphLayout.h"
#include "RunThreads.h"

#ifdef _WIN32
#include "../../WinUIEditor/RegexText.h"
#endif
#include "../winui/NativeUiTrace.h"

using namespace Scintilla;
using namespace Scintilla::Internal;

PrintParameters::PrintParameters() noexcept {
	magnification = 0;
	colourMode = PrintOption::Normal;
	wrapState = Wrap::Word;
}

namespace {

int WidthStyledText(Surface *surface, const ViewStyle &vs, int styleOffset,
	const char *text, const unsigned char *styles, size_t len) {
	int width = 0;
	size_t start = 0;
	while (start < len) {
		const unsigned char style = styles[start];
		size_t endSegment = start;
		while ((endSegment + 1 < len) && (styles[endSegment + 1] == style))
			endSegment++;
		const Font *fontText = vs.styles[style + styleOffset].font.get();
		const std::string_view sv(text + start, endSegment - start + 1);
		width += static_cast<int>(surface->WidthText(fontText, sv));
		start = endSegment + 1;
	}
	return width;
}

}

namespace Scintilla::Internal {

bool ValidStyledText(const ViewStyle &vs, size_t styleOffset, const StyledText &st) noexcept {
	if (st.multipleStyles) {
		for (size_t iStyle = 0; iStyle<st.length; iStyle++) {
			if (!vs.ValidStyle(styleOffset + st.styles[iStyle]))
				return false;
		}
	} else {
		if (!vs.ValidStyle(styleOffset + st.style))
			return false;
	}
	return true;
}

int WidestLineWidth(Surface *surface, const ViewStyle &vs, int styleOffset, const StyledText &st) {
	int widthMax = 0;
	size_t start = 0;
	while (start < st.length) {
		const size_t lenLine = st.LineLength(start);
		int widthSubLine;
		if (st.multipleStyles) {
			widthSubLine = WidthStyledText(surface, vs, styleOffset, st.text + start, st.styles + start, lenLine);
		} else {
			const Font *fontText = vs.styles[styleOffset + st.style].font.get();
			const std::string_view text(st.text + start, lenLine);
			widthSubLine = static_cast<int>(surface->WidthText(fontText, text));
		}
		widthMax = std::max(widthMax, widthSubLine);
		start += lenLine + 1;
	}
	return widthMax;
}

void DrawTextNoClipPhase(Surface *surface, PRectangle rc, const Style &style, XYPOSITION ybase,
	std::string_view text, DrawPhase phase) {
	const Font *fontText = style.font.get();
	if (FlagSet(phase, DrawPhase::back)) {
		if (FlagSet(phase, DrawPhase::text)) {
			// Drawing both
			surface->DrawTextNoClip(rc, fontText, ybase, text,
				style.fore, style.back);
		} else {
			surface->FillRectangleAligned(rc, Fill(style.back));
		}
	} else if (FlagSet(phase, DrawPhase::text)) {
		surface->DrawTextTransparent(rc, fontText, ybase, text, style.fore);
	}
}

void DrawStyledText(Surface *surface, const ViewStyle &vs, int styleOffset, PRectangle rcText,
	const StyledText &st, size_t start, size_t length, DrawPhase phase) {

	if (st.multipleStyles) {
		int x = static_cast<int>(rcText.left);
		size_t i = 0;
		while (i < length) {
			size_t end = i;
			size_t style = st.styles[i + start];
			while (end < length - 1 && st.styles[start + end + 1] == style)
				end++;
			style += styleOffset;
			const Font *fontText = vs.styles[style].font.get();
			const std::string_view text(st.text + start + i, end - i + 1);
			const int width = static_cast<int>(surface->WidthText(fontText, text));
			PRectangle rcSegment = rcText;
			rcSegment.left = static_cast<XYPOSITION>(x);
			rcSegment.right = static_cast<XYPOSITION>(x + width + 1);
			DrawTextNoClipPhase(surface, rcSegment, vs.styles[style],
				rcText.top + vs.maxAscent, text, phase);
			x += width;
			i = end + 1;
		}
	} else {
		const size_t style = st.style + styleOffset;
		DrawTextNoClipPhase(surface, rcText, vs.styles[style],
			rcText.top + vs.maxAscent,
			std::string_view(st.text + start, length), phase);
	}
}

}

EditView::EditView() {
	tabWidthMinimumPixels = 2; // needed for calculating tab stops for fractional proportional fonts
	drawOverstrikeCaret = true;
	bufferedDraw = true;
	phasesDraw = PhasesDraw::Two;
	lineWidthMaxSeen = 0;
	additionalCaretsBlink = true;
	additionalCaretsVisible = true;
	imeCaretBlockOverride = false;
	llc.SetLevel(LineCache::Caret);
	posCache = CreatePositionCache();
	posCache->SetSize(positionCacheDefaultSize);
	maxLayoutThreads = 1;
	tabArrowHeight = 4;
	customDrawTabArrow = nullptr;
	customDrawWrapMarker = nullptr;
}

EditView::~EditView() = default;

bool EditView::SetTwoPhaseDraw(bool twoPhaseDraw) noexcept {
	const PhasesDraw phasesDrawNew = twoPhaseDraw ? PhasesDraw::Two : PhasesDraw::One;
	const bool redraw = phasesDraw != phasesDrawNew;
	phasesDraw = phasesDrawNew;
	return redraw;
}

bool EditView::SetPhasesDraw(int phases) noexcept {
	const PhasesDraw phasesDrawNew = static_cast<PhasesDraw>(phases);
	const bool redraw = phasesDraw != phasesDrawNew;
	phasesDraw = phasesDrawNew;
	return redraw;
}

bool EditView::LinesOverlap() const noexcept {
	return phasesDraw == PhasesDraw::Multiple;
}

void EditView::SetLayoutThreads(unsigned int threads) noexcept {
	maxLayoutThreads = std::clamp(threads, 1U, std::thread::hardware_concurrency());
}

unsigned int EditView::GetLayoutThreads() const noexcept {
	return maxLayoutThreads;
}

void EditView::ClearAllTabstops() noexcept {
	ldTabstops.reset();
}

XYPOSITION EditView::NextTabstopPos(Sci::Line line, XYPOSITION x, XYPOSITION tabWidth) const noexcept {
	const int next = GetNextTabstop(line, static_cast<int>(x + tabWidthMinimumPixels));
	if (next > 0)
		return static_cast<XYPOSITION>(next);
	return (static_cast<int>((x + tabWidthMinimumPixels) / tabWidth) + 1) * tabWidth;
}

bool EditView::ClearTabstops(Sci::Line line) noexcept {
	return ldTabstops && ldTabstops->ClearTabstops(line);
}

bool EditView::AddTabstop(Sci::Line line, int x) {
	if (!ldTabstops) {
		ldTabstops = std::make_unique<LineTabstops>();
	}
	return ldTabstops && ldTabstops->AddTabstop(line, x);
}

int EditView::GetNextTabstop(Sci::Line line, int x) const noexcept {
	if (ldTabstops) {
		return ldTabstops->GetNextTabstop(line, x);
	}
	return 0;
}

void EditView::LinesAddedOrRemoved(Sci::Line lineOfPos, Sci::Line linesAdded) {
	if (ldTabstops) {
		if (linesAdded > 0) {
			for (Sci::Line line = lineOfPos; line < lineOfPos + linesAdded; line++) {
				ldTabstops->InsertLine(line);
			}
		} else {
			for (Sci::Line line = (lineOfPos + -linesAdded) - 1; line >= lineOfPos; line--) {
				ldTabstops->RemoveLine(line);
			}
		}
	}
}

void EditView::DropGraphics() noexcept {
	pixmapLine.reset();
	pixmapIndentGuide.reset();
	pixmapIndentGuideHighlight.reset();
	pixmapDiffGap.reset();
	InvalidateSingles();
}

void EditView::DrawDisplayGap(Surface *surfaceWindow, Surface *surface, PRectangle rcGap,
	ColourRGBA back, ColourRGBA gap, ColourRGBA hatch) {
	const int dpi = surfaceWindow->LogPixelsY();
	if (!pixmapDiffGap || back != diffGapBack || gap != diffGapColour || hatch != diffGapHatch || dpi != diffGapDpi) {
		// One small repeating tile, independent of document or viewport size.
		constexpr int spacing = 8;
		auto tile = surfaceWindow->AllocatePixMap(spacing, spacing);
		if (tile && tile->Initialised()) {
			const PRectangle rcTile = PRectangle::FromInts(0, 0, spacing, spacing);
			tile->FillRectangleAligned(rcTile, ColourRGBA(0));
			tile->FillRectangleAligned(rcTile, back);
			if (gap.GetAlpha()) tile->FillRectangleAligned(rcTile, gap);
			for (int offset = -spacing; offset <= spacing; offset += spacing) {
				tile->LineDraw(Point::FromInts(offset - 1, -1), Point::FromInts(offset + spacing + 1, spacing + 1), Stroke(hatch));
			}
			tile->FlushDrawing();
			pixmapDiffGap = std::move(tile);
			diffGapBack = back;
			diffGapColour = gap;
			diffGapHatch = hatch;
			diffGapDpi = dpi;
		} else {
			pixmapDiffGap.reset();
		}
	}
	if (pixmapDiffGap) {
		surface->FillRectangle(rcGap, *pixmapDiffGap);
	} else {
		surface->FillRectangleAligned(rcGap, back);
		if (gap.GetAlpha()) surface->FillRectangleAligned(rcGap, gap);
	}
}

void EditView::RefreshPixMaps(Surface *surfaceWindow, const ViewStyle &vsDraw) {
	if (!(pixmapIndentGuide && pixmapIndentGuideHighlight)) {
		// 1 extra pixel in height so can handle odd/even positions and so produce a continuous line
		pixmapIndentGuide = surfaceWindow->AllocatePixMap(1, vsDraw.lineHeight + 1);
		pixmapIndentGuideHighlight = surfaceWindow->AllocatePixMap(1, vsDraw.lineHeight + 1);
		const PRectangle rcIG = PRectangle::FromInts(0, 0, 1, vsDraw.lineHeight);
		pixmapIndentGuide->FillRectangle(rcIG, vsDraw.styles[StyleIndentGuide].back);
		pixmapIndentGuideHighlight->FillRectangle(rcIG, vsDraw.styles[StyleBraceLight].back);
		for (int stripe = 1; stripe < vsDraw.lineHeight + 1; stripe += 2) {
			const PRectangle rcPixel = PRectangle::FromInts(0, stripe, 1, stripe + 1);
			pixmapIndentGuide->FillRectangle(rcPixel, vsDraw.styles[StyleIndentGuide].fore);
			pixmapIndentGuideHighlight->FillRectangle(rcPixel, vsDraw.styles[StyleBraceLight].fore);
		}
		pixmapIndentGuide->FlushDrawing();
		pixmapIndentGuideHighlight->FlushDrawing();
	}
}

void EditView::InvalidateSingles() noexcept {
	singlesState = SinglesState::invalid;
}

void EditView::CalculateSingles(const EditModel &model, Surface *surface, const ViewStyle &vstyle) {
	if (singlesState != SinglesState::invalid)
		return;

	std::fill_n(singles, std::size(singles), 0.0f);

	// Check that there are no problems such as some invisible styles since that would be zero width.
	// May be more cases that invalidate the use of a simple lookup.
	for (const Style &style : vstyle.styles) {
		if (!style.visible) {
			singlesState = SinglesState::impossible;
			return;
		}
	}

	std::array<XYPOSITION, Representation::maxLength + 1> repWidth{};
	// Just the low control characters except tab for now but may want to include tab and del
	for (char ch = 0; ch < ' '; ch++) {
		// Let BreakFinder retain ownership of a combined CRLF representation.
		if (ch != '\t' && (ch != '\r' || !model.reprs->ContainsCrLf())) {
			const Representation *repr = model.reprs->GetRepresentation(std::string_view(&ch, 1));
			if (!repr || repr->stringRep.empty())
				continue;
			XWidth representationWidth = static_cast<XWidth>(vstyle.controlCharWidth);
			if (representationWidth <= 0.0f) {
				posCache->MeasureWidths(surface, vstyle, StyleControlChar, true, repr->stringRep,
					repWidth.data(), false);
				representationWidth = static_cast<XWidth>(repWidth[repr->stringRep.length() - 1]);
				if (FlagSet(repr->appearance, RepresentationAppearance::Blob)) {
					representationWidth += static_cast<XWidth>(vstyle.ctrlCharPadding);
				}
			}
			const unsigned char uch = ch;
			singles[uch] = representationWidth;
		}
	}

	singlesState = SinglesState::valid;
}

void EditView::SetVisibleLayoutRetention(bool enabled) noexcept {
	retainVisibleLayouts = enabled;
	if (!enabled) {
		CancelLeadingLayouts();
		llc.ClearVisibleLines();
		posCache->ClearLongLineCaches();
		repaintLeadingLayouts = false;
	}
}

void EditView::NoteVerticalScroll() noexcept {
	// Defer only work that has not yet started. The existing layout timer
	// stays alive while a preview is visible and resumes after the last move.
	const auto now = std::chrono::steady_clock::now();
	if (now - lastScroll < std::chrono::milliseconds(48))
		deferFullUntil = now + std::chrono::milliseconds(48);
	lastScroll = now;
}

void EditView::RememberPrefix(const LineLayout::LeadingLayout &pending) noexcept {
	// Cap retained character/style/position arrays at about 3 MiB per view.
	// Wide or deeply panned worker previews can be considerably larger.
	const auto &preview = pending.preview;
	if (!preview || preview->maxLineLength > 1024) return;
	if (!prefixes) {
		prefixes.reset(new (std::nothrow) CachedPrefix[prefixSlots]);
		if (!prefixes) return;
	}
	prefixes[static_cast<size_t>(preview->LineNumber()) % prefixSlots] =
		{preview, pending.generation, pending.styleClock, pending.sourceStart, pending.sourceLength, pending.style};
}

void EditView::CancelPendingLeadingLayouts() noexcept {
	// A modification outside the viewport may otherwise leave deferred pixels
	// and provisional widths without any paint that can restart their jobs.
	repaintLeadingLayouts |= llc.HasDiscardedLeadingLayouts() || !completedLeadingLines.empty();
	++backgroundLayoutGeneration;
	prefixes.reset();
	lastScroll = deferFullUntil = {};
	completedLeadingLines.clear();
	// A group of edits may send thousands of notifications between paints.
	// Only a new preview can repopulate the rows cleared by the first one.
	if (!mayHaveLeadingLayouts) return;
	mayHaveLeadingLayouts = false;
	for (const auto &entry : llc.VisibleLayouts()) {
		if (entry.second && entry.second->leadingLayout) {
			repaintLeadingLayouts = true;
			entry.second->Invalidate(LineLayout::ValidLevel::invalid);
		}
	}
}

void EditView::CancelLeadingLayouts() noexcept {
	CancelPendingLeadingLayouts();
	llc.Invalidate(LineLayout::ValidLevel::invalid);
	if (backgroundLineService) backgroundLineService->ClearCache();
}

void EditView::UpdateVisibleLineLayouts(const EditModel &model, int lineHeight, PRectangle viewport) {
	if (!retainVisibleLayouts || llc.GetLevel() != LineCache::Page)
		return;
	visibleLayoutLines.clear();
	const auto [first, end] = model.VisibleDisplayRows(viewport, lineHeight);
	for (Sci::Line row = first; row < end; ++row) {
		if (model.pcs->IsDisplayGap(row))
			continue;
		const Sci::Line line = model.pcs->DocFromDisplay(row);
		if (visibleLayoutLines.empty() || visibleLayoutLines.back() != line)
			visibleLayoutLines.push_back(line);
	}
	llc.SetVisibleLines(visibleLayoutLines);
}

namespace {

constexpr Sci::Position minimumBackgroundLineBytes = 64 * 1024;
constexpr Sci::Position minimumUnstyledLineBytes = 8 * 1024;

bool BackgroundLineCandidate(const EditModel &model, Sci::Position length) noexcept {
	return length >= minimumBackgroundLineBytes ||
		(length >= minimumUnstyledLineBytes && !model.pdoc->HasStyleStorage());
}

// Medium TSV rows used to paint synchronously. A tab always disqualifies
// a plain preview, so don't defer the row just to have a worker reject it.
// Search both sides of the edit gap without flattening or allocating.
bool ContainsTab(SplitView source, size_t start, size_t end) noexcept {
	const size_t split = std::clamp(source.length1, start, end);
	return (start < split && std::memchr(source.segment1 + start, '\t', split - start)) ||
		(split < end && std::memchr(source.segment2 + split, '\t', end - split));
}

}

std::shared_ptr<LineLayout> EditView::RetrieveLineLayout(Sci::Line lineNumber, const EditModel &model, bool forPaint) {
	const Sci::Position posLineStart = model.pdoc->LineStart(lineNumber);
	const Sci::Position posLineEnd = model.pdoc->LineStart(lineNumber + 1);
	PLATFORM_ASSERT(posLineEnd >= posLineStart);
	const Sci::Line lineCaret = model.pdoc->SciLineFromPosition(model.sel.MainCaret());
	return llc.Retrieve(lineNumber, lineCaret,
		static_cast<int>(posLineEnd - posLineStart), model.pdoc->GetStyleClock(),
		model.LinesOnScreen() + 1, model.pdoc->LinesTotal(),
		forPaint && enableBackgroundLayout && retainVisibleLayouts && BackgroundLineCandidate(model, posLineEnd - posLineStart) &&
			model.wrapWidth == LineLayout::wrapWidthInfinite && !model.BidirectionalR2L() && model.pdoc->dbcsCodePage == CpUtf8);
}

namespace {

constexpr XYPOSITION epsilon = 0.0001f;	// A small nudge to avoid floating point precision issues

/**
* Return the chDoc argument with case transformed as indicated by the caseForce argument.
* chPrevious is needed for camel casing.
* This only affects ASCII characters and is provided for languages with case-insensitive
* ASCII keywords where the user wishes to view keywords in a preferred case.
*/
inline char CaseForce(Style::CaseForce caseForce, char chDoc, char chPrevious) noexcept {
	switch (caseForce) {
	case Style::CaseForce::mixed:
		return chDoc;
	case Style::CaseForce::lower:
		return MakeLowerCase(chDoc);
	case Style::CaseForce::upper:
		return MakeUpperCase(chDoc);
	case Style::CaseForce::camel:
	default:	// default should not occur, included to avoid warnings
		if (IsUpperOrLowerCase(chDoc) && !IsUpperOrLowerCase(chPrevious)) {
			return MakeUpperCase(chDoc);
		} else {
			return MakeLowerCase(chDoc);
		}
	}
}

void RevalidateLineLayout(const EditModel &model, const ViewStyle &vs, LineLayout &layout, int width,
	Surface *surface, IPositionCache *cache) {
	if (layout.StorageDeferred()) {
		layout.validity = LineLayout::ValidLevel::invalid;
		return;
	}
	if (layout.validity != LineLayout::ValidLevel::checkTextAndStyle)
		return;
	NOTEPADS_EDITOR_TRACE(revalidateTrace, LayoutRevalidate);
	const auto line = layout.LineNumber();
	const auto start = model.pdoc->LineStart(line);
	const auto end = std::min(model.pdoc->LineStart(line + 1), start + layout.maxLineLength);
	const auto length = (vs.viewEOL ? end : model.pdoc->LineEnd(line)) - start;
	bool allSame = length == layout.numCharsInLine;
	if (allSame && !vs.someStylesForceCase) {
		const std::string_view text(layout.chars.get(), static_cast<size_t>(length));
		constexpr size_t tailSize = 1024;
		const bool checkTail = cache && width == LineLayout::wrapWidthInfinite && layout.widthLine == width &&
			length >= 64 * 1024 && layout.HasUniformPlainSegments() && layout.numCharsBeforeEOL == length && !vs.viewEOL &&
			!layout.requiresParagraph && !layout.paragraph && !model.BidirectionalR2L() &&
			model.pdoc->dbcsCodePage == CpUtf8 && vs.edgeState != EdgeVisualStyle::Background;
		const size_t prefix = checkTail ? text.size() - tailSize : text.size();
		allSame = model.pdoc->MatchesTextAndStyle(start, text.substr(0, prefix), layout.styles.get());
		if (allSame && checkTail) {
			std::array<char, tailSize> buffer;
			const auto offset = start + static_cast<Sci::Position>(prefix);
			model.pdoc->GetCharRange(buffer.data(), offset, tailSize);
			const std::string_view tail(buffer.data(), tailSize);
			allSame = model.pdoc->MatchesTextAndStyle(offset, tail, layout.styles.get() + prefix);
			if (allSame && text.substr(prefix) != tail)
				allSame = std::none_of(tail.begin(), tail.end(), [&](unsigned char ch) { return model.reprs->MayContain(ch); }) &&
					layout.TryUpdatePlainTail(tail, *cache, surface, vs);
		}
	} else if (allSame) {
		char previous = 0;
		for (Sci::Position offset = 0; allSame && offset < length; ++offset) {
			const auto position = start + offset;
			const char ch = model.pdoc->CharAt(position);
			const int style = model.pdoc->StyleIndexAt(position);
			allSame = layout.styles[offset] == style &&
				layout.chars[offset] == CaseForce(vs.styles[style].caseForce, ch, previous);
			previous = ch;
		}
	}
	if (allSame) {
		const int lastStyle = end > start ? model.pdoc->StyleIndexAt(end - 1) : 0;
		allSame = layout.styles[length] == lastStyle;
	}
	if (allSame)
		layout.validity = layout.widthLine == width ? LineLayout::ValidLevel::lines : LineLayout::ValidLevel::positions;
	else
		layout.Invalidate(LineLayout::ValidLevel::invalid);
}

// A complete, single-style run can be subdivided directly. Prove this from
// the new snapshot, never from the length or font of the preceding layout.
bool PlainASCIIModel(const EditModel &model, const ViewStyle &vs, const LineLayout &layout, int length) noexcept {
	if (length < 64 * 1024 || model.pdoc->dbcsCodePage != CpUtf8 || model.BidirectionalR2L() ||
		!vs.styles[layout.styles[0]].visible)
		return false;
	for (unsigned char ch = ' '; ch <= '~'; ++ch) {
		if (model.reprs->MayContain(ch)) return false;
	}
	if (std::memcmp(layout.styles.get(), layout.styles.get() + 1, length - 1) != 0)
		return false;

	const auto text = layout.chars.get();
	int offset = 0;
	// Reject bytes outside [0x20, 0x7e]. The least significant offending
	// byte sets a high bit before any carry/borrow can affect later bytes.
	for (; offset <= length - 8; offset += 8) {
		uint64_t word;
		std::memcpy(&word, text + offset, sizeof(word));
		if ((word | (word - 0x2020202020202020ULL) | (word + 0x0101010101010101ULL)) & 0x8080808080808080ULL)
			return false;
	}
	for (; offset < length; ++offset) {
		if (text[offset] < ' ' || text[offset] > '~') return false;
	}
	return true;
}

bool PlainUtf8Text(const EditModel &model, std::string_view text, bool *nonASCII = nullptr) {
	for (size_t offset = 0; offset < text.size();) {
		const auto ch = static_cast<unsigned char>(text[offset]);
		if (ch < 0x20 || ch == 0x7f)
			return false;
		int count = 1;
		if (!UTF8IsAscii(ch)) {
			const int classified = UTF8Classify(text.data() + offset, text.size() - offset);
			if (classified & UTF8MaskInvalid)
				return false;
			count = classified & UTF8MaskWidth;
			if (nonASCII) *nonASCII = true;
		}
		if (model.reprs->MayContain(ch) && model.reprs->GetRepresentation(text.substr(offset, count)))
			return false;
		offset += count;
	}
	return true;
}

// Match BreakFinder's subdivision of one long run. Repeated windows must
// include the lookahead byte, even if the preceding segment ended earlier.
void SubdividePlainRun(std::vector<TextSegment> &segments, std::string_view text, size_t offset) {
	constexpr size_t window = BreakFinder::lengthEachSubdivision;
	// Without a word boundary SafeSegmentUtf8 leaves one byte for the next run.
	segments.reserve(text.size() / (window - 1) + 16);
	std::string_view previous;
	size_t count = 0;
	text.remove_prefix(offset);
	while (text.size() > window) {
		const auto next = text.substr(0, window);
		if (next != previous) {
			count = SafeSegmentUtf8(next);
			previous = next;
		}
		segments.emplace_back(static_cast<int>(offset), static_cast<int>(count));
		offset += count;
		text.remove_prefix(count);
	}
	segments.emplace_back(static_cast<int>(offset), static_cast<int>(text.size()));
}

void LayoutSegments(IPositionCache *pCache, CaretSegmentCache *retained,
	Surface *surface,
	const ViewStyle &vstyle,
	LineLayout *ll,
	const std::vector<TextSegment> &segments,
	std::atomic<uint32_t> &nextIndex,
	const bool textUnicode,
	const bool multiThreaded) {

	std::array<XYPOSITION, lengthStartSubdivision> positionsMeasured {};
	// Alternating UTF-8 subdivisions can repeatedly hash to the same slot.
	// Keep both candidates local to this worker. Their disjoint widths
	// remain valid until CalculatePositions runs after all workers join.
	struct Measurement {
		std::string_view text;
		const XWidth *widths;
		uint32_t key;
		unsigned int style;
	};
	constexpr unsigned int cacheBits = 3;
	std::array<std::array<Measurement, 2>, 1U << cacheBits> recent{};

	while (true) {
		const uint32_t i = nextIndex.fetch_add(1, std::memory_order_acq_rel);
		if (i >= segments.size()) {
			break;
		}
		const TextSegment &ts = segments[i];
		const unsigned int styleSegment = ll->styles[ts.start];
		XWidth *positions = ll->PositionsFor(ts.start);
		if (vstyle.styles[styleSegment].visible) {
			if (ts.representation) {
				XWidth representationWidth = 0.0;
				// Tab is a special case of representation, taking a variable amount of space
				// which will be filled in later.
				if (ll->chars[ts.start] != '\t' || vstyle.tabDrawMode == TabDrawMode::ControlChar) {
					representationWidth = static_cast<XWidth>(vstyle.controlCharWidth);
					if (representationWidth <= 0.0) {
						// An empty representation has no text width, but may still
						// have blob padding. There is no final measured byte to read.
						representationWidth = 0.0f;
						if (!ts.representation->stringRep.empty()) {
							// ts.representation->stringRep is UTF-8.
							pCache->MeasureWidths(surface, vstyle, StyleControlChar, true, ts.representation->stringRep,
								positionsMeasured.data(), multiThreaded);
							representationWidth = static_cast<XWidth>(positionsMeasured[ts.representation->stringRep.length() - 1]);
						}
						if (FlagSet(ts.representation->appearance, RepresentationAppearance::Blob)) {
							representationWidth += static_cast<XWidth>(vstyle.ctrlCharPadding);
						}
					}
				}
				positions[0] = representationWidth;
				std::fill(positions + 1, positions + ts.length, 0.0f);
			} else {
				assert(ts.length <= lengthStartSubdivision);
				const std::string_view text(&ll->chars[ts.start], ts.length);
				if (text.size() >= IPositionCache::longSegmentStart) {
					// Sample both ends to pick a bucket, never to prove a
					// match. Identical prefixes are common in generated text.
					uint32_t first, last;
					std::memcpy(&first, text.data(), sizeof(first));
					std::memcpy(&last, text.data() + text.size() - sizeof(last), sizeof(last));
					const uint32_t key = first ^ last ^ static_cast<uint32_t>(text.size());
					auto &[entry, older] = recent[(key * 0x9E3779B9U) >> (32 - cacheBits)];
					const auto matches = [&](const Measurement &m) noexcept {
						return m.key == key && m.style == styleSegment && m.text == text;
					};
					if (matches(entry)) {
						std::copy_n(entry.widths, text.size(), positions);
						continue;
					}
					if (matches(older)) {
						std::swap(entry, older);
						std::copy_n(entry.widths, text.size(), positions);
						continue;
					}
					older = entry;
					entry = {text, positions, key, styleSegment};
					if (retained && retained->Retrieve(i, ll->styles[ts.start], text, positions))
						continue;
				}
				pCache->MeasureTextSegment(surface, vstyle, styleSegment, textUnicode,
					text, positions, positionsMeasured.data(), multiThreaded, segments.size() == 1);
				if (retained && text.size() >= IPositionCache::longSegmentStart)
					retained->Store(i, ll->styles[ts.start], text, positions);
			}
		} else if (vstyle.styles[styleSegment].invisibleRepresentation[0]) {
			const std::string_view text = vstyle.styles[styleSegment].invisibleRepresentation;
			// invisibleRepresentation is UTF-8.
			pCache->MeasureWidths(surface, vstyle, styleSegment, true, text, positionsMeasured.data(), multiThreaded);
			const XWidth representationWidth = static_cast<XWidth>(positionsMeasured[text.length() - 1]);
			positions[0] = representationWidth;
			std::fill(positions + 1, positions + ts.length, 0.0f);
		}
	}
}

}

/**
* Fill in the LineLayout data for the given line.
* Copy the given @a line and its styles from the document into local arrays.
* Also determine the x position at which each character starts.
*/
bool EditView::StartLeadingLayout(const EditModel &model, Surface *surface, const ViewStyle &vs, LineLayout &layout) {
	NOTEPADS_EDITOR_TRACE(eligibilityTrace, LeadingEligibility);
	const auto line = layout.LineNumber();
	const auto start = model.pdoc->LineStart(line);
	const auto end = model.pdoc->LineEnd(line);
	const auto bytes = static_cast<int>(end - start);
	constexpr int minimumLongLineBytes = 64 * 1024;
	if (bytes < minimumLongLineBytes || bytes > layout.maxLineLength)
		return false;

	// A homogeneous run without representations has the same canonical
	// subdivision boundaries when measured incrementally or all at once.
	{
		NOTEPADS_EDITOR_TRACE(styleCopyTrace, StyleSnapshotCopy);
		model.pdoc->GetStyleRange(layout.styles.get(), start, bytes);
	}
	const unsigned char style = layout.styles[0];
	if (!vs.styles[style].visible || vs.styles[style].italic ||
		!std::all_of(layout.styles.get(), layout.styles.get() + bytes,
			[style](unsigned char value) { return value == style; }))
		return false;
	{
		NOTEPADS_EDITOR_TRACE(textCopyTrace, TextSnapshotCopy);
		model.pdoc->GetCharRange(layout.chars.get(), start, bytes);
	}
	const std::string_view text(layout.chars.get(), bytes);
	bool nonASCII = false;
	{
	NOTEPADS_EDITOR_TRACE(characterScanTrace, LeadingCharacterScan);
	if (!PlainUtf8Text(model, text, &nonASCII)) return false;
	}
	if (nonASCII && model.BidirectionalEnabled() && surface->NeedsParagraphLayout(text))
		return false;

	layout.ClearPositions();
	layout.ClearParagraph();
	layout.widthLine = LineLayout::wrapWidthInfinite;
	layout.numCharsInLine = layout.numCharsBeforeEOL = bytes;
	layout.chars[bytes] = 0;
	layout.styles[bytes] = static_cast<unsigned char>(model.pdoc->StyleIndexAt(model.pdoc->LineStart(line + 1) - 1));
	layout.lines = 1;
	layout.wrapIndent = 0;
	layout.edgeColumn = -1;
	layout.xHighlightGuide = 0;
	layout.requiresParagraph = false;
	layout.leadingLayout = std::make_unique<LineLayout::LeadingLayout>();
	mayHaveLeadingLayouts = true;
	layout.leadingLayout->generation = backgroundLayoutGeneration;
	layout.leadingLayout->styleClock = model.pdoc->GetStyleClock();
	layout.leadingLayout->sourceStart = start;
	layout.leadingLayout->sourceLength = bytes;
	return true;
}

void EditView::MeasureLeadingSegments(const EditModel &model, Surface *surface, const ViewStyle &vs, LineLayout &layout,
	int segmentLimit, XYPOSITION targetWidth, int minimumBytes) {
	NOTEPADS_EDITOR_TRACE(measureTrace, LeadingMeasure);
	auto &pending = *layout.leadingLayout;
	const std::string_view text(layout.chars.get(), layout.numCharsInLine);
	std::array<XYPOSITION, BreakFinder::lengthEachSubdivision> scratch{};
	while (pending.measured < layout.numCharsInLine && segmentLimit-- > 0 &&
		(pending.width < targetWidth || pending.measured < minimumBytes)) {
		const auto remaining = text.substr(pending.measured);
		const auto length = remaining.size() <= BreakFinder::lengthEachSubdivision ? remaining.size() :
			model.pdoc->SafeSegment(remaining.substr(0, BreakFinder::lengthEachSubdivision));
		auto *widths = layout.PositionsFor(pending.measured);
		posCache->MeasureTextSegment(surface, vs, layout.styles[0], true, remaining.substr(0, length),
			widths, scratch.data(), false);
		for (size_t i = 0; i < length; ++i)
			pending.width += widths[i];
		pending.measured += static_cast<int>(length);
	}
	if (pending.measured == layout.numCharsInLine) {
		const bool repaint = pending.deferredPaint;
		NOTEPADS_EDITOR_TRACE(positionsTrace, CalculatePositions);
		layout.CalculatePositions(layout.LineNumber(), *this, vs, false);
		layout.validity = LineLayout::ValidLevel::lines;
		layout.leadingLayout.reset();
		UpdateMaxWidth(layout.GetPosition(layout.numCharsInLine));
		if (repaint) completedLeadingLines.push_back(layout.LineNumber());
	}
}

void EditView::DiscardLeadingLayout(LineLayout &layout, bool repaint) noexcept {
	if (layout.leadingLayout) {
		repaintLeadingLayouts |= repaint;
		layout.leadingLayout.reset();
	}
}

void EditView::FailPendingLeadingLayouts() noexcept {
	for (const auto &entry : llc.VisibleLayouts()) {
		if (entry.second && entry.second->leadingLayout) {
			entry.second->leadingLayout->job.reset();
			entry.second->leadingLayout->backgroundFailed = true;
			repaintLeadingLayouts = true;
		}
	}
}

namespace {

BackgroundParagraphMetrics ParagraphMetrics(const ViewStyle &vs) noexcept {
	return {static_cast<float>(vs.lineHeight), static_cast<float>(vs.maxAscent),
		static_cast<float>(vs.tabWidth), static_cast<float>(vs.aveCharWidth)};
}

struct PrefixPaint {
	bool unsplit;
	Sci::Position lastComplexBoundary = 0;
};

PrefixPaint PrefixPaintFor(const EditModel &model, const LineLayout::LeadingLayout &pending) noexcept {
	PrefixPaint paint{!model.xOffset && !model.sel.IsRectangular() && !model.pdoc->HasStyleStorage()};
	const auto boundary = [&](SelectionPosition position) {
		const auto offset = position.Position() - pending.sourceStart;
		if (offset <= 0 || offset >= pending.sourceLength) return;
		// Only short canonical previews may skip the tail check below.
		// Leave a complete subdivision beyond any such preview. A break
		// between two ASCII characters cannot move back into the preview
		// when BreakFinder isolates a partial grapheme.
		if (UTF8IsAscii(model.pdoc->CharAt(position.Position() - 1)) &&
			UTF8IsAscii(model.pdoc->CharAt(position.Position()))) {
			if (offset >= BreakFinder::minimumIndexedLength + lengthStartSubdivision) return;
		} else {
			paint.lastComplexBoundary = std::max(paint.lastComplexBoundary, offset);
		}
		paint.unsplit = false;
	};
	// Match BreakFinder: only nonempty ranges can introduce a boundary.
	// CanDeferLeadingLayout separately handles rows containing a caret.
	for (size_t r = 0; r < model.sel.Count(); ++r) {
		const auto &selection = model.sel.Range(r);
		if (selection.Empty()) continue;
		boundary(selection.anchor);
		boundary(selection.caret);
	}
	return paint;
}

bool CoversLeadingPreview(const std::shared_ptr<LineLayout> &preview, XYPOSITION right, PrefixPaint paint) noexcept {
	// Background prefixes carry canonical paint segments. Only a selection
	// split or a pan requires room for BreakFinder to subdivide again.
	if (!preview) return false;
	const int length = preview->numCharsInLine;
	if (preview->GetPosition(length) < right + 32) return false;
	if (paint.unsplit && length < BreakFinder::minimumIndexedLength) return true;
	const auto visibleEnd = preview->FindBefore(right + 32, Range(0, length));
	if (length - visibleEnd < lengthStartSubdivision + UTF8MaxBytes) return false;
#ifdef _WIN32
	// An endpoint beyond the prefix can still split a visible run if it
	// falls inside a very long grapheme. Prove the final cluster starts
	// beyond the subdivision lookahead without scanning the unseen suffix.
	if (paint.lastComplexBoundary >= length) {
		const std::string_view text(preview->chars.get(), static_cast<size_t>(length));
		const auto last = ::WinUIEditor::GraphemeAt({text, {}}, length, -1);
		if (last.start < visibleEnd + lengthStartSubdivision) return false;
	}
#endif
	return true;
}

constexpr int prefixBytes = 768;
constexpr int maximumPaintValidationBytes = 128 * 1024;

std::shared_ptr<LineLayout> InstallPaintPrefix(Sci::Line line, BackgroundLineGeometry &geometry) {
	auto preview = std::make_shared<LineLayout>(line, 0, true);
	preview->InstallStorage(geometry);
	preview->PrimePlainPaintSegments(std::move(geometry.segments));
	preview->validity = LineLayout::ValidLevel::lines;
	return preview;
}

// Dense numeric fields can exhaust 16 segments just covering the
// subdivision tail. Allow extra segments only for a selection split.
constexpr unsigned PaintSegmentLimit(bool unsplit) noexcept {
	return BackgroundLineRequest::prefixSegmentLimit * (unsplit ? 1U : 2U);
}

// A fast scroll can evict a pending row before the first worker tick. For
// indexed unstyled rows the document has already checked the entire line.
// With custom representations or no proof, keep the bounded full check.
std::shared_ptr<LineLayout> TryPaintPrefix(const EditModel &model, Surface *surface, const ViewStyle &vs,
	IPositionCache *cache, const TabStopProvider &tabs, Sci::Line line, const LineLayout::LeadingLayout &pending,
	XYPOSITION right, bool unsplit) {
	const bool indexed = model.reprs->OnlyDefaultUtf8() && model.pdoc->IsPlainPreviewLine(line);
	if (!indexed && pending.sourceLength > maximumPaintValidationBytes) return {};
	const int length = indexed ? std::min(prefixBytes, pending.sourceLength) : pending.sourceLength;
	const auto data = model.pdoc->AllView().ContiguousData(pending.sourceStart, length);
	if (!data) return {};
	const std::string_view text(data, static_cast<size_t>(length));
	if (!indexed) {
		// Reject dense RTL early, before scanning up to 128 KiB on the UI.
		// Both pieces must pass, and the boundary must be a scalar boundary.
		const auto eligible = [&](std::string_view part) {
			bool nonASCII = false;
			return PlainUtf8Text(model, part, &nonASCII) &&
				(!nonASCII || !model.BidirectionalEnabled() || !surface->NeedsParagraphLayout(part));
		};
		size_t split = std::min<size_t>(prefixBytes, text.size());
		while (split && split < text.size() && UTF8IsTrailByte(text[split])) --split;
		if (!eligible(text.substr(0, split)) || !eligible(text.substr(split))) return {};
	}

	// Like a one-shot worker, stop after covering the viewport or measuring
	// the segment limit. Short numeric fields can produce many more segments
	// in the remaining bytes. Never shape a partial lookahead window.
	const auto limit = PaintSegmentLimit(unsplit);
	std::vector<TextSegment> segments;
	segments.reserve(limit);
	std::array<XWidth, prefixBytes> widths;
	std::array<XYPOSITION, BreakFinder::lengthEachSubdivision> scratch{};
	XYPOSITION extent = 0;
	const auto prefix = text.substr(0, prefixBytes);
	int measured = 0;
	int tailTarget = 0;
	while (segments.size() < limit) {
		const auto remaining = prefix.substr(measured);
		if (remaining.size() <= scratch.size()) break;
		const auto count = SafeSegmentUtf8(remaining.substr(0, scratch.size()));
		if (!count) return {};
		segments.emplace_back(measured, static_cast<int>(count));
		cache->MeasureTextSegment(surface, vs, pending.style, true, remaining.substr(0, count),
			widths.data() + measured, scratch.data(), false, true);
		measured = segments.back().end();
		for (int i = segments.back().start; i < measured; ++i) extent += widths[i];
		if (extent >= right + 32) {
			if (unsplit) break;
			if (!tailTarget) tailTarget = measured + lengthStartSubdivision + UTF8MaxBytes;
			if (measured >= tailTarget) break;
		}
	}
	if (!measured) return {};
	auto preview = std::make_shared<LineLayout>(line, measured);
	preview->numCharsInLine = preview->numCharsBeforeEOL = measured;
	std::copy_n(data, measured, preview->chars.get());
	preview->chars[measured] = 0;
	std::fill_n(preview->styles.get(), measured + 1, pending.style);
	std::copy_n(widths.data(), measured, preview->PositionsFor(0));
	preview->edgeColumn = -1;
	preview->CalculatePositions(line, tabs, vs, false);
	preview->PrimePlainPaintSegments(std::move(segments));
	preview->validity = LineLayout::ValidLevel::lines;
	return preview;
}

bool NeedsExactLineDecorations(const EditModel &model, Sci::Position start, Sci::Position end) noexcept {
	if (FlagSet(model.changeHistoryOption, ChangeHistoryOption::Indicators) ||
		ForwardRange(start, end).ContainsCharacter(model.braces[0]) ||
		ForwardRange(start, end).ContainsCharacter(model.braces[1]))
		return true;
	for (const auto *decoration : model.pdoc->decorations->View())
		if (!decoration->Empty() && (decoration->ValueAt(start) || decoration->EndRun(start) < end))
			return true;
	return false;
}

bool CanPreparePlainParagraph(const EditModel &model, const ViewStyle &vs, Sci::Line line, Sci::Position length) noexcept {
	// Bound an individual complete paragraph even when it uses the general
	// DirectWrite layout. The paths below read separate logical advances for
	// annotations, indentation or visible EOL cells and keep their original layout.
	return model.BidirectionalEnabled() && !model.BidirectionalR2L() && !model.pdoc->HasStyleStorage() &&
		!vs.viewEOL && vs.viewIndentationGuides == IndentView::None && vs.edgeState != EdgeVisualStyle::Background &&
		!model.GetFoldDisplayText(line) && (vs.eolAnnotationVisible == EOLAnnotationVisible::Hidden ||
			!model.pdoc->EOLAnnotationStyledText(line).text) && length >= minimumUnstyledLineBytes && length <= 1024 * 1024 &&
		!NeedsExactLineDecorations(model, model.pdoc->LineStart(line), model.pdoc->LineEnd(line));
}

}

std::shared_ptr<LineLayout> EditView::FindPrefix(const EditModel &model, Sci::Line line,
	const LineLayout::LeadingLayout &pending, XYPOSITION right) const noexcept {
	if (!prefixes || model.xOffset != 0 || model.pdoc->HasStyleStorage()) return {};
	const auto &cached = prefixes[static_cast<size_t>(line) % prefixSlots];
	if (cached.preview && cached.preview->LineNumber() == line &&
		cached.generation == pending.generation && cached.styleClock == pending.styleClock &&
		cached.sourceStart == pending.sourceStart && cached.sourceLength == pending.sourceLength &&
		cached.style == pending.style && CoversLeadingPreview(cached.preview, right, PrefixPaintFor(model, pending)))
		return cached.preview;
	return {};
}

std::shared_ptr<LineLayout> EditView::LeadingLayoutForPaint(const EditModel &model, Surface *surface, const ViewStyle &vs,
	LineLayout &layout, XYPOSITION viewportWidth, bool allowBackgroundAdoption) {
	// The caller revalidates ordinary rows in LayoutLine. Even the full
	// allocation is too short for a new background layout on these rows.
	if (enableBackgroundLayout && !layout.leadingLayout && layout.maxLineLength < minimumUnstyledLineBytes)
		return {};
	if (!retainVisibleLayouts ||
		llc.GetLevel() != LineCache::Page || viewportWidth <= 0 || vs.wrap.state != Wrap::None ||
		model.wrapWidth != LineLayout::wrapWidthInfinite ||
		model.BidirectionalR2L() || model.pdoc->dbcsCodePage != CpUtf8 || vs.viewEOL ||
		vs.someStylesForceCase || vs.edgeState == EdgeVisualStyle::Background)
		return {};
	// Preserve unchanged completed rows, but let a changed row reuse the
	// preview/background path even when its retained allocation still fits.
	RevalidateLineLayout(model, vs, layout, LineLayout::wrapWidthInfinite, surface, posCache.get());
	if (layout.validity != LineLayout::ValidLevel::invalid)
		return {};
	// Trailing captions are positioned and included in the scroll extent by
	// drawing at the real line end. A prefix must not supply a synthetic end,
	// including when a caption is added after a background job was submitted.
	if (model.GetFoldDisplayText(layout.LineNumber()) ||
		(vs.eolAnnotationVisible != EOLAnnotationVisible::Hidden &&
			model.pdoc->EOLAnnotationStyledText(layout.LineNumber()).text)) {
		DiscardLeadingLayout(layout);
		return {};
	}
	if (model.sel.IsRectangular())
		return {}; // CanDeferLeadingLayout requires exact rectangular geometry.
	const auto start = model.pdoc->LineStart(layout.LineNumber());
	const auto end = model.pdoc->LineEnd(layout.LineNumber());
	// Decorations on other physical lines do not affect this prefix. Keep
	// decorated/brace rows exact, including point indicators and guide extents.
	if (NeedsExactLineDecorations(model, start, end)) {
		DiscardLeadingLayout(layout);
		return {};
	}
	// Caret/drag rows already fail the caller's CanDeferLeadingLayout check.
	// Keep their pending descriptor until LayoutLine consumes it so exact
	// completion diagnostics still identify this synchronous promotion.
	if (!CanDeferLeadingLayout(model, vs, layout.LineNumber()))
		return {};
	// Caret rows were handled above. BreakFinder splits a covering stream
	// prefix at every selection boundary, including additional ranges.

	const XYPOSITION right = viewportWidth + model.xOffset;
	const auto coversPixels = [right](const auto &preview) {
		return preview && preview->GetPosition(preview->numCharsInLine) >= right + 32;
	};
	if (enableBackgroundLayout) {
		if (layout.leadingLayout && layout.leadingLayout->backgroundFailed) return {};
		if (!layout.leadingLayout) {
			const auto bytes = end - start;
			if (bytes > layout.maxLineLength) return {};
			// Medium unstyled lines can be expensive too, especially with font
			// fallback. Validate them on the same worker as longer rows instead
			// of scanning for bidi here and shaping every LTR segment on UI.
			if (!BackgroundLineCandidate(model, bytes)) return {};
			if (bytes < minimumBackgroundLineBytes && !model.pdoc->IsPlainPreviewLine(layout.LineNumber()) &&
				ContainsTab(model.pdoc->AllView(), start, end)) return {};
			const auto style = static_cast<unsigned char>(model.pdoc->StyleIndexAt(start));
			if (!vs.styles[style].visible || vs.styles[style].italic) return {};
			auto pending = std::make_unique<LineLayout::LeadingLayout>();
			pending->generation = backgroundLayoutGeneration;
			pending->styleClock = model.pdoc->GetStyleClock();
			pending->sourceStart = start;
			pending->sourceLength = static_cast<int>(bytes);
			pending->style = style;
			pending->endStyle = static_cast<unsigned char>(model.pdoc->StyleIndexAt(model.pdoc->LineStart(layout.LineNumber() + 1) - 1));
			pending->preview = FindPrefix(model, layout.LineNumber(), *pending, right);
			layout.styles[0] = style;
			layout.lines = 1;
			layout.leadingLayout = std::move(pending);
			mayHaveLeadingLayouts = true;
		}
		if (allowBackgroundAdoption && AdoptBackgroundLayout(model, vs, layout)) return {};
		if (layout.leadingLayout && layout.leadingLayout->backgroundFailed) return {};
		return layout.leadingLayout && CoversLeadingPreview(layout.leadingLayout->preview,
			right, PrefixPaintFor(model, *layout.leadingLayout)) ? layout.leadingLayout->preview : nullptr;
	}
	if (!layout.leadingLayout && (model.xOffset != 0 || !StartLeadingLayout(model, surface, vs, layout))) return {};
	if (!layout.leadingLayout) return {};
	auto paint = PrefixPaintFor(model, *layout.leadingLayout);
	paint.unsplit = false; // Incremental prefixes do not carry canonical paint segments.
	if (CoversLeadingPreview(layout.leadingLayout->preview, right, paint))
		return layout.leadingLayout->preview;
	const auto overscan = std::max<XYPOSITION>(64, viewportWidth / 2);
	// Cache/style revalidation can replace a prefix during a small pan. The
	// same bounded segment budget can cheaply restore that nearby prefix;
	// distant offsets still wait for complete background geometry.
	if (model.xOffset != 0 && !coversPixels(layout.leadingLayout->preview) &&
		(!enableBackgroundLayout || model.xOffset > overscan))
		return {};

	const auto targetWidth = right + overscan;
	MeasureLeadingSegments(model, surface, vs, layout, 64, targetWidth);
	if (!layout.leadingLayout || layout.leadingLayout->width < targetWidth)
		return {};

#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
	::Notepads::Editor::Diagnostics::UiTrace::Scope trace{
		::Notepads::Editor::Diagnostics::UiTrace::Phase::LeadingLayoutPreview};
#endif
	const auto makePreview = [&] {
		const int measured = layout.leadingLayout->measured;
		auto preview = std::make_shared<LineLayout>(layout.LineNumber(), measured);
		preview->numCharsInLine = preview->numCharsBeforeEOL = measured;
		std::copy_n(layout.chars.get(), measured, preview->chars.get());
		std::copy_n(layout.styles.get(), measured, preview->styles.get());
		std::copy_n(layout.PositionsFor(0), measured, preview->PositionsFor(0));
		preview->chars[measured] = 0;
		preview->styles[measured] = layout.styles[0];
		preview->edgeColumn = -1;
		preview->CalculatePositions(layout.LineNumber(), *this, vs, false);
		return preview;
	};
	auto preview = makePreview();
	// Selection boundaries split a uniform run during painting. Keep enough
	// real text after the clip so its artificial final run is subdivided by
	// the same SafeSegment calls as the full line, even with zero-width UTF-8.
	const auto visibleEnd = preview->FindBefore(right + 32, Range(0, preview->numCharsInLine));
	const int minimumBytes = static_cast<int>(std::min<Sci::Position>(layout.numCharsInLine,
		static_cast<Sci::Position>(visibleEnd) + lengthStartSubdivision + UTF8MaxBytes));
	if (layout.leadingLayout->measured < minimumBytes) {
		MeasureLeadingSegments(model, surface, vs, layout, 64, targetWidth, minimumBytes);
		if (!layout.leadingLayout) return {};
		if (layout.leadingLayout->measured < minimumBytes) return {};
		preview = makePreview();
	}
	if (!CoversLeadingPreview(preview, right, paint)) return {};
	layout.leadingLayout->preview = preview;
	return preview;
}

bool EditView::LineNeedsExactCaretGeometry(const EditModel &model, const ViewStyle &vs, Sci::Line line) const noexcept {
	const auto onLine = [&](SelectionPosition position) {
		return model.pdoc->SciLineFromPosition(position.Position()) == line;
	};
	// Rectangles project their carets during paint.
	if (model.sel.IsRectangular()) return true;
	if (model.posDrag.IsValid()) {
		if (onLine(model.posDrag)) return true;
		// BreakFinder still splits a nonempty curses selection around the
		// original caret cell while the drag caret is on another line.
		if (!FlagSet(vs.caret.style, CaretStyle::Curses) || model.sel.RangeMain().Empty()) return false;
	}
	const bool insideSelection = vs.DrawCaretInsideSelection(model.inOverstrike, imeCaretBlockOverride);
	for (size_t r = 0; r < model.sel.Count(); ++r) {
		const auto &range = model.sel.Range(r);
		if (onLine(range.caret)) return true;
		// Block/curses carets can move before the logical selection end,
		// including onto the preceding physical line at a line boundary.
		if (insideSelection && range.caret > range.anchor && range.caret.VirtualSpace() == 0) {
			const SelectionPosition previous(model.pdoc->MovePositionOutsideChar(range.caret.Position() - 1, -1));
			if (onLine(previous)) return true;
		}
	}
	return false;
}

bool EditView::CanDeferLeadingLayout(const EditModel &model, const ViewStyle &vs, Sci::Line line) const noexcept {
	if (!LineNeedsExactCaretGeometry(model, vs, line)) return true;
	// Opening a document at caret zero may await verified text without drawing
	// a synthetic caret. Interior/virtual/block-selection caret geometry remains
	// exact on demand, including additional carets on other physical lines.
	return model.sel.Count() == 1 && !model.sel.IsRectangular() && !model.posDrag.IsValid() &&
		model.sel.RangeMain().Empty() && model.sel.MainCaret() == model.pdoc->LineStart(line) &&
		model.sel.CaretForDisplay().VirtualSpace() == 0 && !imeCaretBlockOverride &&
		vs.CaretShapeForMode(model.inOverstrike, true) == ViewStyle::CaretShape::line;
}

bool EditView::HasPendingLeadingLayouts() const noexcept {
	return repaintLeadingLayouts || llc.HasDiscardedLeadingLayouts() || std::any_of(llc.VisibleLayouts().begin(), llc.VisibleLayouts().end(),
		[](const auto &entry) { return entry.second && entry.second->leadingLayout; });
}

bool EditView::HasPendingLeadingPreviewWork() const noexcept {
	// Do not poll at the faster preview cadence just to wait out a scroll.
	const bool scrolling = std::chrono::steady_clock::now() < deferFullUntil;
	return std::any_of(llc.VisibleLayouts().begin(), llc.VisibleLayouts().end(), [scrolling](const auto &entry) {
		if (!entry.second || !entry.second->leadingLayout) return false;
		const auto &pending = *entry.second->leadingLayout;
		return !pending.backgroundFailed && (pending.job ? pending.job->PendingPreview() :
			!scrolling || !pending.preview || pending.lastPaintDeferred);
	});
}

bool EditView::FinishLeadingLayoutsInIdle(const EditModel &model, Surface *surface, const ViewStyle &vs,
	XYPOSITION previewOriginX, XYPOSITION viewportWidth) {
	if (!enableBackgroundLayout) {
		const auto deadline = std::chrono::steady_clock::now() + std::chrono::milliseconds(4);
		for (const auto &entry : llc.VisibleLayouts()) {
			const auto &layout = entry.second;
			while (layout && layout->leadingLayout) {
				MeasureLeadingSegments(model, surface, vs, *layout, 8, std::numeric_limits<XYPOSITION>::infinity());
				if (std::chrono::steady_clock::now() >= deadline) return HasPendingLeadingLayouts();
			}
		}
		return HasPendingLeadingLayouts();
	}
	// One budget covers submissions, snapshot copies and result adoption for
	// the entire viewport. A single row never reserves a whole UI turn.
	const auto now = std::chrono::steady_clock::now();
	const auto deadline = now + std::chrono::milliseconds(2);
	const bool scrolling = now < deferFullUntil && model.xOffset == 0 && previewOriginX == 0 &&
		viewportWidth > 0 && vs.wrap.state == Wrap::None && !model.pdoc->HasStyleStorage();
	try {
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
		// A timer tick can precede the first layout request. Do not spend
		// the one-shot diagnostic failure on an empty repair pass.
		if ((failBackgroundStages & 4U) && HasPendingLeadingPreviewWork()) {
			failBackgroundStages &= ~4U;
			throw std::bad_alloc();
		}
#endif
		if (!backgroundLineService) backgroundLineService = surface->CreateBackgroundLineService();
		if (!representationSnapshot || representationSnapshotGeneration != backgroundLayoutGeneration) {
			representationSnapshot = model.reprs->SnapshotKeys();
			representationSnapshotGeneration = backgroundLayoutGeneration;
		}
	} catch (...) {
		FailPendingLeadingLayouts();
		return HasPendingLeadingLayouts();
	}
	const auto &visible = llc.VisibleLayouts();
	if (visible.empty()) return HasPendingLeadingLayouts();
	auto next = visible.lower_bound(snapshotNextLine);
	unsigned fullAdoptions = 0;
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
	unsigned copiedChunks = 0;
#endif
	size_t idleVisits = 0;
	while (idleVisits < visible.size() && std::chrono::steady_clock::now() < deadline) {
		if (next == visible.end()) next = visible.begin();
		const auto line = next->first;
		const auto layout = (next++)->second;
		snapshotNextLine = next == visible.end() ? visible.begin()->first : next->first;
		++idleVisits;
		if (!layout || !layout->leadingLayout) continue;
		auto &pending = *layout->leadingLayout;
		if (pending.generation != backgroundLayoutGeneration || pending.styleClock != model.pdoc->GetStyleClock() ||
			pending.sourceStart != model.pdoc->LineStart(line) ||
			pending.sourceLength != model.pdoc->LineEnd(line) - pending.sourceStart) {
			completedLeadingLines.push_back(line);
			layout->Invalidate(LineLayout::ValidLevel::invalid);
			continue;
		}
		if (pending.backgroundFailed) continue;
		try {
			if (!backgroundLineService || (pending.job && (pending.job->Failed() || pending.job->Ineligible()))) {
				pending.job.reset();
				pending.backgroundFailed = true;
				completedLeadingLines.push_back(line);
				continue;
			}
			// A batch can now complete three paragraphs together. Let all
			// three slots turn over within the same shared 2 ms budget.
			if (fullAdoptions < 3 && AdoptBackgroundLayout(model, vs, *layout)) {
				++fullAdoptions;
				idleVisits = 0;
				continue;
			}
			// Adoption can fail after taking a Ready result (for example while
			// allocating its paint index). Repair on the next paint, rather than
			// resubmitting a job that the failed-row guard would never advance.
			if (pending.backgroundFailed) {
				completedLeadingLines.push_back(line);
				continue;
			}
			// A paint may have exhausted its draw budget after measuring
			// this prefix. Adopt it between paints, never between phases of
			// one paint, without waiting for another full snapshot.
			if (pending.deferredPaint && !pending.preview && previewOriginX == 0 && viewportWidth > 0) {
				pending.preview = FindPrefix(model, line, pending, viewportWidth);
				if (pending.preview) completedLeadingLines.push_back(line);
			}
			if (!pending.job) {
				// A verified, covering prefix is enough while moving. Leave the
				// descriptor pending for exact width publication once stationary.
				if (scrolling && CoversLeadingPreview(pending.preview, viewportWidth, PrefixPaintFor(model, pending)) &&
					model.pdoc->IsPlainPreviewLine(line)) continue;
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
				if (failBackgroundStages & 1U) { failBackgroundStages &= ~1U; throw std::bad_alloc(); }
#endif
				BackgroundLineRequest request;
				request.length = static_cast<size_t>(pending.sourceLength);
				// An edited line can retain a much larger allocation. Size the
				// worker snapshot to the current physical line, including EOL.
				request.capacity = static_cast<size_t>(model.pdoc->LineStart(line + 1) - pending.sourceStart) + 2;
				request.style = pending.style;
				request.endStyle = pending.endStyle;
				request.hasStyles = model.pdoc->HasStyleStorage();
				request.indexedPlain = !request.hasStyles && model.reprs->OnlyDefaultUtf8() &&
					model.pdoc->IsPlainPreviewLine(line);
				request.bidirectional = model.BidirectionalEnabled();
				if (CanPreparePlainParagraph(model, vs, line, pending.sourceLength)) {
					request.paragraphMetrics = ParagraphMetrics(vs);
				}
				// The descriptor may precede a viewport restore or horizontal pan.
				// Freeze its preview range only when submitting the immutable job.
				const XYPOSITION right = viewportWidth + previewOriginX;
				request.previewRight = right + 32;
				request.previewTarget = right + std::max<XYPOSITION>(64, viewportWidth / 2);
				if (!request.indexedPlain) request.representationKeys = representationSnapshot;
				pending.job = backgroundLineService->Create(vs.styles[pending.style].font.get(),
					std::move(request), vs.styles[pending.style]);
				if (pending.job) idleVisits = 0;
			}
			if (!pending.job) continue;
			pending.job->TryScheduleParagraph();
			if (pending.job->PreviewReady()) {
				NOTEPADS_EDITOR_TRACE(previewTrace, LeadingLayoutPreview);
				auto geometry = pending.job->TakePreview();
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
				if (failBackgroundStages & 2U) { failBackgroundStages &= ~2U; throw std::bad_alloc(); }
#endif
				auto preview = InstallPaintPrefix(line, geometry);
				// A worker targeting the left edge may publish a shorter
				// prefix than the one already painted. Keep the wider coverage.
				if (!pending.preview || preview->numCharsInLine > pending.preview->numCharsInLine) {
					pending.preview = std::move(preview);
					if (!model.pdoc->HasStyleStorage()) RememberPrefix(pending);
					completedLeadingLines.push_back(line);
				}
				pending.job->Retire(std::move(geometry));
				idleVisits = 0;
			}
			if (auto input = pending.job->CopyBuffer(); input.chars && pending.copied < static_cast<size_t>(pending.sourceLength)) {
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
				// Freeze this view's snapshot, even if several timer ticks
				// precede the first paint. One-shot preview jobs stay active.
				if (snapshotCopyChunkLimit == UINT_MAX) continue;
#endif
				NOTEPADS_EDITOR_TRACE(copyTrace, SnapshotChunkCopy);
				constexpr size_t chunkBytes = 64 * 1024;
				const auto length = std::min(chunkBytes, static_cast<size_t>(pending.sourceLength) - pending.copied);
				const auto position = pending.sourceStart + static_cast<Sci::Position>(pending.copied);
				model.pdoc->GetCharRange(input.chars + pending.copied, position, static_cast<Sci::Position>(length));
				if (input.styles)
					model.pdoc->GetStyleRange(input.styles + pending.copied, position, static_cast<Sci::Position>(length));
				pending.copied += length;
				if (pending.copied == static_cast<size_t>(pending.sourceLength)) pending.job->CommitSnapshot();
				idleVisits = 0;
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
				if (snapshotCopyChunkLimit && ++copiedChunks >= snapshotCopyChunkLimit) break;
#endif
			}
		} catch (...) {
			// Adoption may already have consumed the descriptor before a later
			// publication allocation fails. Reacquire it rather than using pending.
			if (auto *failed = layout->leadingLayout.get()) {
				failed->job.reset();
				failed->backgroundFailed = true;
			}
			repaintLeadingLayouts = true;
		}
	}
	return HasPendingLeadingLayouts();
}
bool EditView::AdoptBackgroundLayout(const EditModel &model, const ViewStyle &vs, LineLayout &layout) {
	auto *pending = layout.leadingLayout.get();
	if (!pending || !pending->job || !pending->job->Ready() ||
		pending->generation != backgroundLayoutGeneration || pending->styleClock != model.pdoc->GetStyleClock() ||
		pending->sourceStart != model.pdoc->LineStart(layout.LineNumber()) ||
		pending->sourceLength != model.pdoc->LineEnd(layout.LineNumber()) - pending->sourceStart)
		return false;
	auto geometry = pending->job->Take();
	const auto width = geometry.width;
	NOTEPADS_EDITOR_TRACE(adoptTrace, BackgroundAdopt);
	const bool repaint = pending->deferredPaint;
	if (geometry.paragraph && (geometry.paragraphMetrics != ParagraphMetrics(vs) ||
		!CanPreparePlainParagraph(model, vs, layout.LineNumber(), geometry.length))) {
		pending->job->Retire(std::move(geometry));
		pending->job.reset();
		pending->backgroundFailed = true;
		return false;
	}
	try {
		const auto capacity = static_cast<size_t>(model.pdoc->LineStart(layout.LineNumber() + 1) - pending->sourceStart) + 2;
		if (!geometry.positions || geometry.capacity < capacity)
			throw std::bad_alloc();
		layout.InstallStorage(geometry);
		layout.storageRetirement = backgroundLineService;
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
		if (failLayoutAdoptions) {
			--failLayoutAdoptions;
			throw std::bad_alloc();
		}
#endif
		if (geometry.paragraph) {
			layout.SetParagraphLines(*geometry.paragraph);
			layout.paragraphWidth = LineLayout::wrapWidthInfinite;
			layout.paragraphWrap = Wrap::None;
			layout.paragraphRightToLeft = false;
			layout.paragraphLeadingPadding = 0;
			layout.paragraphTrailingPadding = vs.aveCharWidth;
			layout.requiresParagraph = true;
			layout.uniformParagraph = true;
			layout.paragraph = std::move(geometry.paragraph);
		} else {
			layout.PrimePlainPaintSegments(std::move(geometry.segments));
		}
	} catch (...) {
		pending->job->Retire(std::move(geometry));
		pending->job.reset();
		pending->backgroundFailed = true;
		return false;
	}
	pending->job->Retire(std::move(geometry));
	layout.leadingLayout.reset();
	layout.validity = LineLayout::ValidLevel::lines;
	UpdateMaxWidth(width);
	if (repaint) completedLeadingLines.push_back(layout.LineNumber());
	return true;
}

void EditView::LayoutLine(const EditModel &model, Surface *surface, const ViewStyle &vstyle, LineLayout *ll, int width, bool callerMultiThreaded) {
	if (!ll)
		return;
	const Sci::Line line = ll->LineNumber();
	PLATFORM_ASSERT(line < model.pdoc->LinesTotal());
	PLATFORM_ASSERT(ll->chars);
	const Sci::Position posLineStart = model.pdoc->LineStart(line);
	const Sci::Position posLineEnd = std::min(model.pdoc->LineStart(line + 1), posLineStart + ll->maxLineLength);
	// Hard to cope when too narrow, so just assume there is space
	constexpr int minimumWidth = 20;
	width = std::max(width, minimumWidth);
	if (ll->uniformParagraph && (width != LineLayout::wrapWidthInfinite ||
		!CanPreparePlainParagraph(model, vstyle, line, ll->numCharsBeforeEOL)))
		ll->Invalidate(LineLayout::ValidLevel::invalid);
	if (!callerMultiThreaded && width == LineLayout::wrapWidthInfinite &&
		AdoptBackgroundLayout(model, vstyle, *ll)) return;
	const bool promoted = !callerMultiThreaded && ll->leadingLayout;
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
	std::optional<::Notepads::Editor::Diagnostics::UiTrace::Scope> exactCompletionTrace;
#endif
	if (ll->leadingLayout) {
		if (!enableBackgroundLayout && width == LineLayout::wrapWidthInfinite && !callerMultiThreaded) {
			NOTEPADS_EDITOR_TRACE(foregroundTrace, ForegroundLayoutCompletion);
			ll->leadingLayout->job.reset();
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
			::Notepads::Editor::Diagnostics::UiTrace::Scope trace{
				::Notepads::Editor::Diagnostics::UiTrace::Phase::LayoutLineRebuild};
#endif
			MeasureLeadingSegments(model, surface, vstyle, *ll, INT_MAX, std::numeric_limits<XYPOSITION>::infinity());
			return;
		}
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
		exactCompletionTrace.emplace(::Notepads::Editor::Diagnostics::UiTrace::Phase::ForegroundLayoutCompletion);
#endif
		DiscardLeadingLayout(*ll, !callerMultiThreaded);
		ll->validity = LineLayout::ValidLevel::invalid;
	}
	// A ready result above can install complete storage without allocating on
	// the UI. Only a genuine exact request or rejected fast path materializes it.
	ll->EnsureStorage();

	RevalidateLineLayout(model, vstyle, *ll, width, surface, callerMultiThreaded ? nullptr : posCache.get());
	if (ll->validity == LineLayout::ValidLevel::invalid) {
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
		::Notepads::Editor::Diagnostics::UiTrace::Scope trace{
			::Notepads::Editor::Diagnostics::UiTrace::Phase::LayoutLineRebuild};
#endif
		ll->ClearParagraph();
		ll->widthLine = LineLayout::wrapWidthInfinite;
		ll->lines = 1;
		if (vstyle.edgeState == EdgeVisualStyle::Background) {
			Sci::Position edgePosition = model.pdoc->FindColumn(line, vstyle.theEdge.column);
			if (edgePosition >= posLineStart) {
				edgePosition -= posLineStart;
			}
			ll->edgeColumn = static_cast<int>(edgePosition);
		} else {
			ll->edgeColumn = -1;
		}

		// Fill base line layout
		const int lineLength = static_cast<int>(posLineEnd - posLineStart);
		model.pdoc->GetCharRange(ll->chars.get(), posLineStart, lineLength);
		model.pdoc->GetStyleRange(ll->styles.get(), posLineStart, lineLength);
		const int numCharsBeforeEOL = static_cast<int>(model.pdoc->LineEnd(line) - posLineStart);
		const int numCharsInLine = (vstyle.viewEOL) ? lineLength : numCharsBeforeEOL;
		const unsigned char styleByteLast = (lineLength > 0) ? ll->styles[lineLength - 1] : 0;
		if (vstyle.someStylesForceCase) {
			char chPrevious = 0;
			for (int charInLine = 0; charInLine<lineLength; charInLine++) {
				const char chDoc = ll->chars[charInLine];
				ll->chars[charInLine] = CaseForce(vstyle.styles[ll->styles[charInLine]].caseForce, chDoc, chPrevious);
				chPrevious = chDoc;
			}
		}
		ll->xHighlightGuide = 0;
		// Extra element at the end of the line to hold end x position and act as
		ll->chars[numCharsInLine] = 0;   // Also triggers processing in the loops as this is a control character
		ll->styles[numCharsInLine] = styleByteLast;	// For eolFilled

		// Layout the line, determining the position of each character,
		// with an extra element at the end for the end of the line.
		ll->ClearPositions();

		constexpr int minLengthOptimizeSingle = 2000;
		// WrapBlock prepares this shared lookup before launching line workers.
		if (numCharsInLine > minLengthOptimizeSingle && !callerMultiThreaded) {
			CalculateSingles(model, surface, vstyle);
		}

		std::vector<TextSegment> segments;
		const bool unwrapped = width == LineLayout::wrapWidthInfinite && ll->edgeColumn < 0 &&
			numCharsInLine == numCharsBeforeEOL;
		const bool ascii = unwrapped && PlainASCIIModel(model, vstyle, *ll, numCharsInLine);
		// A uniform, representation-free UTF-8 run can share its measurement
		// breaks with painting and hit testing, just like an ASCII run.
		const bool plain = ascii || (unwrapped && numCharsInLine >= 64 * 1024 &&
			model.pdoc->dbcsCodePage == CpUtf8 && !model.BidirectionalR2L() &&
			vstyle.styles[ll->styles[0]].visible &&
			std::memcmp(ll->styles.get(), ll->styles.get() + 1, numCharsInLine - 1) == 0 &&
			PlainUtf8Text(model, {ll->chars.get(), static_cast<size_t>(numCharsInLine)}));
		const bool textUnicode = CpUtf8 == model.pdoc->dbcsCodePage;
		IPositionCache *pCache = posCache.get();
		const bool eligible = textUnicode && !ascii && numCharsInLine >= 64 * 1024 && pCache->GetSize();
		const bool caretLine = !callerMultiThreaded && retainVisibleLayouts &&
			(eligible || !pCache->caretSegments.Empty()) && line == model.pdoc->SciLineFromPosition(model.sel.MainCaret());
		const bool retain = caretLine && eligible;
		if (caretLine && !eligible)
			pCache->caretSegments = {};
		const std::string_view lineText(ll->chars.get(), static_cast<size_t>(numCharsInLine));
		uint32_t restored = 0;
		size_t restoredBytes = 0;
		if (plain) {
			restoredBytes = retain ? pCache->caretSegments.RestorePrefix(ll->styles[0], lineText,
				ll->PositionsFor(0), segments) : 0;
			restored = static_cast<uint32_t>(segments.size());
			SubdividePlainRun(segments, lineText, restoredBytes);
		} else {
			BreakFinder bfLayout(ll, nullptr, ForwardRange(0, numCharsInLine), posLineStart, 0, BreakFinder::BreakFor::Text, model.pdoc, model.reprs.get(), nullptr);
			while (bfLayout.More()) {
				if (singlesState != SinglesState::valid || !bfLayout.SetNextSingleByteWidth(singles))
					segments.push_back(bfLayout.Next());
			}
		}

		if (!segments.empty()) {

			const size_t threadsForLength = std::max(1, numCharsInLine / bytesPerLayoutThread);
			size_t threads = std::min<size_t>({ segments.size(), threadsForLength, maxLayoutThreads });
			if (!surface->SupportsFeature(Supports::ThreadSafeMeasureWidths) || callerMultiThreaded) {
				threads = 1;
			}

			std::atomic<uint32_t> nextIndex = restored;
			const bool multiThreadedContext = (threads > 1) || callerMultiThreaded;
			// An insertion can replace the entire LineLayout. Keep measurements
			// in the view's position cache, with its style/font invalidation.
			// Never share writable slots across parallel physical lines.
			CaretSegmentCache *retained = nullptr;
			if (retain && segments.size() <= lineText.size() / 32) {
				retained = &pCache->caretSegments;
				retained->Prepare(segments.size());
				// Switching from dense to paged storage discards the dense
				// snapshot. Seed the slots the workers will skip this time.
				for (size_t i = 0; i < restored; ++i) {
					const auto &part = segments[i];
					if (part.length >= IPositionCache::longSegmentStart)
						retained->Store(i, ll->styles[part.start], lineText.substr(part.start, part.length),
							ll->PositionsFor(part.start));
				}
			}

			// If only 1 thread needed then use the main thread, else spin up multiple
			RunThreads(threads, [pCache, retained, surface, &vstyle, ll, &segments, &nextIndex, textUnicode, multiThreadedContext]() {
				LayoutSegments(pCache, retained, surface, vstyle, ll, segments, nextIndex, textUnicode, multiThreadedContext);
				});
			if (retain && !retained) {
				if (plain)
					pCache->caretSegments.StorePrefix(ll->styles[0], lineText, ll->PositionsFor(0), segments, restoredBytes);
				else if (!pCache->caretSegments.Empty())
					pCache->caretSegments = {};
			}
		}

		ll->numCharsInLine = numCharsInLine;
		ll->numCharsBeforeEOL = numCharsBeforeEOL;

		// Accumulate absolute positions from relative positions within segments and expand tabs
		const auto uniformAdvance = ll->CalculatePositions(line, *this, vstyle, !plain && model.reprs->GetRepresentation("\t") != nullptr);

		ll->requiresParagraph = surface->NeedsParagraphLayout(std::string_view(ll->chars.get(), numCharsBeforeEOL));
		if (plain && !ll->requiresParagraph) {
			ll->PrimePlainPaintSegments(std::move(segments), ascii ? uniformAdvance : 0);
			if (model.BidirectionalEnabled())
				ll->EnsureBidiData(true);
		}
		ll->validity = LineLayout::ValidLevel::positions;
	}
	const bool paragraphLayout = model.BidirectionalEnabled() && (model.BidirectionalR2L() || ll->requiresParagraph);
	if (!callerMultiThreaded && posCache->paragraphRuns &&
		(!paragraphLayout || width != LineLayout::wrapWidthInfinite || model.BidirectionalR2L()) &&
		line == model.pdoc->SciLineFromPosition(model.sel.MainCaret()))
		posCache->paragraphRuns.reset();
	if (paragraphLayout) {
		// Unwrapped LTR geometry is independent of the viewport/canvas width.
		// Keep a stable finite key; RTL still aligns against the common canvas.
		const XYPOSITION layoutWidth = width == LineLayout::wrapWidthInfinite && model.BidirectionalR2L() ?
			model.BidiLayoutWidth() : width;
		const XYPOSITION leadingPadding = model.BidirectionalR2L() ? std::max(2, vstyle.caret.width) : 0;
		// Reserve a stable terminal cell for a selected newline/block caret;
		// visible EOL representations need their measured width as well.
		const XYPOSITION trailingPadding = vstyle.aveCharWidth +
			std::max<XYPOSITION>(0, ll->GetWidth(ll->numCharsInLine, ll->numCharsBeforeEOL));
		// During a wrap transition the unwrapped RTL canvas can be exactly
		// as wide as the wrapped viewport. Width alone cannot identify its rows.
		const auto paragraphWrap = width == LineLayout::wrapWidthInfinite ? Wrap::None : vstyle.wrap.state;
		if (!ll->paragraph || ll->paragraphWidth != layoutWidth || ll->paragraphWrap != paragraphWrap ||
			ll->paragraphRightToLeft != model.BidirectionalR2L() ||
			ll->paragraphLeadingPadding != leadingPadding || ll->paragraphTrailingPadding != trailingPadding) {
			// A uniform, representation-free row uses its first font throughout.
			// Avoid building per-byte representation widths and rediscovering
			// the same font and absence of inline objects in the backend.
			const int bytes = ll->numCharsBeforeEOL;
			const bool uniformText = !callerMultiThreaded && width == LineLayout::wrapWidthInfinite &&
				!model.BidirectionalR2L() && bytes >= 16 * 1024 && bytes == ll->numCharsInLine &&
				model.pdoc->dbcsCodePage == CpUtf8 && vstyle.styles[ll->styles[0]].visible &&
				std::memcmp(ll->styles.get(), ll->styles.get() + 1, bytes - 1) == 0 &&
				PlainUtf8Text(model, { ll->chars.get(), static_cast<size_t>(bytes) });
			if (!uniformText) UpdateBidiData(model, vstyle, ll);
			const ScreenLine wholeLine(ll, -1, vstyle, layoutWidth, tabWidthMinimumPixels);
			NOTEPADS_EDITOR_TRACE(paragraphTrace, ForegroundParagraph);
			// Only the foreground caret line may replace this view's single
			// immutable plan. Never share a writable slot with wrap workers.
			const bool reuse = !callerMultiThreaded && retainVisibleLayouts && paragraphWrap == Wrap::None &&
				!model.BidirectionalR2L() && posCache->GetSize() &&
				line == model.pdoc->SciLineFromPosition(model.sel.MainCaret());
			auto candidate = surface->LayoutParagraph(&wholeLine, model.BidirectionalR2L(),
				paragraphWrap, leadingPadding, trailingPadding, reuse ? &posCache->paragraphRuns : nullptr, uniformText);
			auto candidateWidth = layoutWidth;
			if (width == LineLayout::wrapWidthInfinite && model.BidirectionalR2L() &&
				candidate->WidthIncludingPadding() > layoutWidth) {
				UpdateMaxWidth(candidate->WidthIncludingPadding());
				candidateWidth = model.BidiLayoutWidth();
				const ScreenLine expandedLine(ll, -1, vstyle, candidateWidth, tabWidthMinimumPixels);
				candidate = surface->LayoutParagraph(&expandedLine, model.BidirectionalR2L(), Wrap::None, leadingPadding, trailingPadding);
			}
			// A failed expansion or row-map allocation leaves the previous cache
			// coherent. Commit only after every potentially throwing step succeeds.
			ll->SetParagraphLines(*candidate);
			ll->ClearParagraph();
			ll->paragraph = std::move(candidate);
			ll->uniformParagraph = uniformText && CanPreparePlainParagraph(model, vstyle, line, bytes);
			ll->paragraphWidth = candidateWidth;
			ll->paragraphWrap = paragraphWrap;
			ll->paragraphRightToLeft = model.BidirectionalR2L();
			ll->paragraphLeadingPadding = leadingPadding;
			ll->paragraphTrailingPadding = trailingPadding;
		}
		ll->widthLine = width;
		ll->validity = LineLayout::ValidLevel::lines;
		if (width == LineLayout::wrapWidthInfinite)
			UpdateMaxWidth(ll->paragraph->WidthIncludingPadding());
		return;
	}
	ll->ClearParagraph();
	if ((ll->validity == LineLayout::ValidLevel::positions) || (ll->widthLine != width)) {
		ll->widthLine = width;
		if (width == LineLayout::wrapWidthInfinite) {
			ll->lines = 1;
		} else if (width > ll->GetPosition(ll->numCharsInLine)) {
			// Simple common case where line does not need wrapping.
			ll->lines = 1;
		} else {
			if (FlagSet(vstyle.wrap.visualFlags, WrapVisualFlag::End)) {
				width -= static_cast<int>(vstyle.aveCharWidth); // take into account the space for end wrap mark
			}
			XYPOSITION wrapAddIndent = 0; // This will be added to initial indent of line
			switch (vstyle.wrap.indentMode) {
			case WrapIndentMode::Fixed:
				wrapAddIndent = vstyle.wrap.visualStartIndent * vstyle.aveCharWidth;
				break;
			case WrapIndentMode::Indent:
				wrapAddIndent = model.pdoc->IndentSize() * vstyle.spaceWidth;
				break;
			case WrapIndentMode::DeepIndent:
				wrapAddIndent = model.pdoc->IndentSize() * 2 * vstyle.spaceWidth;
				break;
			default:	// No additional indent for WrapIndentMode::Fixed
				break;
			}
			ll->wrapIndent = wrapAddIndent;
			if (vstyle.wrap.indentMode != WrapIndentMode::Fixed) {
				for (int i = 0; i < ll->numCharsInLine; i++) {
					if (!IsSpaceOrTab(ll->chars[i])) {
						ll->wrapIndent += ll->GetPosition(i); // Add line indent
						break;
					}
				}
			}
			// Check for text width minimum
			if (ll->wrapIndent > width - (static_cast<int>(vstyle.aveCharWidth) * 15))
				ll->wrapIndent = wrapAddIndent;
			// Check for wrapIndent minimum
			if ((FlagSet(vstyle.wrap.visualFlags, WrapVisualFlag::Start)) && (ll->wrapIndent < vstyle.aveCharWidth))
				ll->wrapIndent = vstyle.aveCharWidth; // Indent to show start visual
			ll->WrapLine(model.pdoc, posLineStart, vstyle.wrap.state, width);
		}
		ll->validity = LineLayout::ValidLevel::lines;
	}
	if (promoted && width == LineLayout::wrapWidthInfinite)
		UpdateMaxWidth(ll->GetPosition(ll->numCharsInLine));
}

// Fill the LineLayout bidirectional data fields according to each char style

void EditView::UpdateBidiData(const EditModel &model, const ViewStyle &vstyle, const LineLayout *ll) {
	if (model.BidirectionalEnabled() && (ll->numCharsInLine >= 0)) {
		if (ll->bidiData)
			return;
		// Whole-line DirectWrite hit tests can drift far from the accumulated
		// paint advances and force shaping every fallback run, even at byte 0.
		// Use the renderer's subdivision on single-style LTR text only.
		const int length = ll->numCharsInLine;
		if (length == ll->numCharsBeforeEOL && BreakFinder::UseSegmentIndex(ll) &&
			ll->widthLine == LineLayout::wrapWidthInfinite && !ll->requiresParagraph && !model.BidirectionalR2L() &&
			model.pdoc->dbcsCodePage == CpUtf8 && vstyle.styles[ll->styles[0]].visible) {
			// In a plain TSV row every tab is a separate paint segment with
			// its actual width already resolved by CalculatePositions. Avoid
			// shaping the whole line again at every successive tab stop.
			const auto tabular = [&] {
				return length >= minimumUnstyledLineBytes && !model.pdoc->HasStyleStorage() &&
					model.reprs->OnlyDefaultUtf8() && model.reprs->GetRepresentation("\t") &&
					vstyle.tabDrawMode != TabDrawMode::ControlChar &&
					std::memchr(ll->chars.get(), '\t', length) &&
					std::all_of(ll->chars.get(), ll->chars.get() + length, [](unsigned char ch) {
						return ch == '\t' || (ch >= ' ' && ch < 0x7f);
					});
			};
			if (PlainASCIIModel(model, vstyle, *ll, length) ||
				(std::memcmp(ll->styles.get(), ll->styles.get() + 1, length - 1) == 0 &&
					(tabular() || PlainUtf8Text(model, {ll->chars.get(), static_cast<size_t>(length)})))) {
				ll->EnsureBidiData(true);
				return;
			}
		}
		ll->EnsureBidiData();
		for (int charsInLine = 0; charsInLine < ll->numCharsInLine; charsInLine++) {
			const int charWidth = UTF8DrawBytes(&ll->chars[charsInLine], ll->numCharsInLine - charsInLine);
			const Representation *repr = model.reprs->RepresentationFromCharacter(std::string_view(&ll->chars[charsInLine], charWidth));

			ll->bidiData->widthReprs[charsInLine] = 0.0f;
			if (repr && (ll->chars[charsInLine] != '\t' || vstyle.tabDrawMode == TabDrawMode::ControlChar)) {
				ll->bidiData->widthReprs[charsInLine] = ll->GetWidth(charsInLine + charWidth, charsInLine);
			}
			if (charWidth > 1) {
				for (int c = 1; c < charWidth; c++) {
					charsInLine++;
					ll->bidiData->widthReprs[charsInLine] = 0.0f;
				}
			}
		}
		ll->bidiData->widthReprs[ll->numCharsInLine] = 0.0f;
	} else {
		ll->bidiData.reset();
	}
}

namespace {
// A long unwrapped plain line is painted in bounded runs. Shape only the
// run being queried, using the same subdivision and measured origin as
// painting. Keep DirectWrite cluster hit testing inside that run. Only the
// concrete run layout is cached, never this temporary view of the editor.
class PlainLineHitTest final : public IScreenLineLayout {
	Surface *surface;
	const EditModel &model;
	ScreenLine run;

	XYPOSITION Locate(int position) {
		const auto ll = run.ll;
		const auto segment = BreakFinder::SegmentAt(ll, position, model.pdoc, model.reprs.get());
		run.start = segment.start;
		run.len = segment.length;
		return ll->GetPosition(segment.start);
	}

public:
	PlainLineHitTest(Surface *surface_, const EditModel &model_, const ScreenLine &line) :
		surface(surface_), model(model_), run(line.ll, 0, line.viewStyle, line.width, line.tabWidthMinimumPixels) {}

	XYPOSITION XFromPosition(size_t position) override {
		const auto end = static_cast<size_t>(run.ll->numCharsBeforeEOL);
		position = std::min(position, end);
		const auto origin = Locate(static_cast<int>(position));
		return origin + run.Layout(surface)->XFromPosition(position - run.start);
	}

	size_t PositionFromX(XYPOSITION x, bool charPosition) override {
		const int end = run.ll->numCharsBeforeEOL;
		if (x <= 0) return 0;
		if (x >= run.ll->GetPosition(end)) return end;
		const auto origin = Locate(run.ll->FindBefore(x, Range(0, end)));
		return run.start + run.Layout(surface)->PositionFromX(x - origin, charPosition);
	}

	std::vector<Interval> FindRangeIntervals(size_t start, size_t end) override {
		end = std::min(end, static_cast<size_t>(run.ll->numCharsBeforeEOL));
		if (end <= start) return {};
		// Preserve DirectWrite's partial-cluster ranges (e.g. ligatures).
		// A fully selected middle run needs no additional shaping.
		const auto left = Locate(static_cast<int>(start));
		const auto firstEnd = run.start + run.len;
		auto intervals = run.Layout(surface)->FindRangeIntervals(start - run.start, std::min(end, firstEnd) - run.start);
		for (auto &interval : intervals) interval = interval.Offset(left);
		if (end > firstEnd) {
			const auto right = Locate(static_cast<int>(end - 1));
			// A continuous LTR box must not acquire vertical borders at
			// the artificial run boundaries. Keep the two shaped edges.
			const auto last = run.Layout(surface)->FindRangeIntervals(0, end - run.start);
			if (!intervals.empty() && !last.empty())
				return {{intervals.front().left, right + last.back().right}};
		}
		return intervals;
	}
};

std::shared_ptr<IScreenLineLayout> HitTestLayout(Surface *surface, const EditModel &model, const ScreenLine &line) {
	const auto ll = line.ll;
	if (ll->bidiData && ll->bidiData->plainLtr && !ll->paragraph && !model.BidirectionalR2L() &&
		ll->widthLine == LineLayout::wrapWidthInfinite && ll->lines == 1 && !ll->leadingLayout &&
		line.start == 0 && line.len == static_cast<size_t>(ll->numCharsBeforeEOL))
		return std::make_shared<PlainLineHitTest>(surface, model, line);
	return line.Layout(surface);
}
}

Point EditView::LocationFromPosition(Surface *surface, const EditModel &model, SelectionPosition pos, Sci::Line topLine,
				     const ViewStyle &vs, PointEnd pe, const PRectangle rcClient, std::shared_ptr<IParagraphLayout> *paragraph) {
	Point pt;
	if (paragraph) paragraph->reset();
	if (pos.Position() == Sci::invalidPosition)
		return pt;
	Sci::Line lineDoc = model.pdoc->SciLineFromPosition(pos.Position());
	Sci::Position posLineStart = model.pdoc->LineStart(lineDoc);
	if (FlagSet(pe, PointEnd::lineEnd) && (lineDoc > 0) && (pos.Position() == posLineStart)) {
		// Want point at end of first line
		lineDoc--;
		posLineStart = model.pdoc->LineStart(lineDoc);
	}
	const Sci::Line lineVisible = model.pcs->DisplayFromDoc(lineDoc);
	std::shared_ptr<LineLayout> ll = RetrieveLineLayout(lineDoc, model);
	if (surface && ll) {
		LayoutLine(model, surface, vs, ll.get(), model.wrapWidth);
		const int posInLine = static_cast<int>(pos.Position() - posLineStart);
		if (ll->paragraph) {
			if (paragraph) *paragraph = ll->paragraph;
			const bool trailing = pos.TrailingEdge() || FlagSet(pe, PointEnd::subLineEnd);
			const auto point = ll->paragraph->CaretPoint({ static_cast<size_t>(std::min(posInLine, ll->numCharsBeforeEOL)), trailing });
			return Point(point.x + vs.TextStart(model.BidirectionalR2L()) - model.xOffset +
				pos.VirtualSpaceWidth(vs.spaceWidth) * (model.BidirectionalR2L() ? -1 : 1),
				point.y + static_cast<XYPOSITION>((lineVisible - topLine) * vs.lineHeight));
		}
		pt = ll->PointFromPosition(posInLine, vs.lineHeight, pe);
		pt.x += vs.TextStart(model.BidirectionalR2L()) - model.xOffset;

		// Reordered paragraphs returned above. A plain LTR physical line starts
		// at zero, so locating its first byte needs no second DirectWrite layout.
		// Interior positions still use the exact shaped cluster geometry.
		if (model.BidirectionalEnabled() && (posInLine != 0 || ll->requiresParagraph)) {
			// Fill the line bidi data
			UpdateBidiData(model, vs, ll.get());

			// Find subLine
			const int subLine = ll->SubLineFromPosition(posInLine, pe);
			const int caretPosition = posInLine - ll->LineStart(subLine);

			// Get the point from current position
			const ScreenLine screenLine(ll.get(), subLine, vs, rcClient.right, tabWidthMinimumPixels);
			const auto slLayout = HitTestLayout(surface, model, screenLine);
			pt.x = slLayout->XFromPosition(caretPosition);

			pt.x += vs.TextStart(model.BidirectionalR2L()) - model.xOffset;

			pt.y = 0;
			if (posInLine >= ll->LineStart(subLine)) {
				pt.y = static_cast<XYPOSITION>(subLine*vs.lineHeight);
			}
		}
		pt.y += static_cast<XYPOSITION>((lineVisible - topLine) * vs.lineHeight);
		pt.x += pos.VirtualSpaceWidth(vs.styles[ll->EndLineStyle()].spaceWidth);
	}
	return pt;
}

XYPOSITION EditView::TextLayoutWidth(const EditModel &model) {
	// WrapLines publishes the width used by LayoutLine. It may still differ
	// from the viewport after a gutter resize or a wrapping-policy change.
	return model.wrapWidth == LineLayout::wrapWidthInfinite ?
		model.BidiLayoutWidth() : static_cast<XYPOSITION>(model.wrapWidth);
}

TextPositionX EditView::CaptureTextX(const EditModel &model, const ViewStyle &vs, XYPOSITION x) {
	const bool fromRight = model.BidirectionalR2L() && vs.wrap.state == Wrap::None;
	return {x - (fromRight ? TextLayoutWidth(model) : 0), fromRight};
}

Range EditView::RangeDisplayLine(Surface *surface, const EditModel &model, Sci::Line lineVisible, const ViewStyle &vs) {
	Range rangeSubLine = Range(0, 0);
	if (lineVisible < 0) {
		return rangeSubLine;
	}
	const Sci::Line lineDoc = model.pcs->DocFromDisplay(lineVisible);
	const Sci::Position positionLineStart = model.pdoc->LineStart(lineDoc);
	std::shared_ptr<LineLayout> ll = RetrieveLineLayout(lineDoc, model);
	if (surface && ll) {
		LayoutLine(model, surface, vs, ll.get(), model.wrapWidth);
		const Sci::Line lineStartSet = model.pcs->DisplayFromDoc(lineDoc);
		const int subLine = static_cast<int>(lineVisible - lineStartSet);
		if (subLine < ll->lines) {
			rangeSubLine = ll->SubLineRange(subLine, LineLayout::Scope::visibleOnly);
			if (subLine == ll->lines-1) {
				rangeSubLine.end = model.pdoc->LineStart(lineDoc + 1) -
					positionLineStart;
			}
		}
	}
	rangeSubLine.start += positionLineStart;
	rangeSubLine.end += positionLineStart;
	return rangeSubLine;
}

SelectionPosition EditView::SPositionFromLocation(Surface *surface, const EditModel &model, PointDocument pt, bool canReturnInvalid,
	bool charPosition, bool virtualSpace, const ViewStyle &vs, const PRectangle rcClient) {
	return SPositionFromTextLocation(surface, model, {pt.x - vs.TextStart(model.BidirectionalR2L()), false}, pt.y,
		canReturnInvalid, charPosition, virtualSpace, vs, rcClient);
}

SelectionPosition EditView::SPositionFromTextLocation(Surface *surface, const EditModel &model, TextPositionX x, double y,
	bool canReturnInvalid, bool charPosition, bool virtualSpace, const ViewStyle &vs, const PRectangle rcClient) {
	Sci::Line visibleLine = static_cast<int>(std::floor(y / vs.lineHeight));
	if (!canReturnInvalid && (visibleLine < 0))
		visibleLine = 0;
	const Sci::Line lineDoc = model.pcs->DocFromDisplay(visibleLine);
	if (canReturnInvalid && (lineDoc < 0))
		return SelectionPosition(Sci::invalidPosition);
	if (lineDoc >= model.pdoc->LinesTotal())
		return SelectionPosition(canReturnInvalid ? Sci::invalidPosition :
			model.pdoc->Length());
	if (model.pcs->IsDisplayGap(visibleLine))
		return SelectionPosition(canReturnInvalid ? Sci::invalidPosition :
			model.pdoc->LineStart(model.pcs->GapBoundaryFromDisplay(visibleLine)));
	const int subLine = static_cast<int>(visibleLine - model.pcs->DisplayFromDoc(lineDoc));
	return SPositionFromTextRow(surface, model, x, lineDoc, subLine, canReturnInvalid, charPosition, virtualSpace, vs, rcClient);
}

SelectionPosition EditView::SPositionFromTextRow(Surface *surface, const EditModel &model, TextPositionX x, Sci::Line lineDoc,
	int subLine, bool canReturnInvalid, bool charPosition, bool virtualSpace, const ViewStyle &vs, const PRectangle rcClient) {
	const Sci::Position posLineStart = model.pdoc->LineStart(lineDoc);
	std::shared_ptr<LineLayout> ll = RetrieveLineLayout(lineDoc, model);
	if (surface && ll) {
		LayoutLine(model, surface, vs, ll.get(), model.wrapWidth);
		// Target layout can widen the shared canvas, while wrapped rows may still
		// use the previous wrap width. Resolve against that actual layout only now;
		// raw mouse coordinates use an absolute TextPositionX instead.
		PointDocument pt(x.Resolve(ll->paragraph ? ll->paragraphWidth : TextLayoutWidth(model)), 0);
		if (ll->paragraph && subLine >= 0 && subLine < ll->lines) {
			const auto &row = ll->paragraph->Lines()[subLine];
			const auto hit = ll->paragraph->HitTest(static_cast<float>(pt.x), row.top + row.height / 2, charPosition);
			SelectionPosition position(posLineStart + static_cast<Sci::Position>(hit.position));
			position.SetTrailingEdge(hit.trailing);
			const auto end = ll->paragraph->CaretPoint({ row.start + row.length, true });
			const auto beyond = (pt.x - end.x) * (model.BidirectionalR2L() ? -1 : 1);
			bool canExtend = virtualSpace && subLine == ll->lines - 1 && beyond > 0;
			if (canExtend || canReturnInvalid) {
				bool inside = false;
				XYPOSITION trailingEdge = end.x;
				for (const auto &rect : ll->paragraph->RangeRectangles(row.start, row.start + row.length)) {
					inside = inside || (pt.x >= rect.left && pt.x < rect.left + rect.width);
					trailingEdge = model.BidirectionalR2L() ? std::min<XYPOSITION>(trailingEdge, rect.left) :
						std::max<XYPOSITION>(trailingEdge, rect.left + rect.width);
				}
				// Virtual space belongs to logical EOL. A final opposite-direction
				// run can put EOL inside the row; real text beyond it is not padding.
				canExtend = canExtend && !inside && std::abs(trailingEdge - end.x) < 0.5f;
				if (canReturnInvalid && !inside && !canExtend) return SelectionPosition(Sci::invalidPosition);
			}
			if (canExtend) {
				position.SetPosition(posLineStart + ll->numCharsBeforeEOL);
				position.SetTrailingEdge(true);
				position.SetVirtualSpace(static_cast<Sci::Position>((beyond + vs.spaceWidth / 2) / vs.spaceWidth));
			}
			return position;
		}
		if (subLine < ll->lines) {
			const Range rangeSubLine = ll->SubLineRange(subLine, LineLayout::Scope::visibleOnly);
			const XYPOSITION subLineStart = ll->GetPosition(rangeSubLine.start);
			if (subLine > 0)	// Wrapped
				pt.x -= ll->wrapIndent;
			Sci::Position positionInLine = 0;
			if (model.BidirectionalEnabled()) {
				// Fill the line bidi data
				UpdateBidiData(model, vs, ll.get());

				const ScreenLine screenLine(ll.get(), subLine, vs, rcClient.right, tabWidthMinimumPixels);
				const auto slLayout = HitTestLayout(surface, model, screenLine);
				positionInLine = slLayout->PositionFromX(pt.x, charPosition) +
					rangeSubLine.start;
			} else {
				positionInLine = ll->FindPositionFromX(pt.x + subLineStart,
					rangeSubLine, charPosition);
			}
			if (positionInLine < rangeSubLine.end) {
				return SelectionPosition(model.pdoc->MovePositionOutsideChar(positionInLine + posLineStart, 1));
			}
			if (virtualSpace) {
				const XYPOSITION spaceWidth = vs.styles[ll->EndLineStyle()].spaceWidth;
				const int spaceOffset = static_cast<int>(
					(pt.x + subLineStart - ll->GetPosition(rangeSubLine.end) + (spaceWidth / 2)) / spaceWidth);
				return SelectionPosition(rangeSubLine.end + posLineStart, spaceOffset);
			}
			if (canReturnInvalid) {
				if (pt.x < (ll->GetPosition(rangeSubLine.end) - subLineStart)) {
					return SelectionPosition(model.pdoc->MovePositionOutsideChar(rangeSubLine.end + posLineStart, 1));
				}
			} else {
				return SelectionPosition(rangeSubLine.end + posLineStart);
			}
		}
		if (!canReturnInvalid)
			return SelectionPosition(ll->numCharsInLine + posLineStart);
	}
	return SelectionPosition(canReturnInvalid ? Sci::invalidPosition : posLineStart);
}

/**
* Find the document position corresponding to an x coordinate on a particular document line.
* Ensure is between whole characters when document is in multi-byte or UTF-8 mode.
* This method is used for rectangular selections and does not work on wrapped lines.
*/
SelectionPosition EditView::SPositionFromLineX(Surface *surface, const EditModel &model, Sci::Line lineDoc, TextPositionX positionX, const ViewStyle &vs) {
	std::shared_ptr<LineLayout> ll = RetrieveLineLayout(lineDoc, model);
	if (surface && ll) {
		const Sci::Position posLineStart = model.pdoc->LineStart(lineDoc);
		LayoutLine(model, surface, vs, ll.get(), model.wrapWidth);
		const XYPOSITION x = positionX.Resolve(ll->paragraph ? ll->paragraphWidth : TextLayoutWidth(model));
		const Range rangeSubLine = ll->SubLineRange(0, LineLayout::Scope::visibleOnly);
		if (ll->paragraph) {
			const auto hit = ll->paragraph->HitTest(static_cast<float>(x), 0);
			SelectionPosition position(posLineStart + static_cast<Sci::Position>(hit.position));
			position.SetTrailingEdge(hit.trailing);
			return position;
		}
		const XYPOSITION subLineStart = ll->GetPosition(rangeSubLine.start);
		const Sci::Position positionInLine = ll->FindPositionFromX(x + subLineStart, rangeSubLine, false);
		if (positionInLine < rangeSubLine.end) {
			return SelectionPosition(model.pdoc->MovePositionOutsideChar(positionInLine + posLineStart, 1));
		}
		const XYPOSITION spaceWidth = vs.styles[ll->EndLineStyle()].spaceWidth;
		const int spaceOffset = static_cast<int>(
			(x + subLineStart - ll->GetPosition(rangeSubLine.end) + (spaceWidth / 2)) / spaceWidth);
		return SelectionPosition(rangeSubLine.end + posLineStart, spaceOffset);
	}
	return SelectionPosition(0);
}

Sci::Line EditView::DisplayFromPosition(Surface *surface, const EditModel &model, SelectionPosition pos, const ViewStyle &vs) {
	const Sci::Position position = model.pdoc->ClampPositionIntoDocument(pos.Position());
	const Sci::Line lineDoc = model.pdoc->SciLineFromPosition(position);
	Sci::Line lineDisplay = model.pcs->DisplayFromDoc(lineDoc);
	std::shared_ptr<LineLayout> ll = RetrieveLineLayout(lineDoc, model);
	if (surface && ll) {
		LayoutLine(model, surface, vs, ll.get(), model.wrapWidth);
		const Sci::Position posLineStart = model.pdoc->LineStart(lineDoc);
		const Sci::Position posInLine = position - posLineStart;
		// Paragraphs own both visual homes. Plain LTR caret coordinates and
		// drawing use the following row at a soft wrap, irrespective of affinity.
		// Derive row identity from offsets, not fractional glyph-top coordinates.
		lineDisplay += ll->paragraph ? static_cast<Sci::Line>(ll->paragraph->CaretLine(
			{static_cast<size_t>(posInLine), pos.TrailingEdge()})) :
			ll->SubLineFromPosition(static_cast<int>(posInLine), PointEnd::start);
	}
	return std::clamp<Sci::Line>(lineDisplay, 0, std::max<Sci::Line>(0, model.pcs->LinesDisplayed() - 1));
}

Sci::Position EditView::StartEndDisplayLine(Surface *surface, const EditModel &model, Sci::Position pos, bool start, const ViewStyle &vs) {
	const Sci::Line line = model.pdoc->SciLineFromPosition(pos);
	std::shared_ptr<LineLayout> ll = RetrieveLineLayout(line, model);
	Sci::Position posRet = Sci::invalidPosition;
	if (surface && ll) {
		const Sci::Position posLineStart = model.pdoc->LineStart(line);
		LayoutLine(model, surface, vs, ll.get(), model.wrapWidth);
		const Sci::Position posInLine = pos - posLineStart;
		if (posInLine <= ll->numCharsInLine) {
			for (int subLine = 0; subLine < ll->lines; subLine++) {
				if ((posInLine >= ll->LineStart(subLine)) &&
				    (posInLine <= ll->LineStart(subLine + 1)) &&
				    (posInLine <= ll->numCharsBeforeEOL)) {
					if (start) {
						posRet = ll->LineStart(subLine) + posLineStart;
					} else {
						if (subLine == ll->lines - 1)
							posRet = ll->numCharsBeforeEOL + posLineStart;
						else
							posRet = model.pdoc->MovePositionOutsideChar(ll->LineStart(subLine + 1) + posLineStart - 1, -1, false);
					}
				}
			}
		}
	}
	return posRet;
}

namespace {

constexpr ColourRGBA colourBug(0xff, 0, 0xfe, 0xf0);

// Selection background colours are always defined, the value_or is to show if bug

ColourRGBA SelectionBackground(const EditModel &model, const ViewStyle &vsDraw, InSelection inSelection) {
	if (inSelection == InSelection::inNone)
		return colourBug;	// Not selected is a bug

	Element element = Element::SelectionBack;
	if (inSelection == InSelection::inAdditional)
		element = Element::SelectionAdditionalBack;
	if (!model.primarySelection)
		element = Element::SelectionSecondaryBack;
	if (!model.hasFocus) {
		if (inSelection == InSelection::inAdditional) {
			if (ColourOptional colour = vsDraw.ElementColour(Element::SelectionInactiveAdditionalBack)) {
				return *colour;
			}
		}
		if (ColourOptional colour = vsDraw.ElementColour(Element::SelectionInactiveBack)) {
			return *colour;
		}
	}
	return vsDraw.ElementColour(element).value_or(colourBug);
}

ColourOptional SelectionForeground(const EditModel &model, const ViewStyle &vsDraw, InSelection inSelection) {
	if (inSelection == InSelection::inNone)
		return {};
	Element element = Element::SelectionText;
	if (inSelection == InSelection::inAdditional)
		element = Element::SelectionAdditionalText;
	if (!model.primarySelection)	// Secondary selection
		element = Element::SelectionSecondaryText;
	if (!model.hasFocus) {
		if (inSelection == InSelection::inAdditional) {
			if (ColourOptional colour = vsDraw.ElementColour(Element::SelectionInactiveAdditionalText)) {
				return colour;
			}
		}
		element = Element::SelectionInactiveText;
	}
	return vsDraw.ElementColour(element);
}

ColourRGBA TextBackground(const EditModel &model, const ViewStyle &vsDraw, const LineLayout *ll,
	ColourOptional background, InSelection inSelection, bool inHotspot, int styleMain, Sci::Position i) {
	if (inSelection && (vsDraw.selection.layer == Layer::Base)) {
		return SelectionBackground(model, vsDraw, inSelection).Opaque();
	}
	if ((vsDraw.edgeState == EdgeVisualStyle::Background) &&
		(i >= ll->edgeColumn) &&
		(i < ll->numCharsBeforeEOL))
		return vsDraw.theEdge.colour;
	if (inHotspot) {
		if (const ColourOptional colourHotSpotBack = vsDraw.ElementColour(Element::HotSpotActiveBack)) {
			return colourHotSpotBack->Opaque();
		}
	}
	if (background && (styleMain != StyleBraceLight) && (styleMain != StyleBraceBad)) {
		return *background;
	}
	return vsDraw.styles[styleMain].back;
}

// Draw inverted text in a filled rectangle but omit the 4 corner pixels so appears rounded.
void DrawTextBlob(Surface *surface, const ViewStyle &vsDraw, PRectangle rcSegment,
	std::string_view text, ColourRGBA textBack, ColourRGBA textFore, bool fillBackground) {
	if (rcSegment.Empty())
		return;
	if (fillBackground) {
		surface->FillRectangleAligned(rcSegment, Fill(textBack));
	}
	const Font *ctrlCharsFont = vsDraw.styles[StyleControlChar].font.get();
	const int normalCharHeight = static_cast<int>(std::ceil(vsDraw.styles[StyleControlChar].capitalHeight));
	PRectangle rcCChar = rcSegment;
	rcCChar.left = rcCChar.left + 1;
	rcCChar.top = rcSegment.top + vsDraw.maxAscent - normalCharHeight;
	rcCChar.bottom = rcSegment.top + vsDraw.maxAscent + 1;

	// Ensure pixels to left and right coloured for central part avoiding top and bottom
	// pixels which will be drawn by DrawTextClippedUTF8.
	const PRectangle rcCentral = rcCChar.Inset(Point(0, 1));
	surface->FillRectangleAligned(rcCentral, Fill(textFore));

	const PRectangle rcChar = rcCChar.Inset(Point(1, 0));
	// NOLINTNEXTLINE(readability-suspicious-call-argument) Inverted text
	surface->DrawTextClippedUTF8(rcChar, ctrlCharsFont,
		rcSegment.top + vsDraw.maxAscent, text,
		textBack, textFore);
}

void FillLineRemainder(Surface *surface, const EditModel &model, const ViewStyle &vsDraw, const LineLayout *ll,
	Sci::Line line, PRectangle rcLine, XYPOSITION left, int subLine) {
	if (rcLine.Empty()) {
		return;
	}
	InSelection eolInSelection = InSelection::inNone;
	if (vsDraw.selection.visible && (subLine == (ll->lines - 1))) {
		eolInSelection = model.LineEndInSelection(line);
	}
	const bool drawEOLSelection = eolInSelection && vsDraw.selection.eolFilled && (line < model.pdoc->LinesTotal() - 1);

	const PRectangle rcArea = Clamp(rcLine, Edge::left, left);	// Limit to right side of line from 'left'

	const ColourRGBA selectionBack = drawEOLSelection ? SelectionBackground(model, vsDraw, eolInSelection) : ColourRGBA{};
	ColourRGBA base = vsDraw.styles[StyleDefault].back;
	if (drawEOLSelection && (vsDraw.selection.layer == Layer::Base)) {
		base = selectionBack;
	} else {
		const ColourOptional background = vsDraw.Background(model.GetMark(line), model.caret.active, ll->containsCaret);
		if (background) {
			base = *background;
		} else if (vsDraw.styles[ll->LastStyle()].eolFilled) {
			base = vsDraw.styles[ll->LastStyle()].back;
		}
	}
	surface->FillRectangleAligned(rcArea, Fill(base)); // WinUI
	if (drawEOLSelection && (vsDraw.selection.layer != Layer::Base)) {
		// This may be translucent
		surface->FillRectangleAligned(rcArea, selectionBack);
	}
}

// Stadium ends require different amounts of padding to look reasonable around text.
constexpr XYPOSITION divisorAngle = 2.0;	// <text>
constexpr XYPOSITION divisorCircle = 3.0;	// (text)
constexpr XYPOSITION EndPadding(Surface::Ends side, XYPOSITION height) noexcept {
	switch (side) {
	case Surface::Ends::leftFlat:
	case Surface::Ends::rightFlat:
		return 1;
	case Surface::Ends::leftAngle:
	case Surface::Ends::rightAngle:
		return height / divisorAngle;
	default:
		// semiCircles
		return height / divisorCircle;
	}
}

struct HorizontalPadding {
	XYPOSITION left = 0;
	XYPOSITION right = 0;
};

[[nodiscard]] constexpr PRectangle TextPart(const PRectangle &rc, const HorizontalPadding &padding) noexcept {
	return PRectangle(rc.left + padding.left, rc.top, rc.right - padding.right, rc.bottom);
}

HorizontalPadding StadiumPadding(Scintilla::EOLAnnotationVisible eolAnnotationVisible, XYPOSITION height) noexcept {
	if (eolAnnotationVisible >= EOLAnnotationVisible::Boxed) {
		if (eolAnnotationVisible == EOLAnnotationVisible::Boxed) {
			return { 1, 1 };
		}
		const Surface::Ends leftSide = static_cast<Surface::Ends>(static_cast<int>(eolAnnotationVisible) & 0xf);
		const Surface::Ends rightSide = static_cast<Surface::Ends>(static_cast<int>(eolAnnotationVisible) & 0xf0);
		const XYPOSITION leftSpace = EndPadding(leftSide, height);
		const XYPOSITION rightSpace = EndPadding(rightSide, height);
		return { leftSpace , rightSpace };
	}
	return {};
}

}

void EditView::UpdateMaxWidth(XYPOSITION width) noexcept {
	constexpr XYPOSITION maxInt = INT_MAX;
	const XYPOSITION cappedWidth = std::min(std::ceil(width), maxInt);
	lineWidthMaxSeen = std::max(lineWidthMaxSeen, static_cast<int>(cappedWidth));
}

void EditView::DrawEOL(Surface *surface, const EditModel &model, const ViewStyle &vsDraw, const LineLayout *ll,
	Sci::Line line, int xStart, PRectangle rcLine, int subLine, Sci::Position lineEnd, XYPOSITION subLineStart, ColourOptional background) {
	if (ll->paragraph) {
		if (subLine != ll->lines - 1) return;
		const auto selected = vsDraw.selection.visible && line < model.pdoc->LinesTotal() - 1 ? model.LineEndInSelection(line) : InSelection::inNone;
		if (!selected && ll->numCharsInLine == ll->numCharsBeforeEOL) return;
		const auto end = ll->paragraph->CaretPoint({ static_cast<size_t>(ll->numCharsBeforeEOL), true });
		const auto direction = model.BidirectionalR2L() ? -1 : 1;
		XYPOSITION trailingEdge = end.x;
		const auto &row = ll->paragraph->Lines()[subLine];
		for (const auto &rect : ll->paragraph->RangeRectangles(row.start, row.start + row.length)) {
			trailingEdge = model.BidirectionalR2L() ? std::min<XYPOSITION>(trailingEdge, rect.left) :
				std::max<XYPOSITION>(trailingEdge, rect.left + rect.width);
		}
		// Logical EOL can be inside an opposite-direction run. Its marker
		// occupies the reserved visual tail, never an unselected glyph's box.
		auto x = xStart + trailingEdge + direction * model.VirtualSpaceForLine(line) * vsDraw.spaceWidth;
		for (int i = ll->numCharsBeforeEOL; i < ll->numCharsInLine; ++i) {
			const auto &style = vsDraw.styles[ll->styles[i]];
			const auto width = ll->GetWidth(i + 1, i);
			const auto next = x + direction * width;
			const auto bounds = rcLine.WithHorizontalBounds(Interval(std::min(x, next), std::max(x, next)));
			const auto back = background.value_or(style.back);
			const auto fore = SelectionForeground(model, vsDraw, selected).value_or(style.fore);
			surface->FillRectangleAligned(bounds, selected ? SelectionBackground(model, vsDraw, selected) : back);
			const auto *representation = model.reprs->RepresentationFromCharacter(std::string_view(ll->chars.get() + i, 1));
			DrawTextBlob(surface, vsDraw, bounds, representation ? representation->stringRep : ControlCharacterString(ll->chars[i]),
				back.Opaque(), fore, false);
			x = next;
		}
		if (selected) {
			const auto next = x + direction * vsDraw.aveCharWidth;
			surface->FillRectangleAligned(rcLine.WithHorizontalBounds(Interval(std::min(x, next), std::max(x, next))),
				SelectionBackground(model, vsDraw, selected));
		}
		return;
	}

	const Sci::Position posLineStart = model.pdoc->LineStart(line);

	const bool lastSubLine = subLine == (ll->lines - 1);
	const Sci::Position virtualSpaces = lastSubLine ? model.VirtualSpaceForLine(line) : 0;
	const XYPOSITION spaceWidth = lastSubLine ? vsDraw.styles[ll->EndLineStyle()].spaceWidth : 0;
	const XYPOSITION virtualSpace = static_cast<XYPOSITION>(virtualSpaces) * spaceWidth;
	const XYPOSITION xEol = ll->GetPosition(lineEnd) - subLineStart;

	// Fill the virtual space and show selections within it
	if (virtualSpace > 0.0f) {
		const Interval intervalVirtual = Interval::FromLeftAndWidth(xEol + xStart, virtualSpace);
		const ColourRGBA backgroundFill = background.value_or(vsDraw.styles[ll->LastStyle()].back);
		surface->FillRectangleAligned(rcLine.WithHorizontalBounds(intervalVirtual), backgroundFill);
		if (vsDraw.selection.visible && (vsDraw.selection.layer == Layer::Base)) {
			const Sci::Position posLineEnd = posLineStart + ll->numCharsBeforeEOL;
			const SelectionSegment virtualSpaceRange(SelectionPosition(posLineEnd),
				SelectionPosition(posLineEnd, virtualSpaces));
			for (size_t r = 0; r<model.sel.Count(); r++) {
				const SelectionSegment portion = model.sel.Range(r).Intersect(virtualSpaceRange);
				if (!portion.Empty()) {
					PRectangle rcSegment = rcLine;
					rcSegment.left = xStart + ll->GetPosition(portion.start.Position() - posLineStart) -
						subLineStart + portion.start.VirtualSpaceWidth(spaceWidth);
					rcSegment.right = xStart + ll->GetPosition(portion.end.Position() - posLineStart) -
						subLineStart + portion.end.VirtualSpaceWidth(spaceWidth);
					rcSegment.left = (rcSegment.left > rcLine.left) ? rcSegment.left : rcLine.left;
					rcSegment.right = (rcSegment.right < rcLine.right) ? rcSegment.right : rcLine.right;
					surface->FillRectangleAligned(rcSegment, Fill(
						SelectionBackground(model, vsDraw, model.sel.RangeType(r)).Opaque()));
				}
			}
		}
	}

	const InSelection eolInSelection = (vsDraw.selection.visible && lastSubLine) ?
		model.LineEndInSelection(line) : InSelection::inNone;
	const bool lastLine = line >= (model.pdoc->LinesTotal() - 1);
	const bool drawEOLSelection = eolInSelection && !lastLine;

	const ColourRGBA selectionBack = SelectionBackground(model, vsDraw, eolInSelection);

	// Draw the [CR], [LF], or [CR][LF] blobs if visible line ends are on
	XYPOSITION blobsWidth = 0;
	if (lastSubLine) {
		for (int eolPos = ll->numCharsBeforeEOL; eolPos<ll->numCharsInLine;) {
			const int styleMain = ll->styles[eolPos];
			const ColourOptional selectionFore = SelectionForeground(model, vsDraw, eolInSelection);
			ColourRGBA textFore = selectionFore.value_or(vsDraw.styles[styleMain].fore);
			char hexits[4] = "";
			std::string_view ctrlChar;
			RepresentationAppearance appearance = RepresentationAppearance::Blob;
			const std::string_view rest(&ll->chars[eolPos], ll->numCharsInLine - eolPos);
			const Representation *repr = model.reprs->RepresentationFromCharacter(rest);
			const int widthBytes = repr ? static_cast<int>(rest.length()) : 1;
			if (!repr) {
				// No representation of whole line end so try first byte.
				repr = model.reprs->RepresentationFromCharacter(rest.substr(0, 1));
			}
			if (repr) {
				ctrlChar = repr->stringRep;
				appearance = repr->appearance;
				if (FlagSet(appearance, RepresentationAppearance::Colour)) {
					textFore = repr->colour;
				}
			} else {
				const unsigned char chEOL = rest.front();
				if (UTF8IsAscii(chEOL)) {
					ctrlChar = ControlCharacterString(chEOL);
				} else {
					Hexits(hexits, chEOL);
					ctrlChar = hexits;
				}
			}

			const PRectangle rcBlob = rcLine.WithHorizontalBounds(
				ll->Span(eolPos, eolPos + widthBytes).Offset(xStart - subLineStart + virtualSpace));
			blobsWidth += rcBlob.Width();
			const ColourRGBA textBack = TextBackground(model, vsDraw, ll, background, eolInSelection, false, styleMain, eolPos);
			if (drawEOLSelection && (vsDraw.selection.layer == Layer::Base)) {
				surface->FillRectangleAligned(rcBlob, Fill(selectionBack.Opaque()));
			} else {
				surface->FillRectangleAligned(rcBlob, Fill(textBack));
			}
			ColourRGBA blobText = textBack;
			if (drawEOLSelection && (vsDraw.selection.layer == Layer::UnderText)) {
				surface->FillRectangleAligned(rcBlob, selectionBack);
				blobText = textBack.MixedWith(selectionBack, selectionBack.GetAlphaComponent());
			}
			if (FlagSet(appearance, RepresentationAppearance::Blob)) {
				DrawTextBlob(surface, vsDraw, rcBlob, ctrlChar, blobText.Opaque(), textFore, phasesDraw == PhasesDraw::One); // WinUI
			} else {
				surface->DrawTextTransparentUTF8(rcBlob, vsDraw.styles[StyleControlChar].font.get(),
					rcBlob.top + vsDraw.maxAscent, ctrlChar, textFore);
			}
			if (drawEOLSelection && (vsDraw.selection.layer == Layer::OverText)) {
				surface->FillRectangleAligned(rcBlob, selectionBack);
			}
			eolPos += widthBytes;
		}
	}

	// Draw the eol-is-selected rectangle
	const PRectangle rcEOLIsSelected = rcLine.WithHorizontalBounds(
		Interval::FromLeftAndWidth(xEol + xStart + virtualSpace + blobsWidth, vsDraw.aveCharWidth));
	ColourRGBA base = vsDraw.styles[StyleDefault].back;
	if (drawEOLSelection && (vsDraw.selection.layer == Layer::Base)) {
		base = selectionBack;
	} else if (background) {
		base = *background;
	} else if (const Style &styleLast = vsDraw.styles[ll->LastStyle()]; styleLast.eolFilled) {
		base = styleLast.back;
	}
	surface->FillRectangleAligned(rcEOLIsSelected, Fill(base)); // WinUI
	if (drawEOLSelection && (vsDraw.selection.layer != Layer::Base)) {
		surface->FillRectangleAligned(rcEOLIsSelected, selectionBack);
	}

	const bool drawEOLAnnotationStyledText = (vsDraw.eolAnnotationVisible != EOLAnnotationVisible::Hidden) && model.pdoc->EOLAnnotationStyledText(line).text;
	const bool fillRemainder = (!lastSubLine || (!model.GetFoldDisplayText(line) && !drawEOLAnnotationStyledText));
	if (fillRemainder) {
		// Fill the remainder of the line
		FillLineRemainder(surface, model, vsDraw, ll, line, rcLine, rcEOLIsSelected.right, subLine);
	}

	bool drawWrapMarkEnd = false;

	if (subLine + 1 < ll->lines) {
		if (FlagSet(vsDraw.wrap.visualFlags, WrapVisualFlag::End)) {
			drawWrapMarkEnd = ll->LineStart(subLine + 1) != 0;
		}
		if (vsDraw.IsLineFrameOpaque(model.caret.active, ll->containsCaret)) {
			// Draw right of frame under marker
			surface->FillRectangleAligned(Side(rcLine, Edge::right, vsDraw.GetFrameWidth()),
				vsDraw.ElementColourForced(Element::CaretLineBack).Opaque());
		}
	}

	if (drawWrapMarkEnd) {
		PRectangle rcPlace = rcLine;
		const XYPOSITION maxLeft = rcLine.right - vsDraw.aveCharWidth;

		if (FlagSet(vsDraw.wrap.visualFlagsLocation, WrapVisualLocation::EndByText)) {
			rcPlace.left = std::min(xEol + xStart + virtualSpace, maxLeft);
			rcPlace.right = rcPlace.left + vsDraw.aveCharWidth;
		} else {
			// rcLine is clipped to text area
			rcPlace.right = rcLine.right;
			rcPlace.left = maxLeft;
		}
		if (!customDrawWrapMarker) {
			DrawWrapMarker(surface, rcPlace, true, vsDraw.WrapColour());
		} else {
			customDrawWrapMarker(surface, rcPlace, true, vsDraw.WrapColour());
		}
	}
}

void EditView::DrawFoldDisplayText(Surface *surface, const EditModel &model, const ViewStyle &vsDraw, const LineLayout *ll,
							  Sci::Line line, int xStart, PRectangle rcLine, int subLine, XYPOSITION subLineStart, DrawPhase phase) {
	const bool lastSubLine = subLine == (ll->lines - 1);
	if (!lastSubLine)
		return;

	const char *text = model.GetFoldDisplayText(line);
	if (!text)
		return;

	PRectangle rcSegment = rcLine;
	const std::string_view foldDisplayText(text);
	const Font *fontText = vsDraw.styles[StyleFoldDisplayText].font.get();
	const int widthFoldDisplayText = static_cast<int>(surface->WidthText(fontText, foldDisplayText));

	InSelection eolInSelection = InSelection::inNone;
	if (vsDraw.selection.visible) {
		eolInSelection = model.LineEndInSelection(line);
	}

	const XYPOSITION spaceWidth = vsDraw.styles[ll->EndLineStyle()].spaceWidth;
	const XYPOSITION virtualSpace = static_cast<XYPOSITION>(model.VirtualSpaceForLine(line)) * spaceWidth;
	rcSegment.left = xStart + ll->GetPosition(ll->numCharsInLine) - subLineStart + virtualSpace + vsDraw.aveCharWidth;
	rcSegment.right = rcSegment.left + static_cast<XYPOSITION>(widthFoldDisplayText);

	const ColourOptional background = vsDraw.Background(model.GetMark(line), model.caret.active, ll->containsCaret);
	const ColourOptional selectionFore = SelectionForeground(model, vsDraw, eolInSelection);
	const ColourRGBA textFore = selectionFore.value_or(vsDraw.styles[StyleFoldDisplayText].fore);
	const ColourRGBA textBack = TextBackground(model, vsDraw, ll, background, eolInSelection,
											false, StyleFoldDisplayText, -1);

	if (model.trackLineWidth) {
		// Fold display text border drawn on rcSegment.right with width 1 is the last visible object of the line
		UpdateMaxWidth(rcSegment.right + 1);
	}

	if (FlagSet(phase, DrawPhase::back)) {
		surface->FillRectangleAligned(rcSegment, Fill(textBack));

		// Fill Remainder of the line
		FillLineRemainder(surface, model, vsDraw, ll, line, rcLine, rcSegment.right, subLine);
	}

	if (FlagSet(phase, DrawPhase::text)) {
		if (phasesDraw != PhasesDraw::One) {
			surface->DrawTextTransparent(rcSegment, fontText,
				rcSegment.top + vsDraw.maxAscent, foldDisplayText,
				textFore);
		} else {
			surface->DrawTextNoClip(rcSegment, fontText,
				rcSegment.top + vsDraw.maxAscent, foldDisplayText,
				textFore, textBack);
		}
	}

	if (FlagSet(phase, DrawPhase::indicatorsFore)) {
		if (model.foldDisplayTextStyle == FoldDisplayTextStyle::Boxed) {
			PRectangle rcBox = rcSegment;
			rcBox.left = std::round(rcSegment.left);
			rcBox.right = std::round(rcSegment.right);
			surface->RectangleFrame(rcBox, Stroke(textFore));
		}
	}

	if (FlagSet(phase, DrawPhase::selectionTranslucent)) {
		if (eolInSelection && (line < model.pdoc->LinesTotal() - 1) && (vsDraw.selection.layer != Layer::Base)) {
			surface->FillRectangleAligned(rcSegment, SelectionBackground(model, vsDraw, eolInSelection));
		}
	}
}

void EditView::DrawEOLAnnotationText(Surface *surface, const EditModel &model, const ViewStyle &vsDraw, const LineLayout *ll,
	Sci::Line line, int xStart, PRectangle rcLine, int subLine, XYPOSITION subLineStart, DrawPhase phase) {

	const bool lastSubLine = subLine == (ll->lines - 1);
	if (!lastSubLine)
		return;

	if (vsDraw.eolAnnotationVisible == EOLAnnotationVisible::Hidden) {
		return;
	}
	const StyledText stEOLAnnotation = model.pdoc->EOLAnnotationStyledText(line);
	if (!stEOLAnnotation.text || !ValidStyledText(vsDraw, vsDraw.eolAnnotationStyleOffset, stEOLAnnotation)) {
		return;
	}
	const std::string_view eolAnnotationText(stEOLAnnotation.text, stEOLAnnotation.length);
	const size_t style = stEOLAnnotation.style + vsDraw.eolAnnotationStyleOffset;

	PRectangle rcSegment = rcLine;
	const Font *fontText = vsDraw.styles[style].font.get();

	const Surface::Ends ends = static_cast<Surface::Ends>(static_cast<int>(vsDraw.eolAnnotationVisible) & 0xff);

	const HorizontalPadding padding = StadiumPadding(vsDraw.eolAnnotationVisible, rcLine.Height());

	const int widthEOLAnnotationText = static_cast<int>(surface->WidthTextUTF8(fontText, eolAnnotationText) +
		padding.left + padding.right);

	const XYPOSITION spaceWidth = vsDraw.styles[ll->EndLineStyle()].spaceWidth;
	const XYPOSITION virtualSpace = static_cast<XYPOSITION>(model.VirtualSpaceForLine(line)) * spaceWidth;
	rcSegment.left = xStart +
		ll->GetPosition(ll->numCharsInLine) - subLineStart
		+ virtualSpace + vsDraw.aveCharWidth;

	const char *textFoldDisplay = model.GetFoldDisplayText(line);
	if (textFoldDisplay) {
		const std::string_view foldDisplayText(textFoldDisplay);
		rcSegment.left += static_cast<int>(
			surface->WidthText(vsDraw.styles[StyleFoldDisplayText].font.get(), foldDisplayText)) +
			vsDraw.aveCharWidth;
	}
	rcSegment.right = rcSegment.left + static_cast<XYPOSITION>(widthEOLAnnotationText);

	const ColourOptional background = vsDraw.Background(model.GetMark(line), model.caret.active, ll->containsCaret);
	const ColourRGBA textFore = vsDraw.styles[style].fore;
	const ColourRGBA textBack = TextBackground(model, vsDraw, ll, background, InSelection::inNone,
											false, static_cast<int>(style), -1);

	if (model.trackLineWidth) {
		// EOL Annotation text border drawn on rcSegment.right with width 1 is the last visible object of the line
		UpdateMaxWidth(rcSegment.right + 1);
	}

	if (FlagSet(phase, DrawPhase::back)) {
		// This fills in the whole remainder of the line even though
		// it may be double drawing. This is to allow stadiums with
		// curved or angled ends to have the area outside in the correct
		// background colour.
		surface->FillRectangleAligned(rcSegment, Fill(textBack));
		FillLineRemainder(surface, model, vsDraw, ll, line, rcLine, rcSegment.right, subLine);
	}

	const PRectangle rcText = TextPart(rcSegment, padding);

	// For single phase drawing, draw the text then any box over it
	if (FlagSet(phase, DrawPhase::text)) {
		if (phasesDraw == PhasesDraw::One) {
			surface->DrawTextNoClipUTF8(rcText, fontText,
			rcText.top + vsDraw.maxAscent, eolAnnotationText,
			textFore, textBack);
		}
	}

	// Draw any box or stadium shape
	if (FlagSet(phase, DrawPhase::indicatorsBack)) {
		const PRectangle rcBox = PixelAlign(rcSegment, 1);

		switch (vsDraw.eolAnnotationVisible) {
		case EOLAnnotationVisible::Standard:
			if (phasesDraw != PhasesDraw::One) {
				surface->FillRectangle(rcBox, textBack);
			}
			break;

		case EOLAnnotationVisible::Boxed:
			if (phasesDraw == PhasesDraw::One) {
				// Draw a rectangular outline around the text
				surface->RectangleFrame(rcBox, textFore);
			} else {
				// Draw with a fill to fill the edges of the rectangle.
				surface->RectangleDraw(rcBox, FillStroke(textBack, textFore));
			}
			break;

		default:
			if (phasesDraw == PhasesDraw::One) {
				// Draw an outline around the text
				surface->Stadium(rcBox, FillStroke(ColourRGBA(textBack, 0), textFore), ends);
			} else {
				// Draw with a fill to fill the edges of the shape.
				surface->Stadium(rcBox, FillStroke(textBack, textFore), ends);
			}
			break;
		}
	}

	// For multi-phase drawing draw the text last as transparent over any box
	if (FlagSet(phase, DrawPhase::text)) {
		if (phasesDraw != PhasesDraw::One) {
			surface->DrawTextTransparentUTF8(rcText, fontText,
				rcText.top + vsDraw.maxAscent, eolAnnotationText,
				textFore);
		}
	}
}

namespace {

constexpr bool AnnotationBoxedOrIndented(AnnotationVisible annotationVisible) noexcept {
	return AnyOf(annotationVisible, AnnotationVisible::Boxed, AnnotationVisible::Indented);
}

}

void EditView::DrawAnnotation(Surface *surface, const EditModel &model, const ViewStyle &vsDraw, const LineLayout *ll,
	Sci::Line line, int xOrigin, PRectangle rcLine, int subLine, DrawPhase phase) {
	const int indent = static_cast<int>(model.pdoc->GetLineIndentation(line) * vsDraw.spaceWidth);
	PRectangle rcSegment = rcLine;
	const int annotationLine = subLine - ll->lines;
	const StyledText stAnnotation = model.pdoc->AnnotationStyledText(line);
	if (stAnnotation.text && ValidStyledText(vsDraw, vsDraw.annotationStyleOffset, stAnnotation)) {
		if (FlagSet(phase, DrawPhase::back)) {
			surface->FillRectangleAligned(rcSegment, Fill(vsDraw.styles[0].back));
		}
		rcSegment.left = static_cast<XYPOSITION>(xOrigin);
		if (model.trackLineWidth || AnnotationBoxedOrIndented(vsDraw.annotationVisible)) {
			// Only care about calculating width if tracking or need to draw indented box
			int widthAnnotation = WidestLineWidth(surface, vsDraw, vsDraw.annotationStyleOffset, stAnnotation);
			if (AnnotationBoxedOrIndented(vsDraw.annotationVisible)) {
				widthAnnotation += static_cast<int>(vsDraw.spaceWidth * 2); // Margins
				rcSegment.left = static_cast<XYPOSITION>(xOrigin + indent);
				rcSegment.right = rcSegment.left + widthAnnotation;
			}
			UpdateMaxWidth(widthAnnotation);
		}
		const int annotationLines = model.pdoc->AnnotationLines(line);
		size_t start = 0;
		size_t lengthAnnotation = stAnnotation.LineLength(start);
		int lineInAnnotation = 0;
		while ((lineInAnnotation < annotationLine) && (start < stAnnotation.length)) {
			start += lengthAnnotation + 1;
			lengthAnnotation = stAnnotation.LineLength(start);
			lineInAnnotation++;
		}
		PRectangle rcText = rcSegment;
		if ((FlagSet(phase, DrawPhase::back)) && AnnotationBoxedOrIndented(vsDraw.annotationVisible)) {
			surface->FillRectangleAligned(rcText,
				Fill(vsDraw.styles[stAnnotation.StyleAt(start) + vsDraw.annotationStyleOffset].back));
			rcText.left += vsDraw.spaceWidth;
		}
		DrawStyledText(surface, vsDraw, vsDraw.annotationStyleOffset, rcText,
			stAnnotation, start, lengthAnnotation, phase);
		if ((FlagSet(phase, DrawPhase::back)) && (vsDraw.annotationVisible == AnnotationVisible::Boxed)) {
			const ColourRGBA colourBorder = vsDraw.styles[vsDraw.annotationStyleOffset].fore;
			const PRectangle rcBorder = PixelAlignOutside(rcSegment, surface->PixelDivisions());
			surface->FillRectangle(Side(rcBorder, Edge::left, 1), colourBorder);
			surface->FillRectangle(Side(rcBorder, Edge::right, 1), colourBorder);
			if (subLine == ll->lines) {
				surface->FillRectangle(Side(rcBorder, Edge::top, 1), colourBorder);
			}
			if (subLine == ll->lines + annotationLines - 1) {
				surface->FillRectangle(Side(rcBorder, Edge::bottom, 1), colourBorder);
			}
		}
	} else {
		// No annotation to draw so show bug with colourBug
		if (FlagSet(phase, DrawPhase::back)) {
			surface->FillRectangle(rcSegment, colourBug.Opaque());
		}
	}
}

namespace {

void DrawBlockCaret(Surface *surface, const EditModel &model, const ViewStyle &vsDraw, const LineLayout *ll,
	int subLine, int xOrigin, Sci::Position offset, Sci::Position posCaret, PRectangle rcCaret, ColourRGBA caretColour) {

	const Sci::Position lineStart = ll->LineStart(subLine);
	Sci::Position posBefore = posCaret;
	Sci::Position posAfter = model.pdoc->MovePositionOutsideChar(posCaret + 1, 1);
	Sci::Position numCharsToDraw = posAfter - posCaret;

	// Work out where the starting and ending offsets are. We need to
	// see if the previous character shares horizontal space, such as a
	// glyph / combining character. If so we'll need to draw that too.
	Sci::Position offsetFirstChar = offset;
	Sci::Position offsetLastChar = offset + (posAfter - posCaret);
	while ((posBefore > 0) && ((offsetLastChar - numCharsToDraw) >= lineStart)) {
		if (ll->GetWidth(offsetLastChar, offsetLastChar - numCharsToDraw) > 0) {
			// The char does not share horizontal space
			break;
		}
		// Char shares horizontal space, update the numChars to draw
		// Update posBefore to point to the prev char
		posBefore = model.pdoc->MovePositionOutsideChar(posBefore - 1, -1);
		numCharsToDraw = posAfter - posBefore;
		offsetFirstChar = offset - (posCaret - posBefore);
	}

	// See if the next character shares horizontal space, if so we'll
	// need to draw that too.
	offsetFirstChar = std::max<Sci::Position>(offsetFirstChar, 0);
	numCharsToDraw = offsetLastChar - offsetFirstChar;
	while ((offsetLastChar < ll->LineStart(subLine + 1)) && (offsetLastChar <= ll->numCharsInLine)) {
		// Update posAfter to point to the 2nd next char, this is where
		// the next character ends, and 2nd next begins. We'll need
		// to compare these two
		posBefore = posAfter;
		posAfter = model.pdoc->MovePositionOutsideChar(posAfter + 1, 1);
		offsetLastChar = offset + (posAfter - posCaret);
		if (ll->GetWidth(offsetLastChar, offsetLastChar - (posAfter - posBefore)) > 0) {
			// The char does not share horizontal space
			break;
		}
		// Char shares horizontal space, update the numChars to draw
		numCharsToDraw = offsetLastChar - offsetFirstChar;
	}

	// We now know what to draw, update the caret drawing rectangle
	rcCaret.left = ll->GetWidth(offsetFirstChar, lineStart) + xOrigin;
	rcCaret.right = ll->GetWidth(offsetFirstChar + numCharsToDraw, lineStart) + xOrigin;

	// Adjust caret position to take into account any word wrapping symbols.
	if ((ll->wrapIndent != 0) && (lineStart != 0)) {
		const XYPOSITION wordWrapCharWidth = ll->wrapIndent;
		rcCaret.left += wordWrapCharWidth;
		rcCaret.right += wordWrapCharWidth;
	}

	// This character is where the caret block is, we override the colours
	// (inversed) for drawing the caret here.
	const int styleMain = ll->styles[offsetFirstChar];
	const Font *fontText = vsDraw.styles[styleMain].font.get();
	const std::string_view text(&ll->chars[offsetFirstChar], numCharsToDraw);
	surface->DrawTextClipped(rcCaret, fontText,
		rcCaret.top + vsDraw.maxAscent, text, vsDraw.styles[styleMain].back,
		caretColour);
}

}

void EditView::DrawCarets(Surface *surface, const EditModel &model, const ViewStyle &vsDraw, const LineLayout *ll,
	Sci::Line lineDoc, int xOrigin, PRectangle rcLine, int subLine,
	const std::optional<SelectionRange> &rectangleCaret, bool mainRectangleRow) const {
	// When drag is active it is the only caret drawn
	const bool drawDrag = model.posDrag.IsValid();
	if (!vsDraw.selection.visible && !drawDrag)
		return;
	const bool drawRectangle = !drawDrag && model.sel.selType == Selection::SelTypes::rectangle;
	if (drawRectangle && !rectangleCaret) return;
	const Sci::Position posLineStart = model.pdoc->LineStart(lineDoc);
	// Logical islands are editing ranges, not separate physical rectangle carets.
	const size_t caretCount = (drawDrag || drawRectangle) ? 1 : model.sel.Count();
	for (size_t r = 0; r < caretCount; r++) {
		const bool mainCaret = drawRectangle ? mainRectangleRow : r == model.sel.Main();
		const SelectionRange &range = drawRectangle ? *rectangleCaret : model.sel.Range(r);
		SelectionPosition posCaret = drawDrag ? model.posDrag : range.caret;
		if ((vsDraw.DrawCaretInsideSelection(model.inOverstrike, imeCaretBlockOverride)) &&
			!drawDrag &&
			posCaret > range.anchor) {
			if (posCaret.VirtualSpace() > 0)
				posCaret.SetVirtualSpace(posCaret.VirtualSpace() - 1);
			else
				posCaret.SetPosition(model.pdoc->MovePositionOutsideChar(posCaret.Position()-1, -1));
		}
		const int offset = static_cast<int>(posCaret.Position() - posLineStart);
		const XYPOSITION spaceWidth = vsDraw.styles[ll->EndLineStyle()].spaceWidth;
		const XYPOSITION virtualOffset = posCaret.VirtualSpaceWidth(spaceWidth);
		if ((ll->paragraph ? offset >= 0 : ll->InLine(offset, subLine)) && offset <= ll->numCharsBeforeEOL) {
			if (ll->paragraph && ll->paragraph->CaretLine({ static_cast<size_t>(offset), posCaret.TrailingEdge() }) !=
				static_cast<size_t>(subLine)) continue;
			XYPOSITION xposCaret = ll->GetWidth(offset, ll->LineStart(subLine)) + virtualOffset;
			if (ll->paragraph) {
				xposCaret = ll->paragraph->CaretPoint({ static_cast<size_t>(offset), posCaret.TrailingEdge() }).x +
					virtualOffset * (model.BidirectionalR2L() ? -1 : 1);
			} else if (model.BidirectionalEnabled() && (posCaret.VirtualSpace() == 0)) {
				UpdateBidiData(model, vsDraw, ll);
				// Get caret point
				const ScreenLine screenLine(ll, subLine, vsDraw, rcLine.right, tabWidthMinimumPixels);

				const int caretPosition = offset - ll->LineStart(subLine);

				const auto slLayout = HitTestLayout(surface, model, screenLine);
				const XYPOSITION caretLeft = slLayout->XFromPosition(caretPosition);

				// In case of start of line, the cursor should be at the right
				xposCaret = caretLeft + virtualOffset;
			}
			if (ll->wrapIndent != 0) {
				const Sci::Position lineStart = ll->LineStart(subLine);
				if (lineStart != 0)	// Wrapped
					xposCaret += ll->wrapIndent;
			}
			const bool caretBlinkState = (model.caret.active && model.caret.on) || (!additionalCaretsBlink && !mainCaret);
			const bool caretVisibleState = additionalCaretsVisible || mainCaret;
			if ((xposCaret >= 0) && vsDraw.IsCaretVisible(mainCaret) &&
				(drawDrag || (caretBlinkState && caretVisibleState))) {
				bool canDrawBlockCaret = true;
				bool drawBlockCaret = false;
				XYPOSITION widthOverstrikeCaret;
				XYPOSITION blockStart = xposCaret;
				PRectangle rcCaret = rcLine;

				if (posCaret.Position() == model.pdoc->Length()) {   // At end of document
					canDrawBlockCaret = false;
					widthOverstrikeCaret = vsDraw.aveCharWidth;
				} else if ((posCaret.Position() - posLineStart) >= ll->numCharsInLine) {	// At end of line
					canDrawBlockCaret = false;
					widthOverstrikeCaret = vsDraw.aveCharWidth;
				} else {
					const int widthChar = model.pdoc->LenChar(posCaret.Position());
					widthOverstrikeCaret = ll->GetWidth(offset + widthChar, offset);
					if (ll->paragraph) {
						for (const auto &rect : ll->paragraph->RangeRectangles(offset, offset + widthChar)) {
							if (std::abs(rect.top - subLine * vsDraw.lineHeight) < 0.5f) {
								blockStart = rect.left;
								widthOverstrikeCaret = rect.width;
								break;
							}
						}
					}
				}
				// Make sure block caret visible
				constexpr XYPOSITION minimumBlockCaretWidth = 3.0f;
				widthOverstrikeCaret = std::max(widthOverstrikeCaret, minimumBlockCaretWidth);
				if (ll->paragraph && model.BidirectionalR2L() && !canDrawBlockCaret)
					blockStart -= widthOverstrikeCaret;

				// Move back slightly so line caret overlaps both character cells unless at start of text area.
				constexpr XYPOSITION justOverHalf = 0.51f;
				const XYPOSITION caretWidthOffset = (xposCaret > 0) ? justOverHalf : 0;

				xposCaret += xOrigin;
				const ViewStyle::CaretShape caretShape = drawDrag ? ViewStyle::CaretShape::line :
					vsDraw.CaretShapeForMode(model.inOverstrike, mainCaret);
				if (drawDrag) {
					/* Dragging text, use a line caret */
					rcCaret.left = std::round(xposCaret - caretWidthOffset);
					rcCaret.right = rcCaret.left + vsDraw.caret.width;
				} else if ((caretShape == ViewStyle::CaretShape::bar) && drawOverstrikeCaret) {
					/* Over-strike (insert mode), use a modified bar caret */
					rcCaret.top = rcCaret.bottom - 2;
					rcCaret.left = blockStart + xOrigin + 1;
					rcCaret.right = blockStart + xOrigin + widthOverstrikeCaret - 1;
				} else if ((caretShape == ViewStyle::CaretShape::block) || imeCaretBlockOverride) {
					/* Block caret */
					rcCaret.left = blockStart + xOrigin;
					if (canDrawBlockCaret && !(IsControl(ll->chars[offset]))) {
						drawBlockCaret = true;
						rcCaret.right = rcCaret.left + widthOverstrikeCaret;
					} else {
						rcCaret.right = rcCaret.left + (canDrawBlockCaret ? vsDraw.aveCharWidth : widthOverstrikeCaret);
					}
				} else {
					/* Line caret */
					rcCaret.left = std::round(xposCaret - caretWidthOffset);
					rcCaret.right = rcCaret.left + vsDraw.caret.width;
				}
				const Element elementCaret = mainCaret ? Element::Caret : Element::CaretAdditional;
				const ColourRGBA caretColour = vsDraw.ElementColourForced(elementCaret);
				//assert(caretColour.IsOpaque());
				if (drawBlockCaret && ll->paragraph) {
					surface->FillRectangleAligned(rcCaret, caretColour);
					surface->SetClip(rcCaret);
					const auto &style = vsDraw.styles[ll->styles[offset]];
					surface->DrawParagraph(*ll->paragraph, static_cast<size_t>(subLine), style.font.get(),
						Point(xOrigin, rcLine.top - subLine * vsDraw.lineHeight), rcCaret,
						{{ 0, static_cast<size_t>(ll->numCharsBeforeEOL), style.back }});
					surface->PopClip();
				} else if (drawBlockCaret) {
					DrawBlockCaret(surface, model, vsDraw, ll, subLine, xOrigin, offset, posCaret.Position(), rcCaret, caretColour);
				} else {
					surface->FillRectangleAligned(rcCaret, Fill(caretColour));
				}
			}
		}
		if (drawDrag)
			break;
	}
}

namespace {

void DrawWrapIndentAndMarker(Surface *surface, const ViewStyle &vsDraw, const LineLayout *ll,
	int xStart, PRectangle rcLine, ColourOptional background, DrawWrapMarkerFn customDrawWrapMarker,
	bool caretActive) {
	// default background here..
	surface->FillRectangleAligned(rcLine, Fill(background.value_or(vsDraw.styles[StyleDefault].back)));

	if (vsDraw.IsLineFrameOpaque(caretActive, ll->containsCaret)) {
		// Draw left of frame under marker
		surface->FillRectangleAligned(Side(rcLine, Edge::left, vsDraw.GetFrameWidth()),
			vsDraw.ElementColourForced(Element::CaretLineBack).Opaque());
	}

	if (FlagSet(vsDraw.wrap.visualFlags, WrapVisualFlag::Start)) {

		// draw continuation rect
		PRectangle rcPlace = rcLine;

		rcPlace.left = static_cast<XYPOSITION>(xStart);
		rcPlace.right = rcPlace.left + ll->wrapIndent;

		if (FlagSet(vsDraw.wrap.visualFlagsLocation, WrapVisualLocation::StartByText))
			rcPlace.left = rcPlace.right - vsDraw.aveCharWidth;
		else
			rcPlace.right = rcPlace.left + vsDraw.aveCharWidth;

		if (!customDrawWrapMarker) {
			DrawWrapMarker(surface, rcPlace, false, vsDraw.WrapColour());
		} else {
			customDrawWrapMarker(surface, rcPlace, false, vsDraw.WrapColour());
		}
	}
}

// On the curses platform, the terminal is drawing its own caret, so if the caret is within
// the main selection, do not draw the selection at that position.
// Use iDoc from DrawBackground and DrawForeground here because TextSegment has been adjusted
// such that, if the caret is inside the main selection, the beginning or end of that selection
// is at the end of a text segment.
// This function should only be called if iDoc is within the main selection.
InSelection CharacterInCursesSelection(Sci::Position iDoc, const EditModel &model, const ViewStyle &vsDraw) noexcept {
	const SelectionPosition &posCaret = model.sel.RangeMain().caret;
	const bool caretAtStart = posCaret < model.sel.RangeMain().anchor && posCaret.Position() == iDoc;
	const bool caretAtEnd = posCaret > model.sel.RangeMain().anchor &&
		vsDraw.DrawCaretInsideSelection(false, false) &&
		model.pdoc->MovePositionOutsideChar(posCaret.Position() - 1, -1) == iDoc;
	return (caretAtStart || caretAtEnd) ? InSelection::inNone : InSelection::inMain;
}

bool UniformParagraphColours(const EditModel &model, const ViewStyle &vs, const LineLayout &layout,
	ForwardRange row) noexcept {
	if (!layout.uniformParagraph || row.ContainsCharacter(model.braces[0]) ||
		row.ContainsCharacter(model.braces[1]) ||
		(!model.hotspot.Empty() && model.hotspot.First() < row.Last() && model.hotspot.Last() > row.First()))
		return false;
	if (vs.selection.visible && !model.sel.Empty()) {
		const auto limits = model.sel.Limits();
		if (limits.start.Position() < row.Last() && limits.end.Position() > row.First())
			return false;
	}
	return true;
}

bool ParagraphSpaceMayIntersectClip(const LineLayout &layout, TextSegment segment, Interval clip,
	std::optional<bool> &intersects) {
	// Skip the aggregate geometry query for short or represented runs.
	constexpr int minClipSegmentBytes = 32;
	if (layout.widthLine != LineLayout::wrapWidthInfinite || layout.lines != 1 ||
		segment.representation || segment.length < minClipSegmentBytes) return true;
	if (!intersects) {
		const auto rectangles = layout.paragraph->RangeRectangles(segment.start, segment.end());
		intersects = std::ranges::any_of(rectangles, [clip](const ParagraphRect &rect) {
			return rect.left <= clip.right && rect.left + rect.width >= clip.left;
		});
		// A run can end inside a space's shaping cluster, including within its
		// combining marks. Keep the dot if the cluster boundary is visible.
		if (!*intersects) {
			const auto x = layout.paragraph->CaretPoint({static_cast<size_t>(segment.end()), false}).x;
			intersects = x >= clip.left && x <= clip.right;
		}
	}
	return *intersects;
}

void DrawBackground(Surface *surface, const EditModel &model, const ViewStyle &vsDraw, const LineLayout *ll,
	int xStart, PRectangle rcLine, int subLine, ForwardRange lineRange, Sci::Position posLineStart,
	ColourOptional background) {
	const bool drawWhitespaceBackground = vsDraw.WhitespaceBackgroundDrawn() && !background;
	if (ll->paragraph) {
		const auto base = background.value_or(vsDraw.styles[StyleDefault].back);
		surface->FillRectangleAligned(rcLine, base);
		const bool idempotentBase = base.GetAlpha() == 0 || base.GetAlpha() == 255;
		if (!drawWhitespaceBackground && idempotentBase &&
			UniformParagraphColours(model, vsDraw, *ll, ForwardRange(posLineStart + lineRange.First(), posLineStart + lineRange.Last())) &&
			base == TextBackground(model, vsDraw, ll, background, InSelection::inNone, false, ll->styles[0], 0))
			return;
		auto fillRange = [&](int start, int end, ColourRGBA colour) {
			bool painted = false;
			for (const auto &rect : ll->paragraph->RangeRectangles(start, end)) {
				if (std::abs(rect.top - subLine * vsDraw.lineHeight) >= 0.5f) continue;
				const auto visible = Intersection(rcLine, Interval(xStart + rect.left, xStart + rect.left + rect.width));
				if (!visible.Empty()) {
					surface->FillRectangleAligned(visible, colour);
					painted = true;
				}
			}
			return painted;
		};
		const auto whitespaceBack = drawWhitespaceBackground ?
			vsDraw.ElementColourForced(Element::WhiteSpaceBack).Opaque() : base;
		bool indentation = subLine == 0;
		bool whitespacePainted = false;
		BreakFinder segments(ll, &model.sel, lineRange, posLineStart, 0,
			BreakFinder::BreakFor::ForegroundAndSelection, model.pdoc, model.reprs.get(), &vsDraw);
		while (segments.More()) {
			const auto segment = segments.Next();
			const auto position = posLineStart + segment.start;
			const auto selected = vsDraw.selection.visible ? model.sel.CharacterInSelection(position) : InSelection::inNone;
			const bool hotspot = !model.hotspot.Empty() && model.hotspot.ContainsCharacter(position);
			const auto colour = TextBackground(model, vsDraw, ll, background, selected, hotspot, ll->styles[segment.start], segment.start);
			// Clearing or replacing the same base is idempotent. Translucent
			// fills still need their second blend, as on the ordinary text path.
			if (colour != base || !idempotentBase)
				fillRange(segment.start, segment.end(), colour);
			if (!drawWhitespaceBackground) continue;
			const Interval clip(rcLine.left - xStart, rcLine.right - xStart);
			std::optional<bool> spacesIntersectClip;
			for (int i = segment.start; i < segment.end();) {
				const int start = i++;
				if (ll->chars[start] == ' ' && !segment.representation) {
					while (i < segment.end() && ll->chars[i] == ' ') ++i;
				} else if (ll->chars[start] != '\t' || !segment.representation || vsDraw.tabDrawMode == TabDrawMode::ControlChar) {
					indentation = false;
					continue;
				}
				if (vsDraw.WhiteSpaceVisible(indentation) &&
					(ll->chars[start] == '\t' || ParagraphSpaceMayIntersectClip(*ll, segment, clip, spacesIntersectClip)) &&
					fillRange(start, i, whitespaceBack))
					whitespacePainted = true;
			}
		}
		if (whitespacePainted) {
			NOTEPADS_EDITOR_TRACE(whitespaceTrace, ParagraphWhitespaceBackground);
		}
		return;
	}

	const bool selBackDrawn = vsDraw.SelectionBackgroundDrawn();
	bool inIndentation = subLine == 0;	// Do not handle indentation except on first subline.
	const XYPOSITION subLineStart = ll->GetPosition(lineRange.First());
	const XYPOSITION horizontalOffset = xStart - subLineStart;
	// Does not take margin into account but not significant
	const XYPOSITION xStartVisible = subLineStart - xStart;

	const BreakFinder::BreakFor breakFor = selBackDrawn ? BreakFinder::BreakFor::Selection : BreakFinder::BreakFor::Text;
	BreakFinder bfBack(ll, &model.sel, lineRange, posLineStart, xStartVisible, breakFor, model.pdoc, model.reprs.get(), &vsDraw,
		Interval(rcLine.left - horizontalOffset, rcLine.right - horizontalOffset));

	// Background drawing loop
	while (bfBack.More()) {

		const TextSegment ts = bfBack.Next();
		const Sci::Position i = ts.end() - 1;
		const Sci::Position iDoc = i + posLineStart;

		const Interval horizontal = ll->Span(ts.start, ts.end()).Offset(horizontalOffset);
		// Only try to draw if really visible - enhances performance by not calling environment to
		// draw strings that are completely past the right side of the window.
		if (!horizontal.Empty() && rcLine.Intersects(horizontal)) {
			const PRectangle rcSegment = Intersection(rcLine, horizontal);

			InSelection inSelection = vsDraw.selection.visible ? model.sel.CharacterInSelection(iDoc) : InSelection::inNone;
			if (FlagSet(vsDraw.caret.style, CaretStyle::Curses) && (inSelection == InSelection::inMain))
				inSelection = CharacterInCursesSelection(iDoc, model, vsDraw);
			const bool inHotspot = model.hotspot.ContainsCharacter(iDoc);
			ColourRGBA textBack = TextBackground(model, vsDraw, ll, background, inSelection,
				inHotspot, ll->styles[i], i);
			if (ts.representation) {
				if (ll->chars[i] == '\t' && vsDraw.tabDrawMode != TabDrawMode::ControlChar) {
					// Tab display
					if (drawWhitespaceBackground && vsDraw.WhiteSpaceVisible(inIndentation)) {
						textBack = vsDraw.ElementColourForced(Element::WhiteSpaceBack).Opaque();
					}
				} else {
					// Blob display
					inIndentation = false;
				}
			}
			surface->FillRectangleAligned(rcSegment, Fill(textBack));
			if (!ts.representation) {
				// Normal text display
				if (vsDraw.viewWhitespace != WhiteSpace::Invisible) {
					for (int cpos = 0; cpos <= i - ts.start; ) {
						int countSpaces = 0;
						while ((countSpaces <= i - ts.start - cpos) && (ll->chars[cpos + ts.start + countSpaces] == ' ')) {
							countSpaces++;
						}
						if (countSpaces) {
							if (drawWhitespaceBackground && vsDraw.WhiteSpaceVisible(inIndentation)) {
								const PRectangle rcSpace = Intersection(rcLine,
									ll->Span(cpos + ts.start, cpos + ts.start + countSpaces).Offset(horizontalOffset));
								surface->FillRectangleAligned(rcSpace,
									vsDraw.ElementColourForced(Element::WhiteSpaceBack).Opaque());
							}
							cpos += countSpaces;
						} else {
							inIndentation = false;
							cpos++;
						}
					}
				}
			}
		} else if (horizontal.left > rcLine.right) {
			break;
		}
	}
}

void DrawEdgeLine(Surface *surface, const ViewStyle &vsDraw, const LineLayout *ll,
	int xStart, PRectangle rcLine, ForwardRange lineRange) {
	if (vsDraw.edgeState == EdgeVisualStyle::Line) {
		PRectangle rcSegment = rcLine;
		const int edgeX = static_cast<int>(vsDraw.theEdge.column * vsDraw.spaceWidth);
		rcSegment.left = static_cast<XYPOSITION>(edgeX + xStart);
		if ((ll->wrapIndent != 0) && (lineRange.First() != 0))
			rcSegment.left -= ll->wrapIndent;
		rcSegment.right = rcSegment.left + 1;
		surface->FillRectangleAligned(rcSegment, Fill(vsDraw.theEdge.colour));
	} else if (vsDraw.edgeState == EdgeVisualStyle::MultiLine) {
		for (size_t edge = 0; edge < vsDraw.theMultiEdge.size(); edge++) {
			if (vsDraw.theMultiEdge[edge].column >= 0) {
				PRectangle rcSegment = rcLine;
				const int edgeX = static_cast<int>(vsDraw.theMultiEdge[edge].column * vsDraw.spaceWidth);
				rcSegment.left = static_cast<XYPOSITION>(edgeX + xStart);
				if ((ll->wrapIndent != 0) && (lineRange.First() != 0))
					rcSegment.left -= ll->wrapIndent;
				rcSegment.right = rcSegment.left + 1;
				surface->FillRectangleAligned(rcSegment, Fill(vsDraw.theMultiEdge[edge].colour));
			}
		}
	}
}

// Draw underline mark as part of background if on base layer
void DrawMarkUnderline(Surface *surface, const EditModel &model, const ViewStyle &vsDraw,
	Sci::Line line, PRectangle rcLine) {
	int marks = model.GetMark(line);
	for (int markBit = 0; (markBit <= MarkerMax) && marks; markBit++) {
		if ((marks & 1) && (vsDraw.markers[markBit].markType == MarkerSymbol::Underline) &&
			(vsDraw.markers[markBit].layer == Layer::Base)) {
			PRectangle rcUnderline = rcLine;
			rcUnderline.top = rcUnderline.bottom - 2;
			surface->FillRectangleAligned(rcUnderline, Fill(vsDraw.markers[markBit].back));
		}
		marks >>= 1;
	}
}

void DrawTranslucentSelection(Surface *surface, const EditModel &model, const ViewStyle &vsDraw, const LineLayout *ll,
	Sci::Line line, int xStart, PRectangle rcLine, int subLine, ForwardRange lineRange, int tabWidthMinimumPixels, Layer layer) {
	if (vsDraw.selection.layer == layer) {
		const Sci::Position posLineStart = model.pdoc->LineStart(line);
		const XYPOSITION subLineStart = ll->GetPosition(lineRange.First());
		const XYPOSITION horizontalOffset = xStart - subLineStart;
		// For each selection draw
		const Sci::Position virtualSpaces = (subLine == (ll->lines - 1)) ?
			model.VirtualSpaceForLine(line) : 0;
		const SelectionPosition posStart(posLineStart + lineRange.First());
		const SelectionPosition posEnd(posLineStart + lineRange.Last(), virtualSpaces);
		const SelectionSegment virtualSpaceRange(posStart, posEnd);
		for (size_t r = 0; r < model.sel.Count(); r++) {
			const SelectionSegment portion = model.sel.Range(r).Intersect(virtualSpaceRange);
			if (!portion.Empty()) {
				const SelectionSegment portionInLine = portion.Subtract(posLineStart);
				const ColourRGBA selectionBack = SelectionBackground(
					model, vsDraw, model.sel.RangeType(r));
				const XYPOSITION spaceWidth = vsDraw.styles[ll->EndLineStyle()].spaceWidth;
				const Interval intervalVirtual{
					portion.start.VirtualSpaceWidth(spaceWidth),
					portion.end.VirtualSpaceWidth(spaceWidth) };
				if (model.BidirectionalEnabled()) {
					const SelectionSegment portionInSubLine = portionInLine.Subtract(lineRange.First());

					if (!ll->paragraph) EditView::UpdateBidiData(model, vsDraw, ll);
					const ScreenLine screenLine(ll, subLine, vsDraw, rcLine.right, tabWidthMinimumPixels);
					const auto slLayout = HitTestLayout(surface, model, screenLine);

					if (slLayout) {
						const std::vector<Interval> intervals = slLayout->FindRangeIntervals(
							portionInSubLine.start.Position(), portionInSubLine.end.Position());
						for (const Interval &interval : intervals) {
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
							ll->diagnosticSelectionRight = interval.right;
#endif
							const PRectangle rcSelection = rcLine.WithHorizontalBounds(interval.Offset(xStart));
							surface->FillRectangleAligned(rcSelection, selectionBack);
						}
					}

					if (portion.end.VirtualSpace()) {
						const XYPOSITION xStartVirtual = ll->paragraph ?
							xStart + ll->paragraph->CaretPoint({ static_cast<size_t>(lineRange.Last()), true }).x :
							ll->GetPosition(lineRange.Last()) + horizontalOffset;
						const auto interval = ll->paragraph && model.BidirectionalR2L() ?
							Interval(-intervalVirtual.right, -intervalVirtual.left) : intervalVirtual;
						const PRectangle rcSegment = rcLine.WithHorizontalBounds(interval.Offset(xStartVirtual));
						surface->FillRectangleAligned(rcSegment, selectionBack);
					}
				} else {
					Interval intervalSegment = ll->Span(
						static_cast<int>(portionInLine.start.Position()),
						static_cast<int>(portionInLine.end.Position()))
						.Offset(horizontalOffset);
					intervalSegment.left += intervalVirtual.left;
					intervalSegment.right += intervalVirtual.right;
					if ((ll->wrapIndent != 0) && (lineRange.First() != 0)) {
						if ((portionInLine.start.Position() == lineRange.First()) &&
							model.sel.Range(r).ContainsCharacter(portion.start.Position() - 1))
							intervalSegment.left -= static_cast<int>(ll->wrapIndent); // indentation added to xStart was truncated to int, so we do the same here
					}
					const PRectangle rcSegment = Intersection(rcLine, intervalSegment);
					if (rcSegment.right > rcLine.left)
						surface->FillRectangleAligned(rcSegment, selectionBack);
				}
			}
		}
	}
}

void DrawCaretLineFramed(Surface *surface, const ViewStyle &vsDraw, const LineLayout *ll,
	PRectangle rcLine, int subLine) {
	const ColourOptional caretlineBack = vsDraw.ElementColour(Element::CaretLineBack);
	if (!caretlineBack) {
		return;
	}

	const ColourRGBA colourFrame = (vsDraw.caretLine.layer == Layer::Base) ?
		caretlineBack->Opaque() : *caretlineBack;

	const int width = vsDraw.GetFrameWidth();

	// Avoid double drawing the corners by removing the left and right sides when drawing top and bottom borders
	const PRectangle rcWithoutLeftRight = rcLine.Inset(Point(width, 0.0));

	if (subLine == 0 || ll->wrapIndent == 0 || vsDraw.caretLine.layer != Layer::Base || vsDraw.caretLine.subLine) {
		// Left
		surface->FillRectangleAligned(Side(rcLine, Edge::left, width), colourFrame);
	}
	if (subLine == 0 || vsDraw.caretLine.subLine) {
		// Top
		surface->FillRectangleAligned(Side(rcWithoutLeftRight, Edge::top, width), colourFrame);
	}
	if (subLine == ll->lines - 1 || vsDraw.caretLine.layer != Layer::Base || vsDraw.caretLine.subLine) {
		// Right
		surface->FillRectangleAligned(Side(rcLine, Edge::right, width), colourFrame);
	}
	if (subLine == ll->lines - 1 || vsDraw.caretLine.subLine) {
		// Bottom
		surface->FillRectangleAligned(Side(rcWithoutLeftRight, Edge::bottom, width), colourFrame);
	}
}

// Draw any translucent whole line states
void DrawTranslucentLineState(Surface *surface, const EditModel &model, const ViewStyle &vsDraw, const LineLayout *ll,
	Sci::Line line, PRectangle rcLine, int subLine, Layer layer) {
	if (layer == Layer::UnderText) {
		const unsigned int tint = model.pcs->LineTint(line);
		if (tint) surface->FillRectangleAligned(rcLine, ColourRGBA(static_cast<int>(tint)));
	}
	if ((model.caret.active || vsDraw.caretLine.alwaysShow) && vsDraw.ElementColour(Element::CaretLineBack) && ll->containsCaret &&
		vsDraw.caretLine.layer == layer) {
		if (vsDraw.caretLine.frame) {
			DrawCaretLineFramed(surface, vsDraw, ll, rcLine, subLine);
		} else {
			surface->FillRectangleAligned(rcLine, vsDraw.ElementColourForced(Element::CaretLineBack));
		}
	}
	const int marksOfLine = model.GetMark(line);
	int marksDrawnInText = marksOfLine & vsDraw.maskDrawInText;
	for (int markBit = 0; (markBit <= MarkerMax) && marksDrawnInText; markBit++) {
		if ((marksDrawnInText & 1) && (vsDraw.markers[markBit].layer == layer)) {
			if (vsDraw.markers[markBit].markType == MarkerSymbol::Background) {
				surface->FillRectangleAligned(rcLine, vsDraw.markers[markBit].BackWithAlpha());
			} else if (vsDraw.markers[markBit].markType == MarkerSymbol::Underline) {
				PRectangle rcUnderline = rcLine;
				rcUnderline.top = rcUnderline.bottom - 2;
				surface->FillRectangleAligned(rcUnderline, vsDraw.markers[markBit].BackWithAlpha());
			}
		}
		marksDrawnInText >>= 1;
	}
	int marksDrawnInLine = marksOfLine & vsDraw.maskInLine;
	for (int markBit = 0; (markBit <= MarkerMax) && marksDrawnInLine; markBit++) {
		if ((marksDrawnInLine & 1) && (vsDraw.markers[markBit].layer == layer)) {
			surface->FillRectangleAligned(rcLine, vsDraw.markers[markBit].BackWithAlpha());
		}
		marksDrawnInLine >>= 1;
	}
}

void DrawTabArrow(Surface *surface, PRectangle rcTab, int ymid,
	const ViewStyle &vsDraw, Stroke stroke) {

	const XYPOSITION halfWidth = stroke.width / 2.0;

	const XYPOSITION leftStroke = std::round(std::min(rcTab.left + 2, rcTab.right - 1)) + halfWidth;
	const XYPOSITION rightStroke = std::max(leftStroke, std::round(rcTab.right) - 1.0f - halfWidth);
	const XYPOSITION yMidAligned = ymid + halfWidth;
	const Point arrowPoint(rightStroke, yMidAligned);
	if (rightStroke > leftStroke) {
		// When not enough room, don't draw the arrow shaft
		surface->LineDraw(Point(leftStroke, yMidAligned), arrowPoint, stroke);
	}

	// Draw the arrow head if needed
	if (vsDraw.tabDrawMode == TabDrawMode::LongArrow) {
		XYPOSITION ydiff = std::floor(rcTab.Height() / 2);
		XYPOSITION xhead = rightStroke - ydiff;
		if (xhead <= rcTab.left) {
			ydiff -= rcTab.left - xhead;
			xhead = rcTab.left;
		}
		const Point ptsHead[] = {
			Point(xhead, yMidAligned - ydiff),
			arrowPoint,
			Point(xhead, yMidAligned + ydiff)
		};
		surface->PolyLine(ptsHead, std::size(ptsHead), stroke);
	}
}

void DrawIndicator(int indicNum, Sci::Position startPos, Sci::Position endPos, Surface *surface, const ViewStyle &vsDraw,
	const LineLayout *ll, int xStart, PRectangle rcLine, Sci::Position secondCharacter, int subLine, Indicator::State state,
	int value, const EditModel &model, int tabWidthMinimumPixels, std::shared_ptr<IScreenLineLayout> &indicatorLayout) {

	const XYPOSITION subLineStart = ll->GetPosition(ll->LineStart(subLine));
	const XYPOSITION horizontalOffset = xStart - subLineStart;

	std::vector<PRectangle> rectangles;

	const XYPOSITION left = ll->XInLine(startPos) + horizontalOffset;
	const XYPOSITION right = ll->XInLine(endPos) + horizontalOffset;
	const PRectangle rcIndic(left, rcLine.top + vsDraw.maxAscent, right,
		std::max(rcLine.top + vsDraw.maxAscent + 3, rcLine.bottom));

	if (model.BidirectionalEnabled()) {
		if (!indicatorLayout) {
			if (!ll->paragraph) EditView::UpdateBidiData(model, vsDraw, ll);
			ScreenLine screenLine(ll, subLine, vsDraw, rcLine.right - xStart, tabWidthMinimumPixels);
			indicatorLayout = HitTestLayout(surface, model, screenLine);
		}
		const ForwardRange lineRange = ForwardRange(ll->SubLineRange(subLine, LineLayout::Scope::visibleOnly));

		std::vector<Interval> intervals = indicatorLayout->FindRangeIntervals(
			startPos - lineRange.First(), endPos - lineRange.First());
		for (const Interval &interval : intervals) {
			PRectangle rcInterval = rcIndic;
			rcInterval.left = interval.left + xStart;
			rcInterval.right = interval.right + xStart;
			rectangles.push_back(rcInterval);
		}
	} else {
		rectangles.push_back(rcIndic);
	}

	for (const PRectangle &rc : rectangles) {
		PRectangle rcFirstCharacter = rc;
		// Allow full descent space for character indicators
		rcFirstCharacter.bottom = rcLine.top + vsDraw.maxAscent + vsDraw.maxDescent;
		if (secondCharacter >= 0) {
			rcFirstCharacter.right = ll->XInLine(secondCharacter) + horizontalOffset;
		} else {
			// Indicator continued from earlier line so make an empty box and don't draw
			rcFirstCharacter.right = rcFirstCharacter.left;
		}
		vsDraw.indicators[indicNum].Draw(surface, rc, rcLine, rcFirstCharacter, state, value);
	}
}

void DrawIndicators(Surface *surface, const EditModel &model, const ViewStyle &vsDraw, const LineLayout *ll,
	Sci::Line line, int xStart, PRectangle rcLine, int subLine, Sci::Position lineEnd, bool under, int tabWidthMinimumPixels) {
	// Draw decorators
	const Sci::Position posLineStart = model.pdoc->LineStart(line);
	const Sci::Position lineStart = ll->LineStart(subLine);
	const Sci::Position posLineEnd = posLineStart + lineEnd;
	// Every indicator in this paint pass uses the same screen line and fonts.
	// Shape it lazily once, rather than once per occurrence on a long line.
	// The physical-line cache handles reuse between paints and its invalidation.
	std::shared_ptr<IScreenLineLayout> indicatorLayout;

	for (const IDecoration *deco : model.pdoc->decorations->View()) {
		if (under == vsDraw.indicators[deco->Indicator()].under) {
			Sci::Position startPos = posLineStart + lineStart;
			while (startPos < posLineEnd) {
				const ForwardRange rangeRun(deco->StartRun(startPos), deco->EndRun(startPos));
				const Sci::Position endPos = std::min(rangeRun.Last(), posLineEnd);
				const int value = deco->ValueAt(startPos);
				if (value) {
					const bool hover = vsDraw.indicators[deco->Indicator()].IsDynamic() &&
						rangeRun.ContainsCharacter(model.hoverIndicatorPos);
					const Indicator::State state = hover ? Indicator::State::hover : Indicator::State::normal;
					const Sci::Position posSecond = model.pdoc->MovePositionOutsideChar(rangeRun.First() + 1, 1);
					DrawIndicator(deco->Indicator(), startPos - posLineStart, endPos - posLineStart,
						surface, vsDraw, ll, xStart, rcLine, posSecond - posLineStart, subLine, state,
						value, model, tabWidthMinimumPixels, indicatorLayout);
				}
				startPos = endPos;
			}
		}
	}

	// Use indicators to highlight matching braces
	if ((vsDraw.braceHighlightIndicatorSet && (model.bracesMatchStyle == StyleBraceLight)) ||
		(vsDraw.braceBadLightIndicatorSet && (model.bracesMatchStyle == StyleBraceBad))) {
		const int braceIndicator = (model.bracesMatchStyle == StyleBraceLight) ? vsDraw.braceHighlightIndicator : vsDraw.braceBadLightIndicator;
		if (under == vsDraw.indicators[braceIndicator].under) {
			const ForwardRange rangeLine(posLineStart + lineStart, posLineEnd);
			for (size_t brace = 0; brace <= 1; brace++) {
				if (rangeLine.ContainsCharacter(model.braces[brace])) {
					const Sci::Position braceOffset = model.braces[brace] - posLineStart;
					if (braceOffset < ll->numCharsInLine) {
						const Sci::Position braceEnd = model.pdoc->MovePositionOutsideChar(model.braces[brace] + 1, 1) - posLineStart;
						DrawIndicator(braceIndicator, braceOffset, braceEnd,
							surface, vsDraw, ll, xStart, rcLine, braceEnd, subLine, Indicator::State::normal,
							1, model, tabWidthMinimumPixels, indicatorLayout);
					}
				}
			}
		}
	}

	if (FlagSet(model.changeHistoryOption, ChangeHistoryOption::Indicators)) {
		// Draw editions
		constexpr int indexHistory = static_cast<int>(IndicatorNumbers::HistoryRevertedToOriginInsertion);
		{
			// Draw insertions
			Sci::Position startPos = posLineStart + lineStart;
			while (startPos < posLineEnd) {
				const ForwardRange rangeRun(startPos, model.pdoc->EditionEndRun(startPos));
				const Sci::Position endPos = std::min(rangeRun.Last(), posLineEnd);
				const int edition = model.pdoc->EditionAt(startPos);
				if (edition != 0) {
					const int indicator = ((edition - 1) * 2) + indexHistory;
					const Sci::Position posSecond = model.pdoc->MovePositionOutsideChar(rangeRun.First() + 1, 1);
					DrawIndicator(indicator, startPos - posLineStart, endPos - posLineStart,
						surface, vsDraw, ll, xStart, rcLine, posSecond - posLineStart, subLine, Indicator::State::normal,
						1, model, tabWidthMinimumPixels, indicatorLayout);
				}
				startPos = endPos;
			}
		}
		{
			// Draw deletions
			Sci::Position startPos = posLineStart + lineStart;
			while (startPos <= posLineEnd) {
				const unsigned int editions = model.pdoc->EditionDeletesAt(startPos);
				const Sci::Position posSecond = model.pdoc->MovePositionOutsideChar(startPos + 1, 1);
				for (unsigned int edition = 0; edition < 4; edition++) {
					if (editions & (1 << edition)) {
						const int indicator = (edition * 2) + indexHistory + 1;
						DrawIndicator(indicator, startPos - posLineStart, posSecond - posLineStart,
							surface, vsDraw, ll, xStart, rcLine, posSecond - posLineStart, subLine, Indicator::State::normal,
							1, model, tabWidthMinimumPixels, indicatorLayout);
					}
				}
				startPos = model.pdoc->EditionNextDelete(startPos);
			}
		}
	}
}

void DrawFoldLines(Surface *surface, const EditModel &model, const ViewStyle &vsDraw, const LineLayout *ll,
	Sci::Line line, PRectangle rcLine, int subLine) {
	const bool lastSubLine = subLine == (ll->lines - 1);
	const bool expanded = model.pcs->GetExpanded(line);
	const FoldLevel level = model.pdoc->GetFoldLevel(line);
	const FoldLevel levelNext = model.pdoc->GetFoldLevel(line + 1);
	if (LevelIsHeader(level) &&
		(LevelNumber(level) < LevelNumber(levelNext))) {
		const ColourRGBA foldLineColour = vsDraw.ElementColour(Element::FoldLine).value_or(
			vsDraw.styles[StyleDefault].fore);
		// Paint the line above the fold
		if ((subLine == 0) && FlagSet(model.foldFlags, (expanded ? FoldFlag::LineBeforeExpanded: FoldFlag::LineBeforeContracted))) {
			surface->FillRectangleAligned(Side(rcLine, Edge::top, 1.0), foldLineColour);
		}
		// Paint the line below the fold
		if (lastSubLine && FlagSet(model.foldFlags, (expanded ? FoldFlag::LineAfterExpanded : FoldFlag::LineAfterContracted))) {
			surface->FillRectangleAligned(Side(rcLine, Edge::bottom, 1.0), foldLineColour);
			// If contracted fold line drawn then don't overwrite with hidden line
			// as fold lines are more specific then hidden lines.
			if (!expanded) {
				return;
			}
		}
	}
	if (lastSubLine && model.pcs->GetVisible(line) && !model.pcs->GetVisible(line + 1)) {
		if (const ColourOptional hiddenLineColour = vsDraw.ElementColour(Element::HiddenLine)) {
			surface->FillRectangleAligned(Side(rcLine, Edge::bottom, 1.0), *hiddenLineColour);
		}
	}
}

ColourRGBA InvertedLight(ColourRGBA orig) noexcept {
	unsigned int r = orig.GetRed();
	unsigned int g = orig.GetGreen();
	unsigned int b = orig.GetBlue();
	const unsigned int l = (r + g + b) / 3; 	// There is a better calculation for this that matches human eye
	const unsigned int il = 0xff - l;
	if (l == 0)
		return white;
	r = r * il / l;
	g = g * il / l;
	b = b * il / l;
	return ColourRGBA(std::min(r, maximumByte), std::min(g, maximumByte), std::min(b, maximumByte));
}

}

void EditView::DrawIndentGuide(Surface *surface, XYPOSITION start, PRectangle rcSegment, bool highlight, bool offset) const {
	const Point from = Point::FromInts(0, offset ? 1 : 0);
	const PRectangle rcCopyArea(start + 1, rcSegment.top,
		start + 2, rcSegment.bottom);
	surface->Copy(rcCopyArea, from,
		highlight ? *pixmapIndentGuideHighlight : *pixmapIndentGuide);
}

void EditView::DrawParagraphForeground(Surface *surface, const EditModel &model, const ViewStyle &vsDraw, const LineLayout *ll,
	int xStart, PRectangle rcLine, int subLine, ForwardRange lineRange, Sci::Position posLineStart,
	ColourOptional background) {
	NOTEPADS_EDITOR_TRACE(paragraphTrace, ParagraphPaint);
	if (phasesDraw == PhasesDraw::One)
		DrawBackground(surface, model, vsDraw, ll, xStart, rcLine, subLine, lineRange, posLineStart, background);
	if (!lineRange.Empty() && !vsDraw.indicatorsSetFore && vsDraw.viewWhitespace == WhiteSpace::Invisible &&
		UniformParagraphColours(model, vsDraw, *ll, ForwardRange(posLineStart + lineRange.First(), posLineStart + lineRange.Last()))) {
		const auto &style = vsDraw.styles[ll->styles[0]];
		if (!style.underline) {
			surface->SetClip(rcLine);
			surface->DrawParagraph(*ll->paragraph, static_cast<size_t>(subLine), style.font.get(),
				Point(xStart, rcLine.top - subLine * vsDraw.lineHeight), rcLine,
				{{static_cast<size_t>(lineRange.First()), static_cast<size_t>(lineRange.Last() - lineRange.First()),
					style.visible ? style.fore : ColourRGBA(0)}});
			surface->PopClip();
			return;
		}
	}
	std::vector<ParagraphColourRun> colours;
	BreakFinder segments(ll, &model.sel, lineRange, posLineStart, 0,
		BreakFinder::BreakFor::ForegroundAndSelection, model.pdoc, model.reprs.get(), &vsDraw);
	auto foreground = [&](const TextSegment &segment) {
		const auto &style = vsDraw.styles[ll->styles[segment.start]];
		ColourRGBA colour = style.fore;
		const auto position = posLineStart + segment.start;
		if (!model.hotspot.Empty() && model.hotspot.ContainsCharacter(position))
			colour = vsDraw.ElementColour(Element::HotSpotActive).value_or(colour);
		if (vsDraw.indicatorsSetFore) {
			for (const IDecoration *deco : model.pdoc->decorations->View()) {
				const int value = deco->ValueAt(position);
				if (!value) continue;
				const Indicator &indicator = vsDraw.indicators[deco->Indicator()];
				const bool hover = indicator.IsDynamic() && Range(deco->StartRun(position), deco->EndRun(position)).ContainsCharacter(model.hoverIndicatorPos);
				const auto &appearance = hover ? indicator.sacHover : indicator.sacNormal;
				if (appearance.style == IndicatorStyle::TextFore)
					colour = !hover && FlagSet(indicator.Flags(), IndicFlag::ValueFore) ?
						ColourRGBA::FromRGB(value & static_cast<int>(IndicValue::Mask)) : appearance.fore;
			}
		}
		const auto selected = vsDraw.selection.visible ? model.sel.CharacterInSelection(position) : InSelection::inNone;
		colour = SelectionForeground(model, vsDraw, selected).value_or(colour);
		return style.visible ? colour : ColourRGBA(0);
	};
	while (segments.More()) {
		const auto segment = segments.Next();
		const auto colour = foreground(segment);
		if (!colours.empty() && colours.back().colour == colour) colours.back().length += segment.length;
		else colours.push_back({ static_cast<size_t>(segment.start), static_cast<size_t>(segment.length), colour });
	}
	surface->SetClip(rcLine);
	surface->DrawParagraph(*ll->paragraph, static_cast<size_t>(subLine), vsDraw.styles[ll->styles[0]].font.get(),
		Point(xStart, rcLine.top - subLine * vsDraw.lineHeight), rcLine, colours);
	// Glyphs keep whole-paragraph shaping; decorations use the same visual
	// range geometry, including disjoint islands of a logical style/selection.
	BreakFinder overlays(ll, &model.sel, lineRange, posLineStart, 0,
		BreakFinder::BreakFor::ForegroundAndSelection, model.pdoc, model.reprs.get(), &vsDraw);
	bool indentation = subLine == 0;
	const XYPOSITION whitespacePad = std::max<XYPOSITION>(0, vsDraw.whitespaceSize) + 1;
	const Interval whitespaceClip(rcLine.left - xStart - whitespacePad, rcLine.right - xStart + whitespacePad);
	while (overlays.More()) {
		const auto segment = overlays.Next();
		const auto colour = foreground(segment);
		const auto &style = vsDraw.styles[ll->styles[segment.start]];
		const bool hotspot = !model.hotspot.Empty() && model.hotspot.ContainsCharacter(posLineStart + segment.start);
		const bool decoration = style.underline || (hotspot && vsDraw.hotspotUnderline) ||
			(segment.representation && ll->chars[segment.start] != '\t');
		for (const auto &rect : decoration ? ll->paragraph->RangeRectangles(segment.start, segment.end()) : std::vector<ParagraphRect>{}) {
			if (std::abs(rect.top - subLine * vsDraw.lineHeight) >= 0.5f) continue;
			const PRectangle bounds = rcLine.WithHorizontalBounds(Interval(xStart + rect.left, xStart + rect.left + rect.width));
			if (style.underline || (hotspot && vsDraw.hotspotUnderline)) {
				PRectangle underline = bounds;
				underline.top += vsDraw.maxAscent + 1;
				underline.bottom = underline.top + 1;
				surface->FillRectangleAligned(underline, colour);
			}
			if (segment.representation && ll->chars[segment.start] != '\t') {
				const auto &repr = *segment.representation;
				const auto fore = FlagSet(repr.appearance, RepresentationAppearance::Colour) ? repr.colour : colour;
				const auto back = background.value_or(style.back);
				if (FlagSet(repr.appearance, RepresentationAppearance::Blob))
					DrawTextBlob(surface, vsDraw, bounds, repr.stringRep, back.Opaque(), fore, false);
				else surface->DrawTextTransparentUTF8(bounds, vsDraw.styles[StyleControlChar].font.get(),
					bounds.top + vsDraw.maxAscent, repr.stringRep, fore);
			}
		}
		if (vsDraw.viewWhitespace == WhiteSpace::Invisible) continue;
		std::optional<bool> spacesIntersectClip;
		for (int i = segment.start; i < segment.end(); ++i) {
			if (!IsSpaceOrTab(ll->chars[i])) { indentation = false; continue; }
			if (!vsDraw.WhiteSpaceVisible(indentation)) continue;
			if (ll->chars[i] == ' ' && !ParagraphSpaceMayIntersectClip(*ll, segment, whitespaceClip, spacesIntersectClip)) continue;
			const auto whitespace = vsDraw.ElementColour(Element::WhiteSpace).value_or(colour);
			for (const auto &rect : ll->paragraph->RangeRectangles(i, i + 1)) {
				const XYPOSITION middle = rcLine.top + vsDraw.lineHeight / 2;
				if (ll->chars[i] == ' ') {
					const auto x = xStart + rect.left + rect.width / 2 - vsDraw.whitespaceSize / 2;
					surface->FillRectangleAligned(PRectangle(x, middle, x + vsDraw.whitespaceSize,
						middle + vsDraw.whitespaceSize), whitespace);
				} else {
					const auto a = ll->paragraph->CaretPoint({ static_cast<size_t>(i), false }).x;
					const auto b = ll->paragraph->CaretPoint({ static_cast<size_t>(i + 1), true }).x;
					const auto direction = b < a ? -1.0f : 1.0f;
					const auto end = xStart + b - direction * 2;
					surface->LineDraw(Point(xStart + a + direction * 2, middle), Point(end, middle), Stroke(whitespace, 1));
					if (vsDraw.tabDrawMode == TabDrawMode::LongArrow) {
						const auto head = std::min<XYPOSITION>(tabArrowHeight, rect.width / 3);
						const Point points[] = { Point(end - direction * head, middle - head), Point(end, middle), Point(end - direction * head, middle + head) };
						surface->PolyLine(points, std::size(points), Stroke(whitespace, 1));
					}
				}
			}
		}
	}
	surface->PopClip();
}

void EditView::DrawForeground(Surface *surface, const EditModel &model, const ViewStyle &vsDraw, const LineLayout *ll,
	int xStart, PRectangle rcLine, int subLine, Sci::Line lineVisible, ForwardRange lineRange, Sci::Position posLineStart,
	ColourOptional background) {
	if (ll->paragraph) {
		DrawParagraphForeground(surface, model, vsDraw, ll, xStart, rcLine, subLine, lineRange, posLineStart, background);
		return;
	}

	const bool selBackDrawn = vsDraw.SelectionBackgroundDrawn();
	const bool drawWhitespaceBackground = vsDraw.WhitespaceBackgroundDrawn() && !background;
	bool inIndentation = subLine == 0;	// Do not handle indentation except on first subline.

	const XYPOSITION subLineStart = ll->GetPosition(lineRange.First());
	const XYPOSITION horizontalOffset = xStart - subLineStart;
	const XYPOSITION indentWidth = model.pdoc->IndentSize() * vsDraw.spaceWidth;

	// Does not take margin into account but not significant
	const XYPOSITION xStartVisible = subLineStart - xStart;

	// When lineHeight is odd, dotted indent guides are drawn offset by 1 on odd lines to join together.
	const bool offsetGuide = (lineVisible & 1) && (vsDraw.lineHeight & 1);

	// Same baseline used for all text
	const XYPOSITION ybase = rcLine.top + vsDraw.maxAscent;

	// Foreground drawing loop
	const BreakFinder::BreakFor breakFor = (((phasesDraw == PhasesDraw::One) && selBackDrawn) || vsDraw.SelectionTextDrawn())
		? BreakFinder::BreakFor::ForegroundAndSelection : BreakFinder::BreakFor::Foreground;
	BreakFinder bfFore(ll, &model.sel, lineRange, posLineStart, xStartVisible, breakFor, model.pdoc, model.reprs.get(), &vsDraw,
		Interval(rcLine.left - horizontalOffset, rcLine.right - horizontalOffset));

	while (bfFore.More()) {

		const TextSegment ts = bfFore.Next();
		const Sci::Position i = ts.end() - 1;
		const Sci::Position iDoc = i + posLineStart;

		const Interval horizontal = ll->Span(ts.start, ts.end()).Offset(horizontalOffset);
		// Only try to draw if really visible - enhances performance by not calling environment to
		// draw strings that are completely past the right side of the window.
		if (rcLine.Intersects(horizontal)) {
			const PRectangle rcSegment = rcLine.WithHorizontalBounds(horizontal);
			const int styleMain = ll->styles[i];
			ColourRGBA textFore = vsDraw.styles[styleMain].fore;
			const Font *textFont = vsDraw.styles[styleMain].font.get();
			// Hot-spot foreground
			const bool inHotspot = model.hotspot.ContainsCharacter(iDoc);
			if (inHotspot) {
				if (const ColourOptional colourHotSpot = vsDraw.ElementColour(Element::HotSpotActive)) {
					textFore = *colourHotSpot;
				}
			}
			if (vsDraw.indicatorsSetFore) {
				// At least one indicator sets the text colour so see if it applies to this segment
				for (const IDecoration *deco : model.pdoc->decorations->View()) {
					const int indicatorValue = deco->ValueAt(ts.start + posLineStart);
					if (indicatorValue) {
						const Indicator &indicator = vsDraw.indicators[deco->Indicator()];
						bool hover = false;
						if (indicator.IsDynamic()) {
							const Sci::Position startPos = ts.start + posLineStart;
							const ForwardRange rangeRun(deco->StartRun(startPos), deco->EndRun(startPos));
							hover =	rangeRun.ContainsCharacter(model.hoverIndicatorPos);
						}
						if (hover) {
							if (indicator.sacHover.style == IndicatorStyle::TextFore) {
								textFore = indicator.sacHover.fore;
							}
						} else {
							if (indicator.sacNormal.style == IndicatorStyle::TextFore) {
								if (FlagSet(indicator.Flags(), IndicFlag::ValueFore))
									textFore = ColourRGBA::FromRGB(indicatorValue & static_cast<int>(IndicValue::Mask));
								else
									textFore = indicator.sacNormal.fore;
							}
						}
					}
				}
			}
			// A partially selected grapheme is shaped as one segment. Match
			// the paragraph renderer, which colours it from its first byte.
			InSelection inSelection = vsDraw.selection.visible ?
				model.sel.CharacterInSelection(posLineStart + ts.start) : InSelection::inNone;
			if (FlagSet(vsDraw.caret.style, CaretStyle::Curses) && (inSelection == InSelection::inMain))
				inSelection = CharacterInCursesSelection(iDoc, model, vsDraw);
			if (const ColourOptional selectionFore = SelectionForeground(model, vsDraw, inSelection)) {
				textFore = *selectionFore;
			}
			ColourRGBA textBack = TextBackground(model, vsDraw, ll, background, inSelection, inHotspot, styleMain, i);
			if (ts.representation) {
				if (ll->chars[i] == '\t' && vsDraw.tabDrawMode != TabDrawMode::ControlChar) {
					// Tab display
					if (phasesDraw == PhasesDraw::One) {
						if (drawWhitespaceBackground && vsDraw.WhiteSpaceVisible(inIndentation))
							textBack = vsDraw.ElementColourForced(Element::WhiteSpaceBack).Opaque();
						surface->FillRectangleAligned(rcSegment, Fill(textBack));
					}
					if (inIndentation && vsDraw.viewIndentationGuides == IndentView::Real) {
						const Interval intervalCharacter = ll->SpanByte(static_cast<int>(i));
						for (int indentCount = static_cast<int>((intervalCharacter.left + epsilon) / indentWidth);
							indentCount <= (intervalCharacter.right - epsilon) / indentWidth;
							indentCount++) {
							if (indentCount > 0) {
								const XYPOSITION xIndent = std::floor(indentCount * indentWidth);
								DrawIndentGuide(surface, xIndent + xStart, rcSegment, ll->xHighlightGuide == xIndent, offsetGuide);
							}
						}
					}
					if (vsDraw.viewWhitespace != WhiteSpace::Invisible) {
						if (vsDraw.WhiteSpaceVisible(inIndentation)) {
							const PRectangle rcTab(rcSegment.left + 1, rcSegment.top + tabArrowHeight,
								rcSegment.right - 1, rcSegment.bottom - vsDraw.maxDescent);
							const int segmentTop = static_cast<int>(rcSegment.top) + (vsDraw.lineHeight / 2);
							const ColourRGBA whiteSpaceFore = vsDraw.ElementColour(Element::WhiteSpace).value_or(textFore);
							if (!customDrawTabArrow)
								DrawTabArrow(surface, rcTab, segmentTop, vsDraw, Stroke(whiteSpaceFore, 1.0f));
							else
								customDrawTabArrow(surface, rcTab, segmentTop, vsDraw, Stroke(whiteSpaceFore, 1.0f));
						}
					}
				} else {
					inIndentation = false;
					if (vsDraw.controlCharSymbol >= ' ') {
						// Using one font for all control characters so it can be controlled independently to ensure
						// the box goes around the characters tightly. Seems to be no way to work out what height
						// is taken by an individual character - internal leading gives varying results.
						const Font *ctrlCharsFont = vsDraw.styles[StyleControlChar].font.get();
						const char cc[2] = { static_cast<char>(vsDraw.controlCharSymbol), '\0' };
						// NOLINTNEXTLINE(readability-suspicious-call-argument) Inverted text
						surface->DrawTextNoClip(rcSegment, ctrlCharsFont,
							ybase, cc, textBack, textFore);
					} else {
						if (FlagSet(ts.representation->appearance, RepresentationAppearance::Colour)) {
							textFore = ts.representation->colour;
						}
						if (FlagSet(ts.representation->appearance, RepresentationAppearance::Blob)) {
							DrawTextBlob(surface, vsDraw, rcSegment, ts.representation->stringRep,
								textBack.Opaque(), textFore, phasesDraw == PhasesDraw::One); // WinUI
						} else {
							surface->DrawTextTransparentUTF8(rcSegment, vsDraw.styles[StyleControlChar].font.get(),
								ybase, ts.representation->stringRep, textFore);
						}
					}
				}
			} else {
				// Normal text display
				if (vsDraw.styles[styleMain].visible) {
					const std::string_view text(&ll->chars[ts.start], i - ts.start + 1);
					if (phasesDraw != PhasesDraw::One) {
						surface->DrawTextTransparent(rcSegment, textFont,
							ybase, text, textFore);
					} else {
						surface->DrawTextNoClip(rcSegment, textFont,
							ybase, text, textFore, textBack);
					}
				} else if (vsDraw.styles[styleMain].invisibleRepresentation[0]) {
					const std::string_view text = vsDraw.styles[styleMain].invisibleRepresentation;
					if (phasesDraw != PhasesDraw::One) {
						surface->DrawTextTransparentUTF8(rcSegment, textFont,
							ybase, text, textFore);
					} else {
						surface->DrawTextNoClipUTF8(rcSegment, textFont,
							ybase, text, textFore, textBack);
					}
				}
				if (vsDraw.viewWhitespace != WhiteSpace::Invisible ||
					(inIndentation && vsDraw.viewIndentationGuides != IndentView::None)) {
					for (int cpos = 0; cpos <= i - ts.start; cpos++) {
						if (ll->chars[cpos + ts.start] == ' ') {
							if (vsDraw.viewWhitespace != WhiteSpace::Invisible) {
								if (vsDraw.WhiteSpaceVisible(inIndentation)) {
									const Interval intervalSpace = ll->SpanByte(cpos + ts.start).Offset(horizontalOffset);
									const XYPOSITION xmid = (intervalSpace.left + intervalSpace.right) / 2;
									if ((phasesDraw == PhasesDraw::One) && drawWhitespaceBackground) {
										textBack = vsDraw.ElementColourForced(Element::WhiteSpaceBack).Opaque();
										const PRectangle rcSpace = rcLine.WithHorizontalBounds(intervalSpace);
										surface->FillRectangleAligned(rcSpace, Fill(textBack));
									}
									const int halfDotWidth = vsDraw.whitespaceSize / 2;
									PRectangle rcDot(xmid - halfDotWidth,
										rcSegment.top + (vsDraw.lineHeight / 2), 0.0f, 0.0f);
									rcDot.right = rcDot.left + vsDraw.whitespaceSize;
									rcDot.bottom = rcDot.top + vsDraw.whitespaceSize;
									const ColourRGBA whiteSpaceFore = vsDraw.ElementColour(Element::WhiteSpace).value_or(textFore);
									surface->FillRectangleAligned(rcDot, Fill(whiteSpaceFore));
								}
							}
							if (inIndentation && vsDraw.viewIndentationGuides == IndentView::Real) {
								const Interval intervalCharacter = ll->SpanByte(cpos + ts.start);
								for (int indentCount = static_cast<int>((intervalCharacter.left + epsilon) / indentWidth);
									indentCount <= (intervalCharacter.right - epsilon) / indentWidth;
									indentCount++) {
									if (indentCount > 0) {
										const XYPOSITION xIndent = std::floor(indentCount * indentWidth);
										DrawIndentGuide(surface, xIndent + xStart, rcSegment, ll->xHighlightGuide == xIndent, offsetGuide);
									}
								}
							}
						} else {
							inIndentation = false;
						}
					}
				}
			}
			if ((inHotspot && vsDraw.hotspotUnderline) || vsDraw.styles[styleMain].underline) {
				PRectangle rcUL = rcSegment;
				rcUL.top = ybase + 1;
				rcUL.bottom = ybase + 2;
				ColourRGBA colourUnderline = textFore;
				if (inHotspot && vsDraw.hotspotUnderline) {
					colourUnderline = vsDraw.ElementColour(Element::HotSpotActive).value_or(textFore);
				}
				surface->FillRectangleAligned(rcUL, colourUnderline);
			}
		} else if (horizontal.left > rcLine.right) {
			break;
		}
	}
}

void EditView::DrawIndentGuidesOverEmpty(Surface *surface, const EditModel &model, const ViewStyle &vsDraw, const LineLayout *ll,
	Sci::Line line, int xStart, PRectangle rcLine, int subLine, Sci::Line lineVisible) {
	if (AnyOf(vsDraw.viewIndentationGuides, IndentView::LookForward, IndentView::LookBoth)
		&& (subLine == 0)) {
		const Sci::Position posLineStart = model.pdoc->LineStart(line);
		int indentSpace = model.pdoc->GetLineIndentation(line);
		const Sci::Position indentOffset = std::min(model.pdoc->GetLineIndentPosition(line) - posLineStart,
			static_cast<Sci::Position>(ll->numCharsInLine));
		int xStartText = static_cast<int>(ll->GetPosition(indentOffset));

		// Find the most recent line with some text

		constexpr int largeIndent = 100000;

		constexpr Sci::Line maxCheck = 20;

		Sci::Line lineLastWithText = line;
		while (lineLastWithText > std::max(line - maxCheck, static_cast<Sci::Line>(0)) && model.pdoc->IsWhiteLine(lineLastWithText)) {
			lineLastWithText--;
		}
		if (lineLastWithText < line) {
			xStartText = largeIndent;	// Don't limit to visible indentation on empty line
			// This line is empty, so use indentation of last line with text
			int indentLastWithText = model.pdoc->GetLineIndentation(lineLastWithText);
			const int isFoldHeader = LevelIsHeader(model.pdoc->GetFoldLevel(lineLastWithText));
			if (isFoldHeader) {
				// Level is one more level than parent
				indentLastWithText += model.pdoc->IndentSize();
			}
			if (vsDraw.viewIndentationGuides == IndentView::LookForward) {
				// In LookForward mode, previous line only used if it is a fold header
				if (isFoldHeader) {
					indentSpace = std::max(indentSpace, indentLastWithText);
				}
			} else {	// LookBoth
				indentSpace = std::max(indentSpace, indentLastWithText);
			}
		}

		Sci::Line lineNextWithText = line;
		while (lineNextWithText < std::min(line + maxCheck, model.pdoc->LinesTotal()) && model.pdoc->IsWhiteLine(lineNextWithText)) {
			lineNextWithText++;
		}
		if (lineNextWithText > line) {
			xStartText = largeIndent;	// Don't limit to visible indentation on empty line
			// This line is empty, so use indentation of first next line with text
			indentSpace = std::max(indentSpace,
				model.pdoc->GetLineIndentation(lineNextWithText));
		}

		const bool offsetGuide = (lineVisible & 1) && (vsDraw.lineHeight & 1);
		for (int indentPos = model.pdoc->IndentSize(); indentPos < indentSpace; indentPos += model.pdoc->IndentSize()) {
			const XYPOSITION xIndent = std::floor(indentPos * vsDraw.spaceWidth);
			if (xIndent >= xStartText || xIndent + xStart + 1 >= rcLine.right)
				break;
			DrawIndentGuide(surface, xIndent + xStart, rcLine, ll->xHighlightGuide == xIndent, offsetGuide);
		}
	}
}

void EditView::DrawLine(Surface *surface, const EditModel &model, const ViewStyle &vsDraw, const LineLayout *ll,
	Sci::Line line, Sci::Line lineVisible, int xOrigin, PRectangle rcLine, int subLine, DrawPhase phase) {

	if (subLine >= ll->lines) {
		DrawAnnotation(surface, model, vsDraw, ll, line, xOrigin, rcLine, subLine, phase);
		return; // No further drawing
	}

	const bool clipLine = !bufferedDraw && !LinesOverlap();
	if (clipLine) {
		surface->SetClip(rcLine);
	}

	// See if something overrides the line background colour.
	const ColourOptional background = vsDraw.Background(model.GetMark(line), model.caret.active, ll->containsCaret);

	const Sci::Position posLineStart = model.pdoc->LineStart(line);

	const ForwardRange lineRange = ForwardRange(ll->SubLineRange(subLine, LineLayout::Scope::visibleOnly));
	const ForwardRange lineRangeIncludingEnd = ForwardRange(ll->SubLineRange(subLine, LineLayout::Scope::includeEnd));
	const XYPOSITION subLineStart = ll->GetPosition(lineRange.First());

	if ((ll->wrapIndent != 0) && (subLine > 0)) {
		if (FlagSet(phase, DrawPhase::back)) {
			DrawWrapIndentAndMarker(surface, vsDraw, ll, xOrigin, rcLine, background, customDrawWrapMarker, model.caret.active);
		}
	}
	const int xStart = xOrigin + ((subLine > 0) ? static_cast<int>(ll->wrapIndent) : 0);

	if (phasesDraw != PhasesDraw::One) {
		if (FlagSet(phase, DrawPhase::back)) {
			DrawBackground(surface, model, vsDraw, ll,
				xStart, rcLine, subLine, lineRange, posLineStart,
				background);
			DrawFoldDisplayText(surface, model, vsDraw, ll, line, xStart, rcLine, subLine, subLineStart, DrawPhase::back);
			DrawEOLAnnotationText(surface, model, vsDraw, ll, line, xStart, rcLine, subLine, subLineStart, DrawPhase::back);
			// Remove drawBack to not draw again in DrawFoldDisplayText
			phase = static_cast<DrawPhase>(static_cast<int>(phase) & ~static_cast<int>(DrawPhase::back));
			DrawEOL(surface, model, vsDraw, ll,
				line, xStart, rcLine, subLine, lineRange.Last(), subLineStart, background);
			if (vsDraw.IsLineFrameOpaque(model.caret.active, ll->containsCaret))
				DrawCaretLineFramed(surface, vsDraw, ll, rcLine, subLine);
		}

		if (FlagSet(phase, DrawPhase::indicatorsBack)) {
			DrawIndicators(surface, model, vsDraw, ll, line, xStart, rcLine, subLine,
				lineRangeIncludingEnd.Last(), true, tabWidthMinimumPixels);
			DrawEdgeLine(surface, vsDraw, ll, xStart, rcLine, lineRange);
			DrawMarkUnderline(surface, model, vsDraw, line, rcLine);
		}
	}

	if (FlagSet(phase, DrawPhase::text)) {
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
		ll->diagnosticSelectionRight = -1;
#endif
		if (vsDraw.selection.visible) {
			DrawTranslucentSelection(surface, model, vsDraw, ll,
				line, xStart, rcLine, subLine, lineRange, tabWidthMinimumPixels, Layer::UnderText);
		}
		DrawTranslucentLineState(surface, model, vsDraw, ll, line, rcLine, subLine, Layer::UnderText);
		DrawForeground(surface, model, vsDraw, ll,
			xStart, rcLine, subLine, lineVisible, lineRange, posLineStart,
			background);
	}

	if (FlagSet(phase, DrawPhase::indentationGuides)) {
		DrawIndentGuidesOverEmpty(surface, model, vsDraw, ll, line, xStart, rcLine, subLine, lineVisible);
	}

	if (FlagSet(phase, DrawPhase::indicatorsFore)) {
		DrawIndicators(surface, model, vsDraw, ll, line, xStart, rcLine, subLine,
			lineRangeIncludingEnd.Last(), false, tabWidthMinimumPixels);
	}

	DrawFoldDisplayText(surface, model, vsDraw, ll, line, xStart, rcLine, subLine, subLineStart, phase);
	DrawEOLAnnotationText(surface, model, vsDraw, ll, line, xStart, rcLine, subLine, subLineStart, phase);

	if (phasesDraw == PhasesDraw::One) {
		DrawEOL(surface, model, vsDraw, ll,
			line, xStart, rcLine, subLine, lineRange.Last(), subLineStart, background);
		if (vsDraw.IsLineFrameOpaque(model.caret.active, ll->containsCaret))
			DrawCaretLineFramed(surface, vsDraw, ll, rcLine, subLine);
		DrawEdgeLine(surface, vsDraw, ll, xStart, rcLine, lineRange);
		DrawMarkUnderline(surface, model, vsDraw, line, rcLine);
	}

	if (vsDraw.selection.visible && FlagSet(phase, DrawPhase::selectionTranslucent)) {
		DrawTranslucentSelection(surface, model, vsDraw, ll,
			line, xStart, rcLine, subLine, lineRange, tabWidthMinimumPixels, Layer::OverText);
	}

	if (FlagSet(phase, DrawPhase::lineTranslucent)) {
		DrawTranslucentLineState(surface, model, vsDraw, ll, line, rcLine, subLine, Layer::OverText);
	}

	if (clipLine) {
		surface->PopClip();
	}
}

void EditView::PrefetchLine(Surface *surface, const EditModel &model, const ViewStyle &vsDraw,
	Sci::Line line, int length, Sci::Line row, PRectangle rcClient, bool canonicalY, unsigned &remaining) {
	if (!remaining || !surface->CanPrefetchText()) return;
	// Lookahead may reach a native-lexed row before visible styling does.
	// Rasterizing its temporary default style wastes pixels and worker slots.
	// Keep this optional catch-up bounded and avoid container style callbacks.
	const auto lexer = model.pdoc->GetLexInterface();
	if (lexer && !lexer->UseContainerLexing() &&
		!model.pdoc->EnsureStyledToWithinLimit(model.pdoc->LineStart(line + 1), TextPrefetchPlan::MaximumBytes)) return;
	LineLayout layout(line, length);
	--remaining;
	LayoutLine(model, surface, vsDraw, &layout, model.wrapWidth);
	if (layout.paragraph || layout.lines != 1 || layout.GetPosition(layout.numCharsInLine) > 4096) return;
	auto rectangle = vsDraw.TextRectangle(rcClient, model.BidirectionalR2L());
	rectangle.top = canonicalY ? 0 : model.DisplayRowY(row, vsDraw.lineHeight);
	rectangle.bottom = rectangle.top + vsDraw.lineHeight;
	const auto origin = model.GetVisibleOriginInMain();
	const int xStart = vsDraw.TextStart(model.BidirectionalR2L()) - model.xOffset + static_cast<int>(origin.x);
	const auto start = model.pdoc->LineStart(line);
	const ForwardRange range(layout.SubLineRange(0, LineLayout::Scope::visibleOnly));
	DrawForeground(surface, model, vsDraw, &layout, xStart, rectangle, 0, row, range, start, {});
}

void EditView::PrefetchExpensiveText(Surface *surface, const EditModel &model, const ViewStyle &vsDraw,
	PRectangle rcClient, uint64_t attachment, uint64_t revision, unsigned &remaining) {
	if (!remaining || bufferedDraw || model.pdoc->dbcsCodePage != CpUtf8 || model.BidirectionalR2L() ||
		vsDraw.lineHeight <= 0 || !surface->CanPrefetchText()) return;
	if (model.pdoc->Length() == 0) return;
	// This startup plan is armed by an accepted semantic follow request. Text
	// edits cancel outstanding candidates; they never rescan an ASCII document.
	if (expensiveValid && expensiveAttachment == attachment && expensiveRevision != revision) {
		expensiveRevision = revision;
		expensiveNext = static_cast<unsigned>(expensivePrefetch.candidates.size());
		return;
	}
	if (!expensiveValid || expensiveAttachment != attachment) {
		expensivePrefetch = {};
		expensiveNext = 0;
		std::string text;
		for (Sci::Line line = 0; line < model.pdoc->LinesTotal() && line < TextPrefetchPlan::MaximumLines; ++line) {
			const auto start = model.pdoc->LineStart(line);
			const auto end = model.pdoc->LineStart(line + 1);
			if (start >= static_cast<Sci::Position>(TextPrefetchPlan::MaximumBytes) ||
				end > static_cast<Sci::Position>(TextPrefetchPlan::MaximumBytes)) break;
			const auto length = end - start;
			if (length <= 0 || length > 4096 || !model.pcs->GetVisible(line)) continue;
			text.resize(static_cast<size_t>(length));
			model.pdoc->GetCharRange(text.data(), start, length);
			const auto weight = TextPrefetchPlan::Weight(text);
			if (weight < 8 || weight <= expensivePrefetch.candidates.back().weight) continue;
			if (model.BidirectionalEnabled() && surface->NeedsParagraphLayout(text)) continue;
			expensivePrefetch.Consider(line, static_cast<int>(length), weight);
		}
		expensiveAttachment = attachment;
		expensiveRevision = revision;
		expensiveValid = true;
	}
	while (remaining && expensiveNext < expensivePrefetch.candidates.size() && surface->CanPrefetchText()) {
		const auto &candidate = expensivePrefetch.candidates[expensiveNext++];
		if (candidate.line < 0) continue;
		const auto line = static_cast<Sci::Line>(candidate.line);
		PrefetchLine(surface, model, vsDraw, line, candidate.bytes, model.pcs->DisplayFromDoc(line), rcClient, true, remaining);
	}
}

void EditView::PrefetchText(Surface *surface, const EditModel &model, const ViewStyle &vsDraw,
	PRectangle rcArea, PRectangle rcClient, bool forward, unsigned &remaining) {
	if (!remaining || bufferedDraw || model.pdoc->dbcsCodePage != CpUtf8 || model.BidirectionalR2L() ||
		vsDraw.lineHeight <= 0 || !surface->CanPrefetchText()) return;
	const auto [first, end] = model.VisibleDisplayRows(rcArea, vsDraw.lineHeight);
	if (first >= end) return;
	auto &cursor = forward ? prefetchForward : prefetchBackward;
	if (cursor < first || cursor >= end) cursor = first;
	std::string text;
	for (Sci::Line scanned = 0; scanned < std::min<Sci::Line>(128, end - first) && remaining && surface->CanPrefetchText(); ++scanned) {
		const Sci::Line row = cursor;
		cursor = row + 1 < end ? row + 1 : first;
		if (model.pcs->IsDisplayGap(row)) continue;
		const auto line = model.pcs->DocFromDisplay(row);
		if (model.pcs->DisplayFromDoc(line) != row) continue;
		const auto start = model.pdoc->LineStart(line);
		const auto length = model.pdoc->LineStart(line + 1) - start;
		if (length <= 0 || length > 4096) continue;
		text.resize(static_cast<size_t>(length));
		model.pdoc->GetCharRange(text.data(), start, length);
		if (!std::any_of(text.begin(), text.end(), [](unsigned char ch) { return ch >= 0xF0 && ch <= 0xF4; })) continue;
		if (model.BidirectionalEnabled() && surface->NeedsParagraphLayout(text)) continue;
		// Lookahead must never evict visible rows from LineCache.Page, whose
		// page-sized modulo mapping deliberately favours the current viewport.
		// Reuse the exact style/selection/representation segmenter. This does
		// not update width tracking, caret ownership or document/viewport state.
		PrefetchLine(surface, model, vsDraw, line, static_cast<int>(length), row, rcClient, false, remaining);
	}
}

void EditView::PaintText(Surface *surfaceWindow, const EditModel &model, const ViewStyle &vsDraw,
	PRectangle rcArea, PRectangle rcClient) {
	NOTEPADS_EDITOR_TRACE(paintTrace, TextPaint);
	// Allow text at start of line to overlap 1 pixel into the margin as this displays
	// serifs and italic stems for aliased text.
	const int leftTextOverlap = ((model.xOffset == 0) && (vsDraw.leftMarginWidth > 0)) ? 1 : 0;

	// Do the painting
	const PRectangle textBounds = vsDraw.TextRectangle(rcClient, model.BidirectionalR2L());
	if (rcArea.right > textBounds.left - leftTextOverlap && rcArea.left < textBounds.right) {

		Surface *surface = surfaceWindow;
		if (bufferedDraw) {
			surface = pixmapLine.get();
			PLATFORM_ASSERT(pixmapLine->Initialised());
		}
		surface->SetMode(model.CurrentSurfaceMode());

		const Point ptOrigin = model.GetVisibleOriginInMain();

		const auto [firstRow, endRow] = model.VisibleDisplayRows(rcArea, vsDraw.lineHeight);
		const int screenLinePaintFirst = static_cast<int>(firstRow - model.TopLineOfMain());
		const int xOrigin = vsDraw.TextStart(model.BidirectionalR2L()) - model.xOffset + static_cast<int>(ptOrigin.x);

		const SelectionPosition posCaret = model.posDrag.IsValid() ? model.posDrag : model.sel.CaretForDisplay();
		const Sci::Line lineCaret = model.pdoc->SciLineFromPosition(posCaret.Position());
		const int caretOffset = static_cast<int>(posCaret.Position() - model.pdoc->LineStart(lineCaret));
		const bool drawRectangle = !model.posDrag.IsValid() && model.sel.selType == Selection::SelTypes::rectangle;
		const SelectionRange rectangle = model.sel.RectangularCopy();
		TextPositionX rectangleAnchorX, rectangleEndX;
		Sci::Line rectangleAnchorRow = 0;
		Sci::Line rectangleEndRow = 0;
		if (drawRectangle) {
			// Keep this projection local to the paint. Layout/zoom/scroll changes
			// cannot leave an independently cached rectangle geometry behind.
			const Point rectangleAnchor = LocationFromPosition(surface, model, rectangle.anchor, 0, vsDraw, PointEnd::start, rcClient);
			rectangleAnchorX = CaptureTextX(model, vsDraw, rectangleAnchor.x - vsDraw.TextStart(model.BidirectionalR2L()) + model.xOffset);
			const Point rectangleEnd = LocationFromPosition(surface, model, rectangle.caret, 0, vsDraw, PointEnd::start, rcClient);
			rectangleEndX = CaptureTextX(model, vsDraw, rectangleEnd.x - vsDraw.TextStart(model.BidirectionalR2L()) + model.xOffset);
			rectangleAnchorRow = static_cast<Sci::Line>(rectangleAnchor.y / vsDraw.lineHeight);
			rectangleEndRow = static_cast<Sci::Line>(rectangleEnd.y / vsDraw.lineHeight);
		}

		PRectangle rcTextArea = rcClient;
		if (vsDraw.marginInside) {
			rcTextArea = textBounds;
		} else {
			rcTextArea = rcArea;
		}

		// Remove selection margin from drawing area so text will not be drawn
		// on it in unbuffered mode.
		const bool clipping = !bufferedDraw && vsDraw.marginInside;
		if (clipping) {
			PRectangle rcClipText = rcTextArea;
			rcClipText.left -= leftTextOverlap;
			surfaceWindow->SetClip(rcClipText);
		}

		// Start one soft budget when the first new row enters the viewport.
		std::optional<std::chrono::steady_clock::time_point> previewDeadline;
		// Share the cold viewport with the existing pumps. The UI measures
		// the top rows while workers measure later rows. Never wait for a
		// worker: these short-lived requests belong only to this paint pass.
		struct PaintJob {
			Sci::Line line;
			std::unique_ptr<IBackgroundLineJob> job;
			bool drawingOnly;
		};
		std::vector<PaintJob> paintJobs;
		std::optional<unsigned> initialMisses;
		bool restoredPrefix = false;
		bool refreshDrawings = false;
		bool drawBudgetSpent = false;
		bool openingFirstRow = false;
		bool openingViewport = false;
		// Measuring the initial scroll extent can create descriptors before
		// the first paint. A split selection or wider viewport can need more text.
		// A pan may already have set deferredPaint for the eventual full
		// repaint, so track exhausted measurement budgets independently.
		const auto canMeasurePrefix = [&](const LineLayout::LeadingLayout &pending) noexcept {
			if (pending.backgroundFailed) return false;
			// A first paint at a distant X offset or past the deadline
			// hasn't tried to measure the left edge yet.
			if (!pending.preview) return !pending.exhaustedPrefixSegments;
			const auto paint = PrefixPaintFor(model, pending);
			return pending.exhaustedPrefixSegments < PaintSegmentLimit(paint.unsplit) &&
				!CoversLeadingPreview(pending.preview, textBounds.Width(), paint);
		};
		// A restore can create a descriptor while measuring widths. Allow
		// the same bounded validation as scrolling, but keep cold selections
		// on long, unindexed rows on the asynchronous path.
		const auto canPreviewRestoredRow = [&](Sci::Line line, const LineLayout::LeadingLayout &pending) {
			return ((model.reprs->OnlyDefaultUtf8() && model.pdoc->IsPlainPreviewLine(line)) ||
				pending.sourceLength < minimumBackgroundLineBytes ||
				(pending.sourceLength <= maximumPaintValidationBytes && (pending.preview || model.sel.Empty()))) &&
				CanDeferLeadingLayout(model, vsDraw, line);
		};
		const auto startPaintJobs = [&](Sci::Line first) {
			if (model.sel.Count() != 1 || model.sel.IsRectangular() || !model.sel.RangeMain().Empty() ||
				!model.reprs->OnlyDefaultUtf8() || endRow - first < 8) return;
			const auto last = first + std::min<Sci::Line>(endRow - first, 64);
			const auto &visible = llc.VisibleLayouts();
			// The first font fallback and colour draw can be cold at open.
			// Prepare the next row immediately while that first draw runs.
			// A return scroll has already paid for several misses before
			// starting the refresh. Leave fewer fully synchronous rows.
			const int lead = openingFirstRow ? 1 : (refreshDrawings ? 2 : 4);
			for (auto row = first + lead; row < last; ++row) {
				if (model.pcs->IsDisplayGap(row)) continue;
				const auto line = model.pcs->DocFromDisplay(row);
				// A multi-line annotation can map several display rows to one job.
				if (!paintJobs.empty() && paintJobs.back().line == line) continue;
				if (!model.pdoc->IsPlainPreviewLine(line)) continue;
				const auto it = visible.find(line);
				if (it == visible.end() || (it->second && !it->second->leadingLayout)) continue;
				const auto start = model.pdoc->LineStart(line);
				const auto style = static_cast<unsigned char>(model.pdoc->StyleIndexAt(start));
				bool cachedPrefix = false;
				if (prefixes) {
					const auto &cached = prefixes[static_cast<size_t>(line) % prefixSlots];
					cachedPrefix = cached.preview && cached.preview->LineNumber() == line &&
						cached.generation == backgroundLayoutGeneration && cached.styleClock == model.pdoc->GetStyleClock() &&
						cached.sourceStart == start && cached.sourceLength == model.pdoc->LineEnd(line) - start &&
						cached.style == style && CoversLeadingPreview(cached.preview, textBounds.Width(), {true});
					if (cachedPrefix && !refreshDrawings) continue;
				}
				// In separate background and text passes the restored rows
				// already have covering descriptors. Only geometry jobs need
				// permission to measure a new prefix.
				if (!cachedPrefix && it->second && !canMeasurePrefix(*it->second->leadingLayout)) continue;
				const auto data = model.pdoc->AllView().ContiguousData(start, prefixBytes);
				if (!data) continue;
				if (!vsDraw.styles[style].visible || vsDraw.styles[style].italic) continue;
				if (cachedPrefix && vsDraw.styles[style].monospaceASCII &&
					std::all_of(data, data + prefixBytes, [](unsigned char ch) { return ch >= ' ' && ch <= '~'; }))
					continue; // Fixed-width ASCII measurement produces no drawing layout.
				if (!backgroundLineService) backgroundLineService = surface->CreateBackgroundLineService();
				if (!backgroundLineService) break;
				BackgroundLineRequest request;
				request.style = style;
				request.indexedPlain = true;
				request.prefixOnly.assign(data, prefixBytes);
				request.drawingOnly = cachedPrefix;
				request.length = prefixBytes;
				request.capacity = prefixBytes + 2;
				request.previewRight = request.previewTarget = textBounds.Width() + 32;
				auto job = backgroundLineService->Create(vsDraw.styles[style].font.get(), std::move(request), vsDraw.styles[style]);
				if (!job) break;
				paintJobs.push_back({line, std::move(job), cachedPrefix});
			}
		};
#if defined(TIME_PAINTING)
		double durLayout = 0.0;
		double durPaint = 0.0;
		double durCopy = 0.0;
		ElapsedPeriod epWhole;
#endif
		const bool bracesIgnoreStyle = ((vsDraw.braceHighlightIndicatorSet && (model.bracesMatchStyle == StyleBraceLight)) ||
			(vsDraw.braceBadLightIndicatorSet && (model.bracesMatchStyle == StyleBraceBad)));

		Sci::Line lineDocPrevious = -1;	// Used to avoid laying out one document line multiple times
		std::shared_ptr<LineLayout> ll;
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
		std::shared_ptr<LineLayout> retainedPaintLayout;
#endif
		bool deferred = false;
		DrawPhase phase = DrawPhase::all;
		if ((phasesDraw == PhasesDraw::Multiple) && !bufferedDraw) {
			phase = DrawPhase::back;
		}
		for (;;) {
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
			if (FlagSet(phase, DrawPhase::text) && !FlagSet(phase, DrawPhase::back) && beforeTextPhaseForTest) {
				auto callback = std::move(beforeTextPhaseForTest);
				callback();
			}
#endif
			int yposScreen = screenLinePaintFirst * vsDraw.lineHeight - model.VerticalOffsetPixels();
			int ypos = bufferedDraw ? 0 : yposScreen;
			Sci::Line lineVisible = model.TopLineOfMain() + screenLinePaintFirst;
			while (lineVisible < endRow && yposScreen < rcArea.bottom) {
				if (model.pcs->IsDisplayGap(lineVisible)) {
					PRectangle rcGap = rcTextArea;
					rcGap.top = static_cast<XYPOSITION>(ypos);
					rcGap.bottom = static_cast<XYPOSITION>(ypos + vsDraw.lineHeight);
					rcGap.left = static_cast<XYPOSITION>(vsDraw.TextStart(model.BidirectionalR2L()));
					if (FlagSet(phase, DrawPhase::back)) {
						DrawDisplayGap(surfaceWindow, surface, rcGap, vsDraw.styles[StyleDefault].back,
							ColourRGBA(static_cast<int>(model.pcs->DisplayGapColour())),
							ColourRGBA(static_cast<int>(model.pcs->DisplayGapHatchColour())));
					}
					if (bufferedDraw) {
						const Point from = Point::FromInts(vsDraw.TextStart(model.BidirectionalR2L()) - leftTextOverlap, 0);
						rcGap.top = static_cast<XYPOSITION>(yposScreen);
						rcGap.bottom = static_cast<XYPOSITION>(yposScreen + vsDraw.lineHeight);
						pixmapLine->FlushDrawing();
						surfaceWindow->Copy(rcGap, from, *pixmapLine);
					}
					++lineVisible;
					yposScreen += vsDraw.lineHeight;
					if (!bufferedDraw) ypos += vsDraw.lineHeight;
					continue;
				}

				const Sci::Line lineDoc = model.pcs->DocFromDisplay(lineVisible);
				// Only visible lines should be handled by the code within the loop
				PLATFORM_ASSERT(model.pcs->GetVisible(lineDoc));
				const Sci::Line lineStartSet = model.pcs->DisplayFromDoc(lineDoc);
				const int subLine = static_cast<int>(lineVisible - lineStartSet);

				// Copy this line and its styles from the document into local arrays
				// and determine the x position at which each character starts.
#if defined(TIME_PAINTING)
				ElapsedPeriod ep;
#endif
				if (lineDoc != lineDocPrevious) {
					deferred = false;
					ll = RetrieveLineLayout(lineDoc, model, true);
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
					retainedPaintLayout = ll;
#endif
					// Keep the row's background/text decision stable across phases.
					const bool initial = !ll->leadingLayout;
					auto preview = LeadingLayoutForPaint(model, surface, vsDraw, *ll, textBounds.Width(),
						FlagSet(phase, DrawPhase::back));
					if (initial && preview && FlagSet(phase, DrawPhase::back)) restoredPrefix = true;
					// On a return scroll the prefix geometry can outlive its
					// DirectWrite layouts. Only speculate after actual misses
					// on this pass. Never replace the geometry or wait for ink.
					if (preview && enableBackgroundLayout && FlagSet(phase, DrawPhase::text) &&
						model.xOffset == 0 && !model.pdoc->HasStyleStorage() && prefixes) {
						try {
							if (!previewDeadline && !refreshDrawings && restoredPrefix) {
								const unsigned misses = surface->DrawingLayoutMisses();
								if (!initialMisses) initialMisses = misses;
								if (misses - *initialMisses >= 3) {
									refreshDrawings = true;
									startPaintJobs(lineVisible);
								}
							}
							if (refreshDrawings) {
								const auto found = std::ranges::lower_bound(paintJobs, lineDoc, {}, &PaintJob::line);
								if (found != paintJobs.end() && found->line == lineDoc && found->drawingOnly && found->job) {
									if (found->job->PreviewReady()) {
										NOTEPADS_EDITOR_TRACE(takeTrace, TakePaintPreview);
										found->job->TakePreview(surface);
									} else {
										found->job.reset(); // The draw below won't wait or revisit this row.
									}
								}
							}
						} catch (...) {
							// A drawing cache miss always has a synchronous fallback.
						}
					}
					// Adoption above can fail after swapping storage. In that
					// case the row must proceed straight to exact layout.
					if (!preview && enableBackgroundLayout && ll->leadingLayout && FlagSet(phase, DrawPhase::back) &&
						textBounds.Width() > 0 && model.xOffset == 0 && !model.pdoc->HasStyleStorage() &&
						canMeasurePrefix(*ll->leadingLayout) &&
						(initial || canPreviewRestoredRow(lineDoc, *ll->leadingLayout))) {
						const auto now = std::chrono::steady_clock::now();
						if (!previewDeadline) {
							openingFirstRow = !initial && lineVisible == 0 && lineDoc == 0 && model.pdoc->IsPlainPreviewLine(lineDoc) &&
								model.reprs->OnlyDefaultUtf8() && model.sel.MainCaret() == 0;
							previewDeadline = now + std::chrono::milliseconds(4);
							try {
								if (!refreshDrawings) startPaintJobs(lineVisible);
							} catch (...) {
								// Optional speculation must not disable the normal path.
							}
						} else if (openingFirstRow) {
							// Charge the remaining rows together after first-use
							// font setup. Ordinary scrolls keep the original clock.
							openingFirstRow = false;
							openingViewport = true;
							previewDeadline = now + std::chrono::milliseconds(4);
						}
						try {
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
							if (failBackgroundStages & 8U) { failBackgroundStages &= ~8U; throw std::bad_alloc(); }
#endif
							const auto found = std::ranges::lower_bound(paintJobs, lineDoc, {}, &PaintJob::line);
							const auto job = found != paintJobs.end() && found->line == lineDoc && !found->drawingOnly ?
								found->job.get() : nullptr;
							auto &pending = *ll->leadingLayout;
							const auto paint = PrefixPaintFor(model, pending);
							const bool unsplit = paint.unsplit;
							std::shared_ptr<LineLayout> candidate;
							if (job && job->PreviewReady()) {
								NOTEPADS_EDITOR_TRACE(takeTrace, TakePaintPreview);
								// Even a premeasured row still pays for DrawTextLayout. If
								// drawing is slow, leave the remaining rows to a repair.
								// Allow a nearly complete viewport to finish this frame.
								const bool nearEnd = (paintJobs.end() - found) * 3 <= std::ssize(paintJobs);
								// On open, most rows are already measured while the first
								// font fallback runs. Give ready results a single 20 ms
								// window; never extend synchronous measurement or scrolls.
								const int drawAllowance = openingViewport ? 16 : (nearEnd ? 11 : 7);
								drawBudgetSpent |= now >= *previewDeadline + std::chrono::milliseconds(drawAllowance);
								auto geometry = job->TakePreview(drawBudgetSpent ? nullptr : surface);
								candidate = InstallPaintPrefix(lineDoc, geometry);
							} else if ((!job || !job->Ineligible()) &&
								(now < *previewDeadline || (now < *previewDeadline + std::chrono::milliseconds(6) &&
									model.reprs->OnlyDefaultUtf8() && model.pdoc->IsPlainPreviewLine(lineDoc)))) {
								// The UI has claimed this row. Don't measure its remaining
								// segments twice while other visible rows are waiting.
								if (job) found->job.reset();
								// Remember a failed whole-row validation, too. A deferred
								// paint alone does not imply any work was attempted.
								pending.exhaustedPrefixSegments = PaintSegmentLimit(unsplit);
								candidate = TryPaintPrefix(model, surface, vsDraw, posCache.get(), *this,
									lineDoc, pending, textBounds.Width(), unsplit);
							}
							if (candidate) {
								const bool covers = CoversLeadingPreview(candidate, textBounds.Width(), paint);
								pending.exhaustedPrefixSegments = covers ? 0 : PaintSegmentLimit(unsplit);
								if (covers || !pending.preview || candidate->numCharsInLine > pending.preview->numCharsInLine) {
									pending.preview = candidate;
									RememberPrefix(pending);
								}
								if (covers) {
									if (drawBudgetSpent)
										pending.preview.reset(); // Adopt between paints, never between phases.
									else {
										preview = std::move(candidate);
										// A later dirty tile can finish a row that an
										// earlier tile left blank. Repair the whole row
										// even if full measurement is still deferred.
										if (pending.lastPaintDeferred && (rcArea.left > textBounds.left ||
											rcArea.right < textBounds.right || rcArea.top > yposScreen ||
											rcArea.bottom < yposScreen + vsDraw.lineHeight))
											completedLeadingLines.push_back(lineDoc);
									}
								}
							}
						} catch (...) {
							// This prefix is optional. Leave the descriptor pending so the
							// normal snapshot can repair this row without aborting the paint.
						}
					}
					if (ll->leadingLayout)
						ll->leadingLayout->lastPaintDeferred = !preview;
					if (preview)
						ll = std::move(preview);
					else if (enableBackgroundLayout && ll->leadingLayout &&
						!ll->leadingLayout->backgroundFailed &&
						CanDeferLeadingLayout(model, vsDraw, lineDoc)) {
						deferred = true;
						ll->leadingLayout->deferredPaint = true;
					} else
						LayoutLine(model, surface, vsDraw, ll.get(), model.wrapWidth);
					lineDocPrevious = lineDoc;
				}
#if defined(TIME_PAINTING)
				durLayout += ep.Duration(true);
#endif
				if (ll && deferred) {
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
					retainedPaintLayout->diagnosticCorrectPaintQpc = 0;
#endif
					PRectangle rcDeferred = rcTextArea;
					rcDeferred.top = static_cast<XYPOSITION>(ypos);
					rcDeferred.bottom = rcDeferred.top + vsDraw.lineHeight;
					if (FlagSet(phase, DrawPhase::back)) {
						const auto back = vsDraw.Background(model.GetMark(lineDoc), model.caret.active, false)
							.value_or(vsDraw.styles[ll->styles[0]].back);
						surface->FillRectangleAligned(rcDeferred, Fill(back));
					}
					if (subLine >= ll->lines)
						DrawAnnotation(surface, model, vsDraw, ll.get(), lineDoc, xOrigin, rcDeferred, subLine, phase);
					if (bufferedDraw) {
						const Point from = Point::FromInts(vsDraw.TextStart(model.BidirectionalR2L()), 0);
						rcDeferred.top = static_cast<XYPOSITION>(yposScreen);
						rcDeferred.bottom = rcDeferred.top + vsDraw.lineHeight;
						pixmapLine->FlushDrawing();
						surfaceWindow->Copy(rcDeferred, from, *pixmapLine);
					}
				} else if (ll) {
					ll->containsCaret = vsDraw.selection.visible && (lineDoc == lineCaret)
						&& (ll->lines == 1 || !vsDraw.caretLine.subLine || (ll->paragraph ?
							ll->paragraph->CaretLine({static_cast<size_t>(caretOffset), posCaret.TrailingEdge()}) == static_cast<size_t>(subLine) :
							ll->InLine(caretOffset, subLine)));

					PRectangle rcLine = rcTextArea;
					rcLine.top = static_cast<XYPOSITION>(ypos);
					rcLine.bottom = static_cast<XYPOSITION>(ypos + vsDraw.lineHeight);

					const Sci::Position posLineStart = model.pdoc->LineStart(lineDoc);
					const ForwardRange rangeLine(posLineStart, posLineStart + ll->numCharsInLine);

					// Highlight the current braces if any
					ll->SetBracesHighlight(rangeLine, model.braces, static_cast<char>(model.bracesMatchStyle),
						static_cast<int>(model.highlightGuideColumn * vsDraw.spaceWidth), bracesIgnoreStyle);

					if (leftTextOverlap && (bufferedDraw || ((phasesDraw < PhasesDraw::Multiple) && (FlagSet(phase, DrawPhase::back))))) {
						// Clear the left margin
						PRectangle rcSpacer = rcLine;
						rcSpacer.right = rcSpacer.left;
						rcSpacer.left -= 1;
						surface->FillRectangleAligned(rcSpacer, Fill(vsDraw.styles[StyleDefault].back));
					}

					DrawLine(surface, model, vsDraw, ll.get(), lineDoc, lineVisible, xOrigin, rcLine, subLine, phase);
#if defined(TIME_PAINTING)
					durPaint += ep.Duration(true);
#endif
					// Restore the previous styles for the brace highlights in case layout is in cache.
					ll->RestoreBracesHighlight(rangeLine, model.braces, bracesIgnoreStyle);

					if (FlagSet(phase, DrawPhase::foldLines)) {
						DrawFoldLines(surface, model, vsDraw, ll.get(), lineDoc, rcLine, subLine);
					}

					if (FlagSet(phase, DrawPhase::carets)) {
						std::optional<SelectionRange> rectangleCaret;
						if (drawRectangle && subLine < ll->lines &&
							lineVisible >= std::min(rectangleAnchorRow, rectangleEndRow) &&
							lineVisible <= std::max(rectangleAnchorRow, rectangleEndRow)) {
							const auto project = [&](SelectionPosition position, TextPositionX positionX, Sci::Line originalRow) {
								if (lineVisible == originalRow) return position;
								const double y = static_cast<double>(lineVisible) * vsDraw.lineHeight + vsDraw.lineHeight / 2.0;
								return SPositionFromTextLocation(surface, model, positionX, y, false, false,
									FlagSet(model.virtualSpaceOptions, VirtualSpace::RectangularSelection), vsDraw, rcClient);
							};
							rectangleCaret.emplace(project(rectangle.caret, rectangleEndX, rectangleEndRow),
								project(rectangle.anchor, rectangleAnchorX, rectangleAnchorRow));
						}
						DrawCarets(surface, model, vsDraw, ll.get(), lineDoc, xOrigin, rcLine, subLine,
							rectangleCaret, lineVisible == rectangleEndRow);
					}

					if (bufferedDraw) {
						const Point from = Point::FromInts(vsDraw.TextStart(model.BidirectionalR2L()) - leftTextOverlap, 0);
						const PRectangle rcCopyArea = PRectangle::FromInts(vsDraw.TextStart(model.BidirectionalR2L()) - leftTextOverlap, yposScreen,
							static_cast<int>(rcTextArea.right),
							yposScreen + vsDraw.lineHeight);
						pixmapLine->FlushDrawing();
						surfaceWindow->Copy(rcCopyArea, from, *pixmapLine);
					}

					UpdateMaxWidth(ll->paragraph ? ll->paragraph->WidthIncludingPadding() : ll->GetPosition(ll->numCharsInLine));
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
					if (FlagSet(phase, DrawPhase::text))
						::Notepads::Editor::Diagnostics::UiTrace::Tick(retainedPaintLayout->diagnosticCorrectPaintQpc);
#endif
#if defined(TIME_PAINTING)
					durCopy += ep.Duration(true);
#endif
				}

				if (!bufferedDraw) {
					ypos += vsDraw.lineHeight;
				}

				yposScreen += vsDraw.lineHeight;
				lineVisible++;
			}

			if (phase >= DrawPhase::carets) {
				break;
			}
			phase = static_cast<DrawPhase>(static_cast<int>(phase) * 2);
		}
		ll.reset();
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
		if (phaseCompletionLine >= 0) {
			const auto found = llc.VisibleLayouts().find(phaseCompletionLine);
			if (found != llc.VisibleLayouts().end() && found->second && found->second->leadingLayout &&
				found->second->leadingLayout->lastPaintDeferred)
				phaseCompletionState |= 4U;
			phaseCompletionLine = -1;
		}
#endif
#if defined(TIME_PAINTING)
		if (durPaint < 0.00000001)
			durPaint = 0.00000001;
#endif
		// Right column limit indicator
		PRectangle rcBeyondEOF = (vsDraw.marginInside) ? textBounds : rcArea;
		rcBeyondEOF.left = static_cast<XYPOSITION>(vsDraw.TextStart(model.BidirectionalR2L()));
		rcBeyondEOF.top = model.DisplayRowY(model.pcs->LinesDisplayed(), vsDraw.lineHeight);
		if (rcBeyondEOF.top < rcBeyondEOF.bottom) {
			surfaceWindow->FillRectangleAligned(rcBeyondEOF, Fill(vsDraw.styles[StyleDefault].back));
			if (vsDraw.edgeState == EdgeVisualStyle::Line) {
				const int edgeX = static_cast<int>(vsDraw.theEdge.column * vsDraw.spaceWidth);
				rcBeyondEOF.left = static_cast<XYPOSITION>(edgeX + xOrigin);
				rcBeyondEOF.right = rcBeyondEOF.left + 1;
				surfaceWindow->FillRectangleAligned(rcBeyondEOF, Fill(vsDraw.theEdge.colour));
			} else if (vsDraw.edgeState == EdgeVisualStyle::MultiLine) {
				for (size_t edge = 0; edge < vsDraw.theMultiEdge.size(); edge++) {
					if (vsDraw.theMultiEdge[edge].column >= 0) {
						const int edgeX = static_cast<int>(vsDraw.theMultiEdge[edge].column * vsDraw.spaceWidth);
						rcBeyondEOF.left = static_cast<XYPOSITION>(edgeX + xOrigin);
						rcBeyondEOF.right = rcBeyondEOF.left + 1;
						surfaceWindow->FillRectangleAligned(rcBeyondEOF, Fill(vsDraw.theMultiEdge[edge].colour));
					}
				}
			}
		}

		if (clipping)
			surfaceWindow->PopClip();

		//Platform::DebugPrintf("start display %d, offset = %d\n", model.pdoc->Length(), model.xOffset);
#if defined(TIME_PAINTING)
		Platform::DebugPrintf(
		"Layout:%9.6g    Paint:%9.6g    Ratio:%9.6g   Copy:%9.6g   Total:%9.6g\n",
		durLayout, durPaint, durLayout / durPaint, durCopy, epWhole.Duration());
#endif
	}
}

// Space (3 space characters) between line numbers and text when printing.
#define lineNumberPrintSpace "   "

Sci::Position EditView::FormatRange(bool draw, CharacterRangeFull chrg, Rectangle rc, Surface *surface, Surface *surfaceMeasure,
	const EditModel &model, const ViewStyle &vs) {
	// Can't use measurements cached for screen
	posCache->Clear();
	InvalidateSingles();
	// Printing uses different fonts/scale. Neither measurement cache may
	// escape back to screen layout, including an exceptional formatting exit.
	struct ClearPrintMeasurements {
		EditView &view;
		~ClearPrintMeasurements() {
			view.posCache->Clear();
			view.InvalidateSingles();
		}
	} clearPrintMeasurements{*this};

	ViewStyle vsPrint(vs);
	vsPrint.technology = Technology::Default;

	// Modify the view style for printing as do not normally want any of the transient features to be printed
	// Printing supports only the line number margin.
	int lineNumberIndex = -1;
	for (size_t margin = 0; margin < vs.ms.size(); margin++) {
		if ((vsPrint.ms[margin].style == MarginType::Number) && (vsPrint.ms[margin].width > 0)) {
			lineNumberIndex = static_cast<int>(margin);
		} else {
			vsPrint.ms[margin].width = 0;
		}
	}
	vsPrint.fixedColumnWidth = 0;
	vsPrint.zoomLevel = printParameters.magnification;
	// Don't show indentation guides
	// If this ever gets changed, cached pixmap would need to be recreated if technology != Technology::Default
	vsPrint.viewIndentationGuides = IndentView::None;
	// Don't show the selection when printing
	vsPrint.selection.visible = false;
	vsPrint.elementColours.clear();
	vsPrint.elementBaseColours.clear();
	vsPrint.caretLine.alwaysShow = false;
	// Don't highlight matching braces using indicators
	vsPrint.braceHighlightIndicatorSet = false;
	vsPrint.braceBadLightIndicatorSet = false;

	// Set colours for printing according to users settings
	const PrintOption colourMode = printParameters.colourMode;
	const std::vector<Style>::iterator endStyles = (colourMode == PrintOption::ColourOnWhiteDefaultBG) ?
		vsPrint.styles.begin() + StyleLineNumber : vsPrint.styles.end();
	for (std::vector<Style>::iterator it = vsPrint.styles.begin(); it != endStyles; ++it) {
		if (colourMode == PrintOption::InvertLight) {
			it->fore = InvertedLight(it->fore);
			it->back = InvertedLight(it->back);
		} else if (colourMode == PrintOption::BlackOnWhite) {
			it->fore = black;
			it->back = white;
		} else if (AnyOf(colourMode, PrintOption::ColourOnWhite, PrintOption::ColourOnWhiteDefaultBG)) {
			it->back = white;
		}
	}
	// White background for the line numbers if PrintOption::ScreenColours isn't used
	if (colourMode != PrintOption::ScreenColours) {
		vsPrint.styles[StyleLineNumber].back = white;
	}

	// Printing uses different margins, so reset screen margins
	vsPrint.leftMarginWidth = 0;
	vsPrint.rightMarginWidth = 0;

	vsPrint.Refresh(*surfaceMeasure, model.pdoc->tabInChars);
	// Determining width must happen after fonts have been realised in Refresh
	int lineNumberWidth = 0;
	if (lineNumberIndex >= 0) {
		lineNumberWidth = static_cast<int>(surfaceMeasure->WidthText(vsPrint.styles[StyleLineNumber].font.get(),
			"99999" lineNumberPrintSpace));
		vsPrint.ms[lineNumberIndex].width = lineNumberWidth;
		vsPrint.Refresh(*surfaceMeasure, model.pdoc->tabInChars);	// Recalculate fixedColumnWidth
	}

	// Turn off change history marker backgrounds
	constexpr unsigned int changeMarkers =
		1u << static_cast<unsigned int>(MarkerOutline::HistoryRevertedToOrigin) |
		1u << static_cast<unsigned int>(MarkerOutline::HistorySaved) |
		1u << static_cast<unsigned int>(MarkerOutline::HistoryModified) |
		1u << static_cast<unsigned int>(MarkerOutline::HistoryRevertedToModified);
	vsPrint.maskInLine &= ~changeMarkers;

	const int linesInArea = (rc.bottom - rc.top) / vsPrint.lineHeight;
	const Sci::Line linePrintStart = model.pdoc->SciLineFromPosition(chrg.cpMin);
	const Sci::Line linePrintMax = model.pdoc->SciLineFromPosition(chrg.cpMax);
	const Sci::Line linePrintLast = std::min(std::max(linePrintStart + linesInArea - 1, linePrintStart), linePrintMax);

	//Platform::DebugPrintf("Formatting lines=[%0d,%0d,%0d] top=%0d bottom=%0d line=%0d %0d\n",
	//      linePrintStart, linePrintLast, linePrintMax, rc.top, rc.bottom, vsPrint.lineHeight,
	//      surfaceMeasure->Height(vsPrint.styles[StyleLineNumber].font));
	Sci::Position endPosPrint = model.pdoc->Length();
	if (linePrintLast < model.pdoc->LinesTotal())
		endPosPrint = model.pdoc->LineStart(linePrintLast + 1);

	// Ensure we are styled to where we are formatting.
	model.pdoc->EnsureStyledTo(endPosPrint);

	const int xOrigin = vsPrint.fixedColumnWidth + rc.left;
	int ypos = rc.top;

	Sci::Line lineDoc = linePrintStart;

	Sci::Position nPrintPos = chrg.cpMin;
	int lineVisible = 0;
	int widthPrint = rc.right - rc.left - vsPrint.fixedColumnWidth;
	if (printParameters.wrapState == Wrap::None)
		widthPrint = LineLayout::wrapWidthInfinite;

	while (lineDoc <= linePrintLast && ypos < rc.bottom) {

		// When printing, the hdc and hdcTarget may be the same, so
		// changing the state of surfaceMeasure may change the underlying
		// state of surface. Therefore, any cached state is discarded before
		// using each surface.
		surfaceMeasure->FlushCachedState();

		// Copy this line and its styles from the document into local arrays
		// and determine the x position at which each character starts.
		LineLayout ll(lineDoc, static_cast<int>(model.pdoc->LineStart(lineDoc + 1) - model.pdoc->LineStart(lineDoc) + 1));
		LayoutLine(model, surfaceMeasure, vsPrint, &ll, widthPrint);

		ll.containsCaret = false;

		PRectangle rcLine = PRectangle::FromInts(
			rc.left,
			ypos,
			rc.right - 1,
			ypos + vsPrint.lineHeight);

		// When document line is wrapped over multiple display lines, find where
		// to start printing from to ensure a particular position is on the first
		// line of the page.
		if (lineVisible == 0) {
			const Sci::Position startWithinLine = nPrintPos -
				model.pdoc->LineStart(lineDoc);
			for (int iwl = 0; iwl < ll.lines - 1; iwl++) {
				if (ll.LineStart(iwl) <= startWithinLine && ll.LineStart(iwl + 1) >= startWithinLine) {
					lineVisible = -iwl;
				}
			}

			if (ll.lines > 1 && startWithinLine >= ll.LineStart(ll.lines - 1)) {
				lineVisible = -(ll.lines - 1);
			}
		}

		if (draw && lineNumberWidth &&
			(ypos + vsPrint.lineHeight <= rc.bottom) &&
			(lineVisible >= 0)) {
			const std::string number = std::to_string(lineDoc + 1) + lineNumberPrintSpace;
			PRectangle rcNumber = rcLine;
			rcNumber.right = rcNumber.left + lineNumberWidth;
			// Right justify
			rcNumber.left = rcNumber.right - surfaceMeasure->WidthText(
				vsPrint.styles[StyleLineNumber].font.get(), number);
			surface->FlushCachedState();
			surface->DrawTextNoClip(rcNumber, vsPrint.styles[StyleLineNumber].font.get(),
				ypos + vsPrint.maxAscent, number,
				vsPrint.styles[StyleLineNumber].fore,
				vsPrint.styles[StyleLineNumber].back);
		}

		// Draw the line
		surface->FlushCachedState();

		for (int iwl = 0; iwl < ll.lines; iwl++) {
			if (ypos + vsPrint.lineHeight <= rc.bottom) {
				if (lineVisible >= 0) {
					if (draw) {
						rcLine.top = static_cast<XYPOSITION>(ypos);
						rcLine.bottom = static_cast<XYPOSITION>(ypos + vsPrint.lineHeight);
						DrawLine(surface, model, vsPrint, &ll, lineDoc, lineVisible, xOrigin, rcLine, iwl, DrawPhase::all);
					}
					ypos += vsPrint.lineHeight;
				}
				lineVisible++;
				if (iwl == ll.lines - 1)
					nPrintPos = model.pdoc->LineStart(lineDoc + 1);
				else
					nPrintPos += ll.LineStart(iwl + 1) - ll.LineStart(iwl);
			}
		}

		++lineDoc;
	}

	return nPrintPos;
}
