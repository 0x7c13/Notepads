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
#include <iostream>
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

    // Attempt a wrap at every interior scalar, including forced
    // progress when the entire grapheme is wider than the viewport.
    {
        const auto wrapAt = [](const std::string &text, Wrap mode, int limit) {
            Document source(DocumentOption::Default);
            source.SetDBCSCodePage(CpUtf8);
            source.InsertString(0, text);
            const int count = static_cast<int>(text.size());
            LineLayout row(0, count);
            row.numCharsInLine = row.numCharsBeforeEOL = count;
            std::memcpy(row.chars.get(), text.c_str(), text.size() + 1);
            std::memset(row.styles.get(), 0, count + 1);
            row.SetValue(0, 0);
            int width = 0;
            for (int i = 0; i < count; ++i) {
                if (!UTF8IsTrailByte(text[i])) width += 10;
                row.SetValue(i + 1, static_cast<XWidth>(width));
            }
            row.WrapLine(&source, 0, mode, static_cast<XYPOSITION>(limit));
            std::vector<int> starts;
            for (int i = 0; i < row.lines; ++i) starts.push_back(row.LineStart(i));
            return starts;
        };
        for (const auto mode : {Wrap::Char, Wrap::Word, Wrap::WhiteSpace}) {
            for (const std::string glyph : {"👩‍💻", "👩🏽‍💻", "🇨🇳", "a\u0301", "각"}) {
                const auto scalars = std::count_if(glyph.begin(), glyph.end(), [](char ch) { return !UTF8IsTrailByte(ch); });
                for (int i = 1; i < scalars; ++i) {
                    const auto starts = wrapAt("xx" + glyph + "zz", mode, 25 + i * 10);
                    require(starts.size() > 1 && starts[1] == 2, "Wrap before a joined glyph, not inside it.");
                }
                require(wrapAt(glyph, mode, 10) == std::vector<int>{0},
                    "An oversized grapheme occupies one row without an empty trailing row.");
            }
            require(wrapAt("🇨🇳🇫🇷🇨🇳", mode, 35) == std::vector<int>{0, 8, 16},
                "Repeated flags wrap at complete pairs after each new display row.");
            const auto spaces = wrapAt("ab \u0301cd", mode, 35);
            require(spaces.size() > 1 && spaces[1] == 2,
                "Whitespace breaks cannot separate a combining mark from its space.");
            require(wrapAt("abcdef", mode, 35) == std::vector<int>{0, 3},
                "ASCII wrapping retains the original row widths.");
            for (const std::string mark : {"\u00A8", "\u00B4", "\u02C6"})
                require(wrapAt("ab" + mark + "c", mode, 25) == std::vector<int>{0, 2},
                    "An independent spacing symbol must not pull the preceding letter onto its row.");
        }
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
        // Compare both accumulation loops with non-uniform UTF-8 advances.
        // A continuation byte can share a position with its leading byte.
        {
            constexpr int length = 350001 * 3;
            LineLayout plain(0, length), scanned(0, length), checked(0, length);
            for (LineLayout *row : { &plain, &scanned, &checked }) {
                row->numCharsInLine = row->numCharsBeforeEOL = length;
                for (int i = 0; i < length; ++i) {
                    row->chars[i] = "\xE4\xB8\xAD"[i % 3];
                    row->styles[i] = 0;
                    row->SetValue(i, i % 3 ? 0.0f : i % 5 ? 12.345f : 14.25f);
                }
                // Force the general path with a hidden tab of measured width zero.
                if (row == &checked) {
                    row->chars[length - 1] = '\t';
                    style.styles[0].visible = false;
                }
                row->CalculatePositions(0, tabs, style, row != &plain);
                style.styles[0].visible = true;
            }
            for (int i = 0; i <= length; ++i)
                require(plain.GetPosition(i) == checked.GetPosition(i) && scanned.GetPosition(i) == checked.GetPosition(i),
                    "Plain, scanned and general layouts have identical positions.");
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

        {
            auto metrics = CreatePositionCache();
            auto &segments = metrics->caretSegments;
            std::string key(100, 'q');
            std::array<XWidth, 100> input{}, output{};
            for (size_t i = 0; i < input.size(); ++i) input[i] = static_cast<XWidth>(i + 1);
            segments.Prepare(257);
            segments.Store(256, 2, key, input.data());
            require(segments.Retrieve(256, 2, key, output.data()) && input == output,
                "An identical segment recovers every advance across a page boundary.");
            key[51] = 'z';
            require(!segments.Retrieve(256, 2, key, output.data()), "Equal endpoints do not imply equal text.");
            key[51] = 'q';
            require(!segments.Retrieve(256, 3, key, output.data()) &&
                !segments.Retrieve(256, 2, key + "q", output.data()) &&
                !segments.Retrieve(65535, 2, key, output.data()), "Style, length and admission limits are respected.");
            metrics->ClearLongLineCaches();
            segments.Store(256, 2, key, input.data());
            require(!segments.Retrieve(256, 2, key, output.data()), "Hiding the view releases its segment pages.");
            segments.Prepare(257);
            segments.Store(256, 2, key, input.data());
            metrics->Clear();
            segments.Prepare(257);
            require(!segments.Retrieve(256, 2, key, output.data()), "Font changes must discard retained advances.");

            // In a dense prefix, the first changed block
            // invalidates preceding breaks whose lookahead can overlap it.
            std::string text(30100, '1');
            std::vector<TextSegment> measured, restored;
            std::vector<XWidth> advances(text.size()), copy(text.size());
            // A restore must write every advance it reports. Never let a
            // previous successful read mask a skipped prefix or partial copy.
            const auto freshOutput = [&] {
                std::fill(copy.begin(), copy.end(), -1.0f);
                return copy.data();
            };
            for (int i = 0; i < 30100; ++i) {
                advances[i] = static_cast<XWidth>(i % 7);
                if (i % 10 == 0) measured.emplace_back(i, 10);
            }
            segments.StorePrefix(2, text, advances.data(), measured);
            require(!segments.RestorePrefix(3, text, freshOutput(), restored) && restored.empty(),
                "Dense prefixes must not cross style changes.");
            require(segments.RestorePrefix(2, std::string_view(text).substr(0, 200), freshOutput(), restored) == 100 &&
                restored.capacity() < measured.size(), "A partial hit must not reserve the previous line's segment count.");
            restored.clear();
            for (const int changed : {0, 99, 100, 199}) {
                text[changed] = ',';
                require(!segments.RestorePrefix(2, text, freshOutput(), restored) && restored.empty(),
                    "An edit in the first two windows leaves no reusable lookahead.");
                text[changed] = '1';
            }
            text[27890] = ',';
            const auto recovered = segments.RestorePrefix(2, text, freshOutput(), restored);
            require(recovered == 27700 && restored.size() == 2770 && restored.back().end() == 27700 &&
                std::equal(advances.begin(), advances.begin() + recovered, copy.begin()),
                "Retain exact widths and only breaks with fully matched lookahead across pages.");
            advances[27895] = 123.5f;
            segments.StorePrefix(2, text, advances.data(), measured, recovered);
            restored.clear();
            require(segments.RestorePrefix(2, text, freshOutput(), restored) == 30000 &&
                std::equal(advances.begin(), advances.begin() + 30000, copy.begin()),
                "An incremental store must preserve earlier codes and include new advances.");
            for (int edit = 0; edit < 300; ++edit) {
                advances[27895] = static_cast<XWidth>(edit) + 0.25f;
                segments.StorePrefix(2, text, advances.data(), measured, recovered);
            }
            restored.clear();
            require(segments.UsesPackedWidths() &&
                segments.RestorePrefix(2, text, freshOutput(), restored) == 30000 &&
                std::equal(advances.begin(), advances.begin() + 30000, copy.begin()),
                "Retired tail advances must not force an otherwise packable line into raw storage.");
            // A live tail that genuinely overflows the palette must retain
            // the packed prefix when retrying with full-precision storage.
            for (size_t i = recovered; i < advances.size(); ++i)
                advances[i] = static_cast<XWidth>(i) / 16;
            segments.StorePrefix(2, text, advances.data(), measured, recovered);
            restored.clear();
            require(!segments.UsesPackedWidths() &&
                segments.RestorePrefix(2, text, freshOutput(), restored) == 30000 &&
                std::equal(advances.begin(), advances.begin() + 30000, copy.begin()),
                "Incremental palette overflow must preserve every cached advance.");
            segments.StorePrefix(2, text, advances.data(), measured, recovered);
            restored.clear();
            require(!segments.UsesPackedWidths() &&
                segments.RestorePrefix(2, text, freshOutput(), restored) == 30000 &&
                std::equal(advances.begin(), advances.begin() + 30000, copy.begin()),
                "An unchanged raw prefix must preserve its original precision.");
            std::fill(advances.begin(), advances.end(), 2.5f);
            segments.StorePrefix(3, text, advances.data(), measured);
            restored.clear();
            require(segments.UsesPackedWidths() &&
                segments.RestorePrefix(3, text, freshOutput(), restored) == 30000 &&
                std::equal(advances.begin(), advances.begin() + 30000, copy.begin()),
                "A new style with uniform widths must release the raw fallback.");
            segments = {};
            for (size_t i = 0; i < advances.size(); ++i)
                advances[i] = static_cast<XWidth>(i) / 16;
            segments.StorePrefix(2, text, advances.data(), measured);
            restored.clear();
            require(segments.RestorePrefix(2, text, freshOutput(), restored) == 30000 &&
                std::equal(advances.begin(), advances.begin() + 30000, copy.begin()),
                "More than 256 distinct advances must survive without quantization.");
            restored.clear();
            require(!segments.RestorePrefix(2, std::string_view(text).substr(0, 100), freshOutput(), restored),
                "The final short segment must be recomputed after truncation.");
            // Grow a partially restored prefix past its byte budget. Tail
            // segments must not inflate the next full-hit reservation.
            text.resize(2400000, 'x');
            advances.resize(text.size(), 2.5f);
            copy.assign(text.size(), 0);
            for (int i = 30100; i < 2400000; i += 10) measured.emplace_back(i, 10);
            const auto kept = segments.RestorePrefix(2, text, freshOutput(), restored);
            require(kept == 30000, "An append still reuses the original prefix.");
            segments.StorePrefix(2, text, advances.data(), measured, kept);
            std::vector<TextSegment> grown;
            const auto reused = segments.RestorePrefix(2, text, freshOutput(), grown);
            require(reused > 30000 && reused < text.size() && grown.capacity() < measured.size() &&
                std::equal(advances.begin(), advances.begin() + reused, copy.begin()),
                "Cache growth must preserve exact advances without reserving the uncached tail.");
            segments.Prepare(1);
            require(!segments.Retrieve(0, 2, std::string(100, '1'), copy.data()),
                "Packed blocks are not individually shaped text.");
            segments.Store(0, 2, key, input.data());
            require(!segments.RestorePrefix(2, text, freshOutput(), restored),
                "Switching to ordinary segment storage invalidates the packed prefix.");
            segments.StorePrefix(2, text, advances.data(), measured);
            metrics->Clear();
            require(!segments.RestorePrefix(2, text, freshOutput(), restored),
                "Clearing widths drops dense prefixes too.");

            // Variable UTF-8 segment lengths rarely line up with the 100-byte
            // validation windows. Check both sides of the final window.
            text.clear();
            measured.clear();
            for (int offset = 0; offset < 30100; offset += 7) {
                text += "中🌿";
                measured.emplace_back(offset, 3);
                measured.emplace_back(offset + 3, 4);
            }
            advances.resize(text.size());
            copy.resize(text.size());
            for (size_t i = 0; i < advances.size(); ++i) advances[i] = static_cast<XWidth>(i % 7);
            segments.StorePrefix(2, text, advances.data(), measured);
            for (const size_t change : {29999U, 30000U, 30099U}) {
                text[change] ^= 1;
                restored.clear();
                const auto bytes = segments.RestorePrefix(2, text, freshOutput(), restored);
                const auto boundary = change / 100 * 100 - 100;
                require(bytes >= boundary && bytes <= boundary + 3 && !restored.empty() && restored.size() <= measured.size() &&
                    static_cast<size_t>(restored.back().start) < boundary &&
                    static_cast<size_t>(restored.back().end()) == bytes && copy[bytes] == -1.0f &&
                    std::equal(advances.begin(), advances.begin() + bytes, copy.begin()) &&
                    std::equal(restored.begin(), restored.end(), measured.begin(),
                        [](const TextSegment &a, const TextSegment &b) { return a.start == b.start && a.length == b.length; }),
                    "A changed UTF-8 tail invalidates the overlapping window without splitting a segment.");
                text[change] ^= 1;
            }
        }
        {
            const std::string glyph = "👩🏽‍💻";
            const std::string text = glyph + "\t1";
            const int count = static_cast<int>(text.size());
            Document source(DocumentOption::Default);
            source.SetDBCSCodePage(CpUtf8);
            source.InsertString(0, text.data(), count);
            LineLayout row(0, count);
            row.numCharsInLine = row.numCharsBeforeEOL = count;
            std::memcpy(row.chars.get(), text.c_str(), text.size() + 1);
            std::memset(row.styles.get(), 0, count + 1);
            SpecialRepresentations special;
            special.SetRepresentation("\t", "TAB");
            for (int edge : {4, 8, 11}) {
                Selection selected;
                selected.SetSelection(SelectionRange(edge, 0));
                BreakFinder finder(&row, &selected, ForwardRange(0, count), 0, 0,
                    BreakFinder::BreakFor::ForegroundAndSelection, &source, &special, &style);
                require(finder.Next().length == static_cast<int>(glyph.size()) && selected.MainCaret() == edge,
                    "Selection colour must not reshape a partial emoji or move the logical caret.");
            }
        }

        {
            // A short preview retains the real row's subdivision after
            // byte 99. A caret on another line must not evict that key.
            constexpr int length = 198;
            const auto text = std::string(98, 'i') + "AV" + std::string(16384, 'x') + "\rnext";
            Document source(DocumentOption::Default);
            source.SetDBCSCodePage(CpUtf8);
            source.InsertString(0, text);
            LineLayout row(0, length);
            row.numCharsInLine = row.numCharsBeforeEOL = length;
            row.widthLine = LineLayout::wrapWidthInfinite;
            std::copy_n(text.data(), length, row.chars.get());
            row.chars[length] = 0;
            std::fill_n(row.styles.get(), length + 1, static_cast<unsigned char>(0));
            for (int i = 0; i < length; ++i) row.SetValue(i, 8);
            row.CalculatePositions(0, tabs, style, false);
            row.PrimePlainPaintSegments({TextSegment(0, 99), TextSegment(99, 99)});
            auto curses = MakeGeometryTestStyle();
            curses.caret.style = CaretStyle::Line | CaretStyle::Curses;
            Selection selected;
            selected.SetSelection(SelectionRange(source.LineStart(1) + 1, source.LineStart(1) + 3));
            SpecialRepresentations special;
            BreakFinder finder(&row, &selected, ForwardRange(0, length), 0, 0,
                BreakFinder::BreakFor::ForegroundAndSelection, &source, &special, &curses, Interval(0, 900));
            require(finder.More() && finder.Next().end() == 99,
                "A remote curses caret must preserve canonical short preview paint segments.");
        }

        // A partial match must never recolour "abc" or "def" alongside a cluster.
        for (const std::string glyph : {"👩🏽‍💻", "e\u0301", "🇨🇳", "a\u200D"}) {
            const std::string text = "abc" + glyph + "def";
            const int length = static_cast<int>(text.size());
            const int end = length - 3;
            Document source(DocumentOption::Default);
            source.SetDBCSCodePage(CpUtf8);
            source.InsertString(0, text.data(), length);
            LineLayout row(0, length);
            row.numCharsInLine = row.numCharsBeforeEOL = length;
            std::memcpy(row.chars.get(), text.c_str(), text.size() + 1);
            std::memset(row.styles.get(), 0, length + 1);
            SpecialRepresentations special;
            const auto inside = source.NextPosition(3, 1);
            for (const auto range : {SelectionRange(inside, 0), SelectionRange(end, inside)}) {
                Selection selected;
                selected.SetSelection(range);
                BreakFinder finder(&row, &selected, ForwardRange(0, length), 0, 0,
                    BreakFinder::BreakFor::ForegroundAndSelection, &source, &special, &style);
                const auto before = finder.Next();
                const auto cluster = finder.Next();
                require(before.end() == 3 && cluster.start == 3 && cluster.end() == end && finder.Next().end() == length,
                    "A partial selection isolates exactly the cluster, including a legal break after ZWJ.");
                require((selected.CharacterInSelection(cluster.start) == InSelection::inMain) ==
                    (range.Start().Position() == 0), "Only a selected base supplies the cluster foreground.");
            }
            if (glyph == "🇨🇳") {
                // The same UTF-8 offset now separates two independent glyphs.
                row.Invalidate(LineLayout::ValidLevel::invalid);
                std::memcpy(row.chars.get() + 3, "🌿🌿", 8);
                source.DeleteChars(3, 8);
                source.InsertString(3, "🌿🌿", 8);
                Selection selected;
                // Reuse the exact start/end slots primed by the final iteration.
                selected.SetSelection(SelectionRange(end, inside));
                BreakFinder finder(&row, &selected, ForwardRange(0, length), 0, 0,
                    BreakFinder::BreakFor::ForegroundAndSelection, &source, &special, &style);
                require(finder.Next().end() == inside, "Text invalidation drops cached selection boundaries.");
            }
        }

        // Check the rightmost break in every byte lane, including the
        // scalar remainder, with adjacent UTF-8 bytes and embedded NUL.
        for (size_t size = 9; size <= BreakFinder::lengthEachSubdivision; ++size) {
            for (size_t offset = 1; offset < size; ++offset) {
                std::string text(size, '~');
                text[0] = ' ';
                if (offset > 3) text.replace(offset - 3, 3, "中");
                text[offset] = static_cast<char>(offset % 33);
                require(SafeSegmentUtf8(text) == offset, "Preserve space and control break priority.");
            }
        }

        // A changing counter can share exact shaped spans with the next
        // record. Keep a decorated digit attached to its mark instead.
        {
            constexpr size_t window = BreakFinder::lengthEachSubdivision;
            const std::string prefix = R"({"序号":123)";
            const std::string suffix = R"(,"tag":"👩‍💻"},)";
            const std::string next = prefix + "46" + suffix + std::string(window, 'x');
            const auto first = [&](std::string_view value) {
                return SafeSegmentUtf8(value.substr(0, window));
            };
            const std::string counters = prefix + "45" + suffix + next;
            require(first(counters) == prefix.size() &&
                first(std::string_view(counters).substr(prefix.size())) == 2,
                "Changing suffixes should leave the common mixed-script prefix reusable.");
            for (const std::string digit : {"5️⃣", "5\u0301", "5\uFE0F"}) {
                const auto decorated = prefix + "4" + digit + suffix + next;
                require(first(decorated) >= prefix.size() + 1 + digit.size(),
                    "A decorated final digit cannot be split off as a counter suffix.");
            }
            const std::string unrelated = prefix + "12" + suffix + next;
            require(first(unrelated) == window - 1 &&
                first(std::string_view(unrelated).substr(prefix.size())) == window - 1,
                "A shared prefix or leading pair of digits alone must not subdivide unrelated values.");
            require(first(prefix + "47" + suffix + next) == prefix.size(),
                "Decreasing counters can share the same prefix.");
            const std::string record = R"({"seq":68372,"name":"東京1E45A","v":"🍎-Łódź"},)";
            const std::string mixed = record + std::string(record).replace(7, 5, "14786") + record;
            require(first(mixed) == 7 && first(std::string_view(mixed).substr(7)) == 2 &&
                first(std::string_view(mixed).substr(9)) == 2 && first(std::string_view(mixed).substr(11)) == 1,
                "Repeated compact fields may reuse exact pairs and an odd trailing digit.");
            for (const std::string decorated : {"68372️⃣", "68372\u0301", "🌿‍68372", "abc68372x"}) {
                const std::string sample = R"({"seq":)" + decorated + record.substr(12) + mixed;
                require(first(sample) >= 7 + decorated.size(), "Never split inside a decorated field.");
            }
            for (const auto alternate : {false, true}) {
                std::string repeated = "[";
                for (int i = 0; i < 180790; ++i)
                    repeated += alternate && i % 2 ? R"({"汉":11111113,"":11111113},)" : R"({"汉":11111111,"":11111111},)";
                repeated.back() = ']';
                std::string_view compact(repeated);
                size_t count = 0;
                size_t preview = 0;
                while (compact.size() > window) {
                    const auto bytes = first(compact);
                    if (!bytes || bytes > window) throw std::runtime_error("Compact record subdivision made no progress.");
                    compact.remove_prefix(bytes);
                    if (++count == 128) preview = repeated.size() - compact.size();
                }
                std::cout << "Compact JSON alternate=" << alternate << " segments=" << count + 1
                    << " preview bytes=" << preview << std::endl;
                require(count < repeated.size() / 32 && preview > 4096,
                    "Short fields must not fragment the paint index or starve the preview.");
            }
            for (int step : {1, 2, 3, 4, 5, 6}) {
                std::string dense = "[";
                for (int i = 0; i < 2048; ++i) {
                    if (step == 6) {
                        dense += i % 2 ? R"({"汉":111111,"meaning":222222,"note":"xxxxxx"},)" :
                            R"({"汉":111113,"meaning":222224,"note":"xxxxxx"},)";
                        continue;
                    }
                    const std::string id = step == 3 ? (i % 2 ? R"("AAAAAAA1")" : R"("AAAAAAA3")") :
                        step == 4 ? (i % 2 ? "111" : "113") : std::to_string(11111111 + (i % 2) * step);
                    dense += R"({"汉":)" + id;
                    dense += step == 5 ? R"(,"tag":)" + id : R"(,"x":)" + id + R"(,"z":)" + id;
                    if (step == 4) dense += R"(,"more":)" + id;
                    dense += "},";
                }
                dense.back() = ']';
                std::string_view rest(dense);
                for (int i = 0; i < 128; ++i) rest.remove_prefix(first(rest));
                require(dense.size() - rest.size() > 4096, "Adjacent counters must leave enough bytes for a preview.");
            }

            std::string timestamps;
            for (int i = 0; i < 4096; ++i)
                timestamps += R"({"汉":1234567890123456,"x":1234567890123456},)";
            std::string_view remaining(timestamps);
            size_t parts = 0;
            while (remaining.size() > window) {
                const auto bytes = first(remaining);
                require(bytes && bytes <= window, "Timestamp subdivision must advance within its window.");
                remaining.remove_prefix(bytes);
                ++parts;
            }
            require(parts <= timestamps.size() / 32, "Long numeric fields must not be split into pairs.");
            const std::string ascii = R"({"count":12345},{"count":12346},)" + std::string(window, 'a');
            require(first(ascii) == window - 1, "An ASCII record keeps the ordinary subdivision.");
        }

        for (size_t length = 1; length <= BreakFinder::lengthEachSubdivision; ++length) {
            const auto broken = std::string(length, static_cast<char>(0x80));
            const auto split = SafeSegmentUtf8(broken);
            require(split && split <= length, "An all-trail-byte window must advance without an empty-prefix underflow.");
        }

        for (const std::string scalar : {"é", "中", "🌿"}) {
            constexpr size_t window = BreakFinder::lengthEachSubdivision;
            const std::string text = std::string(window - scalar.size() - 1, 'x') + scalar + "\x80";
            require(SafeSegmentUtf8(text) == window - 1,
                "An isolated trail byte must not split the preceding complete UTF-8 character.");
        }

        {
            std::string joinedPrefix;
            for (int i = 0; i < 24; ++i) joinedPrefix += "a\u200D";
            const std::string text = joinedPrefix + "👩‍💻";
            require(SafeSegmentUtf8(std::string_view(text).substr(0, BreakFinder::lengthEachSubdivision)) == joinedPrefix.size(),
                "A chain of unrelated joiners must not split the final emoji.");
        }
        {
            std::string flag = "🇨🇳";
            while (flag.size() < BreakFinder::lengthEachSubdivision) flag += "\u0301";
            require(SafeSegmentUtf8(flag) == flag.size(), "Do not bisect the only flag and its marks.");
            const std::string modifiers(BreakFinder::lengthEachSubdivision, '^');
            require(SafeSegmentUtf8(modifiers) == modifiers.size() - 1,
                "An ASCII modifier symbol can carry a following accent.");
            std::string full = "e";
            while (full.size() + 2 <= BreakFinder::lengthEachSubdivision) full += "\u0301";
            const auto expected = full.size();
            full += "中";
            require(SafeSegmentUtf8(std::string_view(full).substr(0, BreakFinder::lengthEachSubdivision)) == expected,
                "Keep the final mark of a cluster occupying the entire usable window.");
        }
        for (size_t prefix = 1; prefix <= 4; ++prefix) {
            std::string marked(prefix, 'x');
            marked += 'e';
            while (marked.size() + 2 <= BreakFinder::lengthEachSubdivision) marked += "\u0301";
            require(SafeSegmentUtf8(marked) == prefix, "Keep a base near the start with all of its marks.");
        }

        for (const int lead : {0xE0, 0xF0}) {
            const auto text = std::string(92, 'x') + static_cast<char>(lead) + "abc123,";
            const auto split = SafeSegmentUtf8(text);
            require(split && split <= text.size(), "Malformed lead bytes must not stall subdivision.");
        }

        // A valid byte boundary can still split the glyph being hit-tested.
        // Slide the end of the actual measurement window across every byte.
        for (const std::string glyph : {"\U000111C2\U0001118F", "\U000111C2A", "\u0D4EA",
            "\U000111C2 ", "\U000111C2🇨🇳", "\u0600\u0600🇨🇳",
            "\u1780\u17D2\u179A", "\u1000\u1039\u1000",
            "\u1A20\u1A60\u1A20", "\uA98F\uA9C0\uA98F", "\U00011107\U00011133\U00011107",
            "क्\u0301ष", "क्\u200D\u0301ष", "\u1B13\u1B44\u1B22", "\u0600١", "👩🏽‍💻", "👨‍👩‍👧‍👦", "🇨🇳", "e\u0301", "🌿", "각", "각", "กำ", "ກຳ", "ｶﾞ", "ﾊﾟ", "क्ष", "क्षि", "\u0D4E\u0D15", "\u0915\u094D\u093C\u0937"}) {
            constexpr size_t window = BreakFinder::lengthEachSubdivision;
            for (size_t start = window - glyph.size() - 1; start < window; ++start) {
                const std::string text = std::string(start, 'x') + glyph + "xx";
                const auto split = SafeSegmentUtf8(std::string_view(text).substr(0, window));
                require(split && (split <= start || split >= start + glyph.size()),
                    "A subdivision must keep a complete joined glyph or flag together.");
            }
        }
        for (size_t indicators = 1; indicators <= 25; ++indicators) {
            const size_t start = BreakFinder::lengthEachSubdivision - indicators * 4;
            std::string text(start, 'a');
            for (size_t i = 0; i < indicators; ++i) text += "🇨";
            const auto split = SafeSegmentUtf8(text);
            require(split > 0 && split >= start && (split - start) % 8 == 0,
                "A run of regional indicators must break between pairs.");
        }

        // Compare indexed hit testing with the renderer's independent, sequential
        // subdivision. Every continuation byte belongs to the same shaped run.
        constexpr const char *malformed = "12\xC0" "34\xC2" "56\xED\xA0\x80" "78\xF5" "é\x80,";
        for (const std::string token : {malformed, "กำກຳｶﾞﾊﾟ", "测a🌿", "a🌿bcd", "e\u0301", "\u0301",
            R"({"seq":68372,"name":"東京1E45A","v":"🍎-Łódź"},{"seq":7554,"name":"東京BC47","v":"🍎-Łódź"},)",
            R"({"序号":12345,"x":"👩‍💻"},{"序号":12346,"x":"👩‍💻"},)"}) {
            std::string text;
            while (text.size() < 8192) text += token;
            text += "JSON-END}";
            const int count = static_cast<int>(text.size());
            Document source(DocumentOption::Default);
            source.SetDBCSCodePage(CpUtf8);
            source.InsertString(0, text.data(), count);
            LineLayout row(0, count);
            row.numCharsInLine = row.numCharsBeforeEOL = count;
            std::memcpy(row.chars.get(), text.c_str(), text.size() + 1);
            std::memset(row.styles.get(), 0, count + 1);
            SpecialRepresentations none;
            BreakFinder sequential(&row, nullptr, ForwardRange(0, count), 0, 0,
                BreakFinder::BreakFor::Text, &source, &none, nullptr);
            const auto locate = [&](int position) {
                return BreakFinder::SegmentAt(&row, position, &source, &none);
            };
            int offset = 0;
            while (sequential.More()) {
                const auto expected = sequential.Next();
                require(expected.start == offset && expected.length > 0 &&
                    expected.length <= BreakFinder::lengthEachSubdivision &&
                    (token == malformed || UTF8IsValid(std::string_view(text).substr(expected.start, expected.length))),
                    "Long runs must end on whole UTF-8 characters, even with only combining marks");
                for (; offset < expected.end(); ++offset) {
                    const auto located = locate(offset);
                    require(located.start == expected.start && located.length == expected.length,
                        "The byte index must return the actual painted run at each boundary");
                }
            }
            require(offset == count && locate(count).end() == count,
                "The document end belongs to the final painted run");
        }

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
        const auto checkHitIndex = [&] {
            BreakFinder whole(&paintRow, nullptr, ForwardRange(0, length), 0, 0,
                BreakFinder::BreakFor::Text, &document, &representations, nullptr);
            while (whole.More()) {
                const auto expected = whole.Next();
                for (const int byte : {expected.start, expected.start + expected.length / 2, expected.end() - 1}) {
                    const auto hit = BreakFinder::SegmentAt(&paintRow, byte, &document, &representations);
                    require(hit.start == expected.start && hit.end() == expected.end(),
                        "Hit testing must recover the complete run after paint index eviction.");
                }
            }
        };
        checkHitIndex();
        checkPaintBreaks();
        selection.SetSelection(SelectionRange(5181, 123));
        checkPaintBreaks();
        checkHitIndex();
        paintRow.edgeColumn = 1723;
        checkHitIndex();
        paintRow.edgeColumn = -1;
        checkHitIndex();
        const Sci::Position braces[]{4318, 5161};
        paintRow.SetBracesHighlight(ForwardRange(0, length), braces, 3, 0, false);
        checkPaintBreaks();
        checkHitIndex();
        paintRow.RestoreBracesHighlight(ForwardRange(0, length), braces, false);
        checkPaintBreaks();
        checkHitIndex();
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
