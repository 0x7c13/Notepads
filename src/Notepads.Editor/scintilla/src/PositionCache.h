// Scintilla source code edit control
/** @file PositionCache.h
 ** Classes for caching layout information.
 **/
// Copyright 1998-2009 by Neil Hodgson <neilh@scintilla.org>
// The License.txt file describes the conditions under which this software may be distributed.

// Modifications Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
// See LICENSE.txt in the project root for the Notepads modifications.

#ifndef POSITIONCACHE_H
#define POSITIONCACHE_H

#include <array>
#include <map>
#include <optional>
#include <span>

namespace Scintilla::Internal {

/**
* A point in document space.
* Uses double for sufficient resolution in large (>20,000,000 line) documents.
*/
class PointDocument {
public:
	double x;
	double y;

	explicit PointDocument(double x_ = 0, double y_ = 0) noexcept : x(x_), y(y_) {
	}

	// Conversion from Point.
	explicit PointDocument(Point pt) noexcept : x(pt.x), y(pt.y) {
	}
};

// There are two points for some positions and this enumeration
// can choose between the end of the first line or subline
// and the start of the next line or subline.
enum class PointEnd {
	start = 0x0,
	lineEnd = 0x1,
	subLineEnd = 0x2,
	endEither = lineEnd | subLineEnd,
};

class BidiData {
public:
	std::vector<XYPOSITION> widthReprs;
	bool plainLtr = false;
	void Resize(size_t maxLineLength_);
};

using XWidth = float;

// A protocol for providing tab stops without exposing all of EditView.
struct TabStopProvider {
	[[nodiscard]] virtual XYPOSITION NextTabstopPos(Sci::Line line, XYPOSITION x, XYPOSITION tabWidth) const noexcept = 0;
};

class XPositions {
	// This struct has two phases with different meanings for the positions.
	// During measuring, it holds the width of each byte.
	// Then each is converted into positions offset from the expected value for its index
	// assuming consistent character widths.
	// This allows using 32-bit values over huge lines without overflowing precision.
	// Expects reasonably consistent text throughout the line - a line with many text
	// characters at one end and many representations at the other could have inadequate
	// precision in middle, for example.
	std::unique_ptr<XWidth[]> positions;
	size_t positionsCapacity = 0;
	XYPOSITION characterWidthMean = 0.0;
protected:
	void SetSize(size_t size);
	void Clear(size_t size);
	void SetWidthMean(XYPOSITION characterWidthMean_) noexcept;
	[[nodiscard]] XWidth GetValue(Sci::Position index) const noexcept;
	void SetPosition(int index, XYPOSITION position) noexcept;
public:
	void ExchangeComputedPositions(BackgroundLineGeometry &geometry) noexcept;
	[[nodiscard]] size_t PositionsCapacity() const noexcept { return positionsCapacity; }
	void SetValue(int index, XWidth width) const noexcept;	// Not logically const but required for use by BreakFinder
	[[nodiscard]] XWidth *PositionsFor(int index) const noexcept;
	[[nodiscard]] XYPOSITION GetPosition(Sci::Position index) const noexcept;
	[[nodiscard]] XYPOSITION GetWidth(Sci::Position end, Sci::Position start) const noexcept;
	[[nodiscard]] Interval Span(int start, int end) const noexcept;
	[[nodiscard]] Interval SpanByte(int index) const noexcept;
};

/**
 */
struct ScreenLineLayoutKey {
	const void *backend = nullptr;
	const void *style = nullptr;
	size_t start = 0;
	size_t length = 0;
	XYPOSITION width = 0;
	XYPOSITION height = 0;
	XYPOSITION baseline = 0;
	XYPOSITION tabWidth = 0;
	int tabMinimum = 0;
	const IParagraphLayout *paragraph = nullptr;
	int paragraphLine = 0;
	bool operator==(const ScreenLineLayoutKey &) const noexcept = default;
};

class Representation;
class IPositionCache;

class LineLayout : public XPositions {
private:
	friend class BreakFinder;
	struct PaintSegmentCache {
		std::vector<int> breaks;
		std::vector<TextSegment> segments;
		std::array<int, 2> braceOffsets;
		unsigned char braceStyle;
		XWidth uniformAdvance = 0;
	};
	// Foreground and background can have different selection/indicator breaks.
	mutable std::array<std::unique_ptr<PaintSegmentCache>, 2> paintSegments;
	// Keep one start and end probe, including clean boundaries. Repainting a
	// selection in a long regional-indicator run must not rescan its prefix.
	struct SelectionBoundary {
		int at = -1, start = -1, end = -1;
	};
	mutable std::array<SelectionBoundary, 2> selectionBoundaries{};
	mutable std::pair<int, int> regionalRun{};
	void ClearPaintCaches() noexcept {
		paintSegments = {};
		selectionBoundaries = {};
		regionalRun = {};
	}
	std::array<int, 2> paintBraceOffsets{-1, -1};
	unsigned char paintBraceStyle{};
	struct ScreenLayoutEntry {
		ScreenLineLayoutKey key;
		std::shared_ptr<IScreenLineLayout> layout;
	};
	// Two entries cover the text/indicator and caret/query widths. Their lifetime
	// and source capacity are bounded by the existing physical-line cache.
	mutable std::array<ScreenLayoutEntry, 2> screenLayouts;
	std::unique_ptr<int []>lineStarts;
	int lenLineStarts = 0;
	/// Drawing is only performed for @a maxLineLength characters on each line.
	Sci::Line lineNumber;
	bool storageDeferred = false;
public:
	static constexpr int wrapWidthInfinite = 0x7ffffff;

	int maxLineLength = -1;
	int numCharsInLine = 0;
	int numCharsBeforeEOL = 0;
	enum class ValidLevel { invalid, checkTextAndStyle, positions, lines };
	ValidLevel validity = ValidLevel::invalid;
	int xHighlightGuide = 0;
	bool highlightColumn = false;
	bool containsCaret = false;
	unsigned char bracePreviousStyles[2]{};
	int edgeColumn = 0;
	std::unique_ptr<char[]> chars;
	std::unique_ptr<unsigned char[]> styles;
	std::shared_ptr<IBackgroundLineService> storageRetirement;

	mutable std::unique_ptr<BidiData> bidiData;
	std::shared_ptr<IParagraphLayout> paragraph;
	XYPOSITION paragraphWidth = 0;
	XYPOSITION paragraphLeadingPadding = 0;
	XYPOSITION paragraphTrailingPadding = 0;
	bool paragraphRightToLeft = false;
	bool requiresParagraph = false;
	bool uniformParagraph = false;
	Wrap paragraphWrap = Wrap::None;
	void ClearParagraph() noexcept;

	// Pending measurements stay off the exact geometry path until all
	// positions are ready. Only the text paint path can use their preview.
	struct LeadingLayout {
		std::shared_ptr<LineLayout> preview;
		std::unique_ptr<IBackgroundLineJob> job;
		uint64_t generation = 0;
		int styleClock = 0;
		Sci::Position sourceStart = 0;
		int sourceLength = 0;
		size_t copied = 0;
		unsigned char style = 0;
		unsigned char endStyle = 0;
		bool backgroundFailed = false;
		bool deferredPaint = false;
		bool lastPaintDeferred = false;
		unsigned exhaustedPrefixSegments = 0;
		int measured = 0;
		XYPOSITION width = 0;
	};
	std::unique_ptr<LeadingLayout> leadingLayout;
#if defined(NOTEPADS_EDITOR_DIAGNOSTICS)
	// Timestamp of the latest non-deferred text paint, not a compositor present.
	uint64_t diagnosticCorrectPaintQpc = 0;
	// Text-relative edge of the last translucent selection interval.
	mutable XYPOSITION diagnosticSelectionRight = -1;
#endif

	// Wrapped line support
	int widthLine = wrapWidthInfinite;
	int lines = 1;
	XYPOSITION wrapIndent = 0; // In pixels

	LineLayout(Sci::Line lineNumber_, int maxLineLength_, bool deferStorage = false);
	~LineLayout() noexcept;
	[[nodiscard]] bool StorageDeferred() const noexcept { return storageDeferred; }
	void EnsureStorage();
	void InstallStorage(BackgroundLineGeometry &geometry);
	void Resize(int maxLineLength_);
	void ReSet(Sci::Line lineNumber_, Sci::Position maxLineLength_);
	void EnsureBidiData(bool plainLtr = false) const;
	void ClearPositions();
	void Invalidate(ValidLevel validity_) noexcept;
	void ClearScreenLayouts() const noexcept;
	std::shared_ptr<IScreenLineLayout> CachedScreenLayout(const ScreenLineLayoutKey &key) const noexcept;
	void CacheScreenLayout(const ScreenLineLayoutKey &key, std::shared_ptr<IScreenLineLayout> layout) const noexcept;
	Sci::Line LineNumber() const noexcept;
	bool CanHold(Sci::Line lineDoc, int lineLength_) const noexcept;
	int LineStart(int line) const noexcept;
	int LineLength(int line) const noexcept;
	enum class Scope { visibleOnly, includeEnd };
	int LineLastVisible(int line, Scope scope) const noexcept;
	Range SubLineRange(int subLine, Scope scope) const noexcept;
	bool InLine(int offset, int line) const noexcept;
	int SubLineFromPosition(int posInLine, PointEnd pe) const noexcept;
	void AddLineStart(Sci::Position start);
	void SetBracesHighlight(ForwardRange rangeLine, const Sci::Position braces[],
		char bracesMatchStyle, int xHighlight, bool ignoreStyle);
	void RestoreBracesHighlight(ForwardRange rangeLine, const Sci::Position braces[], bool ignoreStyle);
	int FindBefore(XYPOSITION x, Range range) const noexcept;
	int FindPositionFromX(XYPOSITION x, Range range, bool charPosition) const noexcept;
	Point PointFromPosition(int posInLine, int lineHeight, PointEnd pe) const noexcept;
	XYPOSITION XInLine(Sci::Position index) const noexcept;
	int EndLineStyle() const noexcept;
	[[nodiscard]] int LastStyle() const noexcept;
	void WrapLine(const Document *pdoc, Sci::Position posLineStart, Wrap wrapState, XYPOSITION wrapWidth);
	void SetParagraphLines(const IParagraphLayout &candidate);
	// Returns the common measured advance when uniformity is proven, zero otherwise.
	XWidth CalculatePositions(Sci::Line line, const TabStopProvider &tsp, const ViewStyle &vstyle, bool hasTabRepresentation) noexcept;
	void PrimePlainPaintSegments(std::vector<TextSegment> segments, XWidth uniformAdvance = 0);
	bool HasUniformPlainSegments() const noexcept {
		return (paintSegments[0] && paintSegments[0]->uniformAdvance > 0) ||
			(paintSegments[1] && paintSegments[1]->uniformAdvance > 0);
	}
	bool TryUpdatePlainTail(std::string_view tail, IPositionCache &cache, Surface *surface, const ViewStyle &vs);
};

struct ScreenLine : public IScreenLine {
	const LineLayout *ll;
	const ViewStyle &viewStyle;
	size_t start;
	size_t len;
	XYPOSITION width;
	XYPOSITION height;
	XYPOSITION baseline;
	int paragraphLine;
	int ctrlCharPadding;
	XYPOSITION tabWidth;
	int tabWidthMinimumPixels;

	ScreenLine(const LineLayout *ll_, int subLine, const ViewStyle &vs, XYPOSITION width_, int tabWidthMinimumPixels_);
	// Deleted so ScreenLine objects can not be copied.
	ScreenLine(const ScreenLine &) = delete;
	ScreenLine(ScreenLine &&) = delete;
	void operator=(const ScreenLine &) = delete;
	void operator=(ScreenLine &&) = delete;
	virtual ~ScreenLine();
	std::shared_ptr<IScreenLineLayout> Layout(Surface *surface) const;

	std::string_view Text() const override;
	size_t Length() const override;
	size_t RepresentationCount() const override;
	XYPOSITION Width() const override;
	XYPOSITION Height() const override;
	XYPOSITION Baseline() const override { return baseline; }
	std::shared_ptr<IParagraphLayout> Paragraph() const override { return ll->paragraph; }
	size_t ParagraphStart() const override { return start; }
	int ParagraphLine() const override { return paragraphLine; }
	XYPOSITION TabWidth() const override;
	XYPOSITION TabWidthMinimumPixels() const override;
	const Font *FontOfPosition(size_t position) const override;
	XYPOSITION RepresentationWidth(size_t position) const override;
	XYPOSITION TabPositionAfter(XYPOSITION xPosition) const override;
};

struct SignificantLines {
	Sci::Line lineCaret;
	Sci::Line lineTop;
	Sci::Line linesOnScreen;
	Scintilla::LineCache level;
	bool LineMayCache(Sci::Line line) const noexcept;
};

/**
 */
class LineLayoutCache {
public:
private:
	Scintilla::LineCache level;
	std::vector<std::shared_ptr<LineLayout>>cache;
	// Page-mode layouts for the actual viewport. Non-visible queries use cache.
	std::map<Sci::Line, std::shared_ptr<LineLayout>> visible;
	LineLayout::ValidLevel maxValidity;
	int styleClock;
	bool leadingLayoutsDiscarded = false;
	size_t EntryForLine(Sci::Line line) const noexcept;
	void AllocateForLevel(Sci::Line linesOnScreen, Sci::Line linesInDoc);
	void MakeRoomForPageLayout(size_t requestedSlot, uint64_t requestedCapacity, Sci::Line lineNumber, Sci::Line lineCaret) noexcept;
public:
	LineLayoutCache();
	// Deleted so LineLayoutCache objects can not be copied.
	LineLayoutCache(const LineLayoutCache &) = delete;
	LineLayoutCache(LineLayoutCache &&) = delete;
	void operator=(const LineLayoutCache &) = delete;
	void operator=(LineLayoutCache &&) = delete;
	virtual ~LineLayoutCache();
	void Deallocate() noexcept;
	void SetVisibleLines(std::span<const Sci::Line> lines);
	void ClearVisibleLines() noexcept;
	[[nodiscard]] const auto &VisibleLayouts() const noexcept { return visible; }
	[[nodiscard]] bool HasDiscardedLeadingLayouts() const noexcept { return leadingLayoutsDiscarded; }
	bool TakeDiscardedLeadingLayouts() noexcept;
	void Invalidate(LineLayout::ValidLevel validity_) noexcept;
	void InvalidateRange(Sci::Line first, Sci::Line last, std::optional<int> changedStyleClock = {}) noexcept;
	void SetLevel(Scintilla::LineCache level_) noexcept;
	Scintilla::LineCache GetLevel() const noexcept { return level; }
	std::shared_ptr<LineLayout> Retrieve(Sci::Line lineNumber, Sci::Line lineCaret, int maxChars, int styleClock_,
		Sci::Line linesOnScreen, Sci::Line linesInDoc, bool deferStorage = false);
};

class Representation {
public:
	static constexpr size_t maxLength = 200;
	std::string stringRep;
	RepresentationAppearance appearance;
	ColourRGBA colour;
	explicit Representation(std::string_view value="", RepresentationAppearance appearance_= RepresentationAppearance::Blob) :
		stringRep(value), appearance(appearance_) {
	}
};

constexpr size_t byteValues = 0x100;

using MapRepresentation = std::map<unsigned int, Representation>;

const char *ControlCharacterString(unsigned char ch) noexcept;
void Hexits(char *hexits, int ch) noexcept;

class SpecialRepresentations {
	MapRepresentation mapReprs;
	unsigned short startByteHasReprs[byteValues] {};
	unsigned int maxKey = 0;
	bool crlf = false;
	bool defaultUtf8 = false;
public:
	bool OnlyDefaultUtf8() const noexcept { return defaultUtf8; }
	[[nodiscard]] std::shared_ptr<const std::vector<unsigned int>> SnapshotKeys() const;
	void SetRepresentation(std::string_view charBytes, std::string_view value);
	void SetRepresentationAppearance(std::string_view charBytes, RepresentationAppearance appearance);
	void SetRepresentationColour(std::string_view charBytes, ColourRGBA colour);
	void ClearRepresentation(std::string_view charBytes);
	const Representation *GetRepresentation(std::string_view charBytes) const;
	const Representation *RepresentationFromCharacter(std::string_view charBytes) const;
	bool ContainsCrLf() const noexcept {
		return crlf;
	}
	bool MayContain(unsigned char ch) const noexcept {
		return startByteHasReprs[ch] != 0;
	}
	void Clear();
	void SetDefaultRepresentations(int dbcsCodePage);
};

using SingleByteWidths = XWidth[byteValues];

// If a whole run is longer than lengthStartSubdivision then subdivide
// into smaller runs at spaces or punctuation.
constexpr int lengthStartSubdivision = 300;

// Class to break a line of text into shorter runs at sensible places.
class BreakFinder {
	const LineLayout *ll;
	const ForwardRange lineRange;
	int nextBreak;
	std::vector<int> selAndEdge;
	unsigned int saeCurrentPos;
	int saeNext;
	int subBreak;
	const Document *pdoc;
	const EncodingFamily encodingFamily;
	const SpecialRepresentations *preprs;
	std::optional<std::span<const TextSegment>> clippedSegments;
	void Insert(Sci::Position val);
	static std::span<const TextSegment> CachedPaintSegments(const LineLayout *layout, std::span<const int> breaks) noexcept;
	std::span<const TextSegment> PaintSegments();
	void UsePaintSegments(Interval clip);
public:
	// Try to make each subdivided run lengthEachSubdivision or shorter.
	static constexpr int lengthEachSubdivision = 100;
	enum class BreakFor {
		Text = 0,
		Selection = 1,
		Foreground = 2,
		ForegroundAndSelection = 3,
	};
	BreakFinder(const LineLayout *ll_, const Selection *psel, ForwardRange lineRange_, Sci::Position posLineStart,
		XYPOSITION xStart, BreakFor breakFor, const Document *pdoc_, const SpecialRepresentations *preprs_, const ViewStyle *pvsDraw,
		std::optional<Interval> paintClip = {});
	// Deleted so BreakFinder objects can not be copied.
	BreakFinder(const BreakFinder &) = delete;
	BreakFinder(BreakFinder &&) = delete;
	void operator=(const BreakFinder &) = delete;
	void operator=(BreakFinder &&) = delete;
	~BreakFinder() noexcept;
	static constexpr int minimumIndexedLength = 2000;
	// A short preview can already carry the full row's paint boundaries.
	// Selection geometry must use the same runs so kerning cannot cross them.
	static bool UseSegmentIndex(const LineLayout *layout) noexcept {
		return layout->numCharsBeforeEOL >= minimumIndexedLength || layout->paintSegments[0];
	}
	static TextSegment SegmentAt(const LineLayout *layout, int position, const Document *document,
		const SpecialRepresentations *representations);
	TextSegment Next();
	bool More() const noexcept;
	bool SetNextSingleByteWidth(const SingleByteWidths &singles) noexcept;
};

constexpr size_t positionCacheDefaultSize = 0x400;

// Each foreground layout worker owns a distinct segment index. Reuse only
// raw advances, before tab expansion, accumulation, wrapping and bidi layout.
// Segment indices are hints: even on a hit the full bytes and style must agree.
class CaretSegmentCache {
	static constexpr size_t window = BreakFinder::lengthEachSubdivision;
	struct Entry {
		std::array<XWidth, window> widths;
		std::array<char, window> bytes;
		unsigned char length = 0;
		unsigned char style = 0;
	};
	static constexpr size_t pageSize = 256;
	static constexpr size_t maxPages = 64;
	std::array<std::unique_ptr<Entry[]>, maxPages> pages;
	size_t count = 0;
	// Consecutive, single-style segments need no per-entry padding. Use
	// one byte per advance while the exact values fit in a small palette.
	static constexpr size_t maxBreaks = 256 * 1024;
	static constexpr size_t blockSize = pageSize * window;
	static constexpr size_t maxBytes = (maxPages - 1) * blockSize;
	struct DensePrefix {
		std::array<unsigned char, maxBreaks> breaks;
		std::array<XWidth, 256> values;
		std::unique_ptr<char[]> bytes;
		std::unique_ptr<unsigned char[]> codes;
		std::unique_ptr<XWidth[]> raw;
		size_t capacity = 0;
		size_t length = 0;
		size_t segments = 0;
		size_t used = 0;
		unsigned char style = 0;
	};
	static_assert(sizeof(Entry) * pageSize * maxPages <= 8 * 1024 * 1024);
	static_assert(sizeof(DensePrefix) + maxBytes * (1 + sizeof(XWidth)) <= 8 * 1024 * 1024);
	std::unique_ptr<DensePrefix> prefix;
public:
	bool Empty() const noexcept { return !prefix && !count; }
	bool UsesPackedWidths() const noexcept { return prefix && prefix->codes; }
	size_t RestorePrefix(unsigned char style, std::string_view text, XWidth *widths,
		std::vector<TextSegment> &segments) const;
	void StorePrefix(unsigned char style, std::string_view text, const XWidth *widths,
		const std::vector<TextSegment> &segments, size_t restoredBytes = 0) noexcept;
	void Prepare(size_t segments) noexcept;
	bool Retrieve(size_t index, unsigned char style, std::string_view text, XWidth *widths) const noexcept;
	void Store(size_t index, unsigned char style, std::string_view text, const XWidth *widths) noexcept;
};

class IPositionCache {
	// A complete foreground row can recur outside the line layout cache.
	// Keep only its raw per-byte advances, before wrapping or tab expansion.
	struct MeasuredRow {
		std::weak_ptr<Font> font;
		std::array<XWidth, lengthStartSubdivision> widths;
		std::array<char, lengthStartSubdivision> bytes;
		unsigned int style;
		size_t length = 0;
	};
	static constexpr size_t rowSlots = 128;
	std::unique_ptr<MeasuredRow[]> measuredRows;
public:
	// Short runs use the shared cache. Longer runs use the worker-local cache.
	static constexpr int longSegmentStart = 32;
	CaretSegmentCache caretSegments;
	std::shared_ptr<const struct ParagraphRunCache> paragraphRuns;
	void ClearLongLineCaches() noexcept {
		measuredRows.reset();
		caretSegments = {};
		paragraphRuns.reset();
	}
	virtual ~IPositionCache() = default;
	virtual void Clear() noexcept = 0;
	virtual void SetSize(size_t size_) = 0;
	virtual size_t GetSize() const noexcept = 0;
	virtual void MeasureWidths(Surface *surface, const ViewStyle &vstyle, unsigned int styleNumber,
		bool unicode, std::string_view sv, XYPOSITION *positions, bool needsLocking) = 0;
	void MeasureTextSegment(Surface *surface, const ViewStyle &vs, unsigned int style, bool unicode,
		std::string_view text, XWidth *widths, XYPOSITION *scratch, bool needsLocking, bool reuseForPaint = false);
};

std::unique_ptr<IPositionCache> CreatePositionCache();

}

#endif
