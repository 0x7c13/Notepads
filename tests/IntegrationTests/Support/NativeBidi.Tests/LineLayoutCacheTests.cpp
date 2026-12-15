// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

#include <algorithm>
#include <array>
#include <cstddef>
#include <cstdint>
#include <cstdlib>
#include <cstring>
#include <cmath>
#include <iterator>
#include <map>
#include <memory>
#include <mutex>
#include <optional>
#include <set>
#include <stdexcept>
#include <string>
#include <string_view>
#include <utility>
#include <vector>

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
#include "DirectWriteParagraph.h"
#include "TextPrefetchPlan.h"

Scintilla::Internal::ViewStyle MakeGeometryTestStyle();

namespace {
class PrefetchRecordingLexer final : public Scintilla::ILexer5 {
public:
    unsigned calls{};
    Sci_PositionU start{};
    Sci_Position length{};
    int lineEndTypes{};
    int SCI_METHOD Version() const override { return Scintilla::lvRelease5; }
    void SCI_METHOD Release() override { delete this; }
    const char *SCI_METHOD PropertyNames() override { return ""; }
    int SCI_METHOD PropertyType(const char *) override { return 0; }
    const char *SCI_METHOD DescribeProperty(const char *) override { return ""; }
    Sci_Position SCI_METHOD PropertySet(const char *, const char *) override { return -1; }
    const char *SCI_METHOD DescribeWordListSets() override { return ""; }
    Sci_Position SCI_METHOD WordListSet(int, const char *) override { return -1; }
    void SCI_METHOD Lex(Sci_PositionU first, Sci_Position count, int, Scintilla::IDocument *document) override {
        ++calls; start = first; length = count;
        document->StartStyling(static_cast<Sci_Position>(first));
        document->SetStyleFor(count, 7);
    }
    void SCI_METHOD Fold(Sci_PositionU, Sci_Position, int, Scintilla::IDocument *) override {}
    void *SCI_METHOD PrivateCall(int, void *) override { return nullptr; }
    int SCI_METHOD LineEndTypesSupported() override { return lineEndTypes; }
    int SCI_METHOD AllocateSubStyles(int, int) override { return -1; }
    int SCI_METHOD SubStylesStart(int) override { return -1; }
    int SCI_METHOD SubStylesLength(int) override { return 0; }
    int SCI_METHOD StyleFromSubStyle(int style) override { return style; }
    int SCI_METHOD PrimaryStyleFromStyle(int style) override { return style; }
    void SCI_METHOD FreeSubStyles() override {}
    void SCI_METHOD SetIdentifiers(int, const char *) override {}
    int SCI_METHOD DistanceToSecondaryStyles() override { return 0; }
    const char *SCI_METHOD GetSubStyleBases() override { return ""; }
    int SCI_METHOD NamedStyles() override { return 0; }
    const char *SCI_METHOD NameOfStyle(int) override { return ""; }
    const char *SCI_METHOD TagsOfStyle(int) override { return ""; }
    const char *SCI_METHOD DescriptionOfStyle(int) override { return ""; }
    const char *SCI_METHOD GetName() override { return "prefetch-recording"; }
    int SCI_METHOD GetIdentifier() override { return 0; }
    const char *SCI_METHOD PropertyGet(const char *) override { return ""; }
};
}

size_t CheckLineLayoutCache(IDWriteFactory *factory, IDWriteTextFormat *format) {
    using namespace Scintilla;
    using namespace Scintilla::Internal;
    constexpr uint64_t budget = 256 * 1024;
    constexpr int quarter = 64 * 1024 - 1; // Allocation includes one terminal byte.
    size_t checks = 0;
    const auto require = [&](bool condition, const char *message) {
        if (!condition) throw std::runtime_error(message);
        ++checks;
    };
    for (const auto level : {LineCache::Page, LineCache::Document}) {
        LineLayoutCache cache;
        cache.SetLevel(level);
        const std::array<Sci::Line, 1> visible{20};
        cache.SetVisibleLines(visible);
        const auto row = [&](Sci::Line line) {
            auto layout = cache.Retrieve(line, 19, 8, 1, 32, 200);
            layout->validity = LineLayout::ValidLevel::lines;
            return layout;
        };
        const auto caret = row(19), onScreen = row(20), adjacent = row(21), outside = row(22);
        cache.InvalidateRange(19, 21);
        require(caret->validity == LineLayout::ValidLevel::checkTextAndStyle &&
            onScreen->validity == caret->validity && adjacent->validity == caret->validity &&
            outside->validity == LineLayout::ValidLevel::lines, "Invalidate caret, viewport and ordinary slots only in range.");
        cache.InvalidateRange(-1, 1000);
        require(outside->validity == LineLayout::ValidLevel::checkTextAndStyle, "Invalidate a range larger than the cache.");
    }
    for (Sci::Position prefix = 0; prefix < 32; ++prefix) {
        const std::string run(static_cast<size_t>(prefix), 'x');
        require(UTF8IsValid(run + "\xF0\x9F\x98\x80" + run) && !UTF8IsValid(run + "\xE2\x82") &&
            !UTF8IsValid(run + "\x80" + run), "ASCII skipping must stop at malformed or truncated UTF-8.");
        Document doc(DocumentOption::Default);
        const std::string first = run + "\r\n" + run + "\n" + run + "\r";
        doc.InsertString(0, first);
        doc.InsertString(doc.Length(), "\n" + run + "\r" + run);
        require(doc.LinesTotal() == 5 && doc.LineStart(1) == prefix + 2 &&
            doc.LineStart(2) == prefix * 2 + 3 && doc.LineStart(3) == prefix * 3 + 5 &&
            doc.LineStart(4) == prefix * 4 + 6, "CRLF and single breaks survive all word and block boundaries.");
    }
    for (const auto mode : {DocumentOption::Default, DocumentOption::TextLarge}) {
        for (const bool splitCRLF : {false, true}) {
            Document doc(mode);
            doc.SetDBCSCodePage(CpUtf8);
            doc.AllocateLineCharacterIndex(LineCharacterIndexType::Utf16 | LineCharacterIndexType::Utf32);
            const std::string prefix = std::string("\xE4\xB8\xAD\xF0\x9F\x98\x80") + (splitCRLF ? "\r" : "");
            doc.InsertString(0, prefix);
            doc.DeleteUndoHistory();
            std::string rows = splitCRLF ? "\n" : "";
            for (int i = 0; i < 512; ++i) rows += i % 2 ? "ab\r" : "cd\r\n";
            doc.InsertString(doc.Length(), rows);
            const auto checkIndex = [&]() {
                require(doc.LinesTotal() == (splitCRLF ? 514 : 513), "A bulk append preserves every CRLF boundary.");
                for (Sci::Line i = 1; i <= doc.LinesTotal(); ++i) {
                    const auto pos = doc.LineStart(i);
                    const auto utf16 = doc.IndexLineStart(i, LineCharacterIndexType::Utf16);
                    const auto utf32 = doc.IndexLineStart(i, LineCharacterIndexType::Utf32);
                    require(utf16 == pos - 4 && utf32 == pos - 5, "Both indices account for the mixed-width prefix.");
                    if (i < doc.LinesTotal()) {
                        require(doc.LineFromPosition(pos) == i && doc.LineFromPosition(pos - 1) == i - 1 &&
                            doc.LineFromPositionIndex(utf16, LineCharacterIndexType::Utf16) == i &&
                            doc.LineFromPositionIndex(utf32 - 1, LineCharacterIndexType::Utf32) == i - 1,
                            "Byte and character lookups agree on both sides of the pending index step.");
                    }
                }
            };
            checkIndex();
            doc.Undo();
            require(doc.Length() == static_cast<Sci::Position>(prefix.size()), "Undo removes the append only.");
            doc.Redo();
            checkIndex();
            const auto middle = doc.LineStart(190);
            doc.InsertString(middle, "ascii");
            checkIndex();
            doc.DeleteChars(middle, 6);
            checkIndex();
        }
    }
    const auto retainedCapacity = [](const auto &entries) {
        uint64_t total = 0;
        for (const auto &entry : entries)
            if (const auto live = entry.lock()) total += static_cast<uint64_t>(live->maxLineLength) + 1;
        return total;
    };

    {
        Document document(DocumentOption::Default);
        document.InsertString(0, "unchanged", 9);
        const auto initial = document.GetStyleClock();
        document.EnsureStyledTo(9);
        document.EnsureStyledTo(9);
        require(document.GetStyleClock() == initial,
            "Unanswered styling requests do not invalidate unchanged geometry");
        document.StartStyling(0);
        document.SetStyleFor(9, 1);
        require(document.GetStyleClock() != initial,
            "An actual style write advances the epoch without an attached editor");
        const auto styled = document.GetStyleClock();
        document.StartStyling(0);
        document.SetStyleFor(9, 1);
        require(document.GetStyleClock() == styled, "Identical style bytes preserve the epoch");
        document.StartStyling(0);
        document.SetStyles(9, "222222222");
        require(document.GetStyleClock() != styled, "Style-array writes advance the document epoch");
    }

    {
        Document document(DocumentOption::Default);
        std::string text;
        for (int line = 0; line < 64; ++line) text += "short\n";
        for (int line = 0; line < 3; ++line) text += std::string(80 * 1024, 'x') + '\n';
        document.InsertString(0, text.data(), text.size());
        LineLayoutCache cache;
        cache.SetLevel(LineCache::Page);
        const std::array<Sci::Line, 3> page{64, 65, 66};
        cache.SetVisibleLines(page);
        std::array<std::shared_ptr<LineLayout>, 3> rows;
        std::array<const XWidth *, 3> positions;
        const auto retrieve = [&](Sci::Line line) {
            return cache.Retrieve(line, 0,
                static_cast<int>(document.LineStart(line + 1) - document.LineStart(line)),
                document.GetStyleClock(), 48, document.LinesTotal());
        };
        for (size_t index = 0; index < page.size(); ++index) {
            rows[index] = retrieve(page[index]);
            // Isolate the cache contract from the separate geometry/shaping tests.
            rows[index]->validity = LineLayout::ValidLevel::lines;
            positions[index] = rows[index]->PositionsFor(0);
        }
        document.InsertString(0, "y", 1);
        cache.InvalidateRange(0, 0);
        require(retrieve(64) == rows[0] && rows[0]->validity == LineLayout::ValidLevel::lines,
            "An offscreen edit without line-count changes preserves completed visible long geometry");
        const auto beforeStyle = document.GetStyleClock();
        document.StartStyling(0);
        document.SetStyleFor(1, 1);
        require(static_cast<unsigned int>(document.GetStyleClock()) -
            static_cast<unsigned int>(beforeStyle) == 1U,
            "The range notification represents one observed document style epoch");
        cache.InvalidateRange(0, 0, document.GetStyleClock());
        for (size_t index = 0; index < page.size(); ++index) {
            require(retrieve(page[index]) == rows[index] &&
                rows[index]->validity == LineLayout::ValidLevel::lines &&
                rows[index]->PositionsFor(0) == positions[index],
                "An observed offscreen style write preserves every completed visible long allocation");
        }
        document.StartStyling(document.LineStart(65));
        document.SetStyleFor(1, 2);
        cache.InvalidateRange(65, 65, document.GetStyleClock());
        require(rows[0]->validity == LineLayout::ValidLevel::lines &&
            rows[1]->validity == LineLayout::ValidLevel::checkTextAndStyle &&
            rows[2]->validity == LineLayout::ValidLevel::lines,
            "An observed visible style write rechecks precisely the affected physical line");

        for (const auto &row : rows) row->validity = LineLayout::ValidLevel::lines;
        document.SetStyleStorage(false); // A shared document can advance its epoch without ChangeStyle.
        document.InsertString(0, "z", 1);
        cache.InvalidateRange(0, 0);
        retrieve(64);
        for (const auto &row : rows)
            require(row->validity == LineLayout::ValidLevel::checkTextAndStyle,
                "A text range notification cannot absorb an unobserved style-storage reset");

        for (const auto &row : rows) row->validity = LineLayout::ValidLevel::lines;
        const auto beforeReset = document.GetStyleClock();
        document.SetStyleStorage(true);
        document.StartStyling(0);
        document.SetStyleFor(1, 3);
        require(static_cast<unsigned int>(document.GetStyleClock()) -
            static_cast<unsigned int>(beforeReset) == 2U,
            "A silent storage reset followed by a style write produces a two-epoch gap");
        cache.InvalidateRange(0, 0, document.GetStyleClock());
        for (const auto &row : rows)
            require(row->validity == LineLayout::ValidLevel::checkTextAndStyle,
                "A later known style range cannot hide an earlier unknown style epoch");
    }

    {
        LineLayoutCache cache;
        cache.SetLevel(LineCache::Page);
        const auto retrieve = [&](Sci::Line line) { return cache.Retrieve(line, 0, quarter, 0, 10, 80); };
        const std::array<Sci::Line, 1> first{5};
        const std::array<Sci::Line, 1> second{24}; // A 20-slot allocation has 19 non-caret slots.
        cache.SetVisibleLines(first);
        const auto firstLayout = retrieve(first.front());
        firstLayout->uniformParagraph = true;
        firstLayout->validity = LineLayout::ValidLevel::lines;
        cache.SetVisibleLines(second);
        const auto secondLayout = retrieve(second.front());
        require(secondLayout != firstLayout, "Colliding visible paragraphs use separate layouts");
        secondLayout->uniformParagraph = true;
        secondLayout->validity = LineLayout::ValidLevel::lines;
        cache.SetVisibleLines(first);
        const auto returnedFirst = retrieve(first.front());
        require(returnedFirst == firstLayout && returnedFirst->validity == LineLayout::ValidLevel::lines,
            "Returning to a visible paragraph restores its valid layout before the departing paragraph can overwrite it");
        cache.SetVisibleLines(second);
        const auto returnedSecond = retrieve(second.front());
        require(returnedSecond == secondLayout && returnedSecond->validity == LineLayout::ValidLevel::lines,
            "Both paragraphs remain reusable when scrolling back and forth");
    }

    {
        Document document(DocumentOption::Default);
        auto lexerInterface = std::make_unique<LexInterface>(&document);
        auto lexer = new PrefetchRecordingLexer;
        lexer->lineEndTypes = static_cast<int>(LineEndType::Unicode);
        lexerInterface->SetInstance(lexer);
        document.SetLexInterface(std::move(lexerInterface));
        document.SetDBCSCodePage(CpUtf8);
        document.SetLineEndTypesAllowed(LineEndType::Unicode);
        require(document.GetLineEndTypesActive() == LineEndType::Unicode,
            "The boundary regression uses real UTF-8 Unicode line endings");
        const std::string original = "a\xC2\x85" "b";
        document.InsertString(0, original.data(), original.size());
        const auto lineText = [&](Sci::Line line) {
            const auto first = document.LineStart(line);
            const auto last = line + 1 < document.LinesTotal() ? document.LineStart(line + 1) : document.Length();
            std::string result(static_cast<size_t>(last - first), '\0');
            document.GetCharRange(result.data(), first, last - first);
            return result;
        };
        require(document.LinesTotal() == 2 && lineText(0) == "a\xC2\x85" && lineText(1) == "b",
            "The original UTF-8 NEL separates two real physical lines");
        Document candidate(document.ReplacementOptions());
        candidate.SetDBCSCodePage(CpUtf8);
        candidate.SetUndoCollection(false);
        candidate.AllocateLineCharacterIndex(LineCharacterIndexType::Utf16);
        candidate.InsertString(0, "x\xC2\x85" "b");
        ReplacementBounds bounds;
        bounds.Add({0, 1, 0, 1});
        document.SetReadOnly(true);
        document.SetReadLease(true);
        document.PrepareLeasedReplacement(candidate, [] {}, &bounds);
        document.ReplaceWithPreparedDocument(candidate);
        document.SetReadLease(false);
        document.SetReadOnly(false);
        require(document.GetLineEndTypesActive() == LineEndType::Unicode && document.LinesTotal() == 2 &&
            document.IndexLineStart(1, LineCharacterIndexType::Utf16) == 2 && lineText(0) == "x\xC2\x85",
            "Publishing a lexer-free candidate must preserve the active line endings and index");
        document.Undo();
        require(document.GetLineEndTypesActive() == LineEndType::Unicode && document.LinesTotal() == 2 &&
            document.IndexLineStart(1, LineCharacterIndexType::Utf16) == 2 &&
            lineText(0) == "a\xC2\x85", "Undo preserves the original NEL boundary");
        document.Redo();
        require(document.LinesTotal() == 2 && document.IndexLineStart(1, LineCharacterIndexType::Utf16) == 2 &&
            lineText(0) == "x\xC2\x85", "Redo restores the replacement and its indexed NEL boundary.");
        document.Undo();
        LineLayoutCache cache;
        cache.SetLevel(LineCache::Page);
        const std::array<Sci::Line, 2> page{0, 1};
        cache.SetVisibleLines(page);
        std::array<std::shared_ptr<LineLayout>, 2> rows;
        for (size_t index = 0; index < rows.size(); ++index) {
            const auto source = lineText(static_cast<Sci::Line>(index));
            rows[index] = cache.Retrieve(static_cast<Sci::Line>(index), 0,
                static_cast<int>(source.size()), document.GetStyleClock(), 48, document.LinesTotal());
            std::memcpy(rows[index]->chars.get(), source.data(), source.size());
            rows[index]->numCharsInLine = static_cast<int>(source.size());
            rows[index]->validity = LineLayout::ValidLevel::lines;
        }
        require(document.InsertString(2, "X\nY", 3) == 3, "Inserting inside the UTF-8 NEL succeeds");
        require(document.LinesTotal() == 2 && lineText(0) == "a\xC2" "X\n" &&
            lineText(1) == "Y\x85" "b",
            "Breaking a Unicode NEL while adding LF changes the next row without changing the line count");
        require(document.SciLineFromPosition(2) == 0 &&
            std::string_view(rows[1]->chars.get(), rows[1]->numCharsInLine) != lineText(1),
            "The unchanged-count edit position belongs to the preceding row while the cached next row is stale");
        // Document/cache contract only: the Editor owner must include the adjacent
        // row in its notification; this helper does not instantiate its wiring.
        cache.InvalidateRange(0, 1);
        require(rows[0]->validity == LineLayout::ValidLevel::checkTextAndStyle &&
            rows[1]->validity == LineLayout::ValidLevel::checkTextAndStyle,
            "The expanded physical-line range rechecks both sides of the replaced Unicode EOL");
    }

    {
        constexpr int longLength = 324379;
        LineLayoutCache cache;
        cache.SetLevel(LineCache::Page);
        const std::array<Sci::Line, 1> page{7};
        cache.SetVisibleLines(page);
        const auto row = cache.Retrieve(7, 7, longLength, 1, 48, 200, true);
        require(row->StorageDeferred() && row->CanHold(7, longLength) && row->PositionsCapacity() == 2,
            "Deferred geometry reserves logical long-line capacity with only hint storage");
        require(cache.Retrieve(7, 7, longLength, 1, 48, 200) == row && row->StorageDeferred(),
            "Retrieving the same logical capacity preserves the existing deferred row");
        row->ClearPositions();
        row->EnsureStorage();
        require(!row->StorageDeferred() && row->PositionsCapacity() == static_cast<size_t>(longLength) + 2,
            "Synchronous fallback materializes deferred storage even without logical growth");
        row->chars[longLength] = '\0';
        row->styles[longLength] = 9;
        row->SetValue(longLength + 1, 23);
        row->numCharsInLine = longLength;
        require(row->LastStyle() == 9 && row->PositionsFor(longLength + 1)[0] == 23,
            "Materialized fallback storage includes terminal styles and the final position sentinel");
    }

    {
        LineLayout row(7, 324379, true);
        const auto oldChars = row.chars.get();
        const auto oldStyles = row.styles.get();
        const auto oldPositions = row.PositionsFor(0);
        BackgroundLineGeometry geometry;
        geometry.length = 4;
        geometry.capacity = 6;
        geometry.chars = std::make_unique<char[]>(5);
        std::memcpy(geometry.chars.get(), "text", 5);
        geometry.styles = std::make_unique<unsigned char[]>(5);
        std::fill_n(geometry.styles.get(), 5, static_cast<unsigned char>(3));
        geometry.positions = std::make_unique<float[]>(geometry.capacity);
        geometry.mean = 2;
        const auto incomingChars = geometry.chars.get();
        const auto incomingStyles = geometry.styles.get();
        const auto incomingPositions = geometry.positions.get();
        row.InstallStorage(geometry);
        require(!row.StorageDeferred() && row.maxLineLength == 4 && row.numCharsInLine == 4 &&
            row.CanHold(7, 4) && !row.CanHold(7, 5),
            "Installing worker storage replaces logical hint capacity with the actual adopted capacity");
        require(row.chars.get() == incomingChars && row.styles.get() == incomingStyles &&
            row.PositionsFor(0) == incomingPositions && std::string_view(row.chars.get(), 4) == "text" &&
            row.chars[4] == '\0' && row.LastStyle() == 3 && row.GetPosition(4) == 8,
            "Worker text, styles, residual positions and mean transfer together without copying");
        require(geometry.chars.get() == oldChars && geometry.styles.get() == oldStyles &&
            geometry.positions.get() == oldPositions && geometry.capacity == 2,
            "The retirement payload owns exactly the old hint arrays and their physical capacity");
    }

    {
        LineLayoutCache cache;
        cache.SetLevel(LineCache::Page);
        const std::array<Sci::Line, 1> page{0};
        cache.SetVisibleLines(page);
        const auto row = cache.Retrieve(0, 0, 80 * 1024, 1, 48, 200);
        row->leadingLayout = std::make_unique<LineLayout::LeadingLayout>();
        row->leadingLayout->deferredPaint = true;
        cache.Retrieve(0, 0, 80 * 1024, 2, 48, 200);
        require(!row->leadingLayout && cache.HasDiscardedLeadingLayouts(),
            "Soft invalidation cancels pending geometry and retains its visible repair request");
        require(cache.TakeDiscardedLeadingLayouts() && !cache.TakeDiscardedLeadingLayouts(),
            "A visible repair request is consumed once");
        row->leadingLayout = std::make_unique<LineLayout::LeadingLayout>();
        cache.Invalidate(LineLayout::ValidLevel::invalid);
        cache.ClearVisibleLines();
        require(!cache.HasDiscardedLeadingLayouts(), "Hiding the viewport clears its old repair request");
    }

    {
        const auto limit = static_cast<Sci::Position>(TextPrefetchPlan::MaximumBytes);
        const auto attachLexer = [](Document &document) {
            auto interface = std::make_unique<LexInterface>(&document);
            auto lexer = new PrefetchRecordingLexer;
            interface->SetInstance(lexer);
            document.SetLexInterface(std::move(interface));
            return lexer;
        };
        Document longLine(DocumentOption::Default);
        const std::string longText = std::string(2 * 1024 * 1024, 'x') + "\n🧪\n";
        longLine.InsertString(0, longText.data(), longText.size());
        longLine.StartStyling(0);
        longLine.SetStyleFor(2 * 1024 * 1024 - 4, 0);
        const auto longLexer = attachLexer(longLine);
        const auto styledBefore = longLine.GetEndStyled();
        require(!longLine.EnsureStyledToWithinLimit(longLine.LineStart(2), limit),
            "Lookahead refuses a small suffix that would relex a two MiB preceding line");
        require(longLexer->calls == 0 && longLine.GetEndStyled() == styledBefore,
            "Over-budget lookahead invokes no native lexer and preserves styling progress");

        Document exact(DocumentOption::Default);
        const std::string exactText = std::string(static_cast<size_t>(limit - 1), 'x') + "\n";
        exact.InsertString(0, exactText.data(), exactText.size());
        exact.StartStyling(0); exact.SetStyleFor(limit - 4, 0);
        const auto exactLexer = attachLexer(exact);
        require(exact.EnsureStyledToWithinLimit(exact.LineStart(1), limit),
            "Lookahead admits a complete native relex range of exactly 64 KiB");
        require(exactLexer->calls == 1 && exactLexer->start == 0 && exactLexer->length == limit &&
            exact.GetEndStyled() == limit && exact.StyleAt(limit - 1) == 7,
            "Admitted lookahead uses the real EnsureStyledTo and native lexer line-start path");
        require(exact.EnsureStyledToWithinLimit(exact.LineStart(1), 0) && exactLexer->calls == 1,
            "Already styled lookahead performs no additional lexing even with zero budget");

        Document over(DocumentOption::Default);
        const std::string overText = std::string(static_cast<size_t>(limit), 'x') + "\n";
        over.InsertString(0, overText.data(), overText.size());
        over.StartStyling(0); over.SetStyleFor(limit - 2, 0);
        const auto overLexer = attachLexer(over);
        require(!over.EnsureStyledToWithinLimit(over.LineStart(1), limit) && overLexer->calls == 0,
            "Lookahead rejects a native relex range one byte beyond the 64 KiB limit");
    }

    {
        TextPrefetchPlan plan;
        const std::string heavy = "😀 😅 🫠 🥹 🫨 🥳 🧪 ✨ · 👍 👍🏻 👍🏽 👍🏿 · 👩🏽‍💻 👨‍👩‍👧‍👦 🧑‍🚀 · 🇨🇳 🇯🇵 🇺🇳 · 🏳️‍🌈 🏴‍☠️ · 1️⃣ #️⃣ *️⃣";
        require(TextPrefetchPlan::Weight(heavy) == 32, "The real dense Emoji row has a stable UTF-8 priority");
        require(TextPrefetchPlan::Weight("𝄞𝄞𝄞𝄞𝄞𝄞𝄞𝄞") == 0, "Supplementary musical text does not request colour prefetch");
        require(!plan.Consider(7, 20, 1), "Small heading icons do not consume startup pixel tasks");
        require(plan.Consider(200, 40, 8), "An expensive pictographic candidate is admitted");
        require(plan.Consider(348, static_cast<int>(heavy.size()), TextPrefetchPlan::Weight(heavy)),
            "A dense row beyond the current viewport lookahead is considered");
        require(plan.Consider(352, 231, 9), "A second higher-weight candidate replaces a cheaper run");
        require(plan.candidates[0].line == 348 && plan.candidates[1].line == 352,
            "Startup priming retains the two heaviest runs across a semantic viewport jump");
        require(!plan.Consider(400, 4097, 200), "Oversized source lines do not enter the startup plan");
        require(!plan.Consider(500, 100, 9), "Equal weights retain stable earlier source candidates");
    }

    // Geometry layouts are owned by the physical line, with two immutable
    // contexts and no render-target state. Verify admission, keys and release.
    {
        class Geometry final : public IScreenLineLayout {
            bool cacheable;
        public:
            explicit Geometry(bool cacheable_ = true) : cacheable(cacheable_) {}
            bool IsCacheable() const noexcept override { return cacheable; }
            size_t PositionFromX(XYPOSITION, bool) override { return 0; }
            XYPOSITION XFromPosition(size_t) override { return 0; }
            std::vector<Interval> FindRangeIntervals(size_t, size_t) override { return {}; }
        };
        LineLayout row(0, 32);
        std::fill_n(row.styles.get(), 33, static_cast<unsigned char>(0));
        row.validity = LineLayout::ValidLevel::lines;
        const ScreenLineLayoutKey first{factory, format, 0, 16, 500, 20, 15, 40, 2, nullptr, 0};
        int creations = 0;
        auto get = [&](const ScreenLineLayoutKey &key) {
            if (auto cached = row.CachedScreenLayout(key)) return cached;
            ++creations;
            std::shared_ptr<IScreenLineLayout> layout = std::make_shared<Geometry>();
            row.CacheScreenLayout(key, layout);
            return layout;
        };
        const std::weak_ptr<IScreenLineLayout> firstWeak = get(first);
        for (int i = 0; i < 2000; ++i) require(get(first) == firstWeak.lock(), "Repeated geometry queries reuse one layout");
        require(creations == 1, "Geometry construction count is independent of indicator/query count");
        auto second = first;
        second.width = 600;
        const std::weak_ptr<IScreenLineLayout> secondWeak = get(second);
        require(get(first) == firstWeak.lock(), "Caret and indicator widths coexist");
        auto third = first;
        third.width = 700;
        get(third);
        require(secondWeak.expired() && !firstWeak.expired(), "Only two contexts are retained and least recent geometry is released");
        for (int field = 0; field < 11; ++field) {
            auto changed = first;
            switch (field) {
            case 0: changed.backend = &row; break;
            case 1: changed.style = &row; break;
            case 2: changed.start++; break;
            case 3: changed.length++; break;
            case 4: changed.width++; break;
            case 5: changed.height++; break;
            case 6: changed.baseline++; break;
            case 7: changed.tabWidth++; break;
            case 8: changed.tabMinimum++; break;
            case 9: changed.paragraph = reinterpret_cast<const IParagraphLayout *>(&row); break;
            case 10: changed.paragraphLine++; break;
            }
            row.ClearScreenLayouts();
            get(first);
            require(!row.CachedScreenLayout(changed), "Every geometry dependency participates in the key");
        }
        row.ClearScreenLayouts();
        auto uncached = first;
        uncached.backend = nullptr;
        get(uncached);
        require(!row.CachedScreenLayout(uncached), "Backends must explicitly opt into immutable geometry retention");
        auto healthy = get(first);
        auto failed = std::make_shared<Geometry>(false);
        const std::weak_ptr<IScreenLineLayout> failedWeak = failed;
        row.CacheScreenLayout(second, failed);
        require(!row.CachedScreenLayout(second) && row.CachedScreenLayout(first) == healthy,
            "Failed or incomplete geometry neither poisons a slot nor evicts a healthy layout");
        failed.reset();
        require(failedWeak.expired(), "A failed geometry fallback is released after its caller finishes");
        auto recovered = get(second);
        require(row.CachedScreenLayout(second) == recovered,
            "The next successful geometry construction is admitted and reused after a failure");
        healthy.reset();
        auto borrowed = get(first);
        row.Invalidate(LineLayout::ValidLevel::checkTextAndStyle);
        require(row.CachedScreenLayout(first) == borrowed, "An unchanged style-clock validation can retain geometry");
        row.Invalidate(LineLayout::ValidLevel::invalid);
        require(!row.CachedScreenLayout(first) && borrowed.use_count() == 1, "Invalidation releases the cache while in-flight queries remain owned");
        get(first);
        row.ClearPositions();
        require(!row.CachedScreenLayout(first), "Remeasuring text clears geometry");
        get(first);
        row.Resize(64);
        require(!row.CachedScreenLayout(first), "Growing source storage clears geometry");
        get(first);
        row.ReSet(1, 32);
        require(!row.CachedScreenLayout(first), "Reusing a cache slot for another line clears geometry");
        std::fill_n(row.styles.get(), 65, static_cast<unsigned char>(0));
        const Sci::Position braces[2]{2, 6};
        get(first);
        row.SetBracesHighlight(ForwardRange(0, 16), braces, StyleBraceLight, 0, false);
        require(!row.CachedScreenLayout(first), "Temporary brace fonts invalidate geometry");
        get(first);
        row.RestoreBracesHighlight(ForwardRange(0, 16), braces, false);
        require(!row.CachedScreenLayout(first), "Restoring brace fonts invalidates geometry");
        auto stable = get(first);
        row.SetBracesHighlight(ForwardRange(0, 16), braces, StyleBraceLight, 0, true);
        require(row.CachedScreenLayout(first) == stable, "Indicator-only brace changes retain geometry");
    }

    // Independent cumulative-width oracle for the compact 5.6.7 positions.
    // Include coordinates beyond float's exact integer range, tabs and an
    // empty terminal row; callers must never read a synthetic character -1.
    {
        class TabStops final : public TabStopProvider {
            XYPOSITION NextTabstopPos(Sci::Line, XYPOSITION x, XYPOSITION width) const noexcept override {
                return (std::floor(x / width) + 1) * width;
            }
        } tabs;
        auto style = MakeGeometryTestStyle();
        style.tabWidth = 64;
        style.lastSegItalicsOffset = 3;
        {
            class TailMetrics final : public IPositionCache {
            public:
                void Clear() noexcept override {}
                void SetSize(size_t) override {}
                size_t GetSize() const noexcept override { return 0; }
                void MeasureWidths(Surface *, const ViewStyle &, unsigned int, bool, std::string_view run,
                    XYPOSITION *positions, bool) override {
                    XYPOSITION x = 0;
                    for (char ch : run) *positions++ = (x += ch == 'W' ? 12.5 : 8.125);
                }
            } metrics;
            constexpr int bytes = 65536;
            std::string oldText(bytes - 512, 'x'), newText = oldText;
            for (int n = 0; n < 128; ++n) {
                oldText += "cat ";
                newText += "dog ";
            }
            // Change a word break used by the selection but not by the canonical run.
            newText[bytes - 448 + 99] = 'z';
            const auto rebuild = [&](LineLayout &row, std::string_view text, bool foreground) {
                row.ClearPositions();
                row.numCharsInLine = row.numCharsBeforeEOL = bytes;
                std::copy(text.begin(), text.end(), row.chars.get());
                std::fill_n(row.styles.get(), bytes + 1, static_cast<unsigned char>(0));
                std::vector<TextSegment> segments;
                constexpr size_t window = BreakFinder::lengthEachSubdivision;
                for (int at = 0; at < bytes;) {
                    const auto run = text.substr(at);
                    const auto count = run.size() <= window ? run.size() : SafeSegmentUtf8(run.substr(0, window));
                    segments.emplace_back(at, static_cast<int>(count));
                    for (size_t i = 0; i < count; ++i) row.SetValue(at++, run[i] == 'W' ? 12.5f : 8.125f);
                }
                const auto advance = row.CalculatePositions(0, tabs, style, false);
                row.PrimePlainPaintSegments(std::move(segments), foreground ? advance : 0.0f);
            };
            LineLayout cached(0, bytes), rebuilt(0, bytes);
            rebuild(cached, oldText, false);
            const auto tail = newText.substr(bytes - 1024);
            require(!cached.TryUpdatePlainTail(tail, metrics, nullptr, style), "An unverified background run must rebuild.");
            rebuild(cached, oldText, true);
            rebuild(rebuilt, newText, true);
            for (auto changed : {std::string(tail).replace(99, 1, "z"), std::string(tail).replace(640, 1, "W"),
                std::string(tail).replace(640, 1, "\t"), std::string(1024, 'x')}) {
                require(!cached.TryUpdatePlainTail(changed, metrics, nullptr, style) &&
                    std::string_view(cached.chars.get(), bytes) == oldText,
                    "Changed lookahead, advances, controls and segmentation must preserve the original snapshot on rejection.");
            }
            // Painting a selection pushes the canonical run to the other cache slot.
            cached.widthLine = rebuilt.widthLine = LineLayout::wrapWidthInfinite;
            Selection tailSelection;
            tailSelection.SetSelection(SelectionRange(bytes - 13, bytes - 448));
            Document tailDocument(DocumentOption::Default);
            tailDocument.InsertString(0, oldText);
            SpecialRepresentations tailRepresentations;
            const auto tailBreaks = [&](LineLayout &row) {
                const Interval area(row.GetPosition(bytes - 600), row.GetPosition(bytes));
                BreakFinder finder(&row, &tailSelection, ForwardRange(0, bytes), 0, area.left,
                    BreakFinder::BreakFor::Selection, &tailDocument, &tailRepresentations, &style, area);
                std::vector<int> offsets;
                while (finder.More()) offsets.push_back(finder.Next().start);
                return offsets;
            };
            const auto oldBreaks = tailBreaks(cached);
            require(!oldBreaks.empty() && oldBreaks != tailBreaks(rebuilt), "The selected run changes its paint boundaries.");
            require(cached.TryUpdatePlainTail(tail, metrics, nullptr, style) &&
                std::string_view(cached.chars.get(), bytes) == newText, "Reuse must publish the replacement glyphs.");
            require(tailBreaks(cached) == tailBreaks(rebuilt), "Selected segments agree with a fresh layout.");
            require(cached.HasUniformPlainSegments(), "A selection repaint retains the canonical run for subsequent undo.");
            for (int at = 0; at <= bytes; ++at)
                require(cached.GetPosition(at) == rebuilt.GetPosition(at), "Reused advances must match a full layout exactly.");
            cached.Invalidate(LineLayout::ValidLevel::invalid);
            require(!cached.TryUpdatePlainTail(oldText.substr(bytes - 1024), metrics, nullptr, style),
                "Hard invalidation must retire the measured advance.");
        }
        for (const int length : {0, 1, 4096, 1000000}) {
            LineLayout row(0, length);
            row.numCharsInLine = row.numCharsBeforeEOL = length;
            std::vector<double> expected(static_cast<size_t>(length) + 1);
            double x = 0;
            for (int index = 0; index < length; ++index) {
                const bool tab = index % 257 == 256;
                const float width = tab ? 0.0f : (index % 3 == 0 ? 38.125f : 31.75f);
                row.chars[index] = tab ? '\t' : 'x';
                row.styles[index] = 0;
                row.SetValue(index, width);
                x = tab ? (std::floor(x / 64) + 1) * 64 : x + width;
                expected[index + 1] = x;
            }
            row.chars[length] = 0;
            row.styles[length] = 0;
            row.CalculatePositions(0, tabs, style, true);
            require(row.GetPosition(0) == 0, "Empty and nonempty lines start at zero");
            for (int index = 0; index <= length; ++index) {
                require(std::abs(row.GetPosition(index) - expected[index]) < 0.01,
                    "Compact positions retain subpixel geometry on very long lines");
            }
            require(row.FindPositionFromX(x, Range(0, length), false) == length,
                "Hit testing the final edge returns the final byte");
        }
        LineLayout italic(0, 1);
        italic.chars[0] = 'x';
        italic.styles[0] = 0;
        italic.numCharsInLine = italic.numCharsBeforeEOL = 1;
        italic.SetValue(0, 12.5f);
        style.styles[0].italic = true;
        italic.CalculatePositions(0, tabs, style, true);
        require(italic.GetPosition(1) == 15.5, "Italic terminal ink keeps its trailing allowance");
        italic.numCharsInLine = italic.numCharsBeforeEOL = 0;
        italic.CalculatePositions(0, tabs, style, true);
        require(italic.GetPosition(0) == 0, "An empty italic row has no trailing glyph allowance");

        style.styles[0].italic = false;
        LineLayout tab(0, 1);
        tab.chars[0] = '\t';
        tab.styles[0] = 0;
        tab.numCharsInLine = tab.numCharsBeforeEOL = 1;
        style.styles[0].visible = false;
        tab.SetValue(0, 0);
        tab.CalculatePositions(0, tabs, style, true);
        require(tab.GetPosition(1) == 0, "An invisible tab does not expand to the next stop");
        tab.SetValue(0, 7);
        tab.CalculatePositions(0, tabs, style, true);
        require(tab.GetPosition(1) == 7, "An invisible tab keeps its replacement glyph width");
        style.styles[0].visible = true;
        tab.SetValue(0, 7);
        tab.CalculatePositions(0, tabs, style, false);
        require(tab.GetPosition(1) == 7, "A cleared tab representation keeps the measured width");
        tab.SetValue(0, 7);
        style.tabDrawMode = TabDrawMode::ControlChar;
        tab.CalculatePositions(0, tabs, style, true);
        require(tab.GetPosition(1) == 7, "A control-symbol tab keeps its measured width");

        const int length = 8000;
        LineLayout paintRow(0, length);
        paintRow.numCharsInLine = paintRow.numCharsBeforeEOL = length;
        for (int i = 0; i < length; ++i) {
            paintRow.chars[i] = i % 331 == 0 ? '\t' : i % 13 == 0 ? ' ' : 'a';
            paintRow.styles[i] = i >= 4300 ? 1 : 0;
            paintRow.SetValue(i, 8);
        }
        paintRow.chars[length] = 0;
        paintRow.styles[length] = 1;
        paintRow.CalculatePositions(0, tabs, style, true);
        Document document(DocumentOption::Default);
        document.InsertString(0, paintRow.chars.get(), length);
        SpecialRepresentations representations;
        representations.SetRepresentation("\t", "TAB");
        Selection selection;
        selection.SetSelection(SelectionRange(7350, 2009));
        const auto spans = [&](Interval clip, bool indexed) {
            BreakFinder finder(&paintRow, &selection, ForwardRange(0, length), 0, clip.left,
                BreakFinder::BreakFor::Selection, &document, &representations, &style,
                indexed ? std::optional<Interval>(clip) : std::nullopt);
            std::vector<std::array<int, 3>> segments;
            while (finder.More()) {
                const auto segment = finder.Next();
                if (clip.Intersects(paintRow.Span(segment.start, segment.end())))
                    segments.push_back({segment.start, segment.end(), segment.representation != nullptr});
            }
            return segments;
        };
        const auto checkPaintBreaks = [&] {
            for (const int left : {0, 2090, 4300, 5100, 7860}) {
                const Interval clip(paintRow.GetPosition(left), paintRow.GetPosition(left + 90));
                require(spans(clip, true) == spans(clip, false),
                    "Clipped paint reuses canonical text, selection and tab boundaries");
            }
        };
        checkPaintBreaks();
        selection.SetSelection(SelectionRange(5181, 123));
        checkPaintBreaks();
        const Sci::Position braces[]{4318, 5161};
        paintRow.SetBracesHighlight(ForwardRange(0, length), braces, 3, 0, false);
        checkPaintBreaks();
        paintRow.RestoreBracesHighlight(ForwardRange(0, length), braces, false);
        checkPaintBreaks();
        selection.SetSelection(SelectionRange(2209, 2009));
        selection.AddSelection(SelectionRange(5181, 4283));
        selection.AddSelection(SelectionRange(7990, 7867));
        checkPaintBreaks();
        // Changing the complete multi-range break list must replace the paint
        // index even when two ranges share old selection/brace boundaries.
        selection.AddSelectionWithoutTrim(SelectionRange(5161, 4318));
        checkPaintBreaks();
        selection.SetSelection(SelectionRange(123, 5181));
        checkPaintBreaks();

        std::string body(8000, 'x');
        for (size_t index = 0; index < body.size(); index += 13) body[index] = ' ';
        for (size_t index = 128; index + 7 < body.size(); index += 511)
            body.replace(index, 7, "a\xCC\x81\xF0\x9F\x99\x82", 7);
        Document streamDocument(DocumentOption::Default);
        streamDocument.SetDBCSCodePage(CpUtf8);
        const std::string streamSource = "short\n" + body + "\ntail";
        streamDocument.InsertString(0, streamSource.data(), streamSource.size());
        const Sci::Position streamStart = 6;
        LineLayout complete(1, 8000);
        LineLayout prefix(1, 5000);
        const auto fillStreamRow = [&](LineLayout &row, int bytes) {
            row.numCharsInLine = row.numCharsBeforeEOL = bytes;
            std::copy_n(body.data(), bytes, row.chars.get());
            std::fill_n(row.styles.get(), bytes + 1, static_cast<unsigned char>(0));
            row.chars[bytes] = 0;
            for (int byte = 0; byte < bytes; ++byte) {
                const auto ch = static_cast<unsigned char>(row.chars[byte]);
                // Monotonic cluster geometry with real zero-width UTF-8 bytes.
                row.SetValue(byte, (ch & 0xC0) == 0x80 || ch == 0xCC ? 0.0f : ch == 0xF0 ? 16.0f : 8.0f);
            }
            row.CalculatePositions(1, tabs, style, false);
        };
        fillStreamRow(complete, 8000);
        fillStreamRow(prefix, 5000);
        SpecialRepresentations noRepresentations;
        Selection streams;
        const auto clippedStreamSegments = [&](LineLayout &row, Interval clip, bool indexed) {
            BreakFinder finder(&row, &streams, ForwardRange(0, row.numCharsBeforeEOL), streamStart,
                clip.left, BreakFinder::BreakFor::ForegroundAndSelection, &streamDocument,
                &noRepresentations, &style, indexed ? std::optional<Interval>(clip) : std::nullopt);
            std::vector<std::array<int, 2>> segments;
            while (finder.More()) {
                const auto segment = finder.Next();
                if (clip.Intersects(row.Span(segment.start, segment.end())))
                    segments.push_back({segment.start, segment.end()});
            }
            return segments;
        };
        for (const int anchor : {2150, 2280, 4990, 5010, 7999}) {
            streams.SetSelection(SelectionRange(0, streamStart + 2099));
            streams.AddSelection(SelectionRange(streamDocument.Length(), streamStart + anchor));
            for (const int left : {1800, 2090, 2300}) {
                const Interval clip(complete.GetPosition(left) + 0.25, complete.GetPosition(left + 90) - 0.25);
                require(clippedStreamSegments(prefix, clip, true) == clippedStreamSegments(complete, clip, false),
                    "UTF-8 prefixes with off-row carets preserve all full-line stream-selection paint breaks");
            }
        }
    }

    // The real repeated-measure/paint workload: retain long rows from the
    // visible page, regardless of the direction metadata stored on each row.
    for (const bool rtl : {false, true}) {
        LineLayoutCache cache;
        cache.SetLevel(LineCache::Page);
        std::array<std::weak_ptr<LineLayout>, 15> rows;
        for (size_t index = 0; index < rows.size(); ++index) {
            auto row = cache.Retrieve(static_cast<Sci::Line>(index), 0, 8191, 1, 32, 200);
            row->paragraphRightToLeft = rtl;
            row->validity = LineLayout::ValidLevel::lines;
            rows[index] = row;
        }
        for (size_t index = 0; index < rows.size(); ++index) {
            auto row = cache.Retrieve(static_cast<Sci::Line>(index), 0, 8191, 1, 32, 200);
            require(row == rows[index].lock() && row->validity == LineLayout::ValidLevel::lines &&
                row->paragraphRightToLeft == rtl, "A measured page reuses every long layout while painting");
        }
        require(cache.GetLevel() == LineCache::Page, "Long layouts do not permanently change the configured cache mode");
        require(retainedCapacity(rows) <= budget, "Visible page source capacity stays within the retained budget");
        auto retained = rows[3].lock();
        cache.Retrieve(3, 0, 8191, 2, 32, 200);
        require(retained->validity == LineLayout::ValidLevel::checkTextAndStyle,
            "A reused budgeted layout still receives style-clock invalidation");
        retained.reset();
        cache.Deallocate();
        require(retainedCapacity(rows) == 0, "Deallocate releases every cache-owned layout");
    }

    {
        LineLayoutCache cache;
        cache.SetLevel(LineCache::Page);
        std::array<std::weak_ptr<LineLayout>, 5> rows;
        for (size_t index = 0; index < 4; ++index)
            rows[index] = cache.Retrieve(static_cast<Sci::Line>(index), 0, quarter, 1, 32, 200);
        require(retainedCapacity(rows) == budget, "Four exact quarter-budget capacities fit without eviction");
        rows[4] = cache.Retrieve(4, 0, quarter, 1, 32, 200);
        require(!rows[0].expired() && rows[1].expired() && !rows[2].expired() && !rows[3].expired() && !rows[4].expired(),
            "Budget pressure evicts the farthest non-caret row and preserves the requested row");
        require(retainedCapacity(rows) == budget, "A fifth layout cannot silently exceed the source-capacity budget");
        const auto saved = rows[4].lock();
        require(cache.Retrieve(4, 0, 12, 1, 32, 200) == saved && saved->maxLineLength == quarter,
            "A shorter text request reuses and charges the retained allocation capacity");
    }

    {
        LineLayoutCache cache;
        cache.SetLevel(LineCache::Page);
        std::array<std::weak_ptr<LineLayout>, 3> rows;
        for (size_t index = 0; index < rows.size(); ++index)
            rows[index] = cache.Retrieve(static_cast<Sci::Line>(index), 0, quarter, 1, 32, 200);
        const auto old = rows[0];
        rows[0] = cache.Retrieve(0, 0, 200 * 1024, 1, 32, 200);
        require(old.expired() && rows[1].expired() && rows[2].expired(),
            "Growing one layout releases its old capacity and makes room before retaining the replacement");
        require(retainedCapacity(rows) == 200 * 1024 + 1, "Replacement capacity is counted exactly once");
        cache.Retrieve(0, 0, 12, 1, 32, 200);
        rows[1] = cache.Retrieve(1, 0, quarter, 1, 32, 200);
        require(rows[0].expired() && retainedCapacity(rows) == 64 * 1024,
            "A short request does not disguise a large retained capacity when another layout is admitted");
    }

    {
        LineLayoutCache cache;
        cache.SetLevel(LineCache::Page);
        const auto promoted = cache.Retrieve(1, 0, quarter, 1, 48, 200);
        std::array<Sci::Line, 48> page{};
        for (size_t i = 0; i < page.size(); ++i)
            page[i] = static_cast<Sci::Line>(i + 1);
        cache.SetVisibleLines(page);
        require(cache.Retrieve(1, 0, quarter, 1, 48, 200) == promoted,
            "An existing layout can be promoted into the visible working set");
        std::array<std::weak_ptr<LineLayout>, 48> retained;
        for (size_t i = 0; i < page.size(); ++i) {
            auto layout = cache.Retrieve(page[i], 0, 324380, 1, 48, 200);
            layout->validity = LineLayout::ValidLevel::lines;
            retained[i] = layout;
        }
        for (int pass = 0; pass < 2; ++pass) {
            const auto offscreen = cache.Retrieve(120, 120, 400 * 1024, 1, 48, 200);
            require(offscreen != cache.Retrieve(120, 120, 400 * 1024, 1, 48, 200),
                "An oversized offscreen caret query uses temporary layout storage");
            for (size_t i = 0; i < page.size(); ++i)
                require(cache.Retrieve(page[i], 24, 324380, 1, 48, 200) == retained[i].lock(),
                    "Long physical lines survive repeated paints, caret changes and offscreen queries");
        }
        for (auto &line : page) ++line;
        cache.SetVisibleLines(page);
        require(retained[0].expired(), "Scroll-out releases the departed visible row");
        require(cache.Retrieve(page[0], 0, 324380, 2, 48, 200) == retained[1].lock() &&
            retained[1].lock()->validity == LineLayout::ValidLevel::checkTextAndStyle,
            "Scroll overlap is retained and receives style-clock revalidation");
        cache.ClearVisibleLines();
        require(retained[1].expired(), "Hiding the viewport releases its retained layouts");
    }

    {
        LineLayoutCache cache;
        cache.SetLevel(LineCache::Page);
        const std::array<Sci::Line, 1> page{0};
        cache.SetVisibleLines(page);
        auto active = cache.Retrieve(0, 0, 400 * 1024, 1, 32, 200);
        const std::weak_ptr<LineLayout> old = active;
        active->chars[0] = '!';
        auto next = cache.Retrieve(1, 0, 1024, 1, 32, 200);
        auto replacement = cache.Retrieve(0, 0, 500 * 1024, 1, 32, 200);
        require(active != replacement && active->chars[0] == '!' && active->maxLineLength == 400 * 1024,
            "Eviction preserves an active paint owner's original object and buffers");
        active.reset();
        require(old.expired(), "An evicted oversized layout is released after its final active owner finishes");
        require(next == cache.Retrieve(1, 0, 1024, 1, 32, 200),
            "Small-page reuse resumes after the oversized-line exception");
    }

    {
        LineLayoutCache cache;
        cache.SetLevel(LineCache::Page);
        std::array<std::weak_ptr<LineLayout>, 5> rows;
        for (size_t index = 0; index < 4; ++index)
            rows[index] = cache.Retrieve(static_cast<Sci::Line>(index), 0, quarter, 1, 32, 200);
        rows[4] = cache.Retrieve(4, 0, quarter, 1, 100, 200);
        require(retainedCapacity(rows) <= budget, "Growing page slot count preserves the capacity budget");
        cache.Retrieve(4, 0, quarter, 1, 5, 200);
        require(retainedCapacity(rows) <= budget && cache.GetLevel() == LineCache::Page,
            "Shrinking page slot count preserves the budget without changing cache mode");
        cache.SetLevel(LineCache::Caret);
        require(retainedCapacity(rows) == 0, "Changing cache mode releases the previous page entries");
        cache.SetLevel(LineCache::None);
        const auto uncached = cache.Retrieve(0, 0, 1024, 1, 32, 200);
        require(uncached != cache.Retrieve(0, 0, 1024, 1, 32, 200), "Explicit None mode still bypasses retention");
    }
    {
        LineLayoutCache cache;
        cache.SetLevel(LineCache::Page);
        auto row = cache.Retrieve(0, 0, 64, 1, 32, 200);
        const auto attachParagraph = [&] {
            ParagraphOptions options;
            options.width = 620;
            options.lineHeight = 34;
            options.baseline = 26;
            options.tabWidth = 48;
            auto paragraph = std::make_shared<DirectWriteParagraph>(factory, "abc", format,
                std::span<const ParagraphFontRun>{}, std::span<const ParagraphRepresentation>{}, options);
            require(paragraph->IsValid(), "Cache lifetime fixture owns a valid shaped paragraph");
            row->paragraph = paragraph;
            return std::weak_ptr<IParagraphLayout>(paragraph);
        };
        row->validity = LineLayout::ValidLevel::lines;
        auto paragraph = attachParagraph();
        cache.Retrieve(0, 0, 64, 2, 32, 200);
        require(!paragraph.expired() && row->validity == LineLayout::ValidLevel::checkTextAndStyle,
            "Style-clock revalidation retains an existing paragraph until text and styles are compared");
        cache.Retrieve(0, 0, 64, 3, 32, 200);
        require(!paragraph.expired(), "Repeated pending style checks do not discard an unchanged paragraph");
        row->Invalidate(LineLayout::ValidLevel::positions);
        require(paragraph.expired(), "A geometry invalidation discards a paragraph even while validation is pending");
        for (const auto previous : {LineLayout::ValidLevel::invalid, LineLayout::ValidLevel::positions}) {
            row->validity = previous;
            paragraph = attachParagraph();
            row->Invalidate(LineLayout::ValidLevel::checkTextAndStyle);
            require(paragraph.expired(), "A style check cannot resurrect a previously invalid paragraph");
        }
        row->validity = LineLayout::ValidLevel::lines;
        paragraph = attachParagraph();
        row->Invalidate(LineLayout::ValidLevel::invalid);
        require(paragraph.expired(), "A document or font invalidation releases the shaped paragraph immediately");
    }
    {
        class CachedParagraph final : public IScreenLineLayout {
            std::shared_ptr<IParagraphLayout> paragraph;
        public:
            explicit CachedParagraph(const std::shared_ptr<IParagraphLayout> &value) : paragraph(value) {}
            bool IsCacheable() const noexcept override { return true; }
            size_t PositionFromX(XYPOSITION, bool) override { return 0; }
            XYPOSITION XFromPosition(size_t) override { return 0; }
            std::vector<Interval> FindRangeIntervals(size_t, size_t) override { return {}; }
        };
        class ImmediateRetirement final : public IBackgroundLineService {
        public:
            bool soleOwner = false;
            std::unique_ptr<IBackgroundLineJob> Create(const Font *, BackgroundLineRequest,
                const FontMeasurements &) override { return {}; }
            void Retire(BackgroundLineGeometry geometry) noexcept override {
                soleOwner = geometry.paragraph.use_count() == 1;
            }
            void ClearCache() noexcept override {}
        };
        const auto retirement = std::make_shared<ImmediateRetirement>();
        {
            LineLayout row(0, 32);
            row.storageRetirement = retirement;
            ParagraphOptions options;
            options.width = 620;
            options.lineHeight = 34;
            options.baseline = 26;
            options.tabWidth = 48;
            row.paragraph = std::make_shared<DirectWriteParagraph>(factory, "abc", format,
                std::span<const ParagraphFontRun>{}, std::span<const ParagraphRepresentation>{}, options);
            const ScreenLineLayoutKey key{factory, format, 0, 16, 500, 20, 15, 40, 2, row.paragraph.get(), 0};
            row.CacheScreenLayout(key, std::make_shared<CachedParagraph>(row.paragraph));
        }
        require(retirement->soleOwner, "Screen geometry releases its paragraph reference before worker retirement");
    }
    return checks;
}
