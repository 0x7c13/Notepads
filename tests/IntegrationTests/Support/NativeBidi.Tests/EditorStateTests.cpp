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
#include <iterator>
#include <map>
#include <memory>
#include <optional>
#include <stdexcept>
#include <string>
#include <string_view>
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
#include "UndoHistory.h"
#include "../../../../src/Notepads.Editor/WinUIEditor/NativeEditorState.h"

namespace {
using namespace Scintilla;
using namespace Scintilla::Internal;
using namespace WinUIEditor;

void Require(bool condition, size_t &checks) {
    if (!condition) throw std::runtime_error("Live editor state transfer regression.");
    ++checks;
}
std::string Text(Document &document) {
    std::string text(static_cast<size_t>(document.Length()), '\0');
    document.GetCharRange(text.data(), 0, document.Length());
    return text;
}
std::vector<uint8_t> Encode(Document &document, const EditorViewState &view, size_t chunk, size_t &checks) {
    EditorStateWriter writer(document, 17, view);
    std::vector<uint8_t> bytes(static_cast<size_t>(writer.Length()));
    for (size_t offset = 0; offset < bytes.size();) {
        const auto count = writer.Read(std::span(bytes).subspan(offset, std::min(chunk, bytes.size() - offset)));
        Require(count > 0, checks);
        offset += count;
    }
    std::array<uint8_t, 1> extra{};
    Require(writer.Read(extra) == 0, checks);
    return bytes;
}
EditorState Decode(const std::vector<uint8_t> &bytes, uint64_t length, size_t chunk) {
    EditorStateReader reader(bytes.size());
    for (size_t i = 0; i < bytes.size(); i += chunk)
        reader.Feed(std::span(bytes).subspan(i, std::min(chunk, bytes.size() - i)));
    return reader.Finish(length, 17);
}
void Reject(const std::vector<uint8_t> &bytes, uint64_t length, size_t &checks) {
    bool rejected = false;
    try { auto ignored = Decode(bytes, length, 7); }
    catch (const std::invalid_argument &) { rejected = true; }
    catch (const std::runtime_error &) { rejected = true; }
    Require(rejected, checks);
}
void WordAt(std::vector<uint8_t> &bytes, size_t offset, uint64_t value) {
    for (size_t i = 0; i < 8; ++i) bytes[offset + i] = static_cast<uint8_t>(value >> (i * 8));
}
void Word(std::vector<uint8_t> &bytes, size_t word, uint64_t value) {
    WordAt(bytes, word * 8, value);
}
}

size_t CheckEditorStateTransfer() {
    size_t checks = 0;
    EditorViewState view;
    view.selections = {{{4, 0, true}, {1, 0, false}}, {{10, 2, false}, {10, 7, true}}};
    view.rectangle = view.selections[1];
    view.mode = 2; view.main = 1; view.moveExtends = true;
    view.hasPreferredX = true; view.preferredXDips = -32.5; view.preferredFromRight = true;
    view.tabWidth = 8; view.indent = 2; view.virtualSpaceOptions = 3; view.multiPaste = 1;
    view.overtype = true; view.additionalSelectionTyping = true;

    for (const bool denseSecond : {false, true}) {
        // Interleave mapped and materialized joins with raw actions and a
        // state writer. A query between chunks can overwrite the read buffer.
        Document joined(DocumentOption::Default);
        const std::string first = "prefix\r\n";
        const std::string second("ab\0cd\r", 6);
        const std::string before = first + second + "untouched tail";
        const std::string after = std::string("prefix ab\0cd untouched tail", 27);
        joined.InsertString(0, before);
        joined.DeleteUndoHistory();
        joined.SetSavePoint();
        joined.BeginUndoAction();
        auto replace = [&](Sci::Position at, const std::string &line, size_t ending) {
            auto block = std::make_unique<JoinedLines>();
            if (!denseSecond || at == 0) block->Add(line.size() - ending, ending, true);
            const auto value = line.substr(0, line.size() - ending) + " ";
            Require(joined.ApplyJoin(at, static_cast<Sci::Position>(line.size()), value, std::move(block)) ==
                static_cast<Sci::Position>(value.size()), checks);
        };
        replace(0, first, 2);
        replace(7, second, 1);
        joined.EndUndoAction();
        Require((joined.UndoJoinPair(2) == nullptr) == denseSecond, checks);
        Require(Text(joined) == after && joined.UndoActions() == 4, checks);
        joined.InsertString(joined.Length(), "!");
        joined.SetUndoCurrent(joined.UndoActions());
        EditorStateWriter stream(joined, 17, view);
        std::vector<uint8_t> encoded(static_cast<size_t>(stream.Length()));
        for (size_t offset = 0; offset < encoded.size(); ++offset) {
            Require(stream.Read(std::span(encoded).subspan(offset, 1)) == 1, checks);
            const auto action = (offset % 2) ? 1 : 3;
            Require(joined.UndoActionText(action) == (action == 1 ? "prefix " : std::string("ab\0cd ", 6)), checks);
        }
        auto decoded = Decode(encoded, static_cast<uint64_t>(joined.Length()), 11);
        Document copied(DocumentOption::Default);
        copied.InsertString(0, after + "!");
        copied.ReplaceUndoHistory(std::move(decoded.undo), decoded.collectingUndo);
        for (auto *doc : {&copied, &joined}) {
            doc->Undo();
            Require(Text(*doc) == after, checks);
            doc->Undo();
            Require(Text(*doc) == before && doc->IsSavePoint(), checks);
            doc->Redo();
            doc->Redo();
            Require(Text(*doc) == after + "!", checks);
            doc->Undo();
            doc->Undo();
            doc->InsertString(0, "?");
            Require(!doc->CanRedo() && doc->UndoActionText(0) == "?", checks);
        }
    }

    // The wire format contains ordinary actions. A transferred batch must
    // retain immutable bytes for an outstanding save during undo/redo.
    {
        Document dense(DocumentOption::Default);
        const std::string original("\rabc\0def\r", 9);
        const std::string replacement(" abc\0def ", 9);
        dense.InsertString(0, original + " tail");
        dense.DeleteUndoHistory();
        dense.BeginUndoAction();
        Require(dense.ApplyJoin(0, original.size(), replacement, std::make_unique<JoinedLines>()) == 9, checks);
        dense.EndUndoAction();
        dense.InsertString(dense.Length(), "!");
        auto bytes = Encode(dense, view, 23, checks);
        auto state = Decode(bytes, dense.Length(), 1);
        const auto pair = state.undo->JoinAt(0);
        Require(pair && pair == state.undo->JoinAt(1) && pair->original == original &&
            pair->replacement == replacement && !state.undo->JoinAt(2), checks);
        dense.ReplaceUndoHistory(std::move(state.undo), state.collectingUndo);
        Require(Encode(dense, view, 11, checks) == bytes, checks);
        dense.Undo();
        dense.Undo();
        Require(Text(dense) == original + " tail", checks);
        dense.Redo();
        dense.Redo();
        Require(Text(dense) == replacement + " tail!", checks);
    }

    // Force the same live-transfer fallback as a dense join with >256 MiB
    // of logical history, without allocating a huge document in every run.
    {
        Document sourceJoin(DocumentOption::Default);
        const std::string row = std::string(512, 'a') + std::string("b\0c", 3);
        const std::string before = row + "\r\n" + row + " \r";
        const std::string after = row + " " + row + " ";
        sourceJoin.InsertString(0, before);
        sourceJoin.DeleteUndoHistory();
        sourceJoin.InsertString(sourceJoin.Length(), "!");
        sourceJoin.SetSavePoint();
        sourceJoin.BeginUndoAction();
        auto batch = std::make_unique<JoinedLines>();
        batch->Add(row.size(), 2, true);
        batch->Add(before.size() - 1, 1, false);
        Require(sourceJoin.ApplyJoin(0, static_cast<Sci::Position>(before.size()), after, std::move(batch)) ==
            static_cast<Sci::Position>(after.size()), checks);
        sourceJoin.EndUndoAction();
        sourceJoin.BeginUndoAction();
        sourceJoin.InsertString(sourceJoin.Length(), "?");
        sourceJoin.EndUndoAction();
        sourceJoin.Undo();
        for (const bool redoJoin : {false, true}) {
            if (redoJoin) sourceJoin.Undo();
            EditorStateWriter stream(sourceJoin, 17, view, 512);
            Require(stream.Length() < 512 && sourceJoin.UndoActions() == 4, checks);
            std::vector<uint8_t> bytes(static_cast<size_t>(stream.Length()));
            for (auto &byte : bytes) Require(stream.Read({&byte, 1}) == 1, checks);
            auto state = Decode(bytes, static_cast<uint64_t>(sourceJoin.Length()), 1);
            Document restored(DocumentOption::Default);
            restored.InsertString(0, Text(sourceJoin));
            restored.ReplaceUndoHistory(std::move(state.undo), state.collectingUndo);
            Require(restored.UndoActions() == 5 && restored.UndoCurrent() == (redoJoin ? 1 : 4), checks);
            if (!redoJoin) restored.Undo();
            Require(Text(restored) == before + "!" && restored.IsSavePoint(), checks);
            restored.Redo();
            Require(Text(restored) == after + "!" && !restored.IsSavePoint(), checks);
            restored.Redo();
            Require(Text(restored) == after + "!?", checks);
        }
        bool tooSmall = false;
        try { EditorStateWriter writer(sourceJoin, 17, view, 320); }
        catch (const std::invalid_argument &) { tooSmall = true; }
        Require(tooSmall, checks);
    }

    // A first move can fit as ordinary actions. More edits before the next
    // move may require the original separator edits to fit the same quota.
    for (bool leadingSpace : {false, true}) {
        Document doc(DocumentOption::Default);
        const std::string row(512, 'x');
        const std::string before = "\r\n" + row + "\r";
        const std::string after = (leadingSpace ? " " : "") + row + " ";
        doc.InsertString(0, before);
        doc.DeleteUndoHistory();
        doc.SetSavePoint();
        doc.BeginUndoAction();
        auto batch = std::make_unique<JoinedLines>();
        batch->Add(0, 2, leadingSpace);
        batch->Add(before.size() - 1, 1, true);
        doc.ApplyJoin(0, before.size(), after, std::move(batch));
        doc.EndUndoAction();
        const auto first = Encode(doc, view, 31, checks);
        auto state = Decode(first, doc.Length(), 7);
        doc.ReplaceUndoHistory(std::move(state.undo), state.collectingUndo);
        Require(Encode(doc, view, 31, checks) == first, checks);
        doc.InsertString(doc.Length(), "!");
        EditorStateWriter writer(doc, 17, view, first.size());
        std::vector<uint8_t> second(static_cast<size_t>(writer.Length()));
        Require(writer.Read(second) == second.size(), checks);
        auto moved = Decode(second, doc.Length(), 13);
        doc.ReplaceUndoHistory(std::move(moved.undo), moved.collectingUndo);
        doc.Undo();
        doc.Undo();
        Require(Text(doc) == before && doc.IsSavePoint(), checks);
        doc.Redo();
        doc.Redo();
        Require(Text(doc) == after + "!", checks);
    }

    // Rows ending in spaces need just one deletion per separator. A second
    // transfer can fit those edits even when the full replacement is too big.
    {
        Document doc(DocumentOption::Default);
        std::string before = "\r", after;
        for (int i = 0; i < 299; ++i) {
            before += "abcdefghijklm \r";
            after += "abcdefghijklm ";
        }
        doc.InsertString(0, before);
        doc.DeleteUndoHistory();
        doc.BeginUndoAction();
        doc.ApplyJoin(0, before.size(), after, std::make_unique<JoinedLines>());
        doc.EndUndoAction();
        auto state = Decode(Encode(doc, view, 4096, checks), doc.Length(), 4096);
        doc.ReplaceUndoHistory(std::move(state.undo), state.collectingUndo);
        EditorStateWriter writer(doc, 17, view, 8000);
        std::vector<uint8_t> bytes(static_cast<size_t>(writer.Length()));
        Require(writer.Read(bytes) == bytes.size(), checks);
        auto moved = Decode(bytes, doc.Length(), 4096);
        doc.ReplaceUndoHistory(std::move(moved.undo), moved.collectingUndo);
        doc.Undo();
        Require(Text(doc) == before, checks);
        doc.Redo();
        Require(Text(doc) == after, checks);
    }

    // A mixed history fits only when the dense pair stays compact and
    // the wide pair is serialized as separator edits.
    {
        Document mixed(DocumentOption::Default);
        std::string dense;
        auto shortRows = std::make_unique<JoinedLines>();
        for (int i = 0; i < 40; ++i) {
            dense += "a\r";
            shortRows->Add(dense.size() - 1, 1, true);
        }
        const std::string wide = std::string(2048, 'b') + "\r";
        auto longRow = std::make_unique<JoinedLines>();
        longRow->Add(wide.size() - 1, 1, true);
        const auto joined = [](std::string value) {
            std::replace(value.begin(), value.end(), '\r', ' ');
            return value;
        };
        mixed.InsertString(0, dense + wide);
        mixed.DeleteUndoHistory();
        mixed.SetSavePoint();
        mixed.BeginUndoAction();
        Require(mixed.ApplyJoin(0, dense.size(), joined(dense), std::move(shortRows)) ==
            static_cast<Sci::Position>(dense.size()), checks);
        Require(mixed.ApplyJoin(dense.size(), wide.size(), joined(wide), std::move(longRow)) ==
            static_cast<Sci::Position>(wide.size()), checks);
        mixed.EndUndoAction();
        EditorStateWriter writer(mixed, 17, view, 700);
        std::vector<uint8_t> bytes(static_cast<size_t>(writer.Length()));
        Require(writer.Read(bytes) == bytes.size(), checks);
        auto state = Decode(bytes, mixed.Length(), 7);
        mixed.ReplaceUndoHistory(std::move(state.undo), state.collectingUndo);
        mixed.Undo();
        Require(mixed.IsSavePoint() && Text(mixed) == dense + wide, checks);
        mixed.Redo();
        Require(Text(mixed) == joined(dense + wide), checks);
    }

    // Both batches save bytes, but only one can expand within six actions.
    // The two wide rows must get that budget even when they come last.
    {
        Document mixed(DocumentOption::Default);
        std::string original, result;
        for (int width : {33, 2048}) {
            const std::string row(width, 'z');
            original += row + "\r" + row + "\r";
            result += row + " " + row + " ";
        }
        mixed.InsertString(0, original);
        mixed.DeleteUndoHistory();
        mixed.SetSavePoint();
        mixed.BeginUndoAction();
        size_t start = 0;
        for (int width : {33, 2048}) {
            const auto size = (width + 1) * 2;
            auto pair = std::make_unique<JoinedLines>();
            pair->Add(width, 1, true);
            pair->Add(size - 1, 1, true);
            Require(mixed.ApplyJoin(start, size, result.substr(start, size), std::move(pair)) == size, checks);
            start += size;
        }
        mixed.EndUndoAction();
        EditorStateWriter writer(mixed, 17, view, 700, 6);
        std::vector<uint8_t> bytes(static_cast<size_t>(writer.Length()));
        Require(writer.Read(bytes) == bytes.size(), checks);
        auto state = Decode(bytes, mixed.Length(), 7);
        mixed.ReplaceUndoHistory(std::move(state.undo), state.collectingUndo);
        Require(mixed.UndoActions() == 6, checks);
        mixed.Undo();
        Require(mixed.IsSavePoint() && Text(mixed) == original, checks);
        mixed.Redo();
        Require(Text(mixed) == result, checks);
    }

    // Four extra actions are available. Taking the best ratio (three
    // actions saving 300 bytes) blocks two pairs saving 180 bytes each.
    {
        Document mixed(DocumentOption::Default);
        const std::string first = "\r" + std::string(90, 'a') + "\r" + std::string(95, 'b') + " \r";
        const std::string rest = "\r" + std::string(114, 'c') + "\r";
        const auto original = first + rest + rest;
        mixed.InsertString(0, original);
        mixed.DeleteUndoHistory();
        mixed.SetSavePoint();
        mixed.BeginUndoAction();
        Sci::Position start = 0;
        for (const auto &part : {first, rest, rest}) {
            auto batch = std::make_unique<JoinedLines>();
            std::string replacement;
            for (size_t i = 0; i < part.size(); ++i) {
                if (part[i] != '\r') replacement += part[i];
                else {
                    const bool space = !i || part[i - 1] != ' ';
                    batch->Add(i, 1, space);
                    if (space) replacement += ' ';
                }
            }
            const auto inserted = mixed.ApplyJoin(start, part.size(), replacement, std::move(batch));
            Require(inserted == static_cast<Sci::Position>(replacement.size()), checks);
            start += inserted;
        }
        mixed.EndUndoAction();
        const auto after = Text(mixed);
        const auto fullSize = EditorStateWriter(mixed, 17, view).Length();
        EditorStateWriter writer(mixed, 17, view, fullSize - 350, 10);
        Require(writer.Length() == fullSize - 360, checks);
        std::vector<uint8_t> bytes(static_cast<size_t>(writer.Length()));
        Require(writer.Read(bytes) == bytes.size(), checks);
        auto state = Decode(bytes, mixed.Length(), 17);
        mixed.ReplaceUndoHistory(std::move(state.undo), state.collectingUndo);
        Require(mixed.UndoActions() == 10, checks);
        mixed.Undo();
        Require(mixed.IsSavePoint() && Text(mixed) == original, checks);
        mixed.Redo();
        Require(Text(mixed) == after, checks);
    }

    Document source(DocumentOption::Default);
    source.SetDBCSCodePage(CpUtf8);
    source.InsertString(0, "abc אבג\r中文"); source.DeleteUndoHistory();
    source.BeginUndoAction();
    source.DeleteChars(0, 3); source.InsertString(0, "XYZ");
    source.EndUndoAction(); source.SetSavePoint();
    const auto redoStart = source.UndoCurrent();
    constexpr Sci::Position containerToken = 0x4e504910;
    source.BeginUndoAction();
    source.AddUndoAction(containerToken, true);
    source.InsertString(3, "!");
    source.AddUndoAction(containerToken + 1, true);
    source.EndUndoAction();
    source.Undo(); // Retain a redo tail and a reachable save point.
    const auto bytes = Encode(source, view, 13, checks);
    for (const size_t chunk : {size_t(1), size_t(7), size_t(65536)}) {
        auto state = Decode(bytes, static_cast<uint64_t>(source.Length()), chunk);
        Require(state.view == view, checks); // Includes affinity, unlike SelectionPosition::operator==.
        Require(state.undo->Current() == source.UndoCurrent() && state.undo->SavePoint() == source.UndoSavePoint(), checks);
        Require(state.undo->Type(redoStart) == 0x102 && state.undo->Position(redoStart) == containerToken &&
            state.undo->Length(redoStart) == 0, checks);
        Require(state.undo->Type(redoStart + 2) == 2 && state.undo->Position(redoStart + 2) == containerToken + 1 &&
            state.undo->Length(redoStart + 2) == 0, checks);
        Document target(DocumentOption::Default);
        target.SetDBCSCodePage(CpUtf8); target.InsertString(0, Text(source));
        target.ReplaceUndoHistory(std::move(state.undo), state.collectingUndo);
        Require(target.IsSavePoint(), checks);
        target.Undo(); Require(Text(target) == "abc אבג\r中文", checks);
        target.Redo(); Require(Text(target) == "XYZ אבג\r中文", checks);
        target.Redo(); Require(Text(target) == "XYZ! אבג\r中文", checks);
        target.Undo(); Require(Text(target) == "XYZ אבג\r中文" && target.IsSavePoint(), checks);
    }
    for (size_t end = 0; end < bytes.size(); ++end)
        Reject({bytes.begin(), bytes.begin() + static_cast<ptrdiff_t>(end)}, source.Length(), checks);
    for (const auto [word, value] : std::array<std::pair<size_t, uint64_t>, 16>{{
        {0, 0}, {1, 2}, {2, UINT64_MAX}, {3, 18}, {4, MaximumEditorStateActions + 1},
        {5, UINT64_MAX}, {8, 0}, {8, MaximumEditorStateSelections + 1}, {9, 2}, {10, 5},
        {11, 2}, {12, 0}, {14, 16}, {18, 0x7ff0000000000000}, {21, UINT64_MAX}, {23, 2}}}) {
        auto invalid = bytes; Word(invalid, word, value); Reject(invalid, source.Length(), checks);
    }
    // The first action follows the header and two selections. Reject unknown action
    // kinds, negative positions, and histories whose delete exceeds the real extent.
    for (const auto [word, value] : std::array<std::pair<size_t, uint64_t>, 3>{{
        {39, 3}, {40, UINT64_MAX}, {40, static_cast<uint64_t>(source.Length() + 1)}}}) {
        auto invalid = bytes; Word(invalid, word, value); Reject(invalid, source.Length(), checks);
    }
    auto invalidToken = bytes;
    WordAt(invalidToken, invalidToken.size() - 16, uint64_t{INT32_MAX} + 1);
    Reject(invalidToken, source.Length(), checks);
    auto attributedText = bytes;
    WordAt(attributedText, attributedText.size() - 8, 1);
    attributedText.push_back('x');
    Reject(attributedText, source.Length(), checks);
    auto extra = bytes; extra.push_back(0); Reject(extra, source.Length(), checks);

    source.Redo(); source.SetSavePoint(); source.Undo();
    source.InsertString(0, "new"); // Branch away from a saved redo tail: detached save point.
    auto detached = Decode(Encode(source, view, 64, checks), source.Length(), 11);
    Require(detached.undo->SavePoint() == source.UndoSavePoint() &&
        detached.undo->DetachPoint() == source.UndoDetach(), checks);

    Document empty(DocumentOption::Default);
    EditorViewState emptyView; emptyView.selections.push_back({});
    empty.SetUndoCollection(false);
    auto emptyState = Decode(Encode(empty, emptyView, 1, checks), 0, 1);
    Require(emptyState.undo->Actions() == 0 && !emptyState.collectingUndo, checks);
    empty.BeginUndoAction();
    bool rejected = false;
    try { EditorStateWriter writer(empty, 17, emptyView); }
    catch (const std::invalid_argument &) { rejected = true; }
    empty.EndUndoAction(); Require(rejected, checks);

    Document large(DocumentOption::Default);
    large.InsertString(0, std::string(200000, 'x'));
    auto largeState = Decode(Encode(large, emptyView, 65536, checks), large.Length(), 1023);
    Require(largeState.undo->Text(0) == std::string(200000, 'x'), checks);
    return checks;
}
