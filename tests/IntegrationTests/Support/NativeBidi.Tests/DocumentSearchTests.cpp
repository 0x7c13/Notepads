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
    // Compare the indexed prefix with the scalar walk for every byte in
    // a mixed tail, including a split scalar and a CRLF midpoint.
    for (const int suffix : {0, 4093, 4094}) { // Plus the two CRLF bytes.
        Document document(DocumentOption::Default);
        document.SetDBCSCodePage(CpUtf8);
        const auto prefix = std::string("a\r") + std::string(8192, 'x');
        const auto bytes = prefix + "\xf0\x9f\x98\x80\xe4\xb8\xad\x80" + std::string(suffix, 'z') + "\r\nb";
        document.InsertString(0, bytes);
        const auto at = static_cast<Sci::Position>(prefix.size());
        std::array<Sci::Position, 9> lengths{};
        for (size_t i = 0; i < lengths.size(); ++i)
            lengths[i] = document.CountUTF16(2, at + static_cast<Sci::Position>(i));
        document.AllocateLineCharacterIndex(LineCharacterIndexType::Utf16);
        const auto verify = [&] {
            for (size_t i = 0; i < lengths.size(); ++i)
                require(document.CountUTF16(2, at + static_cast<Sci::Position>(i)) == lengths[i]);
            require(document.CountUTF16(2, document.Length() - 2) == 8192 + 4 + suffix + 1);
            require(document.CountUTF16(3, at + 8) == 8191 + 4);
            const auto after = document.LineStart(2);
            constexpr std::array<int, 5> expected{0, 2, 4, 7, 8};
            for (int i = 0; i < 5; ++i) {
                const auto raw = document.GetRelativePositionUTF16(after, i - 4 - suffix - 2);
                require(raw == at + expected[i]);
                require(document.MovePositionOutsideChar(raw, 1, false) == at + (i == 1 ? 4 : expected[i]));
            }
        };
        verify();
        document.InsertString(at, "\xe4\xb8\xad");
        require(document.CountUTF16(2, at + 11) == 8192 + 5);
        document.Undo();
        verify();
        document.Redo();
        require(document.CountUTF16(2, at + 11) == 8192 + 5);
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
    // Sparse history preparation must poll in bounded batches. The callback
    // includes a system memory query in the app.
    {
        Document document(DocumentOption::Default);
        Document candidate(DocumentOption::Default);
        ReplacementBounds bounds;
        std::string before, after;
        for (uint32_t i = 0; i < 4096; ++i) {
            const auto start = i * 128;
            bounds.spans.push_back({start, start + 3, start, start + 3});
            before += "cat" + std::string(125, ' ');
            after += "dog" + std::string(125, ' ');
        }
        document.SetUndoCollection(false);
        document.InsertString(0, before);
        document.SetUndoCollection(true);
        candidate.SetUndoCollection(false);
        candidate.InsertString(0, after);
        int polls = 0;
        ReplacementBounds whole;
        whole.spans.push_back({0, 4096 * 128, 0, 4096 * 128});
        document.PrepareLeasedReplacement(candidate, [&] { ++polls; }, &whole);
        require(polls >= 16 && polls < 32);
        polls = 0;
        document.PrepareLeasedReplacement(candidate, [&] { ++polls; }, &bounds);
        require(polls >= 32 && polls < 128);
        document.ReplaceWithPreparedDocument(candidate);
        document.Undo();
        require(text(document) == before);
        document.Redo();
        require(text(document) == after);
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

    for (const auto options : {DocumentOption::Default, DocumentOption::StylesNone}) {
        Document document(options);
        document.InsertString(0, text);
        std::array<unsigned char, text.size()> styles{};
        if (options == DocumentOption::Default) {
            document.StartStyling(2);
            document.SetStyleFor(2, static_cast<char>(137));
            styles[2] = styles[3] = 137;
        }
        for (size_t gap = 0; gap <= text.size(); ++gap) {
            document.InsertString(static_cast<Sci::Position>(gap), "!");
            document.DeleteChars(static_cast<Sci::Position>(gap), 1);
            for (size_t first = 0; first <= text.size(); ++first) {
                const auto suffix = text.substr(first);
                auto *expected = styles.data() + first;
                require(document.MatchesTextAndStyle(first, suffix, expected), "Layout comparison handles both sides of a gap");
                if (suffix.empty()) continue;
                std::string different(suffix);
                different.back() ^= 1;
                require(!document.MatchesTextAndStyle(first, different, expected), "Detect text changes beyond NUL");
                styles.back() ^= 1;
                require(!document.MatchesTextAndStyle(first, suffix, expected), "Detect stale styles including disabled storage");
                styles.back() ^= 1;
            }
            require(document.GapPosition() == static_cast<Sci::Position>(gap), "Layout comparison never moves the text gap");
            if (gap > 0 && gap < text.size()) {
                require(!document.MatchesTextAndStyle(0, "xbcabcd\0c"sv, styles.data()), "Detect changes before the gap");
                // Requesting contiguous text moves only the text gap. Styles
                // still straddle the old position, including nonzero bytes.
                document.RangePointer(0, text.size());
                require(document.GapPosition() == 0 && document.MatchesTextAndStyle(0, text, styles.data()),
                    "Text and style gaps can be at different positions");
                styles[0] ^= 1;
                require(!document.MatchesTextAndStyle(0, text.substr(0, gap), styles.data()),
                    "Detect stale styles before a separate style gap on a partial line");
                styles[0] ^= 1;
                styles[gap] ^= 1;
                require(!document.MatchesTextAndStyle(0, text, styles.data()), "Detect a stale style immediately after the gap");
                styles[gap] ^= 1;
            }
        }
        require(!document.MatchesTextAndStyle(-1, text, styles.data()) &&
            !document.MatchesTextAndStyle(1, text, styles.data()) &&
            !document.MatchesTextAndStyle(document.Length() + 1, {}, styles.data()), "Reject ranges outside document storage");
    }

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
    // Reverse block probes may cut a scalar or cross the physical gap.
    // The candidate immediately before that block is still eligible.
    for (int suffix = 8189; suffix < 8205; ++suffix) {
        Document document(DocumentOption::Default);
        document.SetDBCSCodePage(CpUtf8);
        const std::string key = "\xf0\x9f\x98\x80" "cat";
        document.InsertString(0, "x" + key + std::string(suffix, 'x'));
        document.InsertString(3, "!");
        document.DeleteChars(3, 1);
        auto length = static_cast<Sci::Position>(key.size());
        require(document.FindText(document.Length(), 0, key.data(), FindOption::MatchCase, &length) == 1,
            "A reverse block probe must keep matches across its left edge.");
        require(document.FindText(document.Length(), 5, key.data(), FindOption::MatchCase, &length) < 0,
            "A reverse block probe must respect the lower search bound.");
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
    {
        CaseFolderUnicode folder;
        std::string query;
        for (int i = 0; i < 32768; ++i) query += "ab";
        Document document(DocumentOption::Default);
        document.SetDBCSCodePage(CpUtf8);
        document.InsertString(0, query + query);
        query[32766] = 'c';
        const LiteralPattern pattern(query, FindOption::MatchCase, folder);
        Sci::Position length{};
        const auto [hit, next] = document.FindLiteralSlice(0, 0, pattern, length, folder, false);
        require(hit < 0 && next == 32768, "A break inside the sample must not hide the periodic prefix.");
    }
    // Rotate the period and include a unit with its own repeated prefix.
    for (const auto &unit : { "a" + std::string(64, 'b'), std::string(64, 'a') + "b", std::string("abcdefghabcdefghX") }) {
        CaseFolderUnicode folder;
        std::string query;
        while (query.size() < 66560) query += unit;
        Document document(DocumentOption::Default);
        document.SetDBCSCodePage(CpUtf8);
        document.InsertString(0, query + query + query + query);
        query[query.size() - 2] = 'c';
        for (const auto flags : {FindOption::None, FindOption::MatchCase}) {
            const LiteralPattern pattern(query, flags, folder);
            for (const bool previous : {false, true}) {
                const auto origin = previous ? document.Length() : 0;
                auto cursor = origin;
                while (cursor != (previous ? 0 : document.Length())) {
                    Sci::Position length = 0;
                    const auto [hit, next] = document.FindLiteralSlice(cursor, origin, pattern, length, folder, previous);
                    const auto left = previous ? cursor : document.Length() - cursor;
                    require(hit < 0 && (previous ? cursor - next : next - cursor) == std::min<Sci::Position>(32768, left),
                        "A periodic miss must advance one full position-based slice.");
                    cursor = next;
                }
            }
        }
    }
    // An upward drag can place a higher bidi island between two ranges
    // that collapse to the same position during a cross-line replacement.
    for (const bool adjacent : {false, true}) {
        Selection selection;
        selection.selType = Selection::SelTypes::rectangle;
        const SelectionRange right(SelectionPosition(8));
        const SelectionRange left(SelectionPosition(2));
        selection.SetSelection(adjacent ? right : left);
        selection.AddSelectionWithoutTrim(adjacent ? left : right);
        selection.AddSelectionWithoutTrim(left);
        selection.RangeMain().caret.SetTrailingEdge(true);
        selection.AddSelectionWithoutTrim(SelectionRange(SelectionPosition(adjacent ? 0 : 2, 1)));
        selection.SetMain(2);
        selection.CoalesceRectangularRanges();
        require(selection.Count() == 3 && selection.Main() == (adjacent ? 1 : 0) &&
            selection.RangeMain() == left && selection.RangeMain().caret.TrailingEdge() &&
            selection.Range(2).caret.VirtualSpace() == 1,
            "Merge repeated physical carets without losing virtual columns, order or main affinity.");
    }
    // A single non-empty selection must not change which empty carets
    // coalesce. Repeated non-empty ranges keep their own main index.
    for (const bool shuffled : {false, true}) {
        std::vector<SelectionRange> input;
        for (int i = 0; i < 128; ++i) {
            const int at = shuffled ? (i * 13) % 128 : i;
            const SelectionRange range(at, at + (at == 13));
            input.push_back(range);
            input.push_back(range);
        }
        for (const size_t index : {size_t{1}, size_t{3}, size_t{27}, size_t{255}}) {
            Selection selection;
            selection.SetRanges(input);
            selection.SetMain(index);
            selection.RangeMain().caret.SetTrailingEdge(true);
            selection.RemoveDuplicates();
            const auto pair = index / 2;
            const size_t main = pair + (pair >= (shuffled ? 1U : 13U) ? 1U : 0U);
            require(selection.Count() == 129 && selection.Main() == main &&
                selection.RangeMain() == input[index] && selection.RangeMain().caret.TrailingEdge(),
                "Mixed selections retain order, main identity and visual affinity.");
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
        require(actual.Count() == expected.Count() && actual.Main() == expected.Main(), "Preserve every row and the main selection.");
        for (size_t i = 0; i < actual.Count(); ++i) {
            const auto &a = actual.Range(i);
            const auto &b = expected.Range(i);
            require(a == b && a.caret.TrailingEdge() == b.caret.TrailingEdge() &&
                a.anchor.TrailingEdge() == b.anchor.TrailingEdge(), "Ordered selection projection changed a range or visual affinity.");
        }
        require(actual.Rectangular() == expected.Rectangular() && actual.Rectangular().caret.Position() == 20 + shift,
            "A thin rectangle must move with its rows.");
    }
    // Multi-step history must match an eager per-range update even when
    // callbacks read, copy, or edit a row between two changes.
    for (const auto type : {Selection::SelTypes::rectangle, Selection::SelTypes::thin, Selection::SelTypes::stream}) {
        for (const bool reversed : {false, true}) {
            Selection eager;
            eager.selType = type;
            constexpr int rows = 513;
            for (int i = 0; i < rows; ++i) {
                const int p = 16 * (reversed ? rows - i - 1 : i);
                SelectionRange row(SelectionPosition(p + i % 7, i % 3), SelectionPosition(p + 3, i % 5));
                row.caret.SetTrailingEdge(i % 2 != 0);
                row.anchor.SetTrailingEdge(i % 3 != 0);
                if (i) eager.AddSelectionWithoutTrim(row);
                else eager.SetSelection(row);
            }
            eager.Rectangular() = SelectionRange(eager.Range(rows - 1).caret, eager.Range(0).anchor);
            eager.SetMain(314);
            Selection actual = eager;
            const auto same = [](const SelectionRange &a, const SelectionRange &b) {
                return a == b && a.caret.TrailingEdge() == b.caret.TrailingEdge() &&
                    a.anchor.TrailingEdge() == b.anchor.TrailingEdge();
            };
            auto compare = [&](const Selection &snapshot) {
                require(snapshot.Count() == eager.Count() && snapshot.Main() == eager.Main() &&
                    same(snapshot.RectangularCopy(), eager.RectangularCopy()), "History changed the selection shape.");
                for (size_t i = 0; i < eager.Count(); ++i)
                    require(same(snapshot.Range(i), eager.Range(i)), "History lost a row, virtual space or caret affinity.");
            };
            for (int step = 0; step < 1024; ++step) {
                const auto p = (step * 71) % 8100;
                const auto length = 1 + step % 11;
                const bool insert = step % 2 == 0;
                eager.MovePositions(insert, p, length);
                actual.MovePositions(insert, p, length, true);
                if (step % 113 == 0) compare(Selection(actual));
                if (step % 139 == 0) {
                    const auto index = (step + 17) % rows;
                    actual.Range(index).anchor.SetPosition(p);
                    eager.Range(index).anchor.SetPosition(p);
                }
                if (step == 512) {
                    actual.AddSelectionWithoutTrim(SelectionRange(23, 18));
                    eager.AddSelectionWithoutTrim(SelectionRange(23, 18));
                }
                require(actual.MainCaret() == eager.MainCaret() && actual.MainAnchor() == eager.MainAnchor(),
                    "A callback observed a stale main row.");
            }
            compare(actual);
            actual.MovePositions(false, 0, 8192);
            eager.MovePositions(false, 0, 8192);
            compare(actual);
        }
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
        ReplacementBounds bounds;
        constexpr uint32_t count = 400000;
        for (uint32_t i = 0; i < count; ++i) {
            const uint32_t offset = i * 350;
            bounds.Add({offset, offset + 250, offset, offset + 250});
        }
        require(bounds.spans.size() == count && bounds.Payload() == count * 500,
            "Charging unchanged gaps twice must not push a transferable tab over 256 MiB.");
        for (uint32_t i = count; i <= 500000; ++i) {
            const uint32_t offset = i * 350;
            bounds.Add({offset, offset + 250, offset, offset + 250});
        }
        bounds.LimitActions(999999);
        require(bounds.spans.size() == 499999 && bounds.spans.front().oldEnd == 250 &&
            bounds.spans.back().oldStart == 500000 * 350,
            "Account for retained undo actions without coalescing all the equally spaced gaps.");
    }
    {
        ReplacementBounds bounds;
        for (uint32_t i = 0; i < 5; ++i) {
            const uint32_t offset = i * 67533;
            bounds.Add({offset, offset + 65533, offset, offset + 65533});
        }
        bounds.LimitActions(9);
        require(bounds.spans.size() == 5, "Combining distant multi-block actions does not save transfer headers.");
    }
    {
        ReplacementBounds dense, sparse;
        for (uint32_t i = 0; i < 1000; ++i) {
            dense.Add({i * 256, i * 256 + 250, i * 6, i * 6});
            const uint32_t offset = i * 901 - (i % 2) * 200;
            sparse.Add({offset, offset + 1, offset - i, offset - i});
        }
        require(dense.spans.size() == 3 && dense.Payload() < 262000,
            "A long run of deletions repays the extra insert header.");
        sparse.LimitActions(999);
        require(sparse.spans.size() == 998 && sparse.Payload() == 4600,
            "Free one action by coalescing three deletes, not every pair in the document.");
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
            Sci::Position width, FindOption flags, Sci::Position gap = 32768) {
            Document document(DocumentOption::Default);
            document.SetDBCSCodePage(CpUtf8);
            document.InsertString(0, text);
            document.InsertString(gap, "!"sv);
            document.DeleteChars(gap, 1);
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
        // Reverse short searches keep the inclusive start at the left of
        // each block, even when a scalar or the needle straddles the gap.
        for (const int gap : {32767, 32768, 32769}) {
            const auto fill = std::string(32768, 'x');
            scan(fill + "cat" + std::string(32765, 'x'), "cat", 32768, 3, FindOption::MatchCase, gap);
            scan(fill + "\xe4\xb8\xad" + fill, "\xe4\xb8\xad", 32768, 3, FindOption::MatchCase, gap);
            scan(fill + fill, "cat", -1, 0, FindOption::MatchCase, gap);
            scan(fill + fill, "xyz", -1, 0, FindOption::MatchCase, gap);
            scan(fill + "z" + std::string(32767, 'x'), "xxz", 32766, 3, FindOption::MatchCase, gap);
            // The eighth candidate in the second reverse slice ends in
            // the first slice. Probe through the original search limit.
            scan(fill + std::string(6, 'x') + "z" + std::string(32761, 'x'),
                std::string(14, 'x') + "z", 32760, 15, FindOption::MatchCase, gap);
        }
        // A search from inside the document may end exactly at the
        // caret. The adjacent match to its right must remain excluded.
        {
            const auto key = std::string(14, 'x') + "z";
            Document document(DocumentOption::Default);
            document.SetDBCSCodePage(CpUtf8);
            document.InsertString(0, std::string(32768, 'x') + key + key);
            for (const int origin : {32782, 32783}) {
                LiteralSearch search(key, FindOption::MatchCase, folder, true);
                Sci::Position length = 0;
                const auto [hit, next] = search.Next(document, origin, origin, length, folder);
                require(origin == 32782 ? (hit < 0 && next == 14) : (hit == 32768 && length == 15),
                    "Reverse probes must respect the original caret and include the last valid start.");
            }
        }
        for (const int distance : {63, 64, 65}) {
            std::string key(32, 'b');
            key.back() = 'z';
            scan(std::string(32768, 'x') + key + std::string(distance, 'x'), key, 32768, 32, FindOption::MatchCase);
        }
        // Reverse exact search can skip a block with no rare byte, but
        // must keep the partial match that extends into the next block.
        for (const int marker : {0, 7, 31}) {
            std::string key(32, 'a');
            key[marker] = 'b';
            for (int before = 1; before < 32; ++before) {
                std::string haystack(3 * 32768, 'a');
                const int start = 32768 - before;
                haystack.replace(start, key.size(), key);
                scan(haystack, key, start, key.size(), FindOption::MatchCase);
                haystack.assign(3 * 32768, 'x');
                // No incoming partial match. For an interior probe the
                // suffix after the missing byte must still seed the next block.
                haystack.replace(start, key.size(), key);
                scan(haystack, key, start, key.size(), FindOption::MatchCase);
                haystack.assign(3 * 32768, 'x');
                haystack.replace(start + 32768, key.size(), key);
                scan(haystack, key, start + 32768, key.size(), FindOption::MatchCase);
            }
        }
        // Reusing a matcher after a hit must discard prefix state, even
        // for adjacent matches with long self-overlapping prefixes.
        for (const auto flags : {FindOption::MatchCase, FindOption::None}) {
            const std::string key(32, 'a');
            const std::string haystack = key + key + std::string(131072, 'x') + key + key;
            Document document(DocumentOption::Default);
            document.SetDBCSCodePage(CpUtf8);
            document.InsertString(0, haystack);
            for (const bool previous : {false, true}) {
                LiteralSearch search(key, flags, folder, previous);
                const auto origin = previous ? document.Length() : 0;
                auto cursor = origin;
                int hits = 0;
                while (previous ? cursor > 0 : cursor < document.Length()) {
                    Sci::Position length = 0;
                    const auto [found, next] = search.Next(document, cursor, origin, length, folder);
                    if (found < 0) {
                        require(previous ? next < cursor : next > cursor, "A miss must advance the stream.");
                        cursor = next;
                    } else {
                        const auto expected = hits * 32 + (hits >= 2 ? 131072 : 0);
                        require(length == 32 && found == (previous ? origin - expected - 32 : expected),
                            "Adjacent matches must survive a seek across many skipped blocks.");
                        cursor = previous ? found : found + length;
                        ++hits;
                    }
                }
                require(hits == 4, "Both directions must enumerate every non-overlapping match.");
            }
        }
        // Exercise every alignment on both sides of the physical gap
        // and the forward/reverse 32 KiB slice boundary. The first source
        // scalar can expand into two folded bytes right after a skipped run.
        for (int start = 32736; start < 32800; ++start) {
            const std::string before(start, 'x'), after(65536 - start - 3, 'x');
            scan(before + "CaT" + after, "cat", start, 3, FindOption::None);
            scan(before + "\xc3\x9f" "A" + after, "ssa", start, 3, FindOption::None);
            scan(before + "[a]" + after, "[A]", start, 3, FindOption::None);
            scan(before + "{a}" + after, "[A]", -1, 0, FindOption::None);
            scan(before + "\xe2\x84\xaa" + after, "k", start, 3, FindOption::None);
        }
        // An unaligned gap inside a slice must bound the bulk loads, even
        // when it splits a UTF-8 scalar that expands during case folding.
        for (const int gap : {16385, 32751}) {
            for (const int offset : {-33, -31, -1, 0, 1, 31, 33}) {
                const int start = gap + offset;
                const std::string before(start, 'x'), after(65536 - start - 3, 'x');
                scan(before + "CaT" + after, "cat", start, 3, FindOption::None, gap);
                scan(before + "\xc3\x9f" "A" + after, "ssa", start, 3, FindOption::None, gap);
            }
        }
        scan(std::string(65536, 'x'), "cat", -1, 0, FindOption::None);
        scan("CAT" + std::string(65533, 'x'), "cat", 0, 3, FindOption::None);
        scan(std::string(65533, 'x') + "CaT", "cat", 65533, 3, FindOption::None);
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
        // U+212A folds from three UTF-8 bytes to one. The reported interval
        // must still cover the source, including a scalar split by the gap.
        const auto kelvin = left + "\xe2\x84\xaa" + right;
        scan(kelvin, left + "k" + right, 0, 65537, FindOption::None);
        Document split(DocumentOption::Default);
        split.SetDBCSCodePage(CpUtf8);
        split.InsertString(0, kelvin);
        LiteralPattern folded("k", FindOption::None, folder);
        for (const auto gap : {32768, 32769}) {
            split.InsertString(gap, "!"sv);
            split.DeleteChars(gap, 1);
            for (const bool previous : {false, true}) {
                require(split.GapPosition() == gap, "Split the three-byte scalar at each interior byte boundary");
                const auto origin = previous ? split.Length() : 0;
                Sci::Position length = 0;
                auto hit = split.FindLiteralSlice(origin, origin, folded, length, folder, previous);
                if (hit.first < 0) hit = split.FindLiteralSlice(hit.second, origin, folded, length, folder, previous);
                require(hit.first == 32767 && length == 3, "Both slice directions preserve a folded scalar's original byte width.");
            }
        }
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
    // The two document ends would form a second match if a wrap kept the
    // partial prefix from the first pass. Only the match across the caret is real.
    for (const std::string query : {"abcd", "abcdefghijklmnop"}) {
        CaseFolderUnicode folder;
        Document document(DocumentOption::Default);
        document.SetDBCSCodePage(CpUtf8);
        const auto half = query.size() / 2;
        document.InsertString(0, query.substr(half) + "|" + query + "|" + query.substr(0, half));
        const auto start = static_cast<Sci::Position>(half + 1);
        const auto caret = start + static_cast<Sci::Position>(half);
        for (const bool previous : {false, true}) {
            LiteralSearch search(query, FindOption::None, folder, previous);
            Sci::Position length = 0;
            const auto [hit, next] = search.Next(document, caret, caret, length, folder);
            require(hit < 0 && next == (previous ? 0 : document.Length()),
                "The first pass must stop at the boundary without crossing the caret.");
            const auto boundary = previous ? document.Length() : 0;
            const auto wrapped = search.Next(document, boundary, boundary, length, folder);
            require(wrapped.first == start && length == static_cast<Sci::Position>(query.size()),
                "Wrapping must discard the partial prefix and find the match spanning the caret.");
        }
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
    {
        Document document(DocumentOption::StylesNone);
        document.SetDBCSCodePage(CpUtf8);
        document.AllocateLineCharacterIndex(LineCharacterIndexType::Utf16 | LineCharacterIndexType::Utf32);
        document.InsertString(0, "a\r\nx" + std::string(4095, 'a') + "\xc3\xa9Z");
        document.SetSavePoint();
        const auto verify = [&](bool deleted) {
            const int units = deleted ? 4099 : 4101;
            require(document.LinesTotal() == 2 &&
                document.IndexLineStart(1, LineCharacterIndexType::Utf16) == (deleted ? 2 : 3) &&
                document.IndexLineStart(2, LineCharacterIndexType::Utf16) == units &&
                document.IndexLineStart(2, LineCharacterIndexType::Utf32) == units &&
                document.CountUTF16(0, document.Length()) == units,
                "Deleting LF and the next scalar must debit the two affected lines separately.");
        };
        document.DeleteChars(2, 2);
        verify(true);
        document.Undo();
        verify(false);
        document.Redo();
        verify(true);
    }
    {
        Document document(DocumentOption::StylesNone);
        document.SetDBCSCodePage(CpUtf8);
        document.AllocateLineCharacterIndex(LineCharacterIndexType::Utf16 | LineCharacterIndexType::Utf32);
        const std::string row = std::string(124, 'a') + "\xf0\x9f\x98\x80\r";
        constexpr int rows = 2048;
        std::string joinedFixture;
        for (int i = 0; i < rows; ++i) joinedFixture += row;
        document.InsertString(0, joinedFixture);
        document.SetSavePoint();
        document.BeginUndoAction();
        for (int i = 1; i <= rows; ++i) document.DeleteChars(i * 128, 1);
        document.EndUndoAction();
        const auto joined = [&] {
            require(document.LinesTotal() == 1 &&
                document.IndexLineStart(1, LineCharacterIndexType::Utf16) == rows * 126 &&
                document.IndexLineStart(1, LineCharacterIndexType::Utf32) == rows * 125,
                "Joining many lines must preserve both index widths.");
        };
        joined();
        document.Undo();
        require(document.LinesTotal() == rows + 1 && document.IsSavePoint(), "Split replay lost the save point.");
        for (int i = 0; i <= rows; ++i)
            require(document.IndexLineStart(i, LineCharacterIndexType::Utf16) == i * 127 &&
                document.IndexLineStart(i, LineCharacterIndexType::Utf32) == i * 126,
                "A split near the end of a long line must restore every interior boundary.");
        document.Redo();
        joined();
    }
    for (const auto index : {LineCharacterIndexType::Utf16, LineCharacterIndexType::Utf32,
            LineCharacterIndexType::Utf16 | LineCharacterIndexType::Utf32}) {
        Document document(DocumentOption::StylesNone);
        document.SetDBCSCodePage(CpUtf8);
        document.AllocateLineCharacterIndex(index);
        document.InsertString(0, "abcXYZ\r\nend");
        std::string rows;
        for (int i = 0; i < 300; ++i) rows += "0123456789abcdef\r\n";
        document.InsertString(3, rows);
        const auto verify = [&] {
            require(document.LinesTotal() == 302, "Interior ASCII insertion lost a batch of lines.");
            for (Sci::Line i = 0; i <= document.LinesTotal(); ++i) {
                for (const auto type : {LineCharacterIndexType::Utf16, LineCharacterIndexType::Utf32}) {
                    if (FlagSet(index, type))
                        require(document.IndexLineStart(i, type) == document.LineStart(i),
                            "ASCII insertion must shift each active index and its sentinel.");
                }
            }
        };
        verify();
        document.Undo();
        require(document.LinesTotal() == 2 && document.LineStart(1) == 8, "Undo the interior ASCII insertion.");
        document.Redo();
        verify();
    }
    // Large middle deletion with a longer surviving prefix. End inside
    // CRLF, so its LF must retain a boundary after both undo and redo.
    {
        Document document(DocumentOption::StylesNone);
        document.SetDBCSCodePage(CpUtf8);
        document.AllocateLineCharacterIndex(LineCharacterIndexType::Utf16 | LineCharacterIndexType::Utf32);
        const auto prefix = std::string(8192, 'a') + "\xf0\x9f\x98\x80";
        const auto removed = std::string("\r\n") + std::string(4096, 'b') + "\n\xc3\xa9\r";
        document.InsertString(0, prefix + removed + "\nz");
        const auto verify = [&] {
            require(document.LinesTotal() == 2 && document.LineStart(1) == 8197 &&
                document.IndexLineStart(1, LineCharacterIndexType::Utf16) == 8195 &&
                document.IndexLineStart(1, LineCharacterIndexType::Utf32) == 8194,
                "Large deletion ending before LF lost the retained line boundary.");
        };
        document.DeleteChars(static_cast<Sci::Position>(prefix.size()), static_cast<Sci::Position>(removed.size()));
        verify();
        document.Undo();
        require(document.LinesTotal() == 4, "Undo restores the embedded line breaks.");
        document.Redo();
        verify();
    }
    for (const auto &middle : {std::string("x"), std::string("x\ny"), std::string(4096, 'x') + "\ny"}) {
        Document document(DocumentOption::StylesNone);
        document.SetDBCSCodePage(CpUtf8);
        document.AllocateLineCharacterIndex(LineCharacterIndexType::Utf16 | LineCharacterIndexType::Utf32);
        document.InsertString(0, "a\r" + middle + "\n" + std::string(4096, 'b'));
        const auto verifyJoined = [&] {
            require(document.LinesTotal() == 2 && document.LineStart(1) == 3 &&
                document.IndexLineStart(1, LineCharacterIndexType::Utf16) == 3 &&
                document.IndexLineStart(1, LineCharacterIndexType::Utf32) == 3 &&
                document.CountUTF16(document.LineStart(1), document.Length()) == 4096,
                "Joining CR and LF by deletion must move the indexed line start past both bytes.");
        };
        document.DeleteChars(2, static_cast<Sci::Position>(middle.size()));
        verifyJoined();
        document.Undo();
        require(document.IndexLineStart(1, LineCharacterIndexType::Utf16) == 2, "Undo separates CR and LF.");
        document.Redo();
        verifyJoined();
    }
    for (const auto ending : {"\r"sv, "\r\n"sv, "\n"sv}) {
        Document document(DocumentOption::StylesNone);
        document.SetDBCSCodePage(CpUtf8);
        document.AllocateLineCharacterIndex(LineCharacterIndexType::Utf16);
        const auto indexedText = std::string(4096, 'a') + "\xf0\x9f\x98\x80" + std::string(65536, 'b') + std::string(ending) + "z";
        document.InsertString(0, indexedText);
        document.SetSavePoint();
        const auto verify = [&](Sci::Position units) {
            require(document.LinesTotal() == 2 &&
                document.IndexLineStart(1, LineCharacterIndexType::Utf16) == units - 1 &&
                document.IndexLineStart(2, LineCharacterIndexType::Utf16) == units &&
                document.CountUTF16(0, document.Length()) == units,
                "Indexed suffix edits must preserve line starts and surrogate widths.");
        };
        const auto total = static_cast<Sci::Position>(indexedText.size()) - 2;
        verify(total);
        document.DeleteChars(4100, 65536);
        verify(total - 65536);
        document.Undo();
        verify(total);
        document.Redo();
        verify(total - 65536);
        document.DeleteChars(4096, 4 + static_cast<Sci::Position>(ending.size()));
        require(document.LinesTotal() == 1 && document.IndexLineStart(1, LineCharacterIndexType::Utf16) == 4097 &&
            document.CountUTF16(0, 4097) == 4097, "Deleting across a line ending must still recalculate the index.");
        document.Undo();
        verify(total - 65536);
    }
    {
        struct SavedSelections final : ViewState {
            int lastIndex = -1;
            void TruncateUndo(int index) noexcept override { lastIndex = index; }
        };
        Document document(DocumentOption::Default);
        document.InsertString(0, "cat");
        auto first = std::make_shared<SavedSelections>();
        auto second = std::make_shared<SavedSelections>();
        document.SetViewState(first.get(), first);
        document.SetViewState(second.get(), second);
        document.SetReadLease(true);
        document.DeleteUndoHistory();
        require(document.CanUndo() && first->lastIndex == -1 && second->lastIndex == -1,
            "A read lease preserves both text and selection history.");
        document.SetReadLease(false);
        document.DeleteUndoHistory();
        require(!document.CanUndo() && first->lastIndex == 0 && second->lastIndex == 0,
            "Clearing undo history must discard saved selections from every attached view.");
    }
    for (const auto options : {DocumentOption::Default, DocumentOption::StylesNone, DocumentOption::TextLarge}) {
        Document source(options);
        Document candidate(options);
        candidate.SetUndoCollection(false);
        constexpr auto indexType = LineCharacterIndexType::Utf16;
        source.AllocateLineCharacterIndex(indexType);
        candidate.AllocateLineCharacterIndex(indexType);
        std::string original = "cat\r\n";
        for (int i = 0; i < 300; ++i)
            original += "\xe4\xb8\xad\xf0\x9f\x98\x80\r";
        source.InsertString(0, original);
        // Leave gaps and deferred steps partway through both line tables.
        source.InsertString(5, "z\r");
        source.InsertString(5, "!");
        original.insert(5, "!z\r");
        source.DeleteUndoHistory();
        candidate.Allocate(source.Length() + 1);
        require(!source.AllocateIndexedReplacement(candidate), "Only a leased source can lend its indexes.");
        source.AllocateLineCharacterIndex(LineCharacterIndexType::Utf32);
        source.SetReadLease(true);
        require(!source.AllocateIndexedReplacement(candidate), "Additional indexes require the general streaming path.");
        source.SetReadLease(false);
        source.ReleaseLineCharacterIndex(LineCharacterIndexType::Utf32);
        source.SetReadLease(true);
        auto *output = source.AllocateIndexedReplacement(candidate);
        require(output != nullptr, "An indexed candidate must support a mixed UTF-8 source.");
        source.GetCharRange(output, 0, source.Length());
        std::memcpy(output, "dog", 3);
        require(candidate.LinesTotal() == source.LinesTotal(), "Cloned line count.");
        for (Sci::Line row = 0; row <= source.LinesTotal(); ++row) {
            require(candidate.LineStart(row) == source.LineStart(row) &&
                candidate.IndexLineStart(row, indexType) == source.IndexLineStart(row, indexType),
                "Cloned byte and UTF-16 boundaries include the sentinel.");
        }
        ReplacementBounds bounds;
        bounds.Add({0, 3, 0, 3});
        source.PrepareLeasedReplacement(candidate, [] {}, &bounds);
        source.ReplaceWithPreparedDocument(candidate);
        source.SetReadLease(false);
        source.Undo();
        std::string restored(original.size(), '\0');
        source.GetCharRange(restored.data(), 0, source.Length());
        require(restored == original, "Indexed publication preserves undo bytes.");
        source.Redo();
        source.InsertString(0, "\r");
        require(source.CharAt(1) == 'd' && source.LinesTotal() == candidate.LinesTotal() + 1 &&
            source.IndexLineStart(source.LinesTotal(), indexType) == 9 + 300 * 4,
            "Redo and new edits update the independent cloned indexes.");
    }
    for (const bool packed : {true, false}) {
        Document document(DocumentOption::StylesNone);
        document.SetDBCSCodePage(CpUtf8);
        constexpr int bytes = 1024 * 1024;
        document.Allocate(bytes + (packed ? 1 : 32));
        document.InsertString(0, "cat" + std::string(bytes - 3, 'x'));
        document.SetSavePoint();
        document.SetReadOnly(true);
        document.SetReadLease(true);
        InlineEdits plan;
        plan.replacement = "horse";
        plan.edits = {{0, "cat"}};
        const auto capacity = document.TextCapacity();
        require(document.PrepareInlineEdits(plan, [] {}) == !packed,
            "A growing edit must leave the inline path when it would reallocate a large buffer.");
        if (!packed) {
            document.PublishInlineEdits(plan);
            require(document.Length() == bytes + 2, "Reserved growth must remain incremental.");
        }
        require(document.TextCapacity() == capacity, "No UI buffer reallocation.");
        document.SetReadLease(false);
        document.SetReadOnly(false);
        if (!packed) document.Undo();
        require(document.IsSavePoint() && document.Length() == bytes && document.CharAt(0) == 'c',
            "Rejected and undone growth leave the source intact.");
    }
    {
        Document document(DocumentOption::StylesNone);
        constexpr int bytes = 1024 * 1024;
        document.SetDBCSCodePage(CpUtf8);
        document.Allocate(bytes + 256 * 1024);
        document.InsertString(0, "cat" + std::string(bytes - 3, 'x'));
        document.SetStyleStorage(true);
        const auto capacity = document.TextCapacity();
        require(document.HasStyleStorage() && capacity == bytes + 128 * 1024,
            "Re-enabled optional syntax must retain a bounded growth reserve.");
        document.SetSavePoint();
        for (int i = 1; i <= 2; ++i) {
            document.SetReadOnly(true);
            document.SetReadLease(true);
            InlineEdits plan;
            plan.capacityLimit = document.TextCapacity();
            plan.edits = {{0, "cat"}};
            plan.replacement = "cat" + std::string(16, 'y');
            require(document.PrepareInlineEdits(plan, [] {}), "Repeated styled growth must stay incremental.");
            document.PublishInlineEdits(plan);
            document.SetReadLease(false);
            document.SetReadOnly(false);
            require(document.Length() == bytes + 16 * i && document.TextCapacity() == capacity &&
                document.HasStyleStorage(), "Repeated growth must not reallocate or drop syntax.");
        }
        document.Undo();
        document.Undo();
        require(document.IsSavePoint() && document.Length() == bytes, "Styled edits must undo independently.");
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
    {
        Document document(DocumentOption::Default);
        document.SetDBCSCodePage(CpUtf8);
        document.ChangeHistorySet(true);
        document.InsertString(0, "cat!"sv);
        document.DeleteUndoHistory();
        const auto marker = document.EditionAt(3);
        document.SetReadOnly(true);
        document.SetReadLease(true);
        InlineEdits plan;
        plan.edits = {{0, "cat"}};
        plan.replacement = "dog";
        require(marker != 0 && !document.PrepareInlineEdits(plan, [] {}),
            "Inline publication cannot represent change history.");
        Document replacement(DocumentOption::Default);
        replacement.InsertString(0, "dog!"sv);
        bool rejected = false;
        try { document.PrepareLeasedReplacement(replacement, [] {}); }
        catch (const Failure &) { rejected = true; }
        document.SetReadLease(false);
        document.SetReadOnly(false);
        document.InsertString(4, "?"sv);
        require(rejected && document.CharAt(0) == 'c' && document.EditionAt(3) == marker && document.EditionAt(4) != 0,
            "Refusing unsupported batch edits must retain old markers and keep change tracking active.");
    }
    // A nested host callback can stop a journal, detach views and attach a
    // replacement while an outer notification is still walking the same list.
    for (bool incremental : {false, true}) {
        struct Peer final : DocWatcher {
            Peer *earlier{}, *later{}, *added{};
            bool fail{};
            int aborted{}, errors{};
            void NotifyModified(Document *, DocModification change, void *) override {
                if (fail && FlagSet(change.modificationType, ModificationFlags::DeleteText))
                    throw std::bad_alloc();
            }
            void NotifyTransactionAborted(Document *document, void *) noexcept override {
                ++aborted;
                if (earlier) document->SetErrorStatus(0);
            }
            void NotifyErrorOccurred(Document *document, void *, Scintilla::Status) override {
                ++errors;
                if (!earlier) return;
                document->RemoveWatcher(earlier, nullptr);
                document->RemoveWatcher(this, nullptr);
                document->RemoveWatcher(later, nullptr);
                document->AddWatcher(added, nullptr, true);
                document->AddWatcher(later, nullptr);
            }
            void NotifyModifyAttempt(Document *, void *) override {}
            void NotifySavePoint(Document *, void *, bool) override {}
            void NotifyDeleted(Document *, void *) noexcept override {}
            void NotifyStyleNeeded(Document *, void *, Sci::Position) override {}
            void NotifyGroupCompleted(Document *, void *) noexcept override {}
        } journal, first, second, detached, fault, added;
        Document document(DocumentOption::Default), candidate(DocumentOption::Default);
        document.SetDBCSCodePage(CpUtf8);
        document.InsertString(0, "cat"sv);
        candidate.InsertString(0, "dog"sv);
        first.earlier = &journal;
        first.later = &detached;
        first.added = &added;
        fault.fail = true;
        for (auto *peer : {&first, &second, &detached, &fault}) document.AddWatcher(peer, nullptr);
        document.AddWatcher(&journal, nullptr, true);
        document.SetReadLease(true);
        bool failed = false;
        try {
            if (incremental) {
                InlineEdits plan;
                plan.replacement = "dog";
                plan.edits = {{0, "cat"}};
                require(document.PrepareInlineEdits(plan, [] {}), "Prepare incremental rollback.");
                document.PublishInlineEdits(plan, &first);
            } else {
                document.PrepareLeasedReplacement(candidate, [] {});
                document.ReplaceWithPreparedDocument(candidate, nullptr, &first);
            }
        } catch (const std::bad_alloc &) { failed = true; }
        document.SetReadLease(false);
        require(failed && document.Length() == 3 && document.CharAt(0) == 'c' &&
            journal.aborted == 1 && first.aborted == 1 && second.aborted == 1 && fault.aborted == 1 &&
            added.aborted == 0 && detached.aborted == 0, "Rollback must reach each remaining original watcher once.");
        require(journal.errors == 1 && first.errors == 1 && second.errors == 1 && fault.errors == 1 &&
            added.errors == 0 && detached.errors == 0, "The nested callback must retain its own iteration bounds.");
        document.SetErrorStatus(0);
        require(journal.errors == 1 && first.errors == 1 && second.errors == 2 && fault.errors == 2 &&
            added.errors == 1 && detached.errors == 1, "New registrations must join subsequent notifications.");
    }
    // Simulate failure both at the history tip and while replacing a redo branch.
    for (bool branch : {false, true}) {
        struct Fault final : DocWatcher {
            int remaining = 3;
            bool aborted = false;
            char observed[8]{};
            Sci::Position abortedLength = -1;
            void NotifyModified(Document *document, DocModification change, void *) override {
                if (FlagSet(change.modificationType, ModificationFlags::DeleteText | ModificationFlags::InsertText)) {
                    document->GetCharRange(observed, 0, std::min<Sci::Position>(8, document->Length()));
                    if (--remaining == 0) throw std::bad_alloc();
                }
            }
            void NotifyTransactionAborted(Document *document, void *) noexcept override {
                aborted = true;
                abortedLength = document->Length();
                document->GetCharRange(observed, 0, std::min<Sci::Position>(8, abortedLength));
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
        document.AllocateLineCharacterIndex(LineCharacterIndexType::Utf16 | LineCharacterIndexType::Utf32);
        document.DecorationSetCurrentIndicator(8);
        document.DecorationFillRange(0, 5, 3);
        const auto originalUndo = document.UndoCurrent();
        document.StartStyling(0);
        document.SetStyles(8, "12345678");
        document.StartStyling(3);
        document.AddWatcher(&watcher, nullptr);
        document.SetReadOnly(true);
        document.SetReadLease(true);
        InlineEdits plan;
        plan.replacement = "\xf0\x9f\x98\x80";
        plan.edits = {{0, "cat"}, {5, "cat"}};
        require(document.PrepareInlineEdits(plan, [] {}), "Two simple edits should be incremental.");
        bool failed = false;
        try { document.PublishInlineEdits(plan); }
        catch (const std::bad_alloc &) { failed = true; }
        document.RemoveWatcher(&watcher, nullptr);
        document.SetReadLease(false);
        document.SetReadOnly(false);
        std::string restored(document.Length(), '\0');
        document.GetCharRange(restored.data(), 0, document.Length());
        require(failed && watcher.aborted && watcher.abortedLength == 8 && std::string_view(watcher.observed, 8) == restored &&
            restored == "cat\rcat!" && document.LineStart(1) == 4 && document.CountUTF16(0, document.Length()) == 8 &&
            document.UndoCurrent() == originalUndo && document.IsSavePoint() && document.CanRedo() == branch &&
            document.decorations->ValueAt(8, 0) == 5 && document.decorations->End(8, 0) == 3,
            "Failed sparse publication changed text, decoration, line, save point or history.");
        for (int i = 0; i < 8; ++i)
            require(document.StyleAt(i) == '1' + i, "Rollback must preserve each deleted and untouched byte's style.");
        require(document.GetEndStyled() == 3, "Rollback must restore the manual styling cursor.");
        document.SetStyleFor(1, 9);
        require(document.StyleAt(0) == '1' && document.StyleAt(3) == 9, "Continue styling at the original position.");
        for (const auto index : {LineCharacterIndexType::Utf16, LineCharacterIndexType::Utf32})
            require(document.IndexLineStart(1, index) == 4 && document.IndexLineStart(2, index) == 8,
                "Rollback must restore both the interior character boundary and the end sentinel.");
        if (branch) {
            document.Redo();
            require(document.Length() == 9 && document.CharAt(8) == 'z', "Rollback lost the redo tail.");
            document.Undo();

            // A detached view has saved state but no watcher to receive group completion.
            struct Detached final : ViewState {
                int truncatedAt = -1;
                void TruncateUndo(int index) noexcept override { truncatedAt = index; }
            };
            auto detached = std::make_shared<Detached>();
            document.SetViewState(detached.get(), detached);
            Document candidate(DocumentOption::Default);
            candidate.InsertString(0, "a\r"sv);
            document.PrepareWholeDocumentReplacement(candidate);
            watcher.remaining = 2;
            document.AddWatcher(&watcher, nullptr);
            failed = false;
            try { document.ReplaceWithPreparedDocument(candidate); }
            catch (const std::bad_alloc &) { failed = true; }
            document.RemoveWatcher(&watcher, nullptr);
            require(failed && document.CanRedo() && detached->truncatedAt == -1,
                "A failed whole replacement must retain detached views' redo history.");
            document.ReplaceWithPreparedDocument(candidate);
            require(originalUndo > 0 && detached->truncatedAt == originalUndo && !document.CanRedo(),
                "A successful whole replacement must discard detached selections past the fork.");
            document.Undo();
            document.Redo();
            require(document.Length() == 2 && document.CharAt(1) == '\r', "The new branch must replay independently.");
        } else {
            document.Undo();
            document.Redo();
            require(document.Length() == 8 && document.CharAt(0) == 'c' && document.CharAt(7) == '!',
                "Rollback must restore the active scrap cursor after abandoned tentative input.");
        }
    }
    {
        Document document(DocumentOption::Default);
        document.SetDBCSCodePage(CpUtf8);
        const std::string cat = "\xe7\x8c\xab";
        const std::string replacement = "\xf0\x9f\x98\x80x";
        const auto rows = [](const std::string &word) { return word + "!\r\n" + word + "?\rZ"; };
        document.InsertString(0, rows(cat));
        document.DeleteUndoHistory();
        document.AllocateLineCharacterIndex(LineCharacterIndexType::Utf16 | LineCharacterIndexType::Utf32);
        document.DecorationSetCurrentIndicator(8);
        document.DecorationFillRange(3, 5, 1);
        document.DecorationFillRange(9, 7, 1);
        const auto verify = [&](bool changed) {
            std::string actual(static_cast<size_t>(document.Length()), '\0');
            document.GetCharRange(actual.data(), 0, document.Length());
            require(actual == rows(changed ? replacement : cat) && document.LinesTotal() == 3 &&
                document.LineStart(1) == (changed ? 8 : 6) && document.LineStart(2) == (changed ? 15 : 11),
                "A grouped edit must use successive byte offsets and preserve CRLF and CR boundaries.");
            const auto utf16 = LineCharacterIndexType::Utf16, utf32 = LineCharacterIndexType::Utf32;
            require(document.IndexLineStart(1, utf16) == (changed ? 6 : 4) &&
                document.IndexLineStart(2, utf16) == (changed ? 11 : 7) &&
                document.IndexLineStart(3, utf16) == (changed ? 12 : 8) &&
                document.IndexLineStart(1, utf32) == (changed ? 5 : 4) &&
                document.IndexLineStart(2, utf32) == (changed ? 9 : 7) &&
                document.IndexLineStart(3, utf32) == (changed ? 10 : 8),
                "Grouped edits must maintain both character indexes through undo and redo.");
            require(document.decorations->ValueAt(8, changed ? 5 : 3) == 5 &&
                document.decorations->ValueAt(8, changed ? 13 : 9) == 7,
                "Both the intervening and trailing indicators must follow their text.");
        };
        document.SetReadOnly(true);
        document.SetReadLease(true);
        InlineEdits plan;
        plan.replacement = replacement;
        plan.edits = {{0, cat}, {8, cat}};
        require(document.PrepareInlineEdits(plan, [] {}), "Both scalar-aligned edits should publish inline.");
        document.PublishInlineEdits(plan);
        document.SetReadLease(false);
        document.SetReadOnly(false);
        verify(true);
        document.Undo();
        verify(false);
        document.Redo();
        verify(true);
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
#ifdef NOTEPADS_NATIVE_BIDI_TESTS
    {
        Document document(DocumentOption::StylesNone);
        document.SetDBCSCodePage(CpUtf8);
        constexpr auto utf16 = LineCharacterIndexType::Utf16;
        constexpr auto utf32 = LineCharacterIndexType::Utf32;
        document.AllocateLineCharacterIndex(utf16 | utf32);
        document.InsertString(0, "AB"sv);
        document.DeleteUndoHistory();
        document.SetSavePoint();
        std::string payload = "\r";
        for (int i = 0; i < 4096; ++i) payload += "中😀";
        // The last line spans the gap. No scratch allocation may fail after publication.
        FailStyleAllocationForTesting(4);
        document.InsertString(1, payload);
        const auto valid = [&] {
            return document.LinesTotal() == 2 && document.IndexLineStart(1, utf16) == 2 &&
                document.IndexLineStart(2, utf16) == 3 + 4096 * 3 &&
                document.IndexLineStart(2, utf32) == 3 + 4096 * 2 && document.CharAt(document.Length() - 1) == 'B';
        };
        require(valid() && document.CanUndo(), "Multiline insertion must count both sides of the gap.");
        document.Undo();
        require(document.IsSavePoint() && document.Length() == 2 && document.IndexLineStart(1, utf16) == 2,
            "Undo must restore the original UTF-16 index.");
        document.Redo();
        FailStyleAllocationForTesting(0);
        require(valid(), "Redo must restore both character indexes without copying the line.");
    }
    for (size_t split = 1; split < 4; ++split) {
        Document document(DocumentOption::StylesNone);
        document.SetDBCSCodePage(CpUtf8);
        document.AllocateLineCharacterIndex(LineCharacterIndexType::Utf16 | LineCharacterIndexType::Utf32);
        constexpr auto scalar = "😀"sv;
        document.InsertString(0, scalar.substr(split));
        document.InsertString(0, scalar.substr(0, split));
        require(document.IndexLineStart(1, LineCharacterIndexType::Utf16) == 2 &&
            document.IndexLineStart(1, LineCharacterIndexType::Utf32) == 1,
            "A scalar split across the gap must count exactly once.");
    }
#endif
#if defined(_DEBUG) || defined(NOTEPADS_NATIVE_BIDI_TESTS)
    {
        Document document(DocumentOption::Default);
        document.InsertString(0, "A"sv);
        document.DeleteUndoHistory();
        document.SetSavePoint();
        document.InsertString(1, "B"sv);
        document.Undo();
        FailStyleAllocationForTesting(2);
        bool failed = false;
        try { document.InsertString(1, "X"sv); }
        catch (const std::bad_alloc &) { failed = true; }
        require(failed && !document.ModificationInProgress() && document.Length() == 1 &&
            document.CharAt(0) == 'A' && document.IsSavePoint() && !document.CanUndo() && document.CanRedo(),
            "An allocation failure must preserve the text, save point and redo branch.");
        document.Redo();
        require(document.Length() == 2 && document.CharAt(1) == 'B', "Redo must survive a failed insertion.");
    }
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
        // Joining CR and LF can change the preceding line. Compare the
        // indexed result of deleting many entire rows with a fresh buffer.
        for (const auto prefix : {"abc\r", "abc\r\n", "abc", "\xf0\x9f\x98\x80\r"}) {
            for (const auto suffix : {"\nend", "\rend", "end", ""}) {
                const std::string removed = "\n" + std::string(4096, '\r') + "Z";
                const std::string text = prefix + removed + suffix;
                const auto finalText = std::string(prefix) + suffix;
                CellBuffer edited(false, large), reference(false, large);
                bool sequence = false;
                for (auto buffer : {&edited, &reference}) {
                    buffer->SetUTF8Substance(true);
                    buffer->AllocateLineCharacterIndex(indexes);
                }
                edited.InsertString(0, text.data(), text.size(), sequence);
                edited.DeleteChars(std::string_view(prefix).size(), removed.size(), sequence);
                reference.InsertString(0, finalText.data(), finalText.size(), sequence);
                require(edited.Lines() == reference.Lines(), "Large delete line count.");
                for (Sci::Line row = 0; row <= reference.Lines(); ++row)
                    for (const auto type : {LineCharacterIndexType::Utf16, LineCharacterIndexType::Utf32})
                        require(edited.IndexLineStart(row, type) == reference.IndexLineStart(row, type),
                            "Large delete must retain the joined line's character boundaries.");
            }
        }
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
    {
        SplitVector<int> rows;
        rows.InsertValue(0, 4096, 1);
        rows.DeleteRange(0, 4095);
        rows.ReserveInsertion(4352);
        const auto reserved = rows.Capacity();
        rows.InsertValue(0, 4352, 2);
        require(reserved <= 4353 + rows.GetGrowSize() && rows.Capacity() == reserved && rows.ValueAt(4352) == 1,
            "Bulk line reservation must reuse the gap left by deleted rows.");
    }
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
        int edits = 0;
        explicit Insertion(int kind_) : kind(kind_) {}
        void NotifyModified(Document *document, DocModification change, void *) override {
            if (FlagSet(change.modificationType, ModificationFlags::InsertText | ModificationFlags::DeleteText)) ++edits;
            if (kind == 5 && FlagSet(change.modificationType, ModificationFlags::BeforeDelete)) throw std::bad_alloc();
            if (kind == 8 && FlagSet(change.modificationType, ModificationFlags::DeleteText)) throw std::bad_alloc();
            if (!FlagSet(change.modificationType, ModificationFlags::InsertCheck)) return;
            if (kind == 0) document->ChangeInsertion("bad", -1);
            if (kind == 1) document->ChangeInsertion(nullptr, 1);
            if (kind == 2) document->ChangeInsertion(nullptr, 0);
            if (kind == 3) document->ChangeInsertion("X\0Y", 3);
            if (kind == 4) throw std::bad_alloc();
        }
        void NotifyModifyAttempt(Document *, void *) override {}
        void NotifySavePoint(Document *, void *, bool atSavePoint) override {
            if ((kind == 6 && !atSavePoint) || (kind == 7 && atSavePoint)) throw std::bad_alloc();
        }
        void NotifyDeleted(Document *, void *) noexcept override {}
        void NotifyStyleNeeded(Document *, void *, Sci::Position) override {}
        void NotifyErrorOccurred(Document *, void *, Status) override {}
        void NotifyGroupCompleted(Document *, void *) noexcept override {}
        void NotifyTransactionAborted(Document *, void *) noexcept override {}
    };
    {
        Insertion fault(4);
        Document document(DocumentOption::StylesNone);
        document.InsertString(0, "A", 1);
        document.DeleteUndoHistory();
        document.SetSavePoint();
        document.AddWatcher(&fault, nullptr);
        bool failed = false;
        try { document.InsertString(1, "B", 1); }
        catch (const std::bad_alloc &) { failed = true; }
        document.RemoveWatcher(&fault, nullptr);
        require(failed && !document.ModificationInProgress() && document.Length() == 1 &&
            document.UndoCurrent() == 0 && document.IsSavePoint(), "A failed insertion must leave the document editable.");
        require(document.InsertString(1, "X", 1) == 1 && document.CharAt(1) == 'X', "Retry after insertion failure.");
        document.Undo();
        require(document.IsSavePoint() && document.Length() == 1 && document.CharAt(0) == 'A', "Undo after insertion failure.");
    }
    for (bool deleting : {false, true}) {
        // A streaming save borrows the original B by its offset until it is read.
        struct Snapshot : SnapshotObserver {
            Sci::Position offset = 1;
            void Observe(const DocModification &change) noexcept override {
                if (FlagSet(change.modificationType, ModificationFlags::InsertText)) offset += change.length;
                if (FlagSet(change.modificationType, ModificationFlags::DeleteText)) offset -= change.length;
            }
            void Invalidate() noexcept override { offset = -1; }
        };
        Insertion fault(6);
        Document document(DocumentOption::StylesNone);
        document.InsertString(0, "AB");
        document.SetSavePoint();
        auto snapshot = std::make_shared<Snapshot>();
        document.ObserveSnapshot(snapshot);
        document.AddWatcher(&fault, nullptr);
        bool failed = false;
        try {
            if (deleting) document.DeleteChars(0, 1);
            else document.InsertString(0, "X");
        } catch (const std::bad_alloc &) { failed = true; }
        document.RemoveWatcher(&fault, nullptr);
        require(failed && !document.ModificationInProgress() && snapshot->offset == (deleting ? 0 : 2) &&
            document.CharAt(snapshot->offset) == 'B', "Save-point failure exposed stale snapshot offsets.");
        document.Undo();
        require(document.IsSavePoint() && snapshot->offset == 1 && document.CharAt(1) == 'B',
            "Undo after a failed save-point notification must keep the snapshot aligned.");
    }
#ifdef NOTEPADS_NATIVE_BIDI_TESTS
    {
        Document document(DocumentOption::StylesNone);
        document.SetDBCSCodePage(CpUtf8);
        document.AllocateLineCharacterIndex(LineCharacterIndexType::Utf16 | LineCharacterIndexType::Utf32);
        std::string crlf;
        for (int i = 0; i < 65536; ++i) crlf += "\r\n";
        document.InsertString(0, crlf);
        document.DeleteUndoHistory();
        document.DeleteChars(0, document.Length());
        document.Allocate(131072);
        document.AllocateLines(65540);
        FailStyleAllocationForTesting(8);
        document.Undo();
        FailStyleAllocationForTesting(0);
        require(document.Length() == 131072 && document.LinesTotal() == 65537,
            "Undo should reuse sufficient line capacity for complete CRLF pairs.");
    }
    {
        Document document(DocumentOption::StylesNone);
        document.InsertString(0, std::string(1000, '\r'));
        document.DeleteUndoHistory();
        document.BeginUndoAction();
        document.DeleteChars(100, 900);
        document.InsertString(100, std::string(5000, '\r'));
        document.EndUndoAction();
        // A lexer has read only the first row. Restoring fewer rows still
        // needs additional space in its sparse line state.
        document.GetLineState(0);
        const auto cursor = document.UndoCurrent();
        FailStyleAllocationForTesting(8);
        bool failed = false;
        try { document.Undo(); } catch (const std::bad_alloc &) { failed = true; }
        FailStyleAllocationForTesting(0);
        require(failed && document.UndoCurrent() == cursor && document.Length() == 5100 &&
            document.LinesTotal() == 5101 && !document.ModificationInProgress(),
            "Reserve sparse line state before a shrinking replacement changes any text.");
        document.Undo();
        require(document.Length() == 1000 && document.LinesTotal() == 1001,
            "Retry after a sparse line-state failure must restore all rows.");
    }
    {
        Insertion fault(7);
        Document document(DocumentOption::StylesNone);
        document.SetSavePoint();
        document.TentativeStart();
        document.InsertString(0, "x");
        document.AddWatcher(&fault, nullptr);
        bool failed = false;
        try { document.TentativeUndo(); } catch (const std::bad_alloc &) { failed = true; }
        document.RemoveWatcher(&fault, nullptr);
        require(failed && document.IsSavePoint() && document.Length() == 0 && !document.CanRedo() &&
            !document.TentativeActive() && !document.ModificationInProgress(),
            "A late notification failure must not let Redo restore a cancelled composition.");
    }
    {
        Insertion fault(8);
        Document document(DocumentOption::StylesNone);
        document.InsertString(0, "A");
        document.DeleteUndoHistory();
        document.BeginUndoAction();
        document.TentativeStart();
        document.DeleteChars(0, 1);
        document.InsertString(0, "x");
        document.AddWatcher(&fault, nullptr);
        bool failed = false;
        try { document.TentativeUndo(); } catch (const std::bad_alloc &) { failed = true; }
        document.RemoveWatcher(&fault, nullptr);
        document.EndUndoAction();
        require(failed && !document.TentativeActive() && document.Length() == 0 && !document.CanRedo(),
            "A partially cancelled composition must not leave the unconfirmed text in Redo.");
        document.Undo();
        require(document.Length() == 1 && document.CharAt(0) == 'A',
            "Undo must still restore the selection overwritten by the cancelled composition.");
    }
    {
        Document document(DocumentOption::StylesNone);
        document.SetDBCSCodePage(CpUtf8);
        document.AllocateLineCharacterIndex(LineCharacterIndexType::Utf16 | LineCharacterIndexType::Utf32);
        std::string original, replacement;
        for (int i = 0; i < 4096; ++i) {
            original += "a\r";
            replacement += "b\r";
        }
        document.InsertString(0, original + std::string(original.size(), 'c'));
        document.DeleteUndoHistory();
        document.BeginUndoAction();
        document.DeleteChars(0, static_cast<Sci::Position>(original.size()));
        document.InsertString(0, replacement);
        document.EndUndoAction();
        FailStyleAllocationForTesting(8);
        document.Undo();
        require(document.CharAt(0) == 'a' && document.LinesTotal() == 4097,
            "Undo of a partial replacement must reuse the deleted rows.");
        document.Redo();
        FailStyleAllocationForTesting(0);
        require(document.CharAt(0) == 'b' && document.LinesTotal() == 4097,
            "Redo of a partial replacement must reuse the deleted rows.");
    }
    for (const bool includeBreak : {false, true}) {
        Document document(DocumentOption::StylesNone);
        std::string original;
        for (int i = 0; i < 1000; ++i) original += "ab\n";
        document.InsertString(0, original);
        document.DeleteUndoHistory();
        document.BeginUndoAction();
        for (int pos = 2998; pos > 0; pos -= 3) {
            document.DeleteChars(pos, includeBreak ? 2 : 1);
            document.InsertString(pos, includeBreak ? "x\n" : "x");
        }
        document.EndUndoAction();
        if (!includeBreak) document.GetLineState(0);
        FailStyleAllocationForTesting(8);
        document.Undo();
        require(document.LinesTotal() == 1001 && document.CharAt(1) == 'b',
            "Undo of line-end replacements must reuse deleted rows without inventing CRLF splits.");
        document.Redo();
        FailStyleAllocationForTesting(0);
        require(document.LinesTotal() == 1001 && document.CharAt(2998) == 'x',
            "Redo of line-end replacements must reuse existing rows.");
    }
    for (const std::string_view initial : {"ab", "ab\r", "a\r\nb"}) {
        Document document(DocumentOption::StylesNone);
        document.InsertString(0, initial);
        document.DeleteUndoHistory();
        const bool split = initial == "a\r\nb";
        document.BeginUndoAction();
        for (int i = 0; i < 1000; ++i) document.InsertString(split ? 2 : 1, "x");
        document.EndUndoAction();
        document.Undo();
        FailStyleAllocationForTesting(8);
        document.Redo();
        FailStyleAllocationForTesting(0);
        require(document.LinesTotal() == (split ? 3 : initial == "ab" ? 1 : 2) &&
            document.Length() == static_cast<Sci::Position>(initial.size()) + 1000,
            "Replay should reserve only the actual CRLF split for consecutive plain inserts.");
    }
    for (bool ascending : {false, true}) {
        Document document(DocumentOption::StylesNone);
        document.InsertString(0, std::string(1000, '\r') + "xx\rxx\rxx");
        document.DeleteUndoHistory();
        document.BeginUndoAction();
        for (int i = 0; i < 3; ++i)
            document.InsertString(ascending ? 1000 + 4 * i : 1006 - 3 * i, "a");
        document.EndUndoAction();
        document.Undo();
        document.GetLineState(0);
        FailStyleAllocationForTesting(8);
        document.Redo();
        FailStyleAllocationForTesting(0);
        require(document.Length() == 1011 && document.LinesTotal() == 1003,
            "Multi-caret replay at CR-only line starts must not grow sparse line state.");
    }
    for (const int position : {1, 1000}) {
        Document document(DocumentOption::StylesNone);
        document.InsertString(0, std::string(1000, '\r'));
        document.DeleteUndoHistory();
        document.BeginUndoAction();
        document.InsertString(position, "x");
        document.InsertString(position + 1, "y");
        document.EndUndoAction();
        document.Undo();
        document.GetLineState(0);
        FailStyleAllocationForTesting(8);
        document.Redo();
        FailStyleAllocationForTesting(0);
        require(document.Length() == 1002 && document.LinesTotal() == 1001,
            "Plain text edits must not expand sparse line state to the end of the file.");
    }
    for (bool replace : {false, true}) {
        Document document(DocumentOption::StylesNone);
        if (replace) document.InsertString(0, "a");
        document.DeleteUndoHistory();
        document.BeginUndoAction();
        if (replace) document.DeleteChars(0, 1);
        document.InsertString(0, std::string(65536, 'x'));
        document.DeleteChars(65535, 1);
        document.EndUndoAction();
        document.Undo();
        require(document.Length() == (replace ? 1 : 0) && document.TextCapacity() < 65536,
            "Undo must release the intermediate large buffer after a full deletion.");
    }
    {
        Document document(DocumentOption::StylesNone);
        document.InsertString(0, "a");
        document.DeleteUndoHistory();
        document.BeginUndoAction();
        document.DeleteChars(0, 1);
        document.InsertString(0, std::string(65536, 'x'));
        document.DeleteChars(0, 65536);
        document.EndUndoAction();
        document.Undo();
        document.Redo();
        require(document.Length() == 0 && document.TextCapacity() < 65536,
            "A second full deletion must release the replay group's intermediate capacity.");
    }
    for (const bool redo : {false, true}) {
        for (const bool tentative : {false, true}) {
            if (redo && tentative) continue;
            for (const bool replace : {false, true}) {
                for (const bool failRows : {false, true}) {
                    Insertion observer(-1);
                    Document document(DocumentOption::StylesNone);
                    document.SetDBCSCodePage(CpUtf8);
                    document.AllocateLineCharacterIndex(LineCharacterIndexType::Utf16 | LineCharacterIndexType::Utf32);
                    const std::string large(65536, '\r');
                    const std::string shortText = replace ? "X" : "";
                    const auto &before = redo ? shortText : large;
                    const auto &after = redo ? large : shortText;
                    document.InsertString(0, before);
                    document.DeleteUndoHistory();
                    document.SetSavePoint();
                    document.BeginUndoAction();
                    if (!before.empty()) document.DeleteChars(0, document.Length());
                    document.InsertString(0, after);
                    document.EndUndoAction();
                    if (redo) document.Undo();
                    if (tentative) document.SetUndoTentative(0);
                    const auto cursor = document.UndoCurrent();
                    // Leave only the line vectors needing growth in the second case.
                    if (failRows) document.Allocate(65536);
                    document.AddWatcher(&observer, nullptr);
                    const auto replay = [&] {
                        if (redo) document.Redo();
                        else if (tentative) document.TentativeUndo();
                        else document.Undo();
                    };
                    FailStyleAllocationForTesting(8);
                    bool failed = false;
                    try { replay(); } catch (const std::bad_alloc &) { failed = true; }
                    FailStyleAllocationForTesting(0);
                    require(failed && !document.ModificationInProgress() && !document.TentativeActive() && document.UndoCurrent() == cursor &&
                        document.IsSavePoint() == redo && observer.edits == 0 && document.LinesTotal() == 1 &&
                        document.Length() == (replace ? 1 : 0) && (!replace || document.CharAt(0) == 'X'),
                        "A failed history reservation must preserve the entire group before replay.");
                    if (tentative) document.SetUndoTentative(0);
                    replay();
                    require(!document.ModificationInProgress() && document.IsSavePoint() != redo &&
                        document.Length() == 65536 && document.LinesTotal() == 65537 &&
                        document.IndexLineStart(65537, LineCharacterIndexType::Utf16) == 65536 &&
                        document.IndexLineStart(65537, LineCharacterIndexType::Utf32) == 65536 &&
                        observer.edits == (replace ? 2 : 1) && !document.TentativeActive() &&
                        document.InsertString(0, "!") == 1, "History retry must restore indexes and permit further edits.");
                    document.RemoveWatcher(&observer, nullptr);
                }
            }
        }
    }
    for (bool deleting : {false, true}) {
        Insertion observer(-1);
        Document document(DocumentOption::StylesNone);
        document.InsertString(0, "xx xx xx xx ");
        document.SetSavePoint();
        document.DecorationSetCurrentIndicator(8);
        for (int i = 0; i < 4; ++i) document.DecorationFillRange(i * 3, 1, 2);
        document.AddWatcher(&observer, nullptr);
        // Splitting a highlight run can fail after the text and undo record have committed.
        FailStyleAllocationForTesting(7);
        if (deleting) document.DeleteChars(1, 3);
        else document.InsertString(0, "Y");
        FailStyleAllocationForTesting(0);
        require(observer.edits == 1 && document.Length() == (deleting ? 9 : 13) && document.decorations->View().empty(),
            "Failed highlight allocation must not hide a committed edit from watchers.");
        document.DecorationFillRange(document.Length() - 1, 1, 1);
        require(document.decorations->ValueAt(8, document.Length() - 1) == 1 &&
            document.decorations->View().front()->Length() == document.Length(), "Cannot rebuild highlights after allocation failure.");
        document.Undo();
        require(observer.edits == 2 && document.IsSavePoint() && document.Length() == 12,
            "Undo must notify watchers after highlight allocation failure.");
        document.RemoveWatcher(&observer, nullptr);
    }
    {
        Document document(DocumentOption::StylesNone);
        document.SetDBCSCodePage(CpUtf8);
        document.AllocateLineCharacterIndex(LineCharacterIndexType::Utf16);
        document.InsertString(0, std::string(512, '\r'));
        document.DeleteUndoHistory();
        document.SetSavePoint();
        FailStyleAllocationForTesting(6);
        require(document.DeleteChars(0, 512) && document.Length() == 0 && document.LinesTotal() == 1 &&
            document.IndexLineStart(1, LineCharacterIndexType::Utf16) == 0,
            "Clearing the document must work even when shrinking the line table fails.");
        FailStyleAllocationForTesting(0);
        document.Undo();
        require(document.IsSavePoint() && document.LinesTotal() == 513 &&
            document.IndexLineStart(513, LineCharacterIndexType::Utf16) == 512,
            "Undo must restore all line boundaries after a failed shrink.");
        document.DeleteChars(0, 512, "short");
        FailStyleAllocationForTesting(8);
        document.InsertString(0, "short");
        FailStyleAllocationForTesting(0);
        require(document.Length() == 5 && document.LinesTotal() == 1, "Shrinking a full replacement lost its reservation.");
    }
    {
        Document document(DocumentOption::StylesNone);
        document.InsertString(0, "a\rX\nb");
        const int marker = document.AddMark(1, 1);
        document.DeleteChars(2, 1, "Y");
        require(document.LinesTotal() == 2 && document.LineFromHandle(marker) == 0,
            "Joining a CRLF pair lost a marker on the merged line.");
        document.InsertString(2, "Y");
        require(document.LinesTotal() == 3 && document.CharAt(2) == 'Y', "Replacement did not split the CRLF pair.");
    }
    for (bool whole : {false, true}) {
        Document document(DocumentOption::Default);
        document.SetDBCSCodePage(CpUtf8);
        document.AllocateLineCharacterIndex(LineCharacterIndexType::Utf16 | LineCharacterIndexType::Utf32);
        document.InsertString(0, "abc");
        document.SetSavePoint();
        document.InsertString(3, "!");
        document.Undo();
        document.SetLineState(0, 17);
        const auto undo = document.UndoCurrent();
        const int start = whole ? 0 : 1;
        const int length = whole ? 3 : 1;
        const std::string rows(512, '\r');
        // A failed reservation for the insertion must leave the original redo branch intact.
        FailStyleAllocationForTesting(whole ? 2 : 3);
        bool failed = false;
        try { document.DeleteChars(start, length, rows); }
        catch (const std::bad_alloc &) { failed = true; }
        FailStyleAllocationForTesting(0);
        require(failed && document.IsSavePoint() && document.UndoCurrent() == undo && document.CanRedo() &&
            document.Length() == 3 && document.CharAt(1) == 'b' && document.GetLineState(0) == 17,
            "Replacement reservation lost text or redo before inserting.");
        document.Redo();
        require(document.Length() == 4 && document.CharAt(3) == '!', "Replacement reservation corrupted redo.");
        document.Undo();
        document.BeginUndoAction();
        document.DeleteChars(start, length, rows);
        FailStyleAllocationForTesting(8); // No text, style or row buffer may grow after the deletion.
        document.InsertString(start, rows);
        FailStyleAllocationForTesting(0);
        document.EndUndoAction();
        require(document.LinesTotal() == 513 && document.IndexLineStart(513, LineCharacterIndexType::Utf16) == document.Length() &&
            document.IndexLineStart(513, LineCharacterIndexType::Utf32) == document.Length(), "Replacement lost line indexes.");
        document.Undo();
        require(document.IsSavePoint() && document.Length() == 3 && document.CharAt(1) == 'b', "Replacement undo failed.");
    }
    for (bool duringNotification : {false, true}) {
        Insertion observer(5);
        Document document(DocumentOption::StylesNone);
        const std::string original(65536, 'a');
        document.SetUndoCollection(false);
        document.InsertString(0, original);
        document.SetUndoCollection(true);
        document.SetSavePoint();
        document.InsertString(0, "X");
        document.Undo();
        if (duringNotification) document.AddWatcher(&observer, nullptr);
        else FailStyleAllocationForTesting(5);
        bool failed = false;
        try { document.DeleteChars(1, document.Length() - 1); }
        catch (const std::bad_alloc &) { failed = true; }
        if (duringNotification) document.RemoveWatcher(&observer, nullptr);
        FailStyleAllocationForTesting(0);
        require(failed && !document.ModificationInProgress() && document.IsSavePoint() &&
            !document.CanUndo() && document.CanRedo() && document.Length() == 65536 &&
            std::string_view(document.RangePointer(0, document.Length()), original.size()) == original,
            "A failed deletion must preserve text, save point and redo.");
        document.Redo();
        require(document.CharAt(0) == 'X' && document.Length() == 65537, "Redo after a failed deletion.");
        require(document.DeleteChars(1, 65536) && document.Length() == 1 && document.InsertString(1, "Y") == 1,
            "A failed deletion must leave the document editable.");
    }
#endif
#if defined(_DEBUG) || defined(NOTEPADS_NATIVE_BIDI_TESTS)
    for (bool collect : {false, true}) {
        Insertion observer(-1);
        Document document(DocumentOption::StylesNone);
        document.AddWatcher(&observer, nullptr);
        document.SetUndoCollection(collect);
        document.InsertString(0, "A", 1);
        document.SetLineState(0, 17);
        document.DeleteUndoHistory();
        document.SetSavePoint();
        const std::string rows(512, '\r'); // More than one line-index batch.
        FailStyleAllocationForTesting(3);
        bool failed = false;
        try { document.InsertString(1, rows); }
        catch (const std::bad_alloc &) { failed = true; }
        require(failed && !document.ModificationInProgress() && document.Length() == 1 &&
            document.LinesTotal() == 1 && document.GetLineState(0) == 17 && !document.CanUndo() && document.IsSavePoint(),
            "Growing lexer line state must fail before publishing text or undo.");
        require(document.InsertString(1, rows) == 512 && document.LinesTotal() == 513,
            "A failed line state allocation must leave the document editable.");
    }
#endif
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
