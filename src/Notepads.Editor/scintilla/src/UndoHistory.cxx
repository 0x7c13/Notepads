// Scintilla source code edit control
/** @file UndoHistory.cxx
 ** Manages undo for the document.
 **/
// Copyright 1998-2024 by Neil Hodgson <neilh@scintilla.org>
// The License.txt file describes the conditions under which this software may be distributed.

// Modifications Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
// See LICENSE.txt in the project root for the Notepads modifications.

#include <cstddef>
#include <cstdlib>
#include <cstdint>
#include <cassert>
#include <cstring>
#include <cstdio>
#include <cstdarg>
#include <climits>

#include <stdexcept>
#include <utility>
#include <string>
#include <string_view>
#include <vector>
#include <optional>
#include <algorithm>
#include <memory>
#include <functional>

#include "ScintillaTypes.h"

#include "Debugging.h"

#include "Position.h"
#include "SplitVector.h"
#include "Partitioning.h"
#include "RunStyles.h"
#include "SparseVector.h"
#include "ChangeHistory.h"
#include "CellBuffer.h"
#include "UndoHistory.h"

namespace Scintilla::Internal {

template <typename T>
void VectorTruncate(std::vector<T> &v, size_t length) noexcept {
	v.erase(v.begin() + length, v.end());
}

constexpr size_t byteMask = UINT8_MAX;
constexpr size_t byteBits = 8;

size_t ReadValue(const uint8_t *bytes, size_t length) noexcept {
	size_t value = 0;
	for (size_t i = 0; i < length; i++) {
		value = (value << byteBits) + bytes[i];
	}
	return value;
}

void WriteValue(uint8_t *bytes, size_t length, size_t value) noexcept {
	while (length != 0) {
		--length;
		bytes[length] = value & byteMask;
		value = value >> byteBits;
	}
}

size_t ScaledVector::Size() const noexcept {
	return bytes.size() / element.size;
}

size_t ScaledVector::ValueAt(size_t index) const noexcept {
	return ReadValue(bytes.data() + (index * element.size), element.size);
}

intptr_t ScaledVector::SignedValueAt(size_t index) const noexcept {
	return ReadValue(bytes.data() + (index * element.size), element.size);
}

constexpr SizeMax ElementForValue(size_t value) noexcept {
	size_t maxN = byteMask;
	size_t i = 1;
	while (value > byteMask) {
		i++;
		value >>= byteBits;
		maxN = (maxN << byteBits) + byteMask;
	}
	return { i, maxN };
}

// Repeated joins append two actions at a time. Reserving the exact new
// size on every join defeats the normal amortized growth of the vectors.
template <typename Buffer>
static void ReserveForAppend(Buffer &buffer, size_t required) {
	const size_t capacity = buffer.capacity();
	if (required <= capacity) return;
	const size_t growth = std::min(capacity / 2, buffer.max_size() - capacity);
	buffer.reserve(std::max(required, capacity + growth));
}

void ScaledVector::Reserve(size_t count, size_t value) {
	// Check if value fits, if not then expand
	if (value > element.maxValue) {
		const SizeMax elementForValue = ElementForValue(value);
		const size_t length = bytes.size() / element.size;
		if (std::max(count, length) > bytes.max_size() / elementForValue.size) throw std::bad_alloc();
		std::vector<uint8_t> bytesNew;
		bytesNew.reserve(elementForValue.size * std::max(count, length));
		bytesNew.resize(elementForValue.size * length);
		for (size_t i = 0; i < length; i++) {
			const uint8_t *source = bytes.data() + (i * element.size);
			uint8_t *destination = bytesNew.data() + ((i+1) * elementForValue.size) - element.size;
			memcpy(destination, source, element.size);
		}
		std::swap(bytes, bytesNew);
		element = elementForValue;
	} else {
		if (count > bytes.max_size() / element.size) throw std::bad_alloc();
		ReserveForAppend(bytes, count * element.size);
	}
}

void ScaledVector::SetValueAt(size_t index, size_t value) {
	if (value > element.maxValue) Reserve(Size(), value);
	WriteValue(bytes.data() + (index * element.size), element.size, value);
}

void ScaledVector::ClearValueAt(size_t index) noexcept {
	// 0 fits in any size element so no expansion needed so no exceptions
	WriteValue(bytes.data() + (index * element.size), element.size, 0);
}

void ScaledVector::Clear() noexcept {
	bytes.clear();
}

void ScaledVector::Truncate(size_t length) noexcept {
	VectorTruncate(bytes, length * element.size);
	assert(bytes.size() == length * element.size);
}

void ScaledVector::ReSize(size_t length) {
	bytes.resize(length * element.size);
}

void ScaledVector::PushBack() {
	bytes.resize(bytes.size() + element.size);
}

size_t ScaledVector::SizeInBytes() const noexcept {
	return bytes.size();
}

UndoActionType::UndoActionType() noexcept : at(ActionType::insert), mayCoalesce(false) {
}

UndoActions::UndoActions() noexcept = default;

void UndoActions::Truncate(size_t length) noexcept {
	VectorTruncate(types, length);
	assert(types.size() == length);
	positions.Truncate(length);
	lengths.Truncate(length);
}

void UndoActions::PushBack() {
	types.emplace_back();
	positions.PushBack();
	lengths.PushBack();
}

void UndoActions::Clear() noexcept {
	types.clear();
	positions.Clear();
	lengths.Clear();
}

intptr_t UndoActions::SSize() const noexcept {
	return types.size();
}

void UndoActions::Create(size_t index, ActionType at_, Sci::Position position_, Sci::Position lenData_, bool mayCoalesce_) {
	types[index].joined = false;
	types[index].at = at_;
	types[index].mayCoalesce = mayCoalesce_;
	positions.SetValueAt(index, position_);
	lengths.SetValueAt(index, lenData_);
}

bool UndoActions::AtStart(size_t index) const noexcept {
	if (index == 0) {
		return true;
	}
	return !types[index-1].mayCoalesce;
}

size_t UndoActions::LengthTo(size_t index) const noexcept {
	size_t sum = 0;
	for (size_t act = 0; act < index; act++) {
		sum += StoredLength(act);
	}
	return sum;
}

Sci::Position UndoActions::Position(int action) const noexcept {
	return positions.SignedValueAt(action);
}
Sci::Position UndoActions::Length(int action) const noexcept {
	return lengths.SignedValueAt(action);
}

void ScrapStack::Clear() noexcept {
	stack.clear();
	current = 0;
}

void ScrapStack::Reserve(size_t extra) {
#ifdef NOTEPADS_NATIVE_BIDI_TESTS
	CheckStyleAllocationForTesting(5);
#endif
	if (extra > stack.max_size() - current) throw std::bad_alloc();
	ReserveForAppend(stack, current + extra);
}

const char *ScrapStack::Push(const char *text, size_t length) {
	if (current < stack.length()) {
		stack.resize(current);
	}
	stack.append(text, length);
	current = stack.length();
	return stack.data() + current - length;
}

void ScrapStack::SetCurrent(size_t position) noexcept {
	current = position;
}

void ScrapStack::MoveForward(size_t length) noexcept {
	if ((current + length) <= stack.length()) {
		current += length;
	}
}

void ScrapStack::MoveBack(size_t length) noexcept {
	if (current >= length) {
		current -= length;
	}
}

const char *ScrapStack::CurrentText() const noexcept {
	return stack.data() + current;
}

const char *ScrapStack::TextAt(size_t position) const noexcept {
	return stack.data() + position;
}

// The undo history stores a sequence of user operations that represent the user's view of the
// commands executed on the text.
// Each user operation contains a sequence of text insertion and text deletion actions.
// All the user operations are stored in a list of individual actions.
// A false 'mayCoalesce' flag acts as an end to a user operation.
// Initially there are no actions in the history.
// As each action is performed, it is recorded in the history. The action may either become
// part of the current user operation or may start a new user operation. If it is to be part of the
// current operation, then 'mayCoalesce' is true. If it is to be part of a new operation, the
// 'mayCoalesce' flag of the previous action is set false.
// The decision of whether to start a new user operation is based upon two factors. If a
// compound operation has been explicitly started by calling BeginUndoAction and no matching
// EndUndoAction (these calls nest) has been called, then the action is coalesced into the current
// operation. If there is no outstanding BeginUndoAction call then a new operation is started
// unless it looks as if the new action is caused by the user typing or deleting a stream of text.
// Sequences that look like typing or deletion are coalesced into a single user operation.

int UndoHistory::PreviousAction() const noexcept {
	return currentAction - 1;
}

UndoHistory::UndoHistory() {
	scraps = std::make_unique<ScrapStack>();
}

UndoHistory::~UndoHistory() noexcept = default;

namespace {
template <typename Container>
void CopyChecked(Container &target, const Container &source, size_t length, const std::function<void()> &check) {
	assert(length <= source.size());
	target.reserve(length);
	for (size_t offset = 0; offset < length;) {
		if (check) check();
		const auto count = std::min(size_t{65536}, length - offset);
		target.insert(target.end(), source.begin() + offset, source.begin() + offset + count);
		offset += count;
	}
}
}

void ScaledVector::CopyFrom(const ScaledVector &other, size_t count, const std::function<void()> &check) {
	element = other.element;
	CopyChecked(bytes, other.bytes, PrefixBytes(count), check);
}

void ScrapStack::CopyFrom(const ScrapStack &other, const std::function<void()> &check, size_t extraBytes) {
	if (check) check();
	const auto length = extraBytes ? other.current : other.stack.size();
	if (extraBytes > stack.max_size() - length) throw std::bad_alloc();
	stack.reserve(length + extraBytes);
	for (size_t offset = 0; offset < length;) {
		if (check) check();
		const auto count = std::min(size_t{65536}, length - offset);
		stack.append(other.stack.data() + offset, count);
		offset += count;
	}
	current = other.current;
}

bool JoinedLines::Covers(size_t removed, size_t inserted) const noexcept {
	// Validate both spans once, before relying on them for noexcept replay.
	size_t start = 0, written = 0;
	for (const uint32_t entry : breaks) {
		const size_t offset = entry >> 3;
		if (offset < start || offset >= removed) return false;
		written += offset - start + (entry & 1);
		start = offset + 1 + ((entry >> 1) & 3);
	}
	return start == removed && written == inserted;
}

void JoinedLines::Render(char *output) const noexcept {
	size_t start = 0;
	for (const uint32_t entry : breaks) {
		const size_t offset = entry >> 3;
		const size_t length = offset - start;
		if (length) {
			std::memcpy(output, original.data() + start, length);
			output += length;
		}
		if (entry & 1) *output++ = ' ';
		start = offset + 1 + ((entry >> 1) & 3);
	}
	assert(start == original.size());
}

const std::shared_ptr<const JoinedLines> &UndoHistory::JoinAt(int action) const noexcept {
	static const std::shared_ptr<const JoinedLines> none;
	if (action < 0 || action >= Actions() || !actions.types[action].joined) return none;
	const auto found = std::lower_bound(joins.begin(), joins.end(), action,
		[](const JoinedAction &entry, int index) { return entry.index < index; });
	assert(found != joins.end() && found->index == action);
	return found->lines;
}

const char *UndoHistory::JoinedText(int action, JoinBuffer &buffer) const noexcept {
	const auto &lines = JoinAt(action);
	if (actions.types[action].at == ActionType::remove)
		return lines->original.data();
	if (lines->breaks.empty())
		return lines->replacement.data();
	if (buffer.index != action) {
		lines->Render(buffer.text.data());
		buffer.index = action;
	}
	return buffer.text.data();
}

void UndoHistory::TruncateJoins(int count, bool keepBuffers) noexcept {
	if (joins.empty()) return;
	while (!joins.empty() && joins.back().index >= count)
		joins.pop_back();
	if (replay.index >= count) replay.index = -1;
	if (query.index >= count) query.index = -1;
	if (joins.empty() && !keepBuffers) {
		query = {};
		replay = {};
	}
}

void UndoHistory::ReserveJoin(size_t position, size_t removed, size_t inserted, bool needsReplay) {
	const size_t count = static_cast<size_t>(currentAction) + 2;
	ReserveForAppend(actions.types, count);
	actions.positions.Reserve(count, position);
	actions.lengths.Reserve(count, std::max(removed, inserted));
	ReserveForAppend(joins, joins.size() + 2);
	if (!needsReplay) return;
	// Replay and history queries are noexcept. Allocate before deleting.
	// A slightly larger second batch should not grow each buffer by 50%.
	// Reserve explicitly, rounding up to avoid repeated near-equal allocations.
	for (auto *buffer : { &replay, &query }) {
		if (buffer->text.size() < inserted) {
			constexpr size_t granularity = 64 * 1024;
			buffer->text.reserve((inserted + granularity - 1) / granularity * granularity);
			buffer->text.resize(inserted);
		}
	}
}

size_t UndoHistory::MemoryUsage(bool forAppend) const noexcept {
	const size_t count = forAppend ? currentAction : actions.types.size();
	size_t shared = 0, longest = 0;
	for (const auto &entry : joins) {
		if (static_cast<size_t>(entry.index) >= count) break;
		shared += sizeof(JoinedAction);
		// Append preparation only budgets the clone's additional allocations.
		if (!forAppend && actions.types[entry.index].at == ActionType::remove)
			shared += entry.lines->original.capacity() + entry.lines->replacement.capacity() +
				entry.lines->breaks.capacity() * sizeof(uint32_t);
		if (!entry.lines->breaks.empty() && actions.types[entry.index].at == ActionType::insert)
			longest = std::max(longest, static_cast<size_t>(actions.Length(entry.index)));
	}
	const size_t buffers = forAppend ? 2 * longest : replay.text.capacity() + query.text.capacity();
	return shared + buffers + count * sizeof(UndoActionType) + actions.positions.PrefixBytes(count) +
		actions.lengths.PrefixBytes(count) + (forAppend ? scraps->CurrentOffset() : scraps->MemoryUsage());
}

std::unique_ptr<UndoHistory> UndoHistory::Clone(const std::function<void()> &check, size_t appendBytes) const {
	// A nonempty replacement will branch at currentAction. Keep redo in
	// the original for rollback, but don't copy it just to discard it.
	const size_t count = appendBytes ? currentAction : actions.types.size();
	auto copy = std::make_unique<UndoHistory>();
	CopyChecked(copy->actions.types, actions.types, count, check);
	copy->actions.positions.CopyFrom(actions.positions, count, check);
	copy->actions.lengths.CopyFrom(actions.lengths, count, check);
	size_t longest = 0;
	for (const auto &entry : joins) {
		if (static_cast<size_t>(entry.index) >= count) break;
		copy->joins.push_back(entry);
		if (!entry.lines->breaks.empty() && actions.types[entry.index].at == ActionType::insert)
			longest = std::max(longest, static_cast<size_t>(actions.Length(entry.index)));
	}
	copy->query.text.resize(longest);
	copy->replay.text.resize(longest);
	copy->currentAction = currentAction;
	copy->undoSequenceDepth = undoSequenceDepth;
	copy->savePoint = savePoint;
	copy->tentativePoint = tentativePoint;
	copy->detach = detach;
	copy->scraps->CopyFrom(*scraps, check, appendBytes);
	// Text() may update this acceleration cache during a read-only UI query.
	// It is not part of undo state and is rebuilt lazily by the independent clone.
	copy->memory.reset();
	return copy;
}

void UndoHistory::ReserveReplacement(size_t position, size_t removed, size_t inserted) {
	const size_t count = static_cast<size_t>(currentAction) + (removed && inserted ? 2 : 1);
	scraps->Reserve(removed + inserted);
	ReserveForAppend(actions.types, count);
	actions.positions.Reserve(count, position);
	actions.lengths.Reserve(count, std::max(removed, inserted));
}

UndoHistory::AppendMark UndoHistory::MarkAppend() const noexcept {
	assert(!CanRedo() && !UndoSequenceDepth() && !TentativeActive());
	// TentativeUndo can truncate the action list while leaving unused
	// tentative text beyond the active cursor in the scrap buffer.
	return {currentAction, savePoint, detach, scraps->CurrentOffset(),
		currentAction > 0 && actions.types[PreviousAction()].mayCoalesce};
}

void UndoHistory::RollBackAppend(AppendMark mark) noexcept {
	// Each vector may have grown independently before a failed append.
	TruncateJoins(mark.action);
	actions.Truncate(mark.action);
	scraps->Truncate(mark.payload);
	currentAction = mark.action;
	if (currentAction) actions.types[PreviousAction()].mayCoalesce = mark.coalesce;
	undoSequenceDepth = 0;
	savePoint = mark.save;
	detach = mark.detached;
	memory.reset();
}

const char *UndoHistory::AppendAction(ActionType at, Sci::Position position, const char *data, Sci::Position lengthData,
	bool &startSequence, bool mayCoalesce, const std::shared_ptr<const JoinedLines> &join) {
	//Platform::DebugPrintf("%% %d action %d %d %d\n", at, position, lengthData, currentAction);
	//Platform::DebugPrintf("^ %d action %d %d\n", actions[currentAction - 1].at,
	//	actions[currentAction - 1].position, actions[currentAction - 1].lenData);
	if (currentAction < savePoint) {
		savePoint = -1;
		if (!detach) {
			detach = currentAction;
		}
	} else if (detach && (*detach > currentAction)) {
		detach = currentAction;
	}
	if (undoSequenceDepth > 0) {
		// Actions not at top level are always coalesced unless this is after return to top level
		mayCoalesce = true;
	}
	bool coalesce = true;
	if (currentAction >= 1) {
		int targetAct = currentAction - 1;
		if (0 == undoSequenceDepth) {
			// Top level actions may not always be coalesced
			// Container actions may forward the coalesce state of Scintilla Actions.
			while ((targetAct > 0) && (actions.types[targetAct].at == ActionType::container) && actions.types[targetAct].mayCoalesce) {
				targetAct--;
			}
			// See if current action can be coalesced into previous action
			// Will work if both are inserts or deletes and position is same
			if ((currentAction == savePoint) || (currentAction == tentativePoint)) {
				coalesce = false;
			} else if (!mayCoalesce || !actions.types[targetAct].mayCoalesce) {
				coalesce = false;
			} else if (at == ActionType::container || actions.types[targetAct].at == ActionType::container) {
				;	// A coalescible containerAction
			} else if ((at != actions.types[targetAct].at)) { // } && (!actions.AtStart(targetAct))) {
				coalesce = false;
			} else if ((at == ActionType::insert) &&
			           (position != (actions.Position(targetAct) + actions.Length(targetAct)))) {
				// Insertions must be immediately after to coalesce
				coalesce = false;
			} else if (at == ActionType::remove) {
				if ((lengthData == 1) || (lengthData == 2)) {
					if ((position + lengthData) == actions.Position(targetAct)) {
						; // Backspace -> OK
					} else if (position == actions.Position(targetAct)) {
						; // Delete -> OK
					} else {
						// Removals must be at same position to coalesce
						coalesce = false;
					}
				} else {
					// Removals must be of one character to coalesce
					coalesce = false;
				}
			} else {
				// Action coalesced.
			}

		} else {
			// Actions not at top level are always coalesced unless this is after return to top level
			if (!actions.types[targetAct].mayCoalesce)
				coalesce = false;
		}
	} else {
		coalesce = false;
	}
	startSequence = !coalesce;
	// Maybe close previous action
	if ((currentAction > 0) && startSequence) {
		actions.types[PreviousAction()].mayCoalesce = false;
	}
	const char *dataNew = join ? data : lengthData ? scraps->Push(data, lengthData) : nullptr;
	if (CanRedo()) {
		TruncateJoins(currentAction, join != nullptr);
		memory.reset();
	}
	if (currentAction >= actions.SSize()) {
		actions.PushBack();
	} else {
		actions.Truncate(currentAction+1);
	}
	actions.Create(currentAction, at, position, lengthData, mayCoalesce);
	if (join) {
		joins.push_back({currentAction, join});
		actions.types[currentAction].joined = true;
	}
	currentAction++;
	return dataNew;
}

void UndoHistory::BeginUndoAction(bool mayCoalesce) noexcept {
	if (undoSequenceDepth == 0) {
		if (currentAction > 0) {
			actions.types[PreviousAction()].mayCoalesce = mayCoalesce;
		}
	}
	undoSequenceDepth++;
}

void UndoHistory::EndUndoAction() noexcept {
	PLATFORM_ASSERT(undoSequenceDepth > 0);
	undoSequenceDepth--;
	if (0 == undoSequenceDepth) {
		if (currentAction > 0) {
			actions.types[PreviousAction()].mayCoalesce = false;
		}
	}
}

int UndoHistory::UndoSequenceDepth() const noexcept {
	return undoSequenceDepth;
}

bool UndoHistory::AfterUndoSequenceStart() const noexcept {
	if (currentAction == 0) {
		return false;
	}
	// Count back to last sequence start?
	return !actions.AtStart(currentAction-1);
}

void UndoHistory::DropUndoSequence() noexcept {
	undoSequenceDepth = 0;
}

void UndoHistory::DeleteUndoHistory() noexcept {
	actions.Clear();
	joins.clear();
	query = {};
	replay = {};
	currentAction = 0;
	savePoint = 0;
	tentativePoint = -1;
	scraps->Clear();
	memory = {};
}

int UndoHistory::Actions() const noexcept {
	return static_cast<int>(actions.SSize());
}

void UndoHistory::SetSavePoint(int action) noexcept {
	savePoint = action;
}

int UndoHistory::SavePoint() const noexcept {
	return savePoint;
}

void UndoHistory::SetSavePoint() noexcept {
	savePoint = currentAction;
	detach.reset();
}

bool UndoHistory::IsSavePoint() const noexcept {
	return savePoint == currentAction;
}

bool UndoHistory::BeforeSavePoint() const noexcept {
	return (savePoint < 0) || (savePoint > currentAction);
}

bool UndoHistory::PreviousBeforeSavePoint() const noexcept {
	return (savePoint < 0) || (savePoint >= currentAction);
}

bool UndoHistory::BeforeReachableSavePoint() const noexcept {
	return (savePoint > 0) && (savePoint > currentAction);
}

bool UndoHistory::AfterSavePoint() const noexcept {
	return (savePoint >= 0) && (savePoint <= currentAction);
}

void UndoHistory::SetDetachPoint(int action) noexcept {
	if (action == -1) {
		detach = {};
	} else {
		detach = action;
	}
}

int UndoHistory::DetachPoint() const noexcept {
	return detach.value_or(-1);
}

bool UndoHistory::AfterDetachPoint() const noexcept {
	return detach && (*detach < currentAction);
}

bool UndoHistory::AfterOrAtDetachPoint() const noexcept {
	return detach && (*detach <= currentAction);
}

intptr_t UndoHistory::Delta(int action) const noexcept {
	intptr_t sizeChange = 0;
	for (int act = 0; act < action; act++) {
		const intptr_t lengthChange = actions.Length(act);
		sizeChange += (actions.types[act].at == ActionType::insert) ? lengthChange : -lengthChange;
	}
	return sizeChange;
}

bool UndoHistory::Validate(intptr_t lengthDocument) const noexcept {
	// Check history for validity
	const intptr_t sizeChange = Delta(currentAction);
	if (sizeChange > lengthDocument) {
		// Current document size too small for changes made in undo history.
		return false;
	}
	const intptr_t lengthOriginal = lengthDocument - sizeChange;
	intptr_t lengthCurrent = lengthOriginal;
	for (int act = 0; act < actions.SSize(); act++) {
		const intptr_t lengthChange = actions.Length(act);
		if (actions.types[act].at == ActionType::container) {
			if (lengthChange != 0)
				return false;
			continue;
		}
		if (actions.Position(act) > lengthCurrent) {
			// Change outside document.
			return false;
		}
		lengthCurrent += (actions.types[act].at == ActionType::insert) ? lengthChange : -lengthChange;
		if (lengthCurrent < 0) {
			return false;
		}
	}
	return true;
}

void UndoHistory::SetCurrent(int action, intptr_t lengthDocument) {
	if (action < 0 || action > Actions()) throw std::out_of_range("Undo cursor outside history");
	// Find position in scraps for action
	memory = {};
	const size_t lengthSum = actions.LengthTo(action);
	scraps->SetCurrent(lengthSum);
	currentAction = action;
	if (!Validate(lengthDocument)) {
		currentAction = 0;
		DeleteUndoHistory();
		throw std::runtime_error("UndoHistory::SetCurrent: invalid undo history.");
	}
}

int UndoHistory::Current() const noexcept {
	return currentAction;
}

int UndoHistory::Type(int action) const noexcept {
	const int baseType = static_cast<int>(actions.types[action].at);
	const int open = actions.types[action].mayCoalesce ? coalesceFlag : 0;
	return baseType | open;
}

Sci::Position UndoHistory::Position(int action) const noexcept {
	return actions.Position(action);
}

Sci::Position UndoHistory::Length(int action) const noexcept {
	return actions.Length(action);
}

std::string_view UndoHistory::Text(int action) noexcept {
	if (action < 0 || action >= Actions()) return {};
	if (action == 0) {
		memory = {};
	}
	int act = 0;
	size_t position = 0;
	if (memory && memory->act <= action) {
		act = memory->act;
		position = memory->position;
	}
	for (; act < action; act++) {
		position += actions.StoredLength(act);
	}
	const size_t length = actions.Length(action);
	const char *scrap = actions.types[action].joined ? JoinedText(action, query) : scraps->TextAt(position);
	memory = {action, position};
	return {scrap, length};
}

void UndoHistory::PushUndoActionType(int type, Sci::Position position) {
	actions.PushBack();
	actions.Create(actions.SSize()-1, static_cast<ActionType>(type & byteMask),
		position, 0, type & coalesceFlag);
}

void UndoHistory::ChangeLastUndoActionText(size_t length, const char *text) {
	if (actions.SSize() == 0 || actions.types.back().joined || (!text && length != 0)) return;
	const auto action = actions.SSize() - 1;
	assert(actions.lengths.ValueAt(action) == 0);
	actions.lengths.SetValueAt(action, length);
	scraps->Push(text ? text : "", length);
}

void UndoHistory::AppendLastUndoActionText(std::string_view text) {
	if (!actions.SSize() || actions.types.back().joined)
		throw std::logic_error("No writable import action");
	const size_t action = static_cast<size_t>(actions.SSize() - 1);
	const size_t length = actions.lengths.ValueAt(action);
	if (text.size() > static_cast<size_t>(PTRDIFF_MAX) - length)
		throw std::length_error("Undo action text exceeds the position range.");
	scraps->Push(text.data(), text.size());
	actions.lengths.SetValueAt(action, length + text.size());
}

// A later transfer may need to emit individual separators to fit its
// byte limit. Recover the map only if every retained byte and space matches.
static bool MapImportedJoin(JoinedLines &pair, std::string_view output, bool leadingSpace) {
	const std::string_view input = pair.original;
	pair.breaks.clear();
	for (size_t start = 0; start < input.size();) {
		// Keep the same short-row representation as LinesJoin.
		if (pair.breaks.size() >= input.size() / JoinedLines::minimumMappedRowBytes) return false;
		const size_t at = input.find_first_of("\r\n", start);
		const auto row = input.substr(start, at - start);
		if (!output.starts_with(row)) return false;
		output.remove_prefix(row.size());
		const bool space = start == 0 ? leadingSpace : !row.empty() && row.back() != ' ';
		if (space) {
			if (!output.starts_with(' ')) return false;
			output.remove_prefix(1);
		}
		const size_t width = input.substr(at).starts_with("\r\n") ? 2 : 1;
		pair.Add(at, width, space);
		start = at + width;
	}
	return output.empty();
}

void UndoHistory::ShareImportedReplacement() {
	// The transfer format represents a joined batch as two ordinary
	// actions. Restore shared ownership for multiline replacement pairs
	// so a concurrent save can keep either form during undo and redo.
	const int insert = Actions() - 1;
	const int remove = insert - 1;
	if (remove < 0 || actions.types[insert].at != ActionType::insert ||
		actions.types[remove].at != ActionType::remove || !actions.types[remove].mayCoalesce ||
		actions.types[remove].joined || actions.types[insert].joined ||
		actions.Position(remove) != actions.Position(insert)) return;
	const size_t removed = actions.Length(remove);
	const size_t inserted = actions.Length(insert);
	// A batched join starts and ends on a separator and never grows.
	// Leave individual separator edits and ordinary typing in scraps.
	if (removed < 3 || removed > 8 * 1024 * 1024 || !inserted || inserted > removed ||
		removed + inserted > scraps->CurrentOffset()) return;
	const size_t start = scraps->CurrentOffset() - removed - inserted;
	const auto bytes = scraps->TextAt(start);
	const auto eol = [](char ch) { return ch == '\r' || ch == '\n'; };
	if (!eol(bytes[0]) || !eol(bytes[removed - 1])) return;
	auto pair = std::make_shared<JoinedLines>();
	pair->original.assign(bytes, removed);
	const std::string_view output(bytes + removed, inserted);
	// The byte before the first separator is outside the batch. Check
	// both possible leading-space choices against the actual wire text.
	if (!MapImportedJoin(*pair, output, false) &&
		!(output.front() == ' ' && MapImportedJoin(*pair, output, true))) {
		std::vector<uint32_t>().swap(pair->breaks);
		pair->replacement.assign(output);
	}
	ReserveJoin(actions.Position(remove), removed, inserted, !pair->breaks.empty());
	joins.push_back({remove, pair});
	joins.push_back({insert, pair});
	actions.types[remove].joined = actions.types[insert].joined = true;
	scraps->Truncate(start);
	memory.reset();
}

void UndoHistory::SetTentative(int action) noexcept {
	tentativePoint = action;
}

int UndoHistory::TentativePoint() const noexcept {
	return tentativePoint;
}

void UndoHistory::TentativeStart() noexcept {
	tentativePoint = currentAction;
}

void UndoHistory::TentativeCommit() noexcept {
	tentativePoint = -1;
	// Truncate undo history
	TruncateJoins(currentAction);
	actions.Truncate(currentAction);
	memory.reset();
}

bool UndoHistory::TentativeActive() const noexcept {
	return tentativePoint >= 0;
}

int UndoHistory::TentativeSteps() const noexcept {
	// Drop any trailing startAction
	if (tentativePoint >= 0)
		return currentAction - tentativePoint;
	return -1;
}

bool UndoHistory::CanUndo() const noexcept {
	return (currentAction > 0) && (actions.SSize() != 0);
}

int UndoHistory::StartUndo() const noexcept {
	assert(currentAction >= 0);

	// Count the steps in this action
	if (currentAction == 0) {
		return 0;
	}

	int act = currentAction - 1;

	while (act > 0 && !actions.AtStart(act)) {
		act--;
	}
	return currentAction - act;
}

// Inspect successive actions without moving the real history cursor. A relative
// offset avoids rescanning the scrap stack for every step in a backwards group.
Action UndoHistory::ReplayStep(bool redo, int step, ptrdiff_t &offset) const noexcept {
	const int index = redo ? currentAction + step : PreviousAction() - step;
	const auto type = actions.types[index];
	const auto length = actions.Length(index);
	const auto stored = type.joined ? 0 : length;
	if (!redo) offset -= stored;
	Action action{type.at, type.mayCoalesce, actions.Position(index), nullptr, length};
	if (length)
		action.data = type.joined ? JoinedText(index, replay) : scraps->CurrentText() + offset;
	if (redo) offset += stored;
	return action;
}

Action UndoHistory::GetUndoStep() const noexcept {
	ptrdiff_t offset = 0;
	return ReplayStep(false, 0, offset);
}

void UndoHistory::CompletedUndoStep() noexcept {
	scraps->MoveBack(actions.StoredLength(PreviousAction()));
	currentAction--;
}

bool UndoHistory::CanRedo() const noexcept {
	return actions.SSize() > currentAction;
}

int UndoHistory::StartRedo() const noexcept {
	// Count the steps in this action

	if (currentAction >= actions.SSize()) {
		// Already at end so can't redo
		return 0;
	}

	// Slightly unusual logic handles case where last action still has mayCoalesce.
	// Could set mayCoalesce of last action to false in StartUndo but this state is
	// visible to applications so should not be changed.
	const int maxAction = Actions() - 1;
	int act = currentAction;
	while (act <= maxAction && actions.types[act].mayCoalesce) {
		act++;
	}
	act = std::min(act, maxAction);
	return act - currentAction + 1;
}

Action UndoHistory::GetRedoStep() const noexcept {
	ptrdiff_t offset = 0;
	return ReplayStep(true, 0, offset);
}

void UndoHistory::CompletedRedoStep() noexcept {
	scraps->MoveForward(actions.StoredLength(currentAction));
	currentAction++;
}

}
