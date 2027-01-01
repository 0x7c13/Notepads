// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

#include <algorithm>
#include <bit>
#include <cmath>
#include <climits>
#include <cstring>
#include <iterator>
#include <map>
#include <memory>
#include <optional>
#include <stdexcept>
#include <string>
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
#include "NativeEditorState.h"

namespace WinUIEditor {
namespace {
constexpr uint64_t Magic = 0x315453504e; // NPST1, serialized little-endian.
constexpr size_t HeaderWords = 27;
constexpr size_t RangeWords = 6;
using namespace Scintilla::Internal;

void Require(bool condition) {
    if (!condition) throw std::invalid_argument("Invalid or unsupported live editor state.");
}
void Put(std::span<uint8_t> bytes, size_t word, uint64_t value) noexcept {
    for (size_t i = 0; i < 8; ++i) bytes[word * 8 + i] = static_cast<uint8_t>(value >> (i * 8));
}
uint64_t Get(std::span<const uint8_t> bytes, size_t word) noexcept {
    uint64_t value = 0;
    for (size_t i = 0; i < 8; ++i) value |= static_cast<uint64_t>(bytes[word * 8 + i]) << (i * 8);
    return value;
}
bool Boolean(uint64_t value) { Require(value <= 1); return value != 0; }
uint32_t Bounded(uint64_t value, uint64_t maximum) {
    Require(value <= maximum);
    return static_cast<uint32_t>(value);
}
void ValidatePosition(const EditorStatePosition &position, uint64_t length) {
    Require(position.position <= length && position.virtualSpace < 800000000);
}
void ValidateRange(const EditorStateRange &range, uint64_t length) {
    ValidatePosition(range.caret, length);
    ValidatePosition(range.anchor, length);
}
void ValidateView(const EditorViewState &view, uint64_t length) {
    Require(!view.selections.empty() && view.selections.size() <= MaximumEditorStateSelections &&
        view.main < view.selections.size() && view.mode <= 4 && view.tabWidth > 0 &&
        view.tabWidth <= 256 && view.indent <= 256 && view.virtualSpaceOptions <= 7 && view.multiPaste <= 1 &&
        std::isfinite(view.preferredXDips) && std::abs(view.preferredXDips) <= 1e12);
    for (const auto &range : view.selections) ValidateRange(range, length);
    ValidateRange(view.rectangle, length);
}
void PutRange(std::span<uint8_t> bytes, size_t word, const EditorStateRange &range) noexcept {
    Put(bytes, word, range.caret.position); Put(bytes, word + 1, range.caret.virtualSpace);
    Put(bytes, word + 2, range.caret.trailing);
    Put(bytes, word + 3, range.anchor.position); Put(bytes, word + 4, range.anchor.virtualSpace);
    Put(bytes, word + 5, range.anchor.trailing);
}
EditorStateRange GetRange(std::span<const uint8_t> bytes, size_t word) {
    return {{Get(bytes, word), Get(bytes, word + 1), Boolean(Get(bytes, word + 2))},
        {Get(bytes, word + 3), Get(bytes, word + 4), Boolean(Get(bytes, word + 5))}};
}
bool IsContainerAction(int type) {
    return (type & ~0x100) == static_cast<int>(ActionType::container);
}
void ValidateAction(int type, uint64_t position, uint64_t length) {
    Require(position <= INT32_MAX &&
        (IsContainerAction(type) ? length == 0 : (type & ~0x101) == 0 && length <= MaximumEditorStateBytes));
}
void CheckReplay(const UndoHistory &undo, int current, uint64_t documentLength) {
    // Check each actual deletion extent, not just the resulting document length.
    auto step = [](uint64_t &length, uint64_t position, uint64_t count, bool insertion) {
        Require(position <= length);
        if (insertion) { Require(count <= INT32_MAX - length); length += count; }
        else { Require(count <= length - position); length -= count; }
    };
    uint64_t length = documentLength;
    for (int i = current; i-- > 0;) {
        if (!IsContainerAction(undo.Type(i)))
            step(length, static_cast<uint64_t>(undo.Position(i)), static_cast<uint64_t>(undo.Length(i)),
                (undo.Type(i) & 1) != 0);
    }
    length = documentLength;
    for (int i = current; i < undo.Actions(); ++i) {
        if (!IsContainerAction(undo.Type(i)))
            step(length, static_cast<uint64_t>(undo.Position(i)), static_cast<uint64_t>(undo.Length(i)),
                (undo.Type(i) & 1) == 0);
    }
}
}

EditorStateWriter::EditorStateWriter(Scintilla::Internal::Document &document, uint64_t sequence,
    const EditorViewState &view, uint64_t byteLimit, uint64_t actionLimit) :
    _document(document), _actions(document.UndoActions()) {
    Require(byteLimit <= MaximumEditorStateBytes && actionLimit <= MaximumEditorStateActions);
    const auto length = static_cast<uint64_t>(document.Length());
    Require(length <= INT32_MAX && _actions >= 0 && static_cast<uint64_t>(_actions) <= actionLimit &&
        document.UndoSequenceDepth() == 0 && !document.TentativeActive());
    ValidateView(view, length);
    const auto current = document.UndoCurrent();
    const auto save = document.UndoSavePoint();
    const auto detach = document.UndoDetach();
    Require(current >= 0 && current <= _actions && save >= -1 && save <= _actions &&
        detach >= -1 && detach <= _actions && (save < 0 || detach == -1));
    _prefix.resize((HeaderWords + RangeWords * view.selections.size()) * 8);
    const uint64_t flags = static_cast<uint64_t>(view.readOnly) | (static_cast<uint64_t>(view.useTabs) << 1) |
        (static_cast<uint64_t>(view.overtype) << 2) | (static_cast<uint64_t>(view.additionalSelectionTyping) << 3);
    const uint64_t words[] = {Magic, 1, length, sequence, static_cast<uint64_t>(_actions),
        static_cast<uint64_t>(current), static_cast<uint64_t>(save + 1), static_cast<uint64_t>(detach + 1),
        view.selections.size(), view.main, view.mode, view.moveExtends, view.tabWidth, view.indent, flags,
        view.virtualSpaceOptions, view.multiPaste, view.hasPreferredX, std::bit_cast<uint64_t>(view.preferredXDips),
        view.preferredFromRight, document.IsCollectingUndo()};
    for (size_t i = 0; i < std::size(words); ++i) Put(_prefix, i, words[i]);
    PutRange(_prefix, 21, view.rectangle);
    for (size_t i = 0; i < view.selections.size(); ++i) PutRange(_prefix, HeaderWords + i * RangeWords, view.selections[i]);
    _length = _prefix.size();
    for (int i = 0; i < _actions; ++i) {
        const auto bytes = document.UndoActionLength(i);
        ValidateAction(document.UndoActionType(i), static_cast<uint64_t>(document.UndoActionPosition(i)), bytes);
        _length += _actionHeader.size() + bytes;
    }
    if (_length > byteLimit) FitJoinedHistory(byteLimit, actionLimit);
}

void EditorStateWriter::FitJoinedHistory(uint64_t byteLimit, uint64_t actionLimit) {
    // Keep the existing wire format and its quotas. Map history boundaries
    // to the expanded sequence, never split a pair containing a cursor.
    const int current = _document.UndoCurrent();
    const int save = _document.UndoSavePoint();
    const int detach = _document.UndoDetach();
    // Plan before emitting. Short rows early in the document can otherwise
    // consume all the actions needed to fit a later, much wider batch.
    struct Candidate { int index; uint64_t extra; uint64_t saved; };
    std::vector<Candidate> candidates;
    for (int i = 0; i < _actions; ++i) {
        const auto *batch = _document.UndoJoinPair(i);
        if (!batch || i + 1 == current || i + 1 == save || i + 1 == detach) continue;
        const uint64_t pairBytes = 2 * _actionHeader.size() + _document.UndoActionLength(i) +
            _document.UndoActionLength(i + 1);
        uint64_t edits = 0, bytes = 0;
        for (const uint32_t entry : batch->breaks) {
            const uint32_t space = entry & 1;
            edits += 1 + space;
            bytes += (1 + space) * _actionHeader.size() + 1 + ((entry >> 1) & 3) + space;
        }
        if (bytes < pairBytes && edits >= 2 && edits - 2 <= actionLimit - _actions)
            candidates.push_back({i, edits - 2, pairBytes - bytes});
        ++i;
    }
    std::vector<bool> expand(_actions);
    const auto fits = [&]() {
        uint64_t remaining = actionLimit - _actions;
        uint64_t needed = _length - byteLimit;
        for (const auto &item : candidates) {
            if (item.extra > remaining) continue;
            expand[item.index] = true;
            if (item.saved >= needed) return true;
            needed -= item.saved;
            remaining -= item.extra;
        }
        return false;
    };
    // Preserve existing successes in source order. On quota pressure,
    // prioritize bytes saved per extra action, with free savings first.
    if (!fits()) {
        std::fill(expand.begin(), expand.end(), false);
        std::sort(candidates.begin(), candidates.end(), [](const Candidate &a, const Candidate &b) {
            return a.saved * b.extra > b.saved * a.extra;
        });
        if (!fits()) {
            // Whole batches are indivisible. Two lower-ratio choices may
            // fit where the first choice strands the remaining actions.
            // Bound the table on the UI thread (one bit per decision plus
            // one savings row), even for an untransferable history.
            uint64_t possible = 0;
            for (const auto &item : candidates) possible += item.saved;
            const auto needed = _length - byteLimit;
            const size_t columns = static_cast<size_t>(actionLimit - _actions) + 1;
            constexpr size_t maxDecisions = 8 * 1024 * 1024;
            Require(possible >= needed && candidates.size() <= maxDecisions / columns);
            std::vector<bool> take(candidates.size() * columns);
            std::vector<uint64_t> best(columns);
            for (size_t row = 0; row < candidates.size(); ++row) {
                const auto &item = candidates[row];
                const auto cost = static_cast<size_t>(item.extra);
                for (size_t room = columns; room-- > cost;) {
                    const auto saved = best[room - cost] + item.saved;
                    if (saved > best[room]) {
                        best[room] = saved;
                        take[row * columns + room] = true;
                    }
                }
            }
            Require(best.back() >= needed);
            size_t room = columns - 1;
            for (size_t row = candidates.size(); row-- > 0;) {
                const auto &item = candidates[row];
                expand[item.index] = take[row * columns + room];
                if (expand[item.index]) room -= static_cast<size_t>(item.extra);
            }
        }
    }
    uint64_t count = 0;
    _length = _prefix.size();
    for (int i = 0; ; ++i) {
        if (i == current) Put(_prefix, 5, count);
        if (i == save) Put(_prefix, 6, count + 1);
        if (i == detach) Put(_prefix, 7, count + 1);
        if (i == _actions) break;
        if (!expand[i]) {
            _length += _actionHeader.size() + _document.UndoActionLength(i);
            ++count;
        } else {
            const auto *batch = _document.UndoJoinPair(i);
            Require(batch && !batch->breaks.empty());
            uint64_t position = static_cast<uint64_t>(_document.UndoActionPosition(i));
            uint32_t start = 0;
            for (const uint32_t entry : batch->breaks) {
                const uint32_t offset = entry >> 3;
                const auto width = static_cast<uint8_t>(1 + ((entry >> 1) & 3));
                const bool space = (entry & 1) != 0;
                position += offset - start;
                const uint32_t at = Bounded(position, INT32_MAX);
                count += 1 + space;
                Require(count <= actionLimit);
                _edits.push_back({i, at, offset, width, false});
                if (space) _edits.push_back({i, at, 0, 0, false});
                _length += (1 + space) * _actionHeader.size() + width + space;
                start = offset + width;
                position += space;
            }
            _edits.back().last = true;
            ++i;
        }
        Require(count <= actionLimit && _length <= byteLimit);
    }
    Require(_length <= byteLimit);
    Put(_prefix, 4, count);
}

size_t EditorStateWriter::Read(std::span<uint8_t> output) {
    const auto capacity = output.size();
    auto copy = [&output](std::span<const uint8_t> bytes) {
        const auto count = std::min(output.size(), bytes.size());
        if (count) std::memcpy(output.data(), bytes.data(), count);
        output = output.subspan(count);
        return count;
    };
    if (_prefixOffset < _prefix.size()) _prefixOffset += copy(std::span(_prefix).subspan(_prefixOffset));
    while (!output.empty() && _action < _actions) {
        // Another reader may have used the joined-action buffer between chunks.
        const auto *edit = _edit < _edits.size() && _edits[_edit].source == _action ? &_edits[_edit] : nullptr;
        auto actionText = _document.UndoActionText(_action);
        if (edit) actionText = edit->width ? actionText.substr(edit->offset, edit->width) : std::string_view(" ");
        if (!_actionLoaded) {
            int type = _document.UndoActionType(_action);
            if (edit) {
                // Preserve the end of the original undo group, including
                // batches whose last separator needed no space.
                type = static_cast<int>(edit->width ? ActionType::remove : ActionType::insert);
                type |= edit->last ? (_document.UndoActionType(_action + 1) & 0x100) : 0x100;
            }
            Put(_actionHeader, 0, static_cast<uint64_t>(type));
            Put(_actionHeader, 1, edit ? edit->position : static_cast<uint64_t>(_document.UndoActionPosition(_action)));
            Put(_actionHeader, 2, actionText.size());
            _actionOffset = 0;
            _actionLoaded = true;
        }
        if (_actionOffset < _actionHeader.size())
            _actionOffset += copy(std::span(_actionHeader).subspan(_actionOffset));
        if (_actionOffset >= _actionHeader.size()) {
            const auto offset = _actionOffset - _actionHeader.size();
            const auto data = std::span(reinterpret_cast<const uint8_t *>(actionText.data()), actionText.size());
            _actionOffset += copy(data.subspan(offset));
        }
        if (_actionOffset == _actionHeader.size() + actionText.size()) {
            if (edit) {
                ++_edit;
                if (edit->last) _action += 2;
            } else ++_action;
            _actionLoaded = false;
        }
    }
    const auto count = capacity - output.size();
    _written += count;
    Require(_written <= _length);
    return count;
}

EditorState::EditorState() = default;
EditorState::~EditorState() = default;
EditorState::EditorState(EditorState &&) noexcept = default;
EditorState &EditorState::operator=(EditorState &&) noexcept = default;

EditorStateReader::EditorStateReader(uint64_t expectedBytes) : _expectedBytes(expectedBytes) {
    Require(expectedBytes >= HeaderWords * 8 + RangeWords * 8 && expectedBytes <= MaximumEditorStateBytes);
    _state.undo = std::make_unique<Scintilla::Internal::UndoHistory>();
}
void EditorStateReader::NextAction() noexcept {
    _part = _action == _actions ? Part::Done : Part::ActionHeader;
    _recordOffset = 0;
}
void EditorStateReader::ReadRecord() {
    using namespace Scintilla::Internal;
    if (_part == Part::Header) {
        Require(Get(_record, 0) == Magic && Get(_record, 1) == 1);
        _state.documentLength = Bounded(Get(_record, 2), INT32_MAX);
        _state.sequence = Get(_record, 3);
        _actions = Bounded(Get(_record, 4), MaximumEditorStateActions);
        _current = static_cast<int>(Bounded(Get(_record, 5), _actions));
        _save = static_cast<int>(Bounded(Get(_record, 6), _actions + 1)) - 1;
        _detach = static_cast<int>(Bounded(Get(_record, 7), _actions + 1)) - 1;
        Require(_save < 0 || _detach == -1);
        _selections = Bounded(Get(_record, 8), MaximumEditorStateSelections);
        Require(_selections > 0 && HeaderWords * 8 + _selections * RangeWords * 8 + _actions * 24 <= _expectedBytes);
        auto &view = _state.view;
        view.main = Bounded(Get(_record, 9), _selections - 1);
        view.mode = Bounded(Get(_record, 10), 4);
        view.moveExtends = Boolean(Get(_record, 11));
        view.tabWidth = Bounded(Get(_record, 12), 256); Require(view.tabWidth > 0);
        view.indent = Bounded(Get(_record, 13), 256);
        const auto flags = Bounded(Get(_record, 14), 15);
        view.readOnly = (flags & 1) != 0; view.useTabs = (flags & 2) != 0;
        view.overtype = (flags & 4) != 0; view.additionalSelectionTyping = (flags & 8) != 0;
        view.virtualSpaceOptions = Bounded(Get(_record, 15), 7);
        view.multiPaste = Bounded(Get(_record, 16), 1);
        view.hasPreferredX = Boolean(Get(_record, 17));
        view.preferredXDips = std::bit_cast<double>(Get(_record, 18));
        Require(std::isfinite(view.preferredXDips) && std::abs(view.preferredXDips) <= 1e12);
        view.preferredFromRight = Boolean(Get(_record, 19));
        _state.collectingUndo = Boolean(Get(_record, 20));
        view.rectangle = GetRange(_record, 21); ValidateRange(view.rectangle, _state.documentLength);
        view.selections.reserve(static_cast<size_t>(_selections));
        _part = Part::Selection;
    } else if (_part == Part::Selection) {
        const auto range = GetRange(_record, 0);
        ValidateRange(range, _state.documentLength);
        _state.view.selections.push_back(range);
        if (_state.view.selections.size() == _selections) NextAction();
    } else {
        const auto type = Bounded(Get(_record, 0), 0x102);
        const auto position = Get(_record, 1);
        _textRemaining = Get(_record, 2);
        ValidateAction(static_cast<int>(type), position, _textRemaining);
        Require(_textRemaining <= _expectedBytes - _received);
        _state.undo->PushUndoActionType(static_cast<int>(type), static_cast<Sci::Position>(position));
        if (_textRemaining) _part = Part::ActionText;
        else { ++_action; NextAction(); }
    }
    _recordOffset = 0;
}
void EditorStateReader::Feed(std::span<const uint8_t> input) {
    Require(input.size() <= _expectedBytes - _received);
    while (!input.empty()) {
        Require(_part != Part::Done);
        if (_part == Part::ActionText) {
            const auto count = static_cast<size_t>(std::min<uint64_t>(input.size(), _textRemaining));
            _state.undo->AppendLastUndoActionText({reinterpret_cast<const char *>(input.data()), count});
            _textRemaining -= count; _received += count; input = input.subspan(count);
            if (!_textRemaining) {
                _state.undo->ShareImportedReplacement();
                ++_action;
                NextAction();
            }
        } else {
            const size_t size = _part == Part::Header ? HeaderWords * 8 : _part == Part::Selection ? RangeWords * 8 : 24;
            const auto count = std::min(size - _recordOffset, input.size());
            std::memcpy(_record.data() + _recordOffset, input.data(), count);
            _recordOffset += count; _received += count; input = input.subspan(count);
            if (_recordOffset == size) ReadRecord();
        }
    }
}
EditorState EditorStateReader::Finish(uint64_t expectedDocumentLength, uint64_t expectedSequence) {
    Require(_part == Part::Done && _received == _expectedBytes && _state.undo &&
        _state.documentLength == expectedDocumentLength && _state.sequence == expectedSequence);
    ValidateView(_state.view, _state.documentLength);
    CheckReplay(*_state.undo, _current, _state.documentLength);
    _state.undo->SetSavePoint(_save);
    _state.undo->SetDetachPoint(_detach);
    _state.undo->SetCurrent(_current, static_cast<intptr_t>(_state.documentLength));
    return std::move(_state);
}
}
