// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

#include <algorithm>
#include <array>
#include <barrier>
#include <cstddef>
#include <cstdint>
#include <cstdlib>
#include <cstring>
#include <iterator>
#include <latch>
#include <map>
#include <memory>
#include <optional>
#include <stdexcept>
#include <string>
#include <string_view>
#include <thread>
#include <vector>
#include "ScintillaTypes.h"
#include "ILoader.h"
#include "ILexer.h"
#include "Debugging.h"
#include "CharacterType.h"
#include "CharacterCategoryMap.h"
#include "Position.h"
#include "SplitVector.h"
#include "Partitioning.h"
#include "RunStyles.h"
#include "CellBuffer.h"
#include "CharClassify.h"
#include "Decoration.h"
#include "CaseFolder.h"
#include "Document.h"
#include "Selection.h"
#include "TextStoreConversions.h"
#include "UndoHistory.h"

size_t CheckConcurrentDocumentRelease() {
    using namespace Scintilla;
    using namespace Scintilla::Internal;
    constexpr size_t workerCount = 8;
    constexpr size_t rounds = 8192;
    auto *document = new Document(DocumentOption::Default);
    bool previousCountsMatch = document->AddRef() == 0;
    // The owning reference keeps the Document alive until all simulated
    // disconnected save readers have released their pre-acquired references.
    for (size_t index = 1; index <= workerCount * rounds; ++index)
        previousCountsMatch &= document->AddRef() == static_cast<int>(index);

    std::latch start(1);
    std::barrier concurrentRelease(static_cast<std::ptrdiff_t>(workerCount));
    bool abort = false;
    std::array<std::jthread, workerCount> workers;
    try {
        for (auto &worker : workers) {
            worker = std::jthread([&] {
                start.wait();
                if (abort) return;
                for (size_t round = 0; round < rounds; ++round) {
                    concurrentRelease.arrive_and_wait();
                    document->Release();
                }
            });
        }
    } catch (...) {
        abort = true;
        start.count_down();
        for (auto &worker : workers) if (worker.joinable()) worker.join();
        while (document->Release() > 0) { }
        throw;
    }
    start.count_down();
    for (auto &worker : workers) worker.join();
    const int remaining = document->Release();
    // Clean up any leaked references before reporting a lost decrement.
    for (int count = remaining; count > 0;) count = document->Release();
    if (!previousCountsMatch)
        throw std::runtime_error("Document::AddRef must return the previous reference count.");
    if (remaining != 0)
        throw std::runtime_error("Concurrent save-reader releases lost Document references: " + std::to_string(remaining));
    return 2;
}

size_t CheckTextStoreOvertypeAdmission() {
    using namespace Scintilla;
    using namespace Scintilla::Internal;
    using namespace Scintilla::Internal::TextStoreConversions;
    size_t checks = 0;
    const auto require = [&](bool valid) {
        if (!valid) throw std::runtime_error("Text-store overtype admission regression.");
        ++checks;
    };
    struct Fixture { std::string_view bytes; Sci::Position position; LONG removed; };
    for (const auto fixture : std::array{
        Fixture{"x", 0, 1}, Fixture{"p\xe4\xb8\xadz", 1, 1},
        Fixture{"p\xf0\x9f\x98\x80z", 1, 2}, Fixture{"pe\xcc\x81z", 1, 1},
        Fixture{"p\tz", 1, 1}, Fixture{"p\x80z", 1, 1},
        Fixture{"p\r\nz", 1, 0}, Fixture{"p\r\nz", 2, 0},
        Fixture{"p\rz", 1, 0}, Fixture{"p\nz", 1, 0}, Fixture{"p", 1, 0}}) {
        struct Input { std::string_view bytes; LONG units; };
        for (const auto input : std::array{Input{"q", 1}, Input{"\xf0\x9f\x98\x80", 2}, Input{"abc", 3}}) {
            for (const LONG headroom : {0L, 1L, 3L}) {
                for (const bool nearEnd : {false, true}) {
                    Document document(DocumentOption::Default);
                    document.SetDBCSCodePage(CpUtf8);
                    document.InsertString(0, fixture.bytes);
                    const auto smallLength = document.CountUTF16(0, document.Length());
                    // Model the unchanged prefix/suffix numerically, while
                    // using a real Document for the overwritten scalar and edit.
                    // This reaches the ACP boundary without allocating 2 GiB.
                    const auto length = MaximumAcp - headroom;
                    const auto prefix = nearEnd ? length - smallLength : 0;
                    const auto suffix = length - prefix - smallLength;
                    const auto start = static_cast<LONG>(prefix + document.CountUTF16(0, fixture.position));
                    Selection selection;
                    selection.SetSelection(SelectionRange(SelectionPosition(fixture.position)));
                    size_t mapped = 0;
                    const auto map = [&](LONG acp, bool *withinSurrogatePair) {
                        require(acp == start);
                        *withinSurrogatePair = false;
                        ++mapped;
                        return fixture.position;
                    };
                    Replacement result{42, 43, 44};
                    const bool admitted = TryInputReplacement(document, selection, true,
                        length, start, start, input.units, map, result);
                    const bool expected = input.units - fixture.removed <= headroom;
                    require(admitted == expected);
                    if (!admitted) {
                        require(result.end == 42 && result.length == 43 && result.overwritten == 44);
                        continue;
                    }
                    const bool fallback = input.units > headroom;
                    require(mapped == (fallback ? 1U : 0U));
                    require(result.overwritten == (fallback ? fixture.removed : 0));
                    require(result.end == start + input.units);
                    require(result.length == length + input.units - result.overwritten);
                    if (fixture.removed) document.DelChar(fixture.position);
                    document.InsertString(fixture.position, input.bytes);
                    const auto actualLength = prefix + document.CountUTF16(0, document.Length()) + suffix;
                    require(actualLength == length + input.units - fixture.removed && actualLength <= MaximumAcp);
                    if (fallback) {
                        require(result.length == actualLength && ValidRange(result.end, result.end, result.length));
                        TextChangeResult change{};
                        require(TryTextChange(length, start, result.end, result.overwritten, input.units, change));
                        require(change.change.acpStart == start && change.change.acpOldEnd == start + fixture.removed &&
                            change.change.acpNewEnd == result.end && change.insertionStart == start);
                    }
                }
            }
        }
    }

    Document document(DocumentOption::Default);
    document.SetDBCSCodePage(CpUtf8);
    document.InsertString(0, "abc");
    // A single main-caret deletion must not hide growth from extra carets,
    // rectangle reprojection, or realization of virtual spaces.
    for (int shape = 0; shape < 7; ++shape) {
        Selection selection;
        selection.SetSelection(SelectionRange(SelectionPosition(0)));
        if (shape == 1) selection.AddSelection(SelectionRange(SelectionPosition(2)));
        if (shape == 2) selection.selType = Selection::SelTypes::rectangle;
        if (shape == 3) selection.selType = Selection::SelTypes::thin;
        if (shape == 4) selection.SetSelection(SelectionRange(SelectionPosition(0, 2)));
        if (shape == 5) selection.SetSelection(SelectionRange(SelectionPosition(0, 2), SelectionPosition(0, 1)));
        if (shape == 6) selection.SetSelection(SelectionRange(SelectionPosition(1), SelectionPosition(0)));
        size_t mapped = 0;
        const auto unexpectedMap = [&](LONG, bool *withinPair) {
            ++mapped;
            *withinPair = false;
            return Sci::Position{0};
        };
        Replacement result{42, 43, 44};
        require(!TryInputReplacement(document, selection, shape != 0,
            MaximumAcp, 0, 0, 1, unexpectedMap, result));
        require(result.end == 42 && result.length == 43 && result.overwritten == 44);
        require(TryInputReplacement(document, selection, true, 3, 0, 0, 1, unexpectedMap, result));
        require(result.end == 1 && result.length == 4 && result.overwritten == 0);
        require(TryInputReplacement(document, selection, true, MaximumAcp, 0, 1, 1, unexpectedMap, result));
        require(result.end == 1 && result.length == MaximumAcp && result.overwritten == 0);
        require(mapped == 0);
    }
    // A half-surrogate ACP maps beyond the scalar. It cannot justify deleting
    // that next character, nor can any invalid range reach the mapper.
    Selection selection;
    selection.SetSelection(SelectionRange(SelectionPosition(0)));
    Replacement result{42, 43, 44};
    require(!TryInputReplacement(document, selection, true, MaximumAcp, 1, 1, 1,
        [](LONG, bool *withinPair) { *withinPair = true; return Sci::Position{1}; }, result));
    require(result.end == 42 && result.length == 43 && result.overwritten == 44);
    struct Invalid { std::int64_t length; LONG start, end; std::int64_t inserted; };
    for (const auto invalid : std::array{
        Invalid{-1, 0, 0, 1}, Invalid{MaximumAcp + 1, 0, 0, 1}, Invalid{3, -1, -1, 1},
        Invalid{3, 4, 4, 1}, Invalid{3, 2, 1, 1}, Invalid{3, 0, 0, -1},
        Invalid{MaximumAcp, 0, 0, INT64_MAX}, Invalid{MaximumAcp, 2147483647, 2147483647, 1}}) {
        size_t mapped = 0;
        require(!TryInputReplacement(document, selection, true, invalid.length, invalid.start, invalid.end, invalid.inserted,
            [&](LONG, bool *withinPair) { ++mapped; *withinPair = false; return Sci::Position{0}; }, result));
        require(result.end == 42 && result.length == 43 && result.overwritten == 44);
        require(mapped == 0);
    }
    return checks;
}

size_t CheckUtf16RelativePositions() {
    using namespace Scintilla;
    using namespace Scintilla::Internal;
    size_t checks = 0;
    const auto require = [&](bool valid) {
        if (!valid) throw std::runtime_error("UTF-16 relative position midpoint regression.");
        ++checks;
    };
    struct Fixture { std::string_view bytes; std::vector<Sci::Position> positions; };
    for (const auto &fixture : std::array{
        Fixture{"", {0}}, Fixture{"A", {0, 1}},
        Fixture{"\xf0\x9f\x98\x80tail", {0, 2, 4, 5, 6, 7, 8}},
        Fixture{"A\xf0\x9f\x98\x80" "B", {0, 1, 3, 5, 6}},
        Fixture{"\xef\xbf\xbf" "a", {0, 3, 4}}, Fixture{"\xef\xb7\x90" "a", {0, 3, 4}},
        Fixture{"\xf0\x9f\xbf\xbf" "a", {0, 2, 4, 5}},
        Fixture{"\xf0\x9f\x98\x80\xf0\x9f\x98\x80", {0, 2, 4, 6, 8}},
        Fixture{std::string_view("\xe4\xb8\xad\xf0\x9f\x98\x80\r\n\0z", 11), {0, 3, 5, 7, 8, 9, 10, 11}}}) {
        Document document(DocumentOption::Default);
        document.SetDBCSCodePage(CpUtf8);
        document.InsertString(0, fixture.bytes);
        for (size_t start = 0; start < fixture.positions.size(); ++start) {
            for (size_t end = 0; end < fixture.positions.size(); ++end) {
                require(document.GetRelativePositionUTF16(fixture.positions[start],
                    static_cast<Sci::Position>(end) - static_cast<Sci::Position>(start)) == fixture.positions[end]);
            }
            require(document.GetRelativePositionUTF16(fixture.positions[start],
                static_cast<Sci::Position>(fixture.positions.size())) == Sci::invalidPosition);
            require(document.GetRelativePositionUTF16(fixture.positions[start],
                -static_cast<Sci::Position>(fixture.positions.size())) == Sci::invalidPosition);
        }
    }
    return checks;
}

size_t CheckTextStoreAdjacentBoundaries() {
    using namespace Scintilla;
    using namespace Scintilla::Internal;
    using namespace Scintilla::Internal::TextStoreConversions;
    size_t checks = 0;
    const auto require = [&](bool valid) {
        if (!valid) throw std::runtime_error("Adjacent-byte text-store change regression.");
        ++checks;
    };
    {
        Document document(DocumentOption::Default);
        document.SetDBCSCodePage(CpUtf8);
        document.InsertString(0, "(a)");
        document.StartStyling(0);
        document.SetStyleFor(2, 1);
        require(document.GetEndStyled() == 2);
        for (const bool explicitStart : {false, true})
            for (const Sci::Position origin : {Sci::Position{0}, Sci::Position{2}})
                require(document.BraceMatch(origin, 0, 1, explicitStart) == 2 - origin);
        document.StartStyling(2);
        document.SetStyleFor(1, 2);
        require(document.GetEndStyled() == 3);
        for (const bool explicitStart : {false, true})
            for (const Sci::Position origin : {Sci::Position{0}, Sci::Position{2}})
                require(document.BraceMatch(origin, 0, 1, explicitStart) == -1);
    }
    // CP932 0x81 can be both a lead and trail. Backward movement must
    // retrace the actual forward partition, even at an odd run's last lead.
    for (const size_t count : {size_t{1}, size_t{2}, size_t{3}, size_t{4}, size_t{129}}) {
        Document document(DocumentOption::Default);
        document.SetDBCSCodePage(932);
        document.InsertString(0, std::string(count, '\x81') + '\r');
        Sci::Position previous = 0;
        for (Sci::Position at = document.NextPosition(0, 1); at <= document.Length();) {
            require(document.NextPosition(at, -1) == previous);
            require(document.MovePositionOutsideChar(previous, 1, false) == previous);
            if (at == document.Length()) break;
            previous = at;
            at = document.NextPosition(at, 1);
        }
    }
    for (const auto raw : {std::string_view("\x81\x81\xa1\r", 4), std::string_view("\x81\xa0\xa1\r", 4)}) {
        Document document(DocumentOption::Default);
        document.SetDBCSCodePage(950);
        document.InsertString(0, raw);
        Sci::Position previous = 0;
        for (Sci::Position at = document.NextPosition(0, 1); at <= document.Length();) {
            require(document.NextPosition(at, -1) == previous);
            require(document.MovePositionOutsideChar(previous, 1, false) == previous);
            if (at == document.Length()) break;
            previous = at;
            at = document.NextPosition(at, 1);
        }
    }
    struct Observer : DocWatcher {
        DocumentTextChangeWindow before;
        DocumentTextChange result;
        int changes{};
        void NotifyModified(Document *document, DocModification change, void *) override {
            if (FlagSet(change.modificationType, ModificationFlags::BeforeInsert | ModificationFlags::BeforeDelete))
                before = DocumentTextChangeWindow::Capture(*document, change.position, change.length,
                    FlagSet(change.modificationType, ModificationFlags::BeforeInsert),
                    [&](auto position) { return document->CountUTF16(0, position); });
            if (FlagSet(change.modificationType, ModificationFlags::InsertText | ModificationFlags::DeleteText)) {
                result = before.Resolve(*document, change.position, change.length,
                    FlagSet(change.modificationType, ModificationFlags::InsertText));
                ++changes;
            }
        }
        void NotifyModifyAttempt(Document *, void *) override {}
        void NotifySavePoint(Document *, void *, bool) override {}
        void NotifyDeleted(Document *, void *) noexcept override {}
        void NotifyStyleNeeded(Document *, void *, Sci::Position) override {}
        void NotifyErrorOccurred(Document *, void *, Status) override {}
        void NotifyGroupCompleted(Document *, void *) noexcept override {}
        void NotifyTransactionAborted(Document *, void *) noexcept override {}
    };
    struct Fixture { int codePage; std::string source; Sci::Position position, removed; std::string inserted; TS_TEXTCHANGE expected; LONG editEnd; };
    for (const auto &fixture : std::array{
        Fixture{932, "\x81", 1, 0, "@", {0, 1, 1}, 1},
        Fixture{932, "\x81 @", 1, 1, "", {0, 3, 1}, 0},
        Fixture{932, "\x81\x40", 1, 0, " ", {0, 1, 3}, 2},
        Fixture{932, std::string("\x81 ") + std::string(129, '\x81'), 1, 1, "", {0, 67, 65}, 0},
        Fixture{CpUtf8, "\xe1\x80", 2, 0, "\xa0", {0, 2, 1}, 1},
        Fixture{CpUtf8, "\xe1 \x80\xa0", 1, 1, "", {0, 4, 1}, 0},
        Fixture{CpUtf8, "\xe1\x80\xa0", 1, 0, " ", {0, 1, 4}, 2},
        Fixture{CpUtf8, "\xe1\x80\xa0", 1, 1, "", {0, 1, 2}, 1},
        Fixture{CpUtf8, "abc", 1, 0, "\xc3\xa9", {1, 1, 2}, 2},
        Fixture{CpUtf8, "A\xf0\x9f\x98\x80" "B", 1, 4, "", {1, 3, 1}, 1},
        Fixture{0, "\x81", 1, 0, "@", {1, 1, 2}, 2}}) {
        Document document(DocumentOption::Default);
        document.SetDBCSCodePage(fixture.codePage);
        document.InsertString(0, fixture.source);
        const auto decode = [&](std::string_view bytes) {
            std::wstring text(CountDocumentUnits(fixture.codePage, bytes), L'\0');
            require(WriteDocumentUtf16(fixture.codePage, bytes, text.data()));
            return text;
        };
        const auto oldText = decode(fixture.source);
        Observer observer;
        document.AddWatcher(&observer, nullptr);
        if (fixture.removed) document.DeleteChars(fixture.position, fixture.removed);
        else document.InsertString(fixture.position, fixture.inserted);
        document.RemoveWatcher(&observer, nullptr);
        std::string raw(static_cast<size_t>(document.Length()), '\0');
        document.GetCharRange(raw.data(), 0, document.Length());
        require(raw == fixture.source.substr(0, static_cast<size_t>(fixture.position)) + fixture.inserted +
            fixture.source.substr(static_cast<size_t>(fixture.position + fixture.removed)));
        const auto &actual = observer.result;
        require(observer.changes == 1 && actual.valid && actual.change.acpStart == fixture.expected.acpStart &&
            actual.change.acpOldEnd == fixture.expected.acpOldEnd && actual.change.acpNewEnd == fixture.expected.acpNewEnd &&
            actual.editEnd == fixture.editEnd);
        const auto newText = decode(raw);
        require(document.CountUTF16(0, document.Length()) == static_cast<Sci::Position>(newText.size()));
        require(oldText.substr(0, actual.change.acpStart) +
            newText.substr(actual.change.acpStart, actual.change.acpNewEnd - actual.change.acpStart) +
            oldText.substr(actual.change.acpOldEnd) == newText);
        require(actual.editEnd == document.CountUTF16(0, fixture.position + static_cast<Sci::Position>(fixture.inserted.size())));
    }
    return checks;
}

size_t CheckUtf16EndIndex() {
    using namespace Scintilla;
    using namespace Scintilla::Internal;
    size_t checks = 0;
    const auto require = [&](bool valid) {
        if (!valid) throw std::runtime_error("The maintained UTF-16 end index must match document contents.");
        ++checks;
    };
    struct Fixture { std::string_view bytes; Sci::Position units; };
    for (const auto fixture : std::array{
        Fixture{"", 0}, Fixture{"a", 1}, Fixture{"one\rtwo\n", 8},
        Fixture{"\xe4\xb8\xad\xf0\x9f\x98\x80" "e\xcc\x81\r\n\xd7\x91", 8},
        Fixture{"\x80", 1}, Fixture{"\xef\xbf\xbf" "a", 2}, Fixture{"\xef\xbf\xbf\na", 3},
        Fixture{"\xef\xb7\x90" "a", 2}, Fixture{"\xf0\x9f\xbf\xbf" "a", 3}}) {
        Document document(DocumentOption::Default);
        document.SetDBCSCodePage(CpUtf8);
        document.AllocateLineCharacterIndex(LineCharacterIndexType::Utf16);
        document.InsertString(0, fixture.bytes);
        std::string raw(fixture.bytes.size(), '\0');
        document.GetCharRange(raw.data(), 0, document.Length());
        require(raw == fixture.bytes);
        document.DeleteUndoHistory();
        const auto checkLength = [&](Sci::Position expected) {
            require(document.IndexLineStart(document.LinesTotal(), LineCharacterIndexType::Utf16) == expected);
            require(document.CountUTF16(0, document.Length()) == expected);
            Sci::Position previous = 0;
            for (Sci::Line line = 0; line <= document.LinesTotal(); ++line) {
                const auto indexed = document.IndexLineStart(line, LineCharacterIndexType::Utf16);
                require(indexed >= previous && indexed == document.CountUTF16(0, document.LineStart(line)));
                previous = indexed;
            }
        };
        checkLength(fixture.units);
        document.InsertString(document.Length(), "\xf0\x9f\x98\x80");
        checkLength(fixture.units + 2);
        document.Undo();
        checkLength(fixture.units);
        document.Redo();
        checkLength(fixture.units + 2);
        document.DeleteChars(document.Length() - 4, 4);
        checkLength(fixture.units);
        document.ReleaseLineCharacterIndex(LineCharacterIndexType::Utf16);
    }
    return checks + CheckTextStoreAdjacentBoundaries();
}

size_t CheckPreparedReplacementDecorations() {
    using namespace Scintilla;
    using namespace Scintilla::Internal;
    size_t checks = 0;
    const auto require = [&](bool condition) {
        if (!condition) throw std::runtime_error("Prepared replacement decoration regression.");
        ++checks;
    };
    const auto text = [](Document &document) {
        std::string result(static_cast<size_t>(document.Length()), '\0');
        document.GetCharRange(result.data(), 0, document.Length());
        return result;
    };
    const auto checkRuns = [&](Document &document) {
        document.decorations->SetCurrentIndicator(8);
        if (document.Length()) {
            document.decorations->FillRange(document.Length() - 1, 1, 1);
            require(document.decorations->ValueAt(8, document.Length() - 1) == 1);
        }
        for (const auto *decoration : document.decorations->View()) {
            require(decoration->Length() == document.Length());
            // The paint loop must progress even across unmarked runs and EOLs.
            for (Sci::Position position = 0; position < document.Length();) {
                const auto end = decoration->EndRun(position);
                require(end > position && end <= document.Length());
                position = end;
            }
        }
    };
    const std::array<std::string_view, 4> contents{"", "a", "b", "cat Cat scatter cat\rsecond line\rthird"};
    for (const auto before : contents) {
        for (const auto after : contents) {
            Document document(DocumentOption::Default);
            document.InsertString(0, before);
            document.SetSavePoint();
            checkRuns(document);
            Document candidate(DocumentOption::Default);
            candidate.SetUndoCollection(false);
            require(candidate.AddData(after.data(), static_cast<Sci_Position>(after.size())) == static_cast<int>(Status::Ok));
            checkRuns(candidate);
            document.PrepareWholeDocumentReplacement(candidate);
            document.ReplaceWithPreparedDocument(candidate);
            require(text(document) == after);
            checkRuns(document);
            if (!before.empty() || !after.empty()) {
                document.Undo();
                require(text(document) == before);
                checkRuns(document);
                document.Redo();
                require(text(document) == after);
                checkRuns(document);
            }
            // Also materialize a decoration after an empty replacement.
            document.InsertString(document.Length(), "!");
            checkRuns(document);
        }
    }
    return checks;
}

size_t CheckDocumentSearchBounds() {
    using namespace Scintilla;
    using namespace Scintilla::Internal;
    using namespace std::literals;
    constexpr auto text = "abcabcd\0c"sv;
    constexpr std::array queries{"ab"sv, "bc"sv, "cd"sv, "c"sv, "abcd"sv,
        "BC"sv, "c\0"sv, "d\0"sv, "\0c"sv, "\0"sv, "abcabcd\0c?"sv};
    size_t checks = 0;
    auto require = [&](bool condition, const std::string &message) {
        if (!condition) throw std::runtime_error(message);
        ++checks;
    };
    auto lower = [](std::string_view value) {
        std::string result(value);
        for (auto &ch : result) if (ch >= 'A' && ch <= 'Z') ch = static_cast<char>(ch + ('a' - 'A'));
        return result;
    };

    for (const int codePage : {0, CpUtf8}) {
        for (size_t gap = 0; gap <= text.size(); ++gap) {
            Document document(DocumentOption::Default);
            document.SetDBCSCodePage(codePage);
            if (codePage == CpUtf8) document.SetCaseFolder(std::make_unique<CaseFolderUnicode>());
            else document.SetCaseFolder(std::make_unique<CaseFolderTable>());
            document.InsertString(0, text);
            document.InsertString(static_cast<Sci::Position>(gap), "!");
            document.DeleteChars(static_cast<Sci::Position>(gap), 1);
            require(document.GapPosition() == static_cast<Sci::Position>(gap), "Search fixture places the buffer gap");
            for (size_t start = 0; start <= text.size(); ++start) {
                for (size_t end = start; end <= text.size(); ++end) {
                    for (const auto query : queries) {
                        for (const bool backward : {false, true}) {
                            for (const bool ignoreCase : {false, true}) {
                                // A bounded standard-library view is independent of Scintilla's
                                // split buffer, candidate scan and out-of-document CharAt behavior.
                                const auto range = text.substr(start, end - start);
                                const auto haystack = ignoreCase ? lower(range) : std::string(range);
                                const auto needle = ignoreCase ? lower(query) : std::string(query);
                                const auto found = backward ? haystack.rfind(needle) : haystack.find(needle);
                                const auto expected = found == std::string::npos ? Sci::Position{-1} :
                                    static_cast<Sci::Position>(start + found);
                                auto length = static_cast<Sci::Position>(query.size());
                                const auto actual = document.FindText(
                                    static_cast<Sci::Position>(backward ? end : start),
                                    static_cast<Sci::Position>(backward ? start : end), query.data(),
                                    ignoreCase ? FindOption::None : FindOption::MatchCase, &length);
                                require(actual == expected && (actual < 0 || length == static_cast<Sci::Position>(query.size())),
                                    "Search bounds: range=" + std::to_string(start) + ":" + std::to_string(end) +
                                    " gap=" + std::to_string(gap) + " backward=" + std::to_string(backward) +
                                    " ignoreCase=" + std::to_string(ignoreCase) + " queryBytes=" + std::to_string(query.size()) +
                                    " expected=" + std::to_string(expected) + " actual=" + std::to_string(actual));
                            }
                        }
                    }
                }
            }
        }
    }
    {
        Document document(DocumentOption::Default);
        document.SetDBCSCodePage(CpUtf8);
        document.InsertString(0, "\xf0\x9f\x98\x80" "ab");
        Sci::Position length = 2;
        require(document.FindText(1, 0, "ab", FindOption::MatchCase, &length) < 0,
            "Reverse endpoints aligned to the same scalar leave no candidates.");
    }
    // Both directions must advance past cheap mismatches even for long
    // patterns, while a comparison crossing a slice stays eligible.
    for (const auto flags : {FindOption::None, FindOption::MatchCase, FindOption::WholeWord}) {
        for (const bool previous : {false, true}) {
            CaseFolderUnicode folder;
            Document document(DocumentOption::Default);
            document.SetDBCSCodePage(CpUtf8);
            document.SetCaseFolder(std::make_unique<CaseFolderUnicode>());
            const std::string sliceText = std::string(32765, ' ') + " Stra\xc3\x9f" "e " + std::string(32765, ' ');
            document.InsertString(0, sliceText);
            const Sci::Position origin = previous ? document.Length() : 0;
            for (const std::string &query : {std::string("Stra\xc3\x9f" "e"), std::string("STRASSE"), std::string(32768, 'y')}) {
                auto expectedLength = static_cast<Sci::Position>(query.size());
                const auto expected = document.FindText(origin, previous ? 0 : document.Length(), query.data(), flags, &expectedLength);
                const LiteralPattern prepared(query, flags, folder);
                Sci::Position cursor = origin;
                int calls = 0;
                for (;;) {
                    Sci::Position length = 0;
                    const auto [found, next] = document.FindLiteralSlice(cursor, origin, prepared, length, folder, previous);
                    require(++calls <= 4, "Long, unrelated literals must not degenerate into pattern-sized allocations per few bytes.");
                    if (found >= 0 || next == (previous ? 0 : document.Length())) {
                        require(found == expected && (found < 0 || length == expectedLength), "Directional slices match Scintilla across a byte boundary.");
                        break;
                    }
                    require(previous ? next < cursor : next > cursor, "A search slice must advance.");
                    cursor = next;
                }
            }
        }
    }
    {
        CaseFolderUnicode folder;
        Document document(DocumentOption::Default);
        document.SetDBCSCodePage(CpUtf8);
        document.InsertString(0, std::string(262144, 'a'));
        for (const int tail : {8, 9, 128}) {
            const LiteralPattern repeated("aaaaaaaab" + std::string(tail, 'a'), FindOption::MatchCase, folder);
            Sci::Position missLength = 0;
            const auto [hit, next] = document.FindLiteralSlice(0, 0, repeated, missLength, folder, false);
            require(hit < 0 && next == 32768, "A short repeat must not hide the first different byte as a filter.");
        }
        for (const auto prefix : {65535, 65536}) {
            for (const auto flags : {FindOption::None, FindOption::WholeWord, FindOption::WholeWord | FindOption::MatchCase}) {
                const LiteralPattern pattern(std::string(prefix, 'a') + (flags == FindOption::None ? "B" : "a"), flags, folder);
                for (const bool previous : {false, true}) {
                    const Sci::Position start = previous ? 131072 : 1;
                    Sci::Position length = 0;
                    const auto [hit, next] = document.FindLiteralSlice(start, previous ? document.Length() : 0, pattern, length, folder, previous);
                    require(hit < 0 && (previous ? start - next : next - start) == 32768,
                        "A long repeated prefix or non-word-start must not exhaust each slice at one candidate.");
                }
            }
        }
    }
    {
        CaseFolderUnicode folder;
        Document document(DocumentOption::Default);
        document.SetDBCSCodePage(CpUtf8);
        document.InsertString(0, "\xc3\xa9" + std::string(32766, 'a'));
        LiteralPattern pattern(std::string(10000, 'a') + "b", FindOption::None, folder);
        for (const bool previous : {false, true}) {
            const auto origin = previous ? document.Length() : 0;
            Sci::Position length = 0;
            const auto [hit, next] = document.FindLiteralSlice(origin, origin, pattern, length, folder, previous);
            require(hit < 0 && next == (previous ? 0 : document.Length()),
                "An initial Unicode character must not disable filtering on the following ASCII run.");
        }
    }
    {
        // ASCII tail rejection must stop at a variable-width Unicode fold.
        CaseFolderUnicode folder;
        Document document(DocumentOption::Default);
        document.SetDBCSCodePage(CpUtf8);
        document.InsertString(0, std::string(64, 'a') + "\xc3\x9f" + std::string(64, 'a'));
        LiteralPattern pattern(std::string(16, 'a') + "SS", FindOption::None, folder);
        for (bool previous : {false, true}) {
            const auto origin = previous ? document.Length() : 0;
            Sci::Position length = 0;
            const auto hit = document.FindLiteralSlice(origin, origin, pattern, length, folder, previous);
            require(hit.first == 48 && length == 18, "ASCII fast rejection skipped a Unicode match.");
        }
    }
    // Exhaust all forward, reversed and collapsed endpoints around
    // adjacent hits. Compare with individual Scintilla notifications.
    for (const auto inserted : {0, 1, 4}) {
        Selection expected;
        for (int a = 0; a <= 20; ++a) {
            for (int b = 0; b <= 20; ++b) {
                SelectionRange range(SelectionPosition(a, a % 3), SelectionPosition(b, b % 4));
                range.caret.SetTrailingEdge(true);
                range.anchor.SetTrailingEdge(true);
                expected.AddSelectionWithoutTrim(range);
            }
        }
        expected.selType = Selection::SelTypes::rectangle;
        expected.Rectangular() = SelectionRange(20, 3);
        auto actual = expected;
        // Replace All maps thin corners like ordinary rectangle corners.
        // Normal typing retains these corners and only moves row carets.
        actual.selType = Selection::SelTypes::thin;
        ReplacementSelection mapping(actual);
        Sci::Position shift = 0;
        for (const auto start : {0, 2, 4, 8, 12, 14, 16}) {
            mapping.Replace(start, 2, inserted);
            expected.MovePositions(false, start + shift, 2);
            if (inserted) expected.MovePositions(true, start + shift, inserted);
            shift += inserted - 2;
        }
        mapping.Finish();
        for (size_t i = 0; i < actual.Count(); ++i) {
            const auto &a = actual.Range(i);
            const auto &b = expected.Range(i);
            require(a == b && a.caret.TrailingEdge() == b.caret.TrailingEdge() &&
                a.anchor.TrailingEdge() == b.anchor.TrailingEdge(), "Ordered selection projection changed a range or visual affinity.");
        }
        require(actual.Rectangular() == expected.Rectangular() && actual.Rectangular().caret.Position() == 20 + shift,
            "A thin rectangle must move with its rows.");
    }
    for (const uint32_t count : {4096U, 4097U, 16384U, 16385U}) {
        ReplacementBounds bounds;
        for (uint32_t i = 0; i < count; ++i) {
            const uint32_t offset = i * 32768;
            bounds.Add({offset, offset + 3, offset, offset + 3});
        }
        require(bounds.spans.size() == count && bounds.Payload() == count * 6,
            "Sparse history must not include untouched gaps at a match count boundary.");
    }
    {
        ReplacementBounds bounds;
        constexpr uint32_t count = 300 * 1024;
        for (uint32_t i = 0; i < count; ++i) {
            const uint32_t offset = i * 1024;
            bounds.Add({offset, offset + 3, offset, offset + 3});
        }
        require(bounds.Payload() == count * 6 && bounds.spans.size() == count,
            "A large sparse edit must not turn its tail into a whole-document undo record.");
    }
    {
        CaseFolderUnicode folder;
        std::string prefix;
        for (int i = 0; i < 32768; ++i) prefix += "ab";
        for (const auto suffix : {"cb", "bb"}) {
            Document document(DocumentOption::Default);
            document.SetDBCSCodePage(CpUtf8);
            const auto query = prefix + suffix;
            document.InsertString(0, prefix + prefix + prefix + query);
            const auto expected = document.Length() - static_cast<Sci::Position>(query.size());
            document.InsertString(expected + 17, "!"sv);
            document.DeleteChars(expected + 17, 1);
            for (const auto flags : {FindOption::None, FindOption::MatchCase}) {
                const LiteralPattern pattern(query, flags, folder);
                for (const bool previous : {false, true}) {
                    const Sci::Position start = previous ? 131072 : 0;
                    Sci::Position length = 0;
                    const auto [miss, next] = document.FindLiteralSlice(start, previous ? document.Length() : 0, pattern, length, folder, previous);
                    require(miss < 0 && (previous ? start - next : next - start) == 32768,
                        "Periodic near misses must not exhaust each slice at one candidate.");
                    const auto cursor = previous ? expected + 1 : expected - 1;
                    const auto result = document.FindLiteralSlice(cursor, previous ? document.Length() : 0, pattern, length, folder, previous);
                    require(result.first == expected && length == static_cast<Sci::Position>(query.size()),
                        "A periodic literal must still match across a physical gap.");
                }
            }
        }
    }
    {
        CaseFolderUnicode folder;
        const auto repeat = [](std::string_view unit, int count) {
            std::string text;
            while (count-- > 0) text += unit;
            return text;
        };
        const auto scan = [&](const std::string &text, const std::string &query, Sci::Position expected,
            Sci::Position width, FindOption flags) {
            Document document(DocumentOption::Default);
            document.SetDBCSCodePage(CpUtf8);
            document.InsertString(0, text);
            document.InsertString(32768, "!"sv);
            document.DeleteChars(32768, 1);
            for (const bool previous : {false, true}) {
                LiteralSearch search(query, flags, folder, previous);
                const auto origin = previous ? document.Length() : 0;
                const auto end = previous ? 0 : document.Length();
                auto cursor = origin;
                for (;;) {
                    Sci::Position length = 0;
                    const auto [found, next] = search.Next(document, cursor, origin, length, folder);
                    if (found >= 0 || next == end) {
                        require(found == expected && (found < 0 || length == width),
                            "A streamed literal must return the original source range in either direction.");
                        break;
                    }
                    const auto consumed = previous ? cursor - next : next - cursor;
                    require(consumed >= 32765 && consumed <= 32768,
                        "Near misses must consume a full block except for a split UTF-8 scalar.");
                    cursor = next;
                }
            }
        };
        for (const auto flags : {FindOption::None, FindOption::MatchCase}) {
            scan(std::string(262144, 'a'), repeat("aaaaaaab", 9) + "aaaaaaaa", -1, 0, flags);
            scan(std::string(262144, 'x'), repeat("ab", 65) + "xx", -1, 0, flags);
            scan(repeat("aaaaaaaaab", 26215), repeat("aaaaaaaaab", 6554) + "aaaaaaaaacaaaaaaaaab", -1, 0, flags);
            const auto prefix = repeat("ab", 32768);
            scan(prefix + prefix + prefix + prefix, prefix + "cb", -1, 0, flags);
            scan(prefix + prefix + "bb" + prefix, prefix + "bb", 65536, 65538, flags);
            const auto chinese = repeat("\xe4\xb8\xad", 32768);
            scan(chinese + chinese, chinese + "\xe6\x96\x87", -1, 0, flags);
            scan(chinese + chinese + "\xe6\x96\x87", chinese + "\xe6\x96\x87", 98304, 98307, flags);
        }
        // Exercise both the ASCII skip within a continuation and the KMP
        // suffix retained for a cross-slice (or case-expanding) match.
        for (const int start : {40000, 65530, 65536}) {
            const std::string padding(start, 'a');
            scan(padding + "Project Settings ENABLED" + padding, "project settings enabled", start, 24, FindOption::None);
            scan(padding + "aZ!" + padding, "az!", start, 3, FindOption::None);
            scan(padding + "a\xc3\x9f!" + padding, "ass!", start, 4, FindOption::None);
        }
        // The second ASCII block has no possible match end. Its tail
        // must survive the skip in either direction, including mixed case.
        const std::string ascii(65536, 'x'), tail(16, 'x');
        scan(ascii + "B", tail + "b", 65520, 17, FindOption::None);
        // Align the reverse block with the physical gap so it too is contiguous.
        scan(std::string(32767, 'y') + "B" + ascii, "b" + tail, 32767, 17, FindOption::None);
        scan(ascii + "UPPERCASEPATTERN", "uppercasepattern", 65536, 16, FindOption::None);
        scan("UPPERCASEPATTERN" + ascii, "uppercasepattern", 0, 16, FindOption::None);
        scan(std::string(32768, 'x') + "UPPERCASEPATTERN" + ascii,
            "uppercasepattern", 32768, 16, FindOption::None);
        const std::string sparseKey = "a123456789abcdef";
        scan(std::string(2000, 'x') + sparseKey + std::string(32768, 'x'), sparseKey, 2000, 16, FindOption::MatchCase);
        scan(std::string(32760, 'a') + " " + std::string(16, 'a') + " " + std::string(32768, 'x'),
            std::string(16, 'a'), 32761, 16, FindOption::MatchCase | FindOption::WholeWord);
        const std::string left(32767, 'x'), right(32767, 'y');
        const std::string sharpS = "\xc3\x9f";
        scan(left + "\r\n" + right, left + "\r\n" + right, 0, 65536, FindOption::None);
        scan(left + "\xf0\x9f", left + "!", -1, 0, FindOption::None);
        scan(left + "c", left + "b", -1, 0, FindOption::None);
        scan(left + "xxxxxZ", left + "Z", 5, 32768, FindOption::None);
        scan(left + "xxx", std::string(16, 'x'), -1, 0, FindOption::WholeWord);
        scan(left + sharpS + right, left + "SS" + right, 0, 65536, FindOption::None);
        for (const bool previous : {false, true}) {
            Document document(DocumentOption::Default);
            document.SetDBCSCodePage(CpUtf8);
            const std::string run(32766, 'x');
            document.InsertString(0, previous ? "!" + sharpS + run : run + sharpS + "!");
            LiteralSearch search(previous ? "!ss" + run : run + "ss!", FindOption::None, folder, previous);
            const auto origin = previous ? document.Length() : 0;
            Sci::Position length = 0;
            const auto [hit, next] = search.Next(document, origin, origin, length, folder);
            require(hit < 0 && next == (previous ? 1 : 32768), "Expected a partial match ending at a folded scalar.");
            const auto seek = previous ? next + 1 : next - 1;
            require(search.Next(document, seek, seek, length, folder).first < 0,
                "A seek inside a scalar must discard the prefix even when aligned to the old cursor.");
        }
        scan(left + sharpS + right, left + "s", -1, 0, FindOption::None);
        scan(left + sharpS + right, "s" + right, -1, 0, FindOption::None);
        scan(left + "\xef\xac\x83" + right, left + "FFI" + right, 0, 65537, FindOption::None);
        scan(left + "\xf0\x9f\x98\x80" + right, left + "\xf0\x9f\x98\x80" + right, 0, 65538, FindOption::None);
        scan(left + " a a a a a a a a a a", "a a a a a a a a a a", 32768, 19, FindOption::WholeWord);
    }
    {
        Document document(DocumentOption::Default);
        document.InsertString(0, std::string(65536, 'q'));
        document.Undo();
        Document empty(DocumentOption::Default);
        document.PrepareWholeDocumentReplacement(empty);
        require(document.UndoMemoryUsage() >= 65536 && document.UndoMemoryUsage(true) == 0 && empty.CanRedo(),
            "An empty replacement on an empty document must budget and retain the redo history.");
        empty.Redo();
        require(empty.Length() == 65536 && empty.CharAt(65535) == 'q', "Empty replacement lost the retained payload.");
    }
    for (const bool saveOnBranch : {false, true}) {
        Document document(DocumentOption::Default);
        document.SetDBCSCodePage(CpUtf8);
        document.InsertString(0, "cat!"sv);
        document.SetSavePoint();
        document.InsertString(4, std::string(4 * 1024 * 1024, 'q'));
        if (saveOnBranch) document.SetSavePoint();
        document.Undo();
        require(document.CanRedo() && document.UndoMemoryUsage(true) < 128,
            "The replacement memory estimate must exclude the discarded redo branch.");
        document.SetReadOnly(true);
        document.SetReadLease(true);
        InlineEdits plan;
        plan.replacement = "dog";
        plan.edits = {{0, "cat"}};
        require(document.PrepareInlineEdits(plan, [] {}) && plan.history && plan.history->MemoryUsage() < 128,
            "A branch edit must not clone the large redo payload.");
        document.PublishInlineEdits(plan);
        document.SetReadLease(false);
        document.SetReadOnly(false);
        require(!document.CanRedo() && !document.IsSavePoint() && document.CharAt(0) == 'd',
            "A successful branch edit must detach a save point on the abandoned branch.");
        document.Undo();
        require(document.IsSavePoint() == !saveOnBranch && document.Length() == 4 && document.CharAt(0) == 'c',
            "Undo must restore only a retained save point.");
        document.Undo();
        require(document.Length() == 0, "Branch preparation lost the preceding history.");
        document.Redo();
        document.Redo();
        require(document.Length() == 4 && document.CharAt(0) == 'd', "Redo must replay just the new branch.");
    }
    // Simulate failure both at the history tip and while replacing a redo branch.
    for (bool branch : {false, true}) {
        struct Fault final : DocWatcher {
            int remaining = 3;
            bool aborted = false;
            char observed[8]{};
            void NotifyModified(Document *document, DocModification change, void *) override {
                if (FlagSet(change.modificationType, ModificationFlags::DeleteText | ModificationFlags::InsertText)) {
                    document->GetCharRange(observed, 0, std::min<Sci::Position>(8, document->Length()));
                    if (--remaining == 0) throw std::bad_alloc();
                }
            }
            void NotifyTransactionAborted(Document *document, void *) noexcept override {
                aborted = true;
                document->GetCharRange(observed, 0, 8);
            }
            void NotifyModifyAttempt(Document *, void *) override {}
            void NotifySavePoint(Document *, void *, bool) override {}
            void NotifyDeleted(Document *, void *) noexcept override {}
            void NotifyStyleNeeded(Document *, void *, Sci::Position) override {}
            void NotifyErrorOccurred(Document *, void *, Scintilla::Status) override {}
            void NotifyGroupCompleted(Document *, void *) noexcept override {}
        } watcher;
        Document document(DocumentOption::Default);
        document.SetDBCSCodePage(CpUtf8);
        document.InsertString(0, "cat\rcat!"sv);
        document.SetSavePoint();
        document.TentativeStart();
        document.InsertString(8, std::string(1024, 'q'));
        document.TentativeUndo();
        if (branch) {
            document.InsertString(8, "z"sv);
            document.Undo();
        }
        document.AllocateLineCharacterIndex(LineCharacterIndexType::Utf16);
        document.DecorationSetCurrentIndicator(8);
        document.DecorationFillRange(0, 5, 3);
        const auto originalUndo = document.UndoCurrent();
        document.AddWatcher(&watcher, nullptr);
        document.SetReadOnly(true);
        document.SetReadLease(true);
        InlineEdits plan;
        plan.replacement = "foxes";
        plan.edits = {{0, "cat"}, {6, "cat"}};
        require(document.PrepareInlineEdits(plan, [] {}), "Two simple edits should be incremental.");
        bool failed = false;
        try { document.PublishInlineEdits(plan); }
        catch (const std::bad_alloc &) { failed = true; }
        document.RemoveWatcher(&watcher, nullptr);
        document.SetReadLease(false);
        document.SetReadOnly(false);
        std::string restored(document.Length(), '\0');
        document.GetCharRange(restored.data(), 0, document.Length());
        require(failed && watcher.aborted && std::string_view(watcher.observed, 8) == restored && restored == "cat\rcat!" && document.LineStart(1) == 4 &&
            document.UndoCurrent() == originalUndo && document.IsSavePoint() && document.CanRedo() == branch &&
            document.decorations->ValueAt(8, 0) == 5 && document.decorations->End(8, 0) == 3,
            "Failed sparse publication changed text, decoration, line, save point or history.");
        if (branch) {
            document.Redo();
            require(document.Length() == 9 && document.CharAt(8) == 'z', "Rollback lost the redo tail.");
        } else {
            document.Undo();
            document.Redo();
            require(document.Length() == 8 && document.CharAt(0) == 'c' && document.CharAt(7) == '!',
                "Rollback must restore the active scrap cursor after abandoned tentative input.");
        }
    }
    for (const auto replacement : {"foxes"sv, "x"sv}) {
        Document document(DocumentOption::Default);
        document.SetDBCSCodePage(CpUtf8);
        document.InsertString(0, "cat!"sv);
        document.DecorationSetCurrentIndicator(8);
        document.DecorationFillRange(3, 5, 1);
        document.SetReadOnly(true);
        document.SetReadLease(true);
        InlineEdits plan;
        plan.replacement = replacement;
        plan.edits = {{0, "cat"}};
        require(document.PrepareInlineEdits(plan, [] {}), "Simple indicator fixture should use inline edits.");
        document.PublishInlineEdits(plan);
        document.SetReadLease(false);
        document.SetReadOnly(false);
        const auto last = document.Length() - 1;
        require(document.CharAt(last) == '!' && document.decorations->ValueAt(8, last) == 5 &&
            document.decorations->End(8, last) == document.Length(), "A committed edit must shift the trailing indicator exactly once.");
    }
#ifdef _DEBUG
    {
        Document document(DocumentOption::StylesNone);
        document.SetDBCSCodePage(CpUtf8);
        document.InsertString(0, "cat"sv);
        document.SetStyleStorage(true);
        document.SetReadOnly(true);
        document.SetReadLease(true);
        InlineEdits plan;
        plan.replacement = "kitten";
        plan.edits = {{0, "cat"}};
        require(document.PrepareInlineEdits(plan, [] {}), "Optional styles allow inline growth.");
        FailStyleAllocationForTesting(2);
        document.PublishInlineEdits(plan);
        document.SetReadLease(false);
        document.SetReadOnly(false);
        require(document.Length() == 6 && document.CharAt(0) == 'k' && document.StyleStorageFailed() &&
            !document.HasStyleStorage(), "A failed optional style allocation must preserve the text edit.");
    }
#endif
    // Candidate limits constrain starts only: matches and whole-word checks
    // retain the complete document range, including across the buffer gap.
    for (const auto haystack : {"a\0b a\0b"sv, " prefix prefixX PREFIX "sv, "\xc3\x9f SS ss "sv, "\xe4\xb8\xad\xe6\x96\x87 x"sv}) {
        for (const auto query : {"a\0b"sv, "prefix"sv, "SS"sv, "\xc3\x9f"sv, "\xe4\xb8\xad\xe6\x96\x87"sv}) {
            Document document(DocumentOption::Default);
            document.SetDBCSCodePage(CpUtf8);
            document.SetCaseFolder(std::make_unique<CaseFolderUnicode>());
            document.InsertString(0, haystack);
            const auto gap = document.MovePositionOutsideChar(document.Length() / 2, 1, false);
            document.InsertString(gap, "!");
            document.DeleteChars(gap, 1);
            require(document.GapPosition() == gap, "Candidate-limit fixture places the buffer gap.");
            for (const auto flags : {FindOption::None, FindOption::MatchCase, FindOption::WholeWord}) {
                for (Sci::Position start = 0; start < document.Length(); start = document.NextPosition(start, 1)) {
                    auto expectedLength = static_cast<Sci::Position>(query.size());
                    const auto expected = document.FindText(start, document.Length(), query.data(), flags, &expectedLength);
                    for (auto end = start; end <= document.Length(); ++end) {
                        auto length = static_cast<Sci::Position>(query.size());
                        const auto actual = document.FindText(start, document.Length(), query.data(), flags, &length, end);
                        require(actual == (expected >= end ? -1 : expected) && (actual < 0 || length == expectedLength),
                            "Forward candidate limits preserve Unicode folding, NUL, whole words and crossing matches.");
                    }
                }
            }
        }
    }
    return checks;
}


size_t CheckCharacterIndexLifecycle() {
    using namespace Scintilla;
    using namespace Scintilla::Internal;
    size_t checks = 0;
    const auto require = [&](bool value, const char *message) {
        if (!value) throw std::runtime_error(message);
        ++checks;
    };
    const auto indexes = LineCharacterIndexType::Utf16 | LineCharacterIndexType::Utf32;
    for (const bool large : {false, true}) {
        for (const bool bornUtf8 : {false, true}) {
            CellBuffer buffer(false, large);
            buffer.SetUTF8Substance(bornUtf8);
            buffer.AllocateLineCharacterIndex(indexes);
            buffer.SetUTF8Substance(false);
            bool sequence = false;
            buffer.InsertString(0, "abc", 3, sequence);
            buffer.DeleteChars(1, 1, sequence);
            buffer.SetUTF8Substance(true);
            require(buffer.LineCharacterIndex() == indexes && buffer.Length() == 2 &&
                buffer.IndexLineStart(buffer.Lines(), LineCharacterIndexType::Utf16) == 2 &&
                buffer.IndexLineStart(buffer.Lines(), LineCharacterIndexType::Utf32) == 2,
                "A legacy-born request or temporary-codepage partial delete lost its UTF index.");
            buffer.ReleaseLineCharacterIndex(indexes);
            require(buffer.LineCharacterIndex() == LineCharacterIndexType::None,
                "A balanced legacy allocation/release retained an extra character-index reference.");
            buffer.ReleaseLineCharacterIndex(indexes);
            buffer.AllocateLineCharacterIndex(indexes);
            require(buffer.LineCharacterIndex() == indexes,
                "An unmatched release underflowed the next character-index allocation.");
        }
        CellBuffer lines(false, large);
        lines.SetUTF8Substance(true);
        bool sequence = false;
        const std::string raw = "a\xc2\x85" "b\n\xf0\x9f\x98\x80z";
        lines.InsertString(0, raw.data(), static_cast<Sci::Position>(raw.size()), sequence);
        lines.AllocateLineCharacterIndex(indexes);
        lines.AllocateLineCharacterIndex(indexes);
        for (int iteration = 0; iteration < 4; ++iteration) {
            lines.SetLineEndTypes(LineEndType::Unicode);
            require(lines.Lines() == 3 && lines.IndexLineStart(1, LineCharacterIndexType::Utf16) == 2 &&
                lines.IndexLineStart(3, LineCharacterIndexType::Utf16) == 7 &&
                lines.IndexLineStart(3, LineCharacterIndexType::Utf32) == 6,
                "A Unicode line-end reset changed valid UTF-16/UTF-32 widths.");
            lines.SetLineEndTypes(LineEndType::Default);
            require(lines.Lines() == 2 && lines.IndexLineStart(1, LineCharacterIndexType::Utf16) == 4 &&
                lines.IndexLineStart(2, LineCharacterIndexType::Utf16) == 7,
                "A default line-end reset left placeholder widths in the character index.");
        }
        lines.ReleaseLineCharacterIndex(indexes);
        require(lines.LineCharacterIndex() == indexes, "Line-end reset lost another consumer's index reference.");
        lines.ReleaseLineCharacterIndex(indexes);
        require(lines.LineCharacterIndex() == LineCharacterIndexType::None,
            "Line-end reset acquired phantom character-index references.");
    }
    return checks;
}


size_t CheckNativeArgumentState() {
    using namespace Scintilla;
    using namespace Scintilla::Internal;
    size_t checks = 0;
    const auto require = [&](bool value, const char *message) {
        if (!value) throw std::runtime_error(message);
        ++checks;
    };
    Document styled(DocumentOption::Default);
    styled.InsertString(0, "abcd");
    styled.StartStyling(1);
    require(!styled.SetStyleFor(-1, 3) && styled.GetEndStyled() == 1 && styled.StyleAt(1) == 0,
        "A negative uniform-style count changed styling position or bytes.");
    require(!styled.SetStyles(-1, "x") && styled.GetEndStyled() == 1 && styled.StyleAt(1) == 0,
        "A negative style-buffer count changed styling position or bytes.");
    require(!styled.SetStyles(1, nullptr) && styled.GetEndStyled() == 1 && styled.SetStyles(0, nullptr) && styled.GetEndStyled() == 1,
        "Style buffers must reject null positive counts and preserve empty-null no-ops.");
    styled.MarginSetText(0, "mark"); styled.MarginSetStyle(0, 5);
    styled.MarginSetStyles(0, nullptr);
    const auto margin = styled.MarginStyledText(0);
    require(margin.length == 4 && !margin.multipleStyles && margin.style == 5 && std::string_view(margin.text, 4) == "mark",
        "A null margin-style buffer changed text or converted its uniform style.");
    styled.AnnotationSetText(0, "anno"); styled.AnnotationSetStyle(0, 9);
    styled.AnnotationSetStyles(0, nullptr);
    const auto annotation = styled.AnnotationStyledText(0);
    require(annotation.length == 4 && !annotation.multipleStyles && annotation.style == 9 && std::string_view(annotation.text, 4) == "anno",
        "A null annotation-style buffer changed text or converted its uniform style.");
    const unsigned char styles[]{1, 2, 3, 4};
    styled.MarginSetStyles(0, styles); styled.MarginSetStyles(0, nullptr);
    const auto individual = styled.MarginStyledText(0);
    require(individual.multipleStyles && std::equal(std::begin(styles), std::end(styles), individual.styles),
        "A null style buffer changed an existing individual-style array.");
    UndoHistory history;
    history.ChangeLastUndoActionText(1, "x");
    require(history.Actions() == 0, "An empty undo history accepted text without an action.");
    history.PushUndoActionType(static_cast<int>(ActionType::insert), 0);
    history.ChangeLastUndoActionText(1, nullptr);
    require(history.Actions() == 1 && history.Length(0) == 0, "A missing undo-text buffer changed the pending action length.");
    history.ChangeLastUndoActionText(0, nullptr);
    require(history.Actions() == 1 && history.Length(0) == 0, "Empty-null undo text did not preserve its zero-length action.");
    history.ChangeLastUndoActionText(2, "a\0");
    require(history.Length(0) == 2 && history.Text(0) == std::string_view("a\0", 2), "Counted undo text lost its embedded NUL.");
    struct Insertion : DocWatcher {
        int kind;
        explicit Insertion(int kind_) : kind(kind_) {}
        void NotifyModified(Document *document, DocModification change, void *) override {
            if (!FlagSet(change.modificationType, ModificationFlags::InsertCheck)) return;
            if (kind == 0) document->ChangeInsertion("bad", -1);
            if (kind == 1) document->ChangeInsertion(nullptr, 1);
            if (kind == 2) document->ChangeInsertion(nullptr, 0);
            if (kind == 3) document->ChangeInsertion("X\0Y", 3);
        }
        void NotifyModifyAttempt(Document *, void *) override {}
        void NotifySavePoint(Document *, void *, bool) override {}
        void NotifyDeleted(Document *, void *) noexcept override {}
        void NotifyStyleNeeded(Document *, void *, Sci::Position) override {}
        void NotifyErrorOccurred(Document *, void *, Status) override {}
        void NotifyGroupCompleted(Document *, void *) noexcept override {}
        void NotifyTransactionAborted(Document *, void *) noexcept override {}
    };
    for (int kind = 0; kind != 4; ++kind) {
        Insertion insertion(kind); // Outlives the document even if an assertion throws.
        Document document(DocumentOption::Default);
        document.AddWatcher(&insertion, nullptr);
        const auto written = document.InsertString(0, "abc", 3);
        std::string text(static_cast<size_t>(document.Length()), '\0');
        document.GetCharRange(text.data(), 0, document.Length());
        const std::string expected = kind < 2 ? "abc" : kind == 2 ? "" : std::string("X\0Y", 3);
        require(text == expected && written == static_cast<Sci::Position>(expected.size()),
            "Insertion-check validation changed the original insert or lost valid empty/counting replacement semantics.");
        document.RemoveWatcher(&insertion, nullptr);
    }
    return checks;
}
